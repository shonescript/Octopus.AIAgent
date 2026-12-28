using Octopus.FreeHand.Shell;
using Octopus.Platform;
using Octopus.Platform.Unix;
using Octopus.Platform.Windows;

namespace Octopus.FreeHand.Tests;

public sealed class ShellPipelineTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus pipes ").FullName;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ShellPipelineTests()
    {
        var nested = Directory.CreateDirectory(Path.Combine(_root, "nested dir")).FullName;
        File.WriteAllText(Path.Combine(_root, "input"), "red\nblue\nred\ngreen\nyellow\nlast");
        File.WriteAllText(Path.Combine(nested, "input"), "another\nfile\n");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("pwd && ls")]
    [InlineData("pwd || ls")]
    [InlineData("ls | head")]
    [InlineData("echo one&&echo two||echo three")]
    [InlineData("test -f absent && cat absent || echo skipped")]
    [InlineData("test -f absent || test -d missing && echo incorrect")]
    [InlineData("test -f input || echo skipped && echo ok")]
    [InlineData("[ -d 'nested dir' ] && echo 'a|b && c'")]
    [InlineData("echo a\\|b\\&\\&c|head")]
    [InlineData("echo -n partial && echo next")]
    [InlineData("cd 'nested dir' && pwd && cat input")]
    [InlineData("pwd && cd -- 'nested dir' && cd .. && head -n1 input")]
    [InlineData("cd 'nested dir' && cat input | head -1 && pwd")]
    [InlineData("cat input|head -n2|tail -1")]
    [InlineData("cat input | tail -n 3 | head -1")]
    [InlineData("cat input | wc -l")]
    [InlineData("cat input | wc -c")]
    [InlineData("cat input | sed -n '2,4p' | head -1")]
    [InlineData("cat input | sed -n 6p | wc -l")]
    [InlineData("cat input | grep -nFi RE | tail -2")]
    [InlineData("cat input | grep -cF red")]
    [InlineData("cat input | grep -vF red | cut -c1-2 | sort -ru")]
    [InlineData("cat input | grep -qF red && echo ok")]
    [InlineData("cat input | grep -qF last && echo ok")]
    [InlineData("cat input | grep absent || echo missing")]
    [InlineData("cat input | grep absent | wc -l && echo ok")]
    [InlineData("cat input | head -0 | grep -cF a")]
    [InlineData("cat input | sort | uniq -c | head -2")]
    [InlineData("cat input | sort | head -2 | wc -l")]
    [InlineData("cat input | tail -2 | wc -l")]
    [InlineData("cat input | tail -0")]
    [InlineData("cat input | head -1 && cat input | tail -1")]
    [InlineData("cat missing | wc -l && echo ok")]
    [InlineData("cat missing | grep missing || echo no")]
    [InlineData("cat input | rg -n 'red|blue'")]
    [InlineData("cat input | rg -c missing")]
    public async Task PipelinesAndConditionalsMatchBash(string command)
    {
        var actual = await BuiltinTest.RunAsync(_root, command, Token);
        var expected = await BuiltinTest.BashAsync(_root, command, Token);
        Assert.SkipWhen(command.Contains("| rg ", StringComparison.Ordinal) && expected.ExitCode == 127, "ripgrep is unavailable.");
        if (OperatingSystem.IsMacOS() &&
            (command.Contains("wc -", StringComparison.Ordinal) || command.Contains("uniq -c", StringComparison.Ordinal)))
        {
            expected = expected with { Output = Unpad(expected.Output) };
            actual = actual with { Output = Unpad(actual.Output) };
        }
        Assert.Equal(expected, actual);

        static string Unpad(string text) => string.Join('\n', text.Split('\n').Select(line => line.TrimStart()));
    }

    [Theory]
    [InlineData("pwd &&")]
    [InlineData("pwd |")]
    [InlineData("pwd | | wc -l")]
    [InlineData("| head")]
    [InlineData("pwd &&& ls")]
    [InlineData("pwd |& wc -l")]
    [InlineData("echo text & echo next")]
    [InlineData("echo text | head -n $(pwd)")]
    [InlineData("echo text | head -n 1 > out")]
    [InlineData("echo text | grep 'a.*'")]
    [InlineData("echo text | rg --json foo")]
    [InlineData("echo text | grep text input")]
    [InlineData("echo text | head -n 1 input")]
    [InlineData("echo 中 | cut -b1 | head | wc -c")]
    [InlineData("echo text | sh")]
    [InlineData("echo text && sort -o file input")]
    [InlineData("cd 'nested dir' || pwd")]
    [InlineData("cd - && pwd")]
    [InlineData("echo foo | cd dir && pwd")]
    [InlineData("cd 'nested dir' && unknown | head")]
    public void UnsupportedStageRejectsTheWholeRequest(string command) => Assert.Null(ShellBuiltins.TryPlan(command, _root));

    [Fact]
    public async Task PipelineDepthIsBoundedBeforeExecution()
    {
        var command = "echo ok" + string.Concat(Enumerable.Repeat(" | head -1", 31));
        var result = await BuiltinTest.RunAsync(_root, command, Token);
        Assert.Equal(new BashResult(BashStatus.Completed, 0, "ok", false), result);
        Assert.Null(ShellBuiltins.TryPlan(command + " | wc -l", _root));
    }

    [Fact]
    public async Task IntermediateTextIsNotTruncatedAndNeverRequiresAChildProcess()
    {
        var sentinel = Path.Combine(_root, "unlaunchable");
        var data = string.Concat(Enumerable.Repeat("中alpha\n", 20_000));
        await File.WriteAllTextAsync(sentinel, data + "end", Token);
        var request = new BashRequest(Guid.NewGuid(), "call", "cat unlaunchable | grep -cF alpha && cat unlaunchable | tail -n 1", "", 10, false);
        var result = await new FreeHandShell().RunAsync(sentinel, _root, request, Token);
        Assert.Equal(new BashResult(BashStatus.Completed, 0, "20000\nend", false), result);
    }

    [Fact]
    public async Task AFilterLimitDoesNotBecomeAnUpstreamReadErrorOrAFalseSuccess()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "big"), new string('x', 8 * 1024 * 1024 + 1), Token);
        var result = await BuiltinTest.RunAsync(_root, "cat big | sort && echo unexpected", Token);
        Assert.Equal(BashStatus.Failed, result.Status);
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Pipeline line exceeds", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("unexpected", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidRegexLetsTheConditionalHandleTheFailure()
    {
        var result = await BuiltinTest.RunAsync(_root, "echo hi | rg '(' || echo handled", Token);
        Assert.Equal(0, result.ExitCode);
        Assert.StartsWith("rg: ", result.Output, StringComparison.Ordinal);
        Assert.EndsWith("\nhandled", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SedPrintRangeDoesNotHideSubsequentDiagnostics()
    {
        var result = await BuiltinTest.RunAsync(_root, "cat input missing | sed -n '1p'", Token);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("red", result.Output, StringComparison.Ordinal);
        Assert.Contains("cat: missing:", result.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("cat bom | wc -c", "7")]
    [InlineData("cat bom | head -1 | wc -c", "7")]
    [InlineData("cat bom bom | wc -c", "14")]
    [InlineData("cat bom | head -1", "中")]
    [InlineData("echo -n before && cat bom | head -1", "before\uFEFF中")]
    [InlineData("echo 中 | cut -b1 | wc -c", "2")]
    [InlineData("cut -b1-4 bom | wc -c", "5")]
    public async Task ByteCountsAreTakenBeforeDecodingAndStrippingTheInitialBom(string command, string expected)
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "bom"), "\uFEFF中\n", Token);
        var result = await BuiltinTest.RunAsync(_root, command, Token);
        Assert.Equal(new BashResult(BashStatus.Completed, 0, expected, false), result);
        var bash = await BuiltinTest.BashAsync(_root, command, Token);
        Assert.Equal(bash with { Output = bash.Output.TrimStart() }, result);
    }

    [Fact]
    public async Task UnsupportedSuffixGoesToBashOnceWithAllOriginalQuoting()
    {
        IBashLocator locator = OperatingSystem.IsWindows()
            ? new WindowsBashLocator(new WindowsExecutableLocator())
            : new UnixBashLocator(new UnixExecutableLocator());
        var executable = locator.FindBash();
        Assert.SkipWhen(executable is null, "Bash is unavailable.");
        const string command = "cd 'nested dir' && echo 'a|b' && echo once >> count && cat count";
        var request = new BashRequest(Guid.NewGuid(), "call", command, "", 10, false);
        var result = await new FreeHandShell().RunAsync(executable, _root, request, Token);
        Assert.Equal(new BashResult(BashStatus.Completed, 0, "a|b\nonce", false), result);
        Assert.False(File.Exists(Path.Combine(_root, "count")));
        Assert.Equal("once", Assert.Single(await File.ReadAllLinesAsync(Path.Combine(_root, "nested dir", "count"), Token)));
    }

    [Fact]
    public async Task ChangingDirectoryDoesNotEscapeTheRequest()
    {
        var session = await BuiltinTest.RunAsync(_root, "cd 'nested dir' && head -1 input", Token);
        Assert.Equal("another", session.Output);
        var next = await BuiltinTest.RunAsync(_root, "head -1 input", Token);
        Assert.Equal("red", next.Output);
        var failed = await BuiltinTest.RunAsync(_root, "cd missing && echo unexpected", Token);
        Assert.Equal(1, failed.ExitCode);
        Assert.DoesNotContain("unexpected", failed.Output, StringComparison.Ordinal);
    }
}
