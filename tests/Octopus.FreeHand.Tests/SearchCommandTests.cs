using LibGit2Sharp;
using Octopus.FreeHand.Shell;

namespace Octopus.FreeHand.Tests;

public sealed class SearchCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus search 测试 ").FullName;

    public SearchCommandTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "src", "nested"));
        File.WriteAllText(Path.Combine(_root, "src", "a file.cs"), "foo\r\nno\r\nbar foo\r\n");
        File.WriteAllText(Path.Combine(_root, "src", "nested", "代码.CS"), "FOO\nfoo|bar");
        File.WriteAllText(Path.Combine(_root, ".hidden"), "foo");
        File.WriteAllText(Path.Combine(_root, "readme.md"), "bar\n");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("find . -mindepth 1 -maxdepth 1 -type d", "./src")]
    [InlineData("find . -maxdepth 0", ".")]
    [InlineData("find src -type f -name '*.cs'", "src/a file.cs")]
    [InlineData("find . -name '.hidden' -print", "./.hidden")]
    [InlineData("find src -mindepth 2 -iname '*.cs'", "src/nested/代码.CS")]
    [InlineData("find . -type f -name 'missing'", "")]
    [InlineData("rg -n 'foo|bar' 'src/a file.cs'", "1:foo\r\n3:bar foo")]
    [InlineData("rg -iFn 'Foo|bar' 'src/nested/代码.CS'", "2:foo|bar")]
    [InlineData("rg -c -i 'foo' 'src/nested/代码.CS'", "2")]
    [InlineData("rg -l 'bar' 'src/a file.cs'", "src/a file.cs")]
    [InlineData("rg -n '^no' 'src/a file.cs'", "2:no")]
    [InlineData(@"rg -n '\bno\b' 'src/a file.cs'", "2:no")]
    [InlineData("rg -m 1 -n foo 'src/a file.cs'", "1:foo")]
    [InlineData("rg --files -g '*.md'", "readme.md")]
    [InlineData("rg --files --hidden -g '.hidden'", ".hidden")]
    public async Task CommonSearchesRunInProcess(string command, string expected)
    {
        var result = await BuiltinTest.RunAsync(_root, command, TestContext.Current.CancellationToken);
        Assert.Equal(new BashResult(BashStatus.Completed, 0, expected, false), result);
    }

    [Theory]
    [InlineData("rg --files")]
    [InlineData("rg --files -g '*.cs'")]
    [InlineData("rg --files -g '!**/nested/**'")]
    [InlineData("rg -g '*.cs' -i foo .")]
    [InlineData("rg -n 'foo|bar' src")]
    [InlineData("rg -l -i 'FOO' src readme.md")]
    [InlineData("rg -c --hidden 'foo' .")]
    [InlineData("rg -n 'foo' 'src/a file.cs'")]
    [InlineData("find . -type f -iname '*.cs'")]
    public async Task RelativePathsAndPrefixesMatchTheTool(string command)
    {
        var token = TestContext.Current.CancellationToken;
        var actual = await BuiltinTest.RunAsync(_root, command, token);
        var expected = await BuiltinTest.BashAsync(_root, command, token);
        Assert.SkipWhen(expected.ExitCode == 127, "The native search command is unavailable.");
        Assert.Equal(expected.ExitCode, actual.ExitCode);
        // Parallel walks can change which CRLF ends the output and gets stripped by the shell.
        Assert.Equal(expected.Output.ReplaceLineEndings("\n").Split('\n').Order(StringComparer.Ordinal),
            actual.Output.ReplaceLineEndings("\n").Split('\n').Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task DirectorySearchHonorsGitAndLocalIgnoreRules()
    {
        _ = Repository.Init(_root);
        File.WriteAllText(Path.Combine(_root, ".gitignore"), "*.md\n[Bb]in/\n");
        Directory.CreateDirectory(Path.Combine(_root, "bin"));
        File.WriteAllText(Path.Combine(_root, "bin", "output.txt"), "foo");
        File.WriteAllText(Path.Combine(_root, "src", ".ignore"), "*.cs\n*.CS\n");
        File.WriteAllText(Path.Combine(_root, "src", "nested", ".rgignore"), "!代码.CS\n");
        var token = TestContext.Current.CancellationToken;
        var result = await BuiltinTest.RunAsync(_root, "rg --files", token);
        Assert.Equal(Path.Combine("src", "nested", "代码.CS"), result.Output);
        var unfiltered = await BuiltinTest.RunAsync(_root, "rg --files --no-ignore", token);
        Assert.Equal(4, unfiltered.Output.Split('\n').Length);
    }

    [Fact]
    public async Task NoMatchesAndMissingFilesHaveDifferentExitCodes()
    {
        var token = TestContext.Current.CancellationToken;
        Assert.Equal(1, (await BuiltinTest.RunAsync(_root, "rg -n absent src", token)).ExitCode);
        Assert.Equal(2, (await BuiltinTest.RunAsync(_root, "rg -n absent missing", token)).ExitCode);
        Assert.Equal(1, (await BuiltinTest.RunAsync(_root, "find missing", token)).ExitCode);
    }

    [Fact]
    public async Task ALongLineCrossingMultipleBuffersIsMatchedAndCountedOnce()
    {
        var token = TestContext.Current.CancellationToken;
        var line = new string('x', 8188) + "foobar" + new string('x', 20_000);
        File.WriteAllText(Path.Combine(_root, "long.txt"), line + "\n" + line);
        var count = await BuiltinTest.RunAsync(_root, "rg -c foobar long.txt", token);
        Assert.Equal("2", count.Output);
        var result = await BuiltinTest.RunAsync(_root, "rg -n foobar long.txt", token);
        Assert.True(result.Truncated);
        // The shell trims the final LF after applying the output limit.
        Assert.Equal(FreeHandShell.OutputLimit - 1, result.Output.Length);
    }

    [Theory]
    [InlineData("rg -n 'needle' src")]
    [InlineData("rg -n 'needle' src/sample.bin")]
    [InlineData("rg -n 'needle' src/sample.bin src")]
    [InlineData("rg -c 'needle' src/sample.bin")]
    [InlineData("rg -l 'needle' src/sample.bin")]
    public async Task ExplicitAndDiscoveredBinaryFilesBehaveLikeRipgrep(string command)
    {
        var token = TestContext.Current.CancellationToken;
        File.WriteAllBytes(Path.Combine(_root, "src", "sample.bin"), "abc\0needle\n"u8.ToArray());
        var expected = await BuiltinTest.BashAsync(_root, command, token);
        Assert.SkipWhen(expected.ExitCode == 127, "ripgrep is unavailable.");
        Assert.Equal(expected, await BuiltinTest.RunAsync(_root, command, token));
    }

    [Theory]
    [InlineData("rg pattern")]
    [InlineData("rg -P '(?=foo)' .")]
    [InlineData("rg --json foo src")]
    [InlineData("rg -g '*.{js,ts}' foo src")]
    [InlineData("find . -delete")]
    [InlineData("find . -exec echo '{}' +")]
    [InlineData("find . -name '*.cs' -o -name '*.md'")]
    [InlineData("find -L .")]
    public void UnsupportedSearchUsesBash(string command) => Assert.Null(ShellBuiltins.TryPlan(command, _root));
}
