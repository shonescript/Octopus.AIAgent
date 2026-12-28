using System.ComponentModel;
using System.Text;
using Octopus.FreeHand.Shell;
using Octopus.Platform;
using Octopus.Platform.Unix;
using Octopus.Platform.Windows;

namespace Octopus.FreeHand.Tests;

public sealed class BackgroundJobRegistryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus jobs 测试 ").FullName;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string Redact(string value) => value.Replace("synthetic-value", "[redacted]", StringComparison.Ordinal);

    private static BashRequest Request(string command, int seconds = 15) => new(Guid.NewGuid(), "call", command, "", seconds, true);

    private static string FindBash()
    {
        IBashLocator locator = OperatingSystem.IsWindows()
            ? new WindowsBashLocator(new WindowsExecutableLocator())
            : new UnixBashLocator(new UnixExecutableLocator());
        var executable = locator.FindBash();
        Assert.SkipWhen(executable is null, "Bash is unavailable on this host.");
        return executable;
    }

    private string Log(BashResult result) => BackgroundJobRegistry.LogPath(_root, Assert.IsType<string>(result.JobId));

    private static async Task<string> ReadLogAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        return await reader.ReadToEndAsync(cancellationToken);
    }

    private static async Task WaitForLiveOutputAsync(string path, CancellationToken cancellationToken)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(Deadline);
        while (new FileInfo(path).Length == 0) await Task.Delay(15, wait.Token);
    }

    [Fact]
    public async Task StreamsRedactedOutputAcrossTurnsAndKeepsRealExitCode()
    {
        await using var jobs = new BackgroundJobRegistry(_root, Redact);
        using var turn = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var done = new TaskCompletionSource<BashResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = Request("""
            printf 'synthetic-'
            sleep 0.1
            echo value
            while [[ ! -f continue ]]; do sleep 0.05; done
            echo '-----BEGIN PRIVATE KEY-----'
            echo 'sensitive-content'
            echo '-----END PRIVATE KEY-----'
            printf '测试' >&2
            exit 23
            """);
        BashResult? launched = null;
        var start = jobs.StartAsync(new FreeHandShell(), FindBash(), _root, request, result => launched = result, done.SetResult, turn.Token);
        Assert.NotNull(launched);
        Assert.Equal(launched, await start);
        Assert.Equal(BashStatus.BackgroundStarted, launched.Status);
        await turn.CancelAsync();
        var path = Log(launched);
        await WaitForLiveOutputAsync(path, Token);
        Assert.Equal("[redacted]\n", await ReadLogAsync(path, Token));
        Assert.True(jobs.HasActiveJobs);
        Assert.False(done.Task.IsCompleted);
        await File.WriteAllTextAsync(Path.Combine(_root, "continue"), "", Token);
        var result = await done.Task.WaitAsync(Deadline, Token);
        Assert.Equal(new BashResult(BashStatus.Failed, 23, "[redacted]\n[REDACTED PRIVATE KEY]\n测试", false, launched.JobId), result);
        Assert.Equal(result.Output, await ReadLogAsync(path, Token));
        using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task AlreadyCompletedCommandsStillAnnounceLaunchBeforeOneRedactedResult()
    {
        await using var jobs = new BackgroundJobRegistry(_root, Redact);
        var notifications = new List<BashResult>();
        var launch = await jobs.StartAsync(new ImmediateShell(), "bash", _root, Request("fast"),
            notifications.Add, notifications.Add, Token);
        await jobs.DisposeAsync();
        Assert.Equal([launch, new BashResult(BashStatus.Completed, 0, "[redacted]", false, launch.JobId)], notifications);
        Assert.Equal("[redacted]", await ReadLogAsync(Log(launch), Token));
    }

    [Fact]
    public async Task LogFailureTerminatesTheProcessWithoutWritingUnredactedOutput()
    {
        await using var jobs = new BackgroundJobRegistry(_root, _ => throw new IOException("log unavailable"));
        var done = new TaskCompletionSource<BashResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var launch = await jobs.StartAsync(new FreeHandShell(), FindBash(), _root,
            Request("echo synthetic-value; sleep 30", 60), _ => { }, done.SetResult, Token);
        var result = await done.Task.WaitAsync(Deadline, Token);
        Assert.Equal(new BashResult(BashStatus.Failed, null, "", true, launch.JobId), result);
        Assert.Empty(await ReadLogAsync(Log(launch), Token));
    }

    [Fact]
    public async Task CapsUtf8LogAndPreviewWithoutBlockingTheWriter()
    {
        await using var jobs = new BackgroundJobRegistry(_root, Redact);
        var done = new TaskCompletionSource<BashResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = Request("printf '%1048569s测试\\n%300000s' '' ''");
        var launch = await jobs.StartAsync(new FreeHandShell(), FindBash(), _root, request, _ => { }, done.SetResult, Token);
        var result = await done.Task.WaitAsync(Deadline, Token);
        Assert.Equal(BashStatus.Completed, result.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Truncated);
        Assert.Equal(40_000, result.Output.Length);
        var log = Log(launch);
        Assert.InRange(new FileInfo(log).Length, 1_048_570, 1_048_576);
        Assert.EndsWith("\n…\n", await ReadLogAsync(log, Token), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("single", BashStatus.Stopped)]
    [InlineData("close", BashStatus.Stopped)]
    [InlineData("timeout", BashStatus.TimedOut)]
    public async Task StopsProcessTreeAndClosesLogsBeforeReturning(string method, BashStatus expected)
    {
        await using var jobs = new BackgroundJobRegistry(_root, Redact);
        var done = new TaskCompletionSource<BashResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = Request("(echo ready; sleep 2; echo survived > unexpected) & wait", method == "timeout" ? 1 : 10);
        var launch = await jobs.StartAsync(new FreeHandShell(), FindBash(), _root, request, _ => { }, done.SetResult, Token);
        var path = Log(launch);
        await WaitForLiveOutputAsync(path, Token);
        if (method == "single") Assert.True(await jobs.StopAsync(Assert.IsType<string>(launch.JobId)).WaitAsync(Deadline, Token));
        if (method == "close") await jobs.DisposeAsync().AsTask().WaitAsync(Deadline, Token);
        if (method != "timeout") Assert.True(done.Task.IsCompletedSuccessfully);
        var result = await done.Task.WaitAsync(Deadline, Token);
        Assert.Equal(new BashResult(expected, null, "ready", false, launch.JobId), result);
        using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        await Task.Delay(2100, Token);
        Assert.False(File.Exists(Path.Combine(_root, "unexpected")));
        Assert.False(jobs.HasActiveJobs);
    }

    [Fact]
    public async Task TurnStopIsScopedAndRepeatedCloseWaitsForAllFinalNotifications()
    {
        await using var jobs = new BackgroundJobRegistry(_root, Redact);
        var shell = new BlockingShell();
        var first = Request("first");
        var second = Request("second");
        var earlier = new TaskCompletionSource<BashResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completions = new System.Collections.Concurrent.ConcurrentBag<BashResult>();
        var old = await jobs.StartAsync(shell, "bash", _root, first, _ => { }, earlier.SetResult, Token);
        var one = await jobs.StartAsync(shell, "bash", _root, second, _ => { }, completions.Add, Token);
        var two = await jobs.StartAsync(shell, "bash", _root, second with { CallId = "other" }, _ => { }, completions.Add, Token);
        await Task.WhenAll(jobs.StopTurnAsync(second.TurnId), jobs.StopTurnAsync(second.TurnId)).WaitAsync(Deadline, Token);
        Assert.True(jobs.HasActiveJobs);
        Assert.False(earlier.Task.IsCompleted);
        Assert.Equal(2, completions.Count);
        Assert.All(completions, result => Assert.Equal(BashStatus.Stopped, result.Status));
        Assert.Contains(completions, result => result.JobId == one.JobId);
        Assert.Contains(completions, result => result.JobId == two.JobId);
        Assert.False(await jobs.StopAsync(Assert.IsType<string>(two.JobId)));
        await Task.WhenAll(jobs.DisposeAsync().AsTask(), jobs.DisposeAsync().AsTask()).WaitAsync(Deadline, Token);
        Assert.False(jobs.HasActiveJobs);
        Assert.Equal(new BashResult(BashStatus.Stopped, null, "", false, old.JobId), await earlier.Task);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => jobs.StartAsync(shell, "bash", _root, first, _ => { }, earlier.SetResult, Token));
    }

    [Fact]
    public async Task CancellationBeforeSpawnCannotLaunchAndCancellationDuringStartupWaitsForFinalNotification()
    {
        using var turn = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await using var jobs = new BackgroundJobRegistry(_root, Redact);
        var shell = new BlockingShell();
        var request = Request("test");
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            jobs.StartAsync(shell, "bash", _root, request, _ => { }, _ => { }, cancelled.Token));
        Assert.False(shell.Started);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));

        // Hold the startup audit open while the turn is cancelled from another thread.
        var announced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var finished = new List<BashResult>();
        var launch = Task.Run(() => jobs.StartAsync(shell, "bash", _root, request, _ =>
        {
            announced.SetResult();
            if (!release.Wait(Deadline, Token)) throw new TimeoutException();
        }, finished.Add, turn.Token), Token);
        await announced.Task.WaitAsync(Deadline, Token);
        await turn.CancelAsync();
        var stopping = jobs.StopTurnAsync(request.TurnId);
        try
        {
            Assert.True(shell.Started);
            Assert.True(jobs.HasActiveJobs);
            Assert.False(stopping.IsCompleted);
        }
        finally
        {
            release.Set();
        }
        var started = await launch.WaitAsync(Deadline, Token);
        await stopping.WaitAsync(Deadline, Token);
        Assert.Equal(new BashResult(BashStatus.Stopped, null, "", false, started.JobId), Assert.Single(finished));
        Assert.True(shell.Stopped);
        Assert.False(jobs.HasActiveJobs);
        using var exclusive = File.Open(Log(started), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task FailedStartupOrAuditNeverPublishesCompletionOrLeavesAnActiveJob()
    {
        await using var jobs = new BackgroundJobRegistry(_root, Redact);
        var request = Request("test");
        var started = 0;
        var finished = 0;
        await Assert.ThrowsAsync<Win32Exception>(() => jobs.StartAsync(new FreeHandShell(), Path.Combine(_root, "missing"),
            _root, request, _ => started++, _ => finished++, Token));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "jobs")));
        Assert.Equal(0, started);
        Assert.False(jobs.HasActiveJobs);
        var shell = new BlockingShell();
        await Assert.ThrowsAsync<IOException>(() => jobs.StartAsync(shell, "bash", _root, request,
            _ => throw new IOException("audit unavailable"), _ => finished++, Token).WaitAsync(Deadline, Token));
        Assert.False(jobs.HasActiveJobs);
        Assert.True(shell.Stopped);
        Assert.Equal(0, finished);
        var log = Assert.Single(Directory.EnumerateFiles(Path.Combine(_root, "jobs")));
        using var exclusive = File.Open(log, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task RemovesOnlyExpiredJobLogsAndRejectsUntrustedIdentifiers()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "jobs"));
        var old = BackgroundJobRegistry.LogPath(_root, Guid.NewGuid().ToString("N"));
        var recent = BackgroundJobRegistry.LogPath(_root, Guid.NewGuid().ToString("N"));
        var other = Path.Combine(folder.FullName, "manual.log");
        foreach (var path in new[] { old, recent, other }) await File.WriteAllTextAsync(path, "", Token);
        var now = DateTimeOffset.UtcNow;
        File.SetLastWriteTimeUtc(old, now.AddDays(-8).UtcDateTime);
        File.SetLastWriteTimeUtc(other, now.AddDays(-8).UtcDateTime);
        await using var jobs = new BackgroundJobRegistry(_root, Redact);
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(other));
        Assert.Throws<ArgumentException>(() => BackgroundJobRegistry.LogPath(_root, "../history/events"));
    }

    private sealed class ImmediateShell : IFreeHandShell
    {
        public Task<BashResult> RunAsync(string executable, string workingDirectory, BashRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new BashResult(BashStatus.Completed, 0, "synthetic-value", false));
    }

    private sealed class BlockingShell : IFreeHandShell
    {
        internal bool Started { get; private set; }
        internal bool Stopped { get; private set; }

        public async Task<BashResult> RunAsync(string executable, string workingDirectory, BashRequest request, CancellationToken cancellationToken)
        {
            Started = true;
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException();
            }
            finally
            {
                Stopped = true;
            }
        }
    }
}
