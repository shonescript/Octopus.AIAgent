using System.Text;
using System.Text.Json;
using Octopus.InProcessAgents;

namespace Octopus.FreeHand.Tests;

public sealed class WorkspaceSearchToolsTests : IDisposable
{
    private readonly string _sandbox = Directory.CreateTempSubdirectory("octopus search ").FullName;
    private readonly string _root;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public WorkspaceSearchToolsTests()
    {
        _root = Directory.CreateDirectory(Path.Combine(_sandbox, "work")).FullName;
        Directory.CreateDirectory(Path.Combine(_root, "src", "nested"));
        Directory.CreateDirectory(Path.Combine(_root, ".hidden"));
        File.WriteAllText(Path.Combine(_root, "read me.md"), "Find Me");
        File.WriteAllText(Path.Combine(_root, "src", "a.cs"), "Alpha\r\nFind Me\r\nbeta", Encoding.UTF8);
        File.WriteAllText(Path.Combine(_root, "src", "nested", "b.cs"), "foo\nfind me\nFind [me]");
        File.WriteAllText(Path.Combine(_root, ".hidden", "other.cs"), "Find Me");
    }

    public void Dispose() => Directory.Delete(_sandbox, recursive: true);

    [Fact]
    public void DirectoryListsOnlyImmediateEntriesWithWorkspacePaths()
    {
        var result = Run(WorkspaceSearchTools.List, "{}");
        Assert.Equal("Completed", result.Status);
        Assert.Equal(["read me.md", "src/"], result.Output.Split('\n').Order(StringComparer.Ordinal));
        var src = Run(WorkspaceSearchTools.List, """{"path":"src/"}""");
        Assert.Equal(["src/a.cs", "src/nested/"], src.Output.Split('\n').Order(StringComparer.Ordinal));
        Assert.Contains(".hidden/", Run(WorkspaceSearchTools.List, """{"include_hidden":true}""").Output, StringComparison.Ordinal);
    }

    [Fact]
    public void GlobMatchesRelativeToSearchPathButReportsWorkspacePaths()
    {
        var source = Run(WorkspaceSearchTools.Glob, """{"pattern":"src/**/*.cs"}""");
        Assert.Equal(["src/a.cs", "src/nested/b.cs"], source.Output.Split('\n').Order(StringComparer.Ordinal));
        var nested = Run(WorkspaceSearchTools.Glob, """{"path":"src","pattern":"nested/?.cs"}""");
        Assert.Equal("src/nested/b.cs", nested.Output);
        var visible = Run(WorkspaceSearchTools.Glob, """{"pattern":"*.cs"}""");
        Assert.DoesNotContain(".hidden", visible.Output, StringComparison.Ordinal);
        var hidden = Run(WorkspaceSearchTools.Glob, """{"pattern":"*.cs","include_hidden":true}""");
        Assert.Contains(".hidden/other.cs", hidden.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void GrepProvidesLineNumbersRegexGlobAndLiteralModes()
    {
        var result = Run(WorkspaceSearchTools.Grep, """{"pattern":"^F.nd Me$","ignore_case":true,"glob":"*.cs"}""");
        Assert.Equal(["src/a.cs:2:Find Me", "src/nested/b.cs:2:find me"], result.Output.Split('\n').Order(StringComparer.Ordinal));
        var literal = Run(WorkspaceSearchTools.Grep, """{"pattern":"[me]","path":"src/nested/b.cs","literal":true}""");
        Assert.Equal("src/nested/b.cs:3:Find [me]", literal.Output);
        var single = Run(WorkspaceSearchTools.Grep, """{"path":"read me.md","pattern":"find Me"}""");
        Assert.Equal("No matches.", single.Output);
        Assert.Equal("Completed", single.Status);
    }

    [Fact]
    public void GrepSkipsBinaryAndOversizedFiles()
    {
        File.WriteAllBytes(Path.Combine(_root, "binary.bin"), "needle\0needle"u8.ToArray());
        File.WriteAllText(Path.Combine(_root, "large.txt"), "needle" + new string('a', 1024 * 1024));
        File.WriteAllText(Path.Combine(_root, "small.txt"), "needle");
        Assert.Equal("small.txt:1:needle", Run(WorkspaceSearchTools.Grep, """{"pattern":"needle"}""").Output);
    }

    [Fact]
    public void LimitOnlyTruncatesWhenThereIsAnotherResult()
    {
        var limited = Run(WorkspaceSearchTools.Glob, """{"pattern":"*.cs","limit":1}""");
        Assert.Equal("Truncated", limited.Status);
        Assert.Equal("Completed", Run(WorkspaceSearchTools.Glob, """{"pattern":"*.cs","limit":2}""").Status);
        File.WriteAllText(Path.Combine(_root, "long.txt"), new string('a', BuiltInTool.OutputLimit));
        var longLine = Run(WorkspaceSearchTools.Grep, """{"pattern":"a","path":"long.txt"}""");
        Assert.Equal("Truncated", longLine.Status);
        Assert.InRange(longLine.Output.Length, 1, BuiltInTool.OutputLimit);
    }

    [Fact]
    public void NoToolCanLeaveTheWorkspaceOrRunAfterCancellation()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        foreach (var tool in new[] { WorkspaceSearchTools.List, WorkspaceSearchTools.Glob, WorkspaceSearchTools.Grep })
        {
            var list = tool == WorkspaceSearchTools.List;
            var outside = JsonElement.Parse(list ? """{"path":".."}""" : """{"path":"..","pattern":"foo"}""");
            Assert.Throws<UnauthorizedAccessException>(() => tool.Execute(_root, outside, Token));
            var args = JsonElement.Parse(list ? "{}" : """{"pattern":"foo"}""");
            Assert.Throws<OperationCanceledException>(() => tool.Execute(_root, args, cancelled.Token));
        }
    }

    [Fact]
    public void LinksAreSkippedInAllSearchesAndRefusedAsStartingPoints()
    {
        var external = Directory.CreateDirectory(Path.Combine(_sandbox, "outside")).FullName;
        var file = Path.Combine(external, "elsewhere.txt");
        File.WriteAllText(file, "elsewhere");
        try
        {
            File.CreateSymbolicLink(Path.Combine(_root, "link.txt"), file);
            Directory.CreateSymbolicLink(Path.Combine(_root, "linked"), external);
        }
        catch (Exception e) when (e is UnauthorizedAccessException || e.HResult == unchecked((int)0x80070522))
        {
            Assert.Skip("The account cannot create symbolic links.");
        }
        Assert.DoesNotContain("link", Run(WorkspaceSearchTools.List, "{}").Output, StringComparison.Ordinal);
        Assert.Equal("No matches.", Run(WorkspaceSearchTools.Glob, """{"pattern":"*.txt"}""").Output);
        Assert.Equal("No matches.", Run(WorkspaceSearchTools.Grep, """{"pattern":"elsewhere"}""").Output);
        Assert.Throws<UnauthorizedAccessException>(() => Run(WorkspaceSearchTools.List, """{"path":"linked"}"""));
        Assert.Throws<UnauthorizedAccessException>(() => Run(WorkspaceSearchTools.Grep, """{"path":"link.txt","pattern":"x"}"""));
    }

    [Fact]
    public void SchemasRejectMissingUnknownDuplicateOrMistypedArguments()
    {
        Assert.False(WorkspaceSearchTools.List.Accepts(JsonElement.Parse("""{"pattern":"file"}""")));
        Assert.False(WorkspaceSearchTools.List.Accepts(JsonElement.Parse("""{"path":"a","path":"b"}""")));
        Assert.False(WorkspaceSearchTools.Glob.Accepts(JsonElement.Parse("""{"pattern":"*","limit":501}""")));
        Assert.False(WorkspaceSearchTools.Glob.Accepts(JsonElement.Parse("""{"pattern":"*","literal":false}""")));
        Assert.False(WorkspaceSearchTools.Grep.Accepts(JsonElement.Parse("""{"glob":"*.cs"}""")));
        Assert.False(WorkspaceSearchTools.Grep.Accepts(JsonElement.Parse("""{"pattern":"x","ignore_case":1}""")));
        Assert.False(WorkspaceSearchTools.Grep.Accepts(JsonElement.Parse("""{"pattern":"x","limit":0}""")));
    }

    private ToolResult Run(BuiltInTool tool, string json)
    {
        var args = JsonElement.Parse(json);
        Assert.True(tool.Accepts(args));
        return tool.Execute(_root, args, Token);
    }
}
