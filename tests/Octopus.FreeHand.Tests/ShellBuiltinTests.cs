using Octopus.FreeHand.Shell;

namespace Octopus.FreeHand.Tests;

public sealed class ShellBuiltinTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("octopus shell 测试 ").FullName;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData("pwd")]
    [InlineData("echo 'quoted $HOME' \"two words\" '' end")]
    [InlineData("echo -n one\\ two")]
    [InlineData("echo \"\\$HOME \\\"ok\\\"\"")]
    [InlineData("echo a' b'c \"|\" '#' '&&'")]
    [InlineData("basename -- '/root/文 件.txt'")]
    [InlineData("basename /")]
    [InlineData("dirname 'x y/file/'")]
    [InlineData("dirname /file")]
    [InlineData("dirname item")]
    [InlineData("test -d .")]
    [InlineData("[ -e missing ]")]
    [InlineData("[ -f 'file 1' ]")]
    public async Task SimpleCommandsMatchBash(string command)
    {
        await File.WriteAllTextAsync(Path.Combine(_directory, "file 1"), "hello", Token);
        var actual = await BuiltinTest.RunAsync(_directory, command, Token);
        Assert.Equal(await BuiltinTest.BashAsync(_directory, command, Token), actual);
    }

    [Theory]
    [InlineData("echo $HOME")]
    [InlineData("echo \"$(pwd)\"")]
    [InlineData("echo `pwd`")]
    [InlineData("echo 'unterminated")]
    [InlineData("echo dangling\\")]
    [InlineData("echo ~")]
    [InlineData("echo # comment")]
    [InlineData("echo one; pwd")]
    [InlineData("pwd && unknown")]
    [InlineData("pwd || unknown")]
    [InlineData("echo first\r\necho second")]
    [InlineData("cat file 2>&1")]
    [InlineData("echo data >> out")]
    [InlineData("cat <(echo data)")]
    [InlineData("cat *.cs")]
    [InlineData("cat name[ab]")]
    [InlineData("cat /dev/null")]
    [InlineData("cat missing/../file")]
    [InlineData("rg -n text /dev/null")]
    [InlineData("find missing/../folder -type f")]
    [InlineData("cat /proc/self/environ")]
    [InlineData("ls {a,b}")]
    [InlineData("ls | head -c 3")]
    [InlineData("FOO=bar pwd")]
    [InlineData("git commit -m message")]
    [InlineData("git status --invalid")]
    [InlineData("git log | awk '{print $1}'")]
    [InlineData("find . -delete")]
    [InlineData("dotnet build")]
    public void UnsupportedCommandsLeaveTheOriginalRequestToBash(string command) =>
        Assert.Null(ShellBuiltins.TryPlan(command, _directory));

    [Fact]
    public async Task ForegroundUsesNoExecutableAndDoesNotRetryFailures()
    {
        // This file exists but could never start a process, even as a fallback.
        var sentinel = Path.Combine(_directory, "unlaunchable");
        await File.WriteAllTextAsync(sentinel, "value", Token);
        var shell = new FreeHandShell();
        var request = new BashRequest(Guid.NewGuid(), "call", "cat unlaunchable", "", 5, false);
        var result = await shell.RunAsync(sentinel, _directory, request, Token);
        Assert.Equal(new BashResult(BashStatus.Completed, 0, "value", false), result);

        var failure = await shell.RunAsync(sentinel, _directory, request with { Command = "cat absent" }, Token);
        Assert.Equal(BashStatus.Failed, failure.Status);
        Assert.Equal(1, failure.ExitCode);
        Assert.Contains("absent", failure.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RequestsUseIndependentWorkingDirectoriesAndUnderstandBashDrivePaths()
    {
        var other = Directory.CreateDirectory(Path.Combine(_directory, "other")).FullName;
        await File.WriteAllTextAsync(Path.Combine(_directory, "file"), "first", Token);
        await File.WriteAllTextAsync(Path.Combine(other, "file"), "second", Token);
        var results = await Task.WhenAll(BuiltinTest.RunAsync(_directory, "cat file", Token),
            BuiltinTest.RunAsync(other, "cat file", Token),
            BuiltinTest.RunAsync(other, $"cat '{FreeHandShell.BashPath(Path.Combine(_directory, "file"))}'", Token));
        Assert.Equal(["first", "second", "first"], results.Select(result => result.Output));
    }

    [Theory]
    [InlineData(40_000, 47)]
    [InlineData(40_001, 4096)]
    [InlineData(98_765, 1)]
    [InlineData(120_000, 75_000)]
    public void BoundedOutputMatchesBashTruncationAcrossChunkSizes(int length, int chunkSize)
    {
        var original = string.Create(length, 0, (span, _) =>
        {
            for (var i = 0; i < span.Length; i++) span[i] = (char)('a' + i % 26);
        });
        var output = new ShellOutputBuffer();
        for (var i = 0; i < length; i += chunkSize) output.Append(original.AsSpan(i, Math.Min(chunkSize, length - i)));
        var result = output.Result(0, false);
        Assert.Equal(length > 40_000, result.Truncated);
        Assert.Equal(result.Truncated ? original[..20_000] + "\n…\n" + original[^19_997..] : original, result.Output);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TimeoutPreservesPartialOutputAndCallerCancellationPreservesToken(bool timeout)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new ManualClock();
        var task = ShellBuiltins.RunAsync(context =>
        {
            context.Write("partial");
            started.SetResult();
            context.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
            context.Token.ThrowIfCancellationRequested();
            return 0;
        }, _directory, 30, clock, stop.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        if (timeout)
        {
            clock.Fire();
            Assert.Equal(new BashResult(BashStatus.TimedOut, null, "partial", false), await task);
        }
        else
        {
            await stop.CancelAsync();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.Equal(stop.Token, error.CancellationToken);
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private Action? _fire;
        internal void Fire() => _fire?.Invoke();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _fire = () => callback(state);
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }
}
