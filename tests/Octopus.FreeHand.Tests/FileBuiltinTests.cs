using Octopus.FreeHand.Shell;

namespace Octopus.FreeHand.Tests;

public sealed class FileBuiltinTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("freehand file commands ").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData("ls")]
    [InlineData("ls -1A .")]
    [InlineData("ls -a folder")]
    [InlineData("ls 'a file'")]
    [InlineData("cat 'a file' text")]
    [InlineData("cat -- -file")]
    [InlineData("head text")]
    [InlineData("head -n 2 text")]
    [InlineData("tail -1 text")]
    [InlineData("tail -n2 text")]
    [InlineData("tail -n 2 'a file'")]
    [InlineData("tail -n 0 text")]
    [InlineData("grep -Fin 'a.*' text")]
    [InlineData("grep -iv abc text")]
    [InlineData("grep -c abc text")]
    [InlineData("grep -q nothing text")]
    [InlineData("grep -n -- '-dot' text")]
    [InlineData("sed -n '2,3p' text")]
    [InlineData("sed -n '4p' text")]
    [InlineData("sed -n '9,12p' text")]
    public async Task CommonArgumentsMatchBash(string command)
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateDirectory(Path.Combine(_directory, "folder")).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, ".hidden"), "", token);
        await File.WriteAllTextAsync(Path.Combine(folder, "normal"), "", token);
        if (command == "cat -- -file") await File.WriteAllTextAsync(Path.Combine(_directory, "-file"), "dash\n", token);
        await File.WriteAllTextAsync(Path.Combine(_directory, "a file"), "one\ntwo\nthree\n", token);
        await File.WriteAllTextAsync(Path.Combine(_directory, "text"), "abc A.*\r\n中-dot\nABC\r\nabc a.*", token);

        var actual = await BuiltinTest.RunAsync(_directory, command, token);
        Assert.Equal(await BuiltinTest.BashAsync(_directory, command, token), actual);
    }

    [Theory]
    [InlineData("wc -l text", "2 text")]
    [InlineData("wc -c text", "8 text")]
    public async Task CountsBytesAndLfWithUnterminatedUtf8Text(string command, string expected)
    {
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(Path.Combine(_directory, "text"), "a\r\n中\nb", token);
        var actual = await BuiltinTest.RunAsync(_directory, command, token);
        Assert.Equal(new BashResult(BashStatus.Completed, 0, expected, false), actual);
        var shell = await BuiltinTest.BashAsync(_directory, command, token);
        // BSD wc pads the single count where GNU wc does not.
        Assert.Equal(shell with { Output = shell.Output.TrimStart() }, actual);
    }

    [Theory]
    [InlineData("cat missing", 1)]
    [InlineData("ls missing", 2)]
    [InlineData("grep -F abc missing", 2)]
    [InlineData("sed -n '1,2p' missing", 2)]
    [InlineData("tail missing", 1)]
    [InlineData("wc -l missing", 1)]
    public async Task MissingFileIsACommandFailure(string command, int code)
    {
        var result = await BuiltinTest.RunAsync(_directory, command, TestContext.Current.CancellationToken);
        Assert.Equal(BashStatus.Failed, result.Status);
        Assert.Equal(code, result.ExitCode);
        Assert.Contains("missing", result.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ls -lR")]
    [InlineData("ls a b")]
    [InlineData("cat")]
    [InlineData("cat -")]
    [InlineData("cat file -n")]
    [InlineData("head -c 4 file")]
    [InlineData("head -n -3 file")]
    [InlineData("tail -f file")]
    [InlineData("wc -w file")]
    [InlineData("grep 'a.*' file")]
    [InlineData("grep -rF name folder")]
    [InlineData("sed -i 's/a/b/' file")]
    [InlineData("sed -n '1,2p;4p' file")]
    public void UnsupportedFormsGoToBash(string command) =>
        Assert.Null(ShellBuiltins.TryPlan(command, _directory));

    [Fact]
    public async Task CatPreservesFileBoundariesAndReportsErrorsInOrder()
    {
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(Path.Combine(_directory, "项目 file"), "A\r\nB", token);
        var result = await BuiltinTest.RunAsync(_directory, "cat '项目 file' missing '项目 file'", token);
        Assert.Equal(new BashResult(BashStatus.Failed, 1, "A\r\nBcat: missing: No such file or directory\nA\r\nB", false), result);
    }

    [Fact]
    public async Task CatKeepsByteOrderMarksInsideTheOutput()
    {
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(Path.Combine(_directory, "file"), "\uFEFFabc", token);
        var result = await BuiltinTest.RunAsync(_directory, "cat file file", token);
        Assert.Equal(new BashResult(BashStatus.Completed, 0, "abc\uFEFFabc", false), result);
        Assert.Equal(await BuiltinTest.BashAsync(_directory, "cat file file", token), result);
    }

    [Fact]
    public async Task GrepFindsTextAcrossUtf8BlockBoundariesWithoutSplittingTheLine()
    {
        var token = TestContext.Current.CancellationToken;
        var line = new string('a', 8191) + "中END";
        await File.WriteAllTextAsync(Path.Combine(_directory, "file"), line + "\nother\n" + new string('a', 25000), token);
        var match = await BuiltinTest.RunAsync(_directory, "grep -inF 'a中end' file", token);
        Assert.Equal(new BashResult(BashStatus.Completed, 0, "1:" + line, false), match);
        var miss = await BuiltinTest.RunAsync(_directory, "grep -cF absent file", token);
        Assert.Equal(new BashResult(BashStatus.Failed, 1, "0", false), miss);
    }

    [Fact]
    public async Task LongLinesCanBeSkippedAndPrintedWithBoundedOutput()
    {
        var token = TestContext.Current.CancellationToken;
        var path = Path.Combine(_directory, "large");
        await File.WriteAllTextAsync(path, "first\nleft" + new string('x', 200_000) + "right\nlast\n", token);
        var range = await BuiltinTest.RunAsync(_directory, "sed -n '2,2p' large", token);
        Assert.True(range.Truncated);
        Assert.StartsWith("left", range.Output, StringComparison.Ordinal);
        Assert.EndsWith("right", range.Output, StringComparison.Ordinal);
        var tail = await BuiltinTest.RunAsync(_directory, "tail -2 large", token);
        Assert.True(tail.Truncated);
        Assert.StartsWith("left", tail.Output, StringComparison.Ordinal);
        Assert.EndsWith("right\nlast", tail.Output, StringComparison.Ordinal);
        var last = await BuiltinTest.RunAsync(_directory, "sed -n 3p large", token);
        Assert.Equal(new BashResult(BashStatus.Completed, 0, "last", false), last);
    }
}
