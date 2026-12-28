using System.ComponentModel;
using Octopus.FreeHand.Shell;
using Octopus.Platform;
using Octopus.Platform.Unix;
using Octopus.Platform.Windows;

namespace Octopus.FreeHand.Tests;

public sealed class FreeHandShellTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus shell 测试 ").FullName;
    private readonly FreeHandShell _shell = new();

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(@"E:\project dir\测试", "/e/project dir/测试")]
    [InlineData("D:/", "/d/")]
    [InlineData(@"\\server\share\file", "//server/share/file")]
    [InlineData(@"/tmp/x\y", @"/tmp/x\y")]
    public void BashPathHandlesDrivesSharesAndUnixPaths(string input, string expected) =>
        Assert.Equal(expected, FreeHandShell.BashPath(input));

    [Fact]
    public async Task RunsInWorkspaceCombinesOutputAndClosesInput()
    {
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(Path.Combine(_root, "message"), "测试", ct);
        const string command = "[[ -n $BASH_VERSION ]] || exit 1\r\nprintf '%s' \"$(<message)\"\r\necho ' error' >&2\r\nread -r value || exit 7";
        var result = await RunAsync(command, ct);
        Assert.Equal(new BashResult(BashStatus.Failed, 7, "测试 error", false), result);
    }

    [Fact]
    public async Task DoesNotInheritSecretsOrBashStartupScripts()
    {
        var variable = "FREEHAND_TEST_API_KEY_" + Guid.NewGuid().ToString("N");
        var previousStartup = Environment.GetEnvironmentVariable("BASH_ENV");
        var startup = Path.Combine(_root, "startup");
        await File.WriteAllTextAsync(startup, "export FREEHAND_STARTUP=sourced", TestContext.Current.CancellationToken);
        try
        {
            Environment.SetEnvironmentVariable(variable, "synthetic");
            Environment.SetEnvironmentVariable("BASH_ENV", FreeHandShell.BashPath(startup));
            var command = "echo ${" + variable + "-unset} ${BASH_ENV-unset} ${FREEHAND_STARTUP-unset}";
            var result = await RunAsync(command, TestContext.Current.CancellationToken);
            Assert.Equal(new BashResult(BashStatus.Completed, 0, "unset unset unset", false), result);
            Assert.Equal("synthetic", Environment.GetEnvironmentVariable(variable));
        }
        finally
        {
            Environment.SetEnvironmentVariable("BASH_ENV", previousStartup);
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public async Task DrainsBothStreamsAndKeepsTheBeginningAndEndOfLongOutput()
    {
        var result = await RunAsync("printf 'A%100000s' ''; printf '%100000sZ' '' >&2", TestContext.Current.CancellationToken);
        Assert.Equal(BashStatus.Completed, result.Status);
        Assert.True(result.Truncated);
        Assert.Equal(40_000, result.Output.Length);
        Assert.StartsWith("A", result.Output, StringComparison.Ordinal);
        Assert.EndsWith("Z", result.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, false, "echo started > unexpected")]
    [InlineData(86401, false, "echo started > unexpected")]
    [InlineData(1, true, "echo started > unexpected")]
    [InlineData(1, false, "echo started > unexpected\0ignored")]
    public async Task InvalidForegroundRequestNeverLaunches(int seconds, bool background, string command)
    {
        var request = new BashRequest(Guid.NewGuid(), "call", command, "", seconds, background);
        var executable = Path.Combine(_root, "unavailable");
        await Assert.ThrowsAsync<ArgumentException>(() => _shell.RunAsync(executable, _root, request, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
    }

    [Fact]
    public void MissingExecutableFailsBeforeReturningAStartedTask()
    {
        var request = new BashRequest(Guid.NewGuid(), "call", "echo unexpected", "", 10, false);
        var executable = Path.Combine(_root, "missing-bash");
        Task<BashResult>? started = null;
        Assert.Throws<Win32Exception>(() =>
        {
            started = _shell.RunAsync(executable, _root, request, TestContext.Current.CancellationToken);
        });
        Assert.Null(started);
    }

    [Fact]
    public async Task AForegroundCommandCannotLeaveJobsRunningAfterBashExits()
    {
        var ct = TestContext.Current.CancellationToken;
        var result = await RunAsync("(sleep 1; echo survived > unexpected) & echo ok", ct);
        Assert.Equal(new BashResult(BashStatus.Completed, 0, "ok", false), result);
        await Task.Delay(1200, ct);
        Assert.False(File.Exists(Path.Combine(_root, "unexpected")));
    }

    [Fact]
    public async Task TimeoutRetainsPartialOutputAndKillsDescendants()
    {
        var ct = TestContext.Current.CancellationToken;
        var result = await RunAsync("echo started; (sleep 2; echo survived > unexpected) & wait", 1, ct)
            .WaitAsync(TimeSpan.FromSeconds(8), ct);
        Assert.Equal(new BashResult(BashStatus.TimedOut, null, "started", false), result);
        await Task.Delay(1500, ct);
        Assert.False(File.Exists(Path.Combine(_root, "unexpected")));
    }

    [Fact]
    public async Task CancellationStopsProcessTreeAndReportsTheCallerToken()
    {
        var ct = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = RunAsync("(echo ready > started; sleep 1; echo survived > unexpected) & wait", stop.Token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (!File.Exists(Path.Combine(_root, "started"))) await Task.Delay(15, timeout.Token);
        await stop.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal(stop.Token, error.CancellationToken);
        await Task.Delay(1200, ct);
        Assert.False(File.Exists(Path.Combine(_root, "unexpected")));
    }

    private Task<BashResult> RunAsync(string command, CancellationToken cancellationToken) =>
        RunAsync(command, 10, cancellationToken);

    private Task<BashResult> RunAsync(string command, int seconds, CancellationToken cancellationToken) =>
        _shell.RunAsync(FindBash(), _root, new BashRequest(Guid.NewGuid(), "call", command, "", seconds, false), cancellationToken);

    private static string FindBash()
    {
        IBashLocator locator = OperatingSystem.IsWindows()
            ? new WindowsBashLocator(new WindowsExecutableLocator())
            : new UnixBashLocator(new UnixExecutableLocator());
        var executable = locator.FindBash();
        Assert.SkipWhen(executable is null, "Bash is unavailable on this host.");
        return executable;
    }
}
