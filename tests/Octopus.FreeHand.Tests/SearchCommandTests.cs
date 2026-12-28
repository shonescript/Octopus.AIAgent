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
    [InlineData("find . -name '*.cs' -o -name '*.md'")]
    [InlineData(@"find . -type f -a \( -name '*.cs' -o -name '*.md' \)")]
    [InlineData("find . -name nested -prune -o -type f -print")]
    [InlineData("find . -path './src/*' -type f ! -iname '代码.cs'")]
    [InlineData("find . -type f -not -ipath '*/SRC/*'")]
    [InlineData("find src -type f -size +5c -size -17c")]
    [InlineData("find . -type f -size 1k")]
    [InlineData("rg --files -tcs -t md")]
    [InlineData("rg --files --type=csharp")]
    [InlineData("rg -n -tcs -w foo src")]
    [InlineData("rg -n -tcs --context=1 foo src")]
    [InlineData("rg -n -tcs --context=1 foo 'src/a file.cs'")]
    [InlineData("rg -n --type csharp -v foo src")]
    [InlineData("rg --files -t cs -g '*.md'")]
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

    [Theory]
    [InlineData("find . -type f -name readme.md -print0")]
    [InlineData("find . -name src -prune -o -name '*.cs' -print")]
    [InlineData("find src -type f -size 18c -print0")]
    [InlineData("find src -maxdepth 1 -type f -size +0 -size -2")]
    [InlineData("rg -C 1 -n foo context.md")]
    [InlineData("rg -nA2 foo context.md")]
    [InlineData("rg -nB1 -A 1 foo context.md")]
    [InlineData("rg -nC2 -A1 foo context.md")]
    [InlineData("rg -nC2 foo context.md | head -n 2")]
    [InlineData("rg --before-context=2 --after-context=3 -w foo context.md")]
    [InlineData("rg -nv 'foo|bar' context.md")]
    [InlineData("rg -nvC1 'foo|bar' context.md")]
    [InlineData("rg -nwo 'foo|bar' context.md")]
    [InlineData("rg -no '[a-z]+' context.md")]
    [InlineData("rg -n -o -m 2 '^' context.md")]
    [InlineData("rg -no 'o*' context.md")]
    [InlineData(@"rg -no '\b' context.md")]
    [InlineData("rg -no '$' context.md")]
    [InlineData("rg -oF 'foo.bar' context.md")]
    [InlineData("rg -nio 'foo' context.md")]
    [InlineData("rg -c -vw foo context.md")]
    [InlineData("rg --word-regexp --only-matching foo context.md")]
    [InlineData("rg --invert-match foo context.md")]
    public async Task ContextAndFindActionsMatchTheToolExactly(string command)
    {
        var token = TestContext.Current.CancellationToken;
        File.WriteAllText(Path.Combine(_root, "context.md"), "first\nfoo\nfoo\nx\ny\nz\nq\nfoo.bar\nFOO\nfoobar\nbar foo\n\nfoo");
        await CheckPipelineToolAsync(command, token);
        var actual = await BuiltinTest.RunAsync(_root, command, token);
        var expected = await BuiltinTest.BashAsync(_root, command, token);
        Assert.SkipWhen(expected.ExitCode == 127, "The native search command is unavailable.");
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("find . -type f -name readme.md -print0 | wc -c")]
    [InlineData("find . -name src -prune -o -name '*.md' -print | wc -l")]
    [InlineData("rg -w -o foo 'src/a file.cs' | wc -l")]
    [InlineData("rg -o '^' 'src/a file.cs' | wc -l")]
    [InlineData("rg --files -t cs | wc -l")]
    public async Task SearchResultsAreForwardedToCounters(string command)
    {
        var token = TestContext.Current.CancellationToken;
        await CheckPipelineToolAsync(command, token);
        var actual = await BuiltinTest.RunAsync(_root, command, token);
        var expected = await BuiltinTest.BashAsync(_root, command, token);
        Assert.Equal(expected.ExitCode, actual.ExitCode);
        // BSD wc pads the result with leading spaces.
        Assert.Equal(expected.Output.TrimStart(), actual.Output.TrimStart());
    }

    private async Task CheckPipelineToolAsync(string command, CancellationToken cancellationToken)
    {
        // The downstream process can succeed even if the shell couldn't find ripgrep.
        if (!command.StartsWith("rg ", StringComparison.Ordinal) || !command.Contains(" | ", StringComparison.Ordinal)) return;
        var probe = await BuiltinTest.BashAsync(_root, "command -v rg", cancellationToken);
        Assert.SkipWhen(probe.ExitCode != 0, "ripgrep is unavailable.");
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

    [Theory]
    [InlineData("rg foo missing | wc -l")]
    [InlineData("find missing | wc -l")]
    public async Task DiagnosticsBypassThePipe(string command)
    {
        var result = await BuiltinTest.RunAsync(_root, command, TestContext.Current.CancellationToken);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("missing", result.Output, StringComparison.Ordinal);
        Assert.Equal("0", result.Output.Split('\n')[^1].TrimStart());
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
    [InlineData(@"rg -o '\pL+' src")]
    [InlineData(@"rg -n '\PZ+' src")]
    [InlineData(@"rg -n '\n' src")]
    [InlineData("rg -o '[a-z&&[^aeiou]]+' src")]
    [InlineData("rg -n '[a-z--aeiou]' src")]
    [InlineData("rg --json foo src")]
    [InlineData("rg -g '*.{js,ts}' foo src")]
    [InlineData("find . -delete")]
    [InlineData("find . -exec echo '{}' +")]
    [InlineData("find . -name '*.cs' -o -exec echo '{}' +")]
    [InlineData(@"find . \( -name '*.cs' -o -name '*.md'")]
    [InlineData("find . -type f -o")]
    [InlineData("find . -type f -size 12Z")]
    [InlineData("find . -size +1M")]
    [InlineData("find . -type f -o -size +1k")]
    [InlineData("rg -tunknown foo .")]
    [InlineData("rg -C -1 foo .")]
    [InlineData("rg -C 10 -o foo .")]
    [InlineData("rg -B 3 -m 1 foo .")]
    [InlineData("rg -o -v foo .")]
    [InlineData("rg -w '@foo' .")]
    [InlineData("find -L .")]
    public void UnsupportedSearchUsesBash(string command) => Assert.Null(ShellBuiltins.TryPlan(command, _root));
}
