using System.Text;
using System.Text.Json;
using Octopus.InProcessAgents;

namespace Octopus.FreeHand.Tests;

public sealed class TextFileToolsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus files ").FullName;
    private string FilePath => Path.Combine(_root, "note.txt");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void ReadReturnsNumberedLinesAtTheRequestedOneBasedOffset()
    {
        Run(TextFileTools.Write, """{"path":"note.txt","content":"first\n第二行\r\n\nlast"}""");
        var page = Run(TextFileTools.Read, """{"path":"note.txt","offset":2,"limit":2}""");
        Assert.Equal("Truncated", page.Status);
        Assert.Equal("2\t第二行\r\n3\t\n", page.Output);
        var last = Run(TextFileTools.Read, """{"path":"note.txt","offset":4}""");
        Assert.Equal("Completed", last.Status);
        Assert.Equal("4\tlast", last.Output);
    }

    [Fact]
    public void ReadBoundsLongLinesWithoutSplittingSurrogates()
    {
        File.WriteAllText(FilePath, new string('x', BuiltInTool.OutputLimit - 3) + "😀");
        var result = Run(TextFileTools.Read, """{"path":"note.txt"}""");
        Assert.Equal("Truncated", result.Status);
        Assert.Equal(BuiltInTool.OutputLimit - 1, result.Output.Length);
        Assert.Equal('x', result.Output[^1]);
    }

    [Fact]
    public void WriteRequiresExplicitOverwriteAndPreservesUtf8Preamble()
    {
        File.WriteAllText(FilePath, "Before", Encoding.UTF8);
        Assert.Throws<ArgumentException>(() => Run(TextFileTools.Write, """{"path":"note.txt","content":"After"}"""));
        Assert.Equal("Before", File.ReadAllText(FilePath));
        Run(TextFileTools.Write, """{"path":"note.txt","content":"After","overwrite":true}""");
        Assert.Equal("After", File.ReadAllText(FilePath));
        Assert.True(File.ReadAllBytes(FilePath).AsSpan().StartsWith(Encoding.UTF8.Preamble));
        Assert.Equal(FilePath, Assert.Single(Directory.EnumerateFileSystemEntries(_root)));
    }

    [Fact]
    public void EditRequiresOneExactMatchAndSupportsReplacingAllAndDeleting()
    {
        File.WriteAllText(FilePath, "first\r\nsame\r\nsame\r\nlast");
        Assert.Throws<ArgumentException>(() => Run(TextFileTools.Edit, """{"path":"note.txt","old_text":"same","new_text":"changed"}"""));
        Assert.Throws<ArgumentException>(() => Run(TextFileTools.Edit, """{"path":"note.txt","old_text":"First","new_text":"changed"}"""));
        Assert.Equal("first\r\nsame\r\nsame\r\nlast", File.ReadAllText(FilePath));
        Run(TextFileTools.Edit, """{"path":"note.txt","old_text":"same","new_text":"changed","replace_all":true}""");
        Run(TextFileTools.Edit, """{"path":"note.txt","old_text":"first\r\nchanged\r\n","new_text":""}""");
        Assert.Equal("changed\r\nlast", File.ReadAllText(FilePath));
        Assert.False(File.ReadAllBytes(FilePath).AsSpan().StartsWith(Encoding.UTF8.Preamble));
        Assert.Equal(FilePath, Assert.Single(Directory.EnumerateFileSystemEntries(_root)));
    }

    [Fact]
    public void InvalidUtf8AndBinaryDataCannotBeReadOrRewritten()
    {
        foreach (var bytes in new byte[][] { [65, 0, 66], [65, 255, 66] })
        {
            File.WriteAllBytes(FilePath, bytes);
            Assert.ThrowsAny<ArgumentException>(() => Run(TextFileTools.Read, """{"path":"note.txt"}"""));
            Assert.ThrowsAny<ArgumentException>(() => Run(TextFileTools.Edit, """{"path":"note.txt","old_text":"A","new_text":"X"}"""));
            Assert.ThrowsAny<ArgumentException>(() => Run(TextFileTools.Write, """{"path":"note.txt","content":"X","overwrite":true}"""));
            Assert.Equal(bytes, File.ReadAllBytes(FilePath));
        }
    }

    [Fact]
    public void ReadsAndOverwritesRejectFilesBeyondTheSizeLimit()
    {
        const long tooLarge = 8 * 1024 * 1024 + 1;
        using (var file = File.Create(FilePath))
        {
            file.SetLength(tooLarge);
        }
        Assert.Throws<ArgumentException>(() => Run(TextFileTools.Read, """{"path":"note.txt","limit":1}"""));
        Assert.Throws<ArgumentException>(() => Run(TextFileTools.Write, """{"path":"note.txt","content":"X","overwrite":true}"""));
        Assert.Equal(tooLarge, new FileInfo(FilePath).Length);
    }

    [Fact]
    public void OversizeReplacementStopsBeforePublishing()
    {
        var original = new string('x', 1024 * 1024);
        File.WriteAllText(FilePath, original);
        Assert.Throws<ArgumentException>(() =>
            Run(TextFileTools.Edit, """{"path":"note.txt","old_text":"x","new_text":"123456789","replace_all":true}"""));
        Assert.Equal(original, File.ReadAllText(FilePath));
        Assert.Equal(FilePath, Assert.Single(Directory.EnumerateFileSystemEntries(_root)));
    }

    [Theory]
    [InlineData("read_file", "null")]
    [InlineData("read_file", """{"path":"x","offset":0}""")]
    [InlineData("read_file", """{"path":"x","limit":2001}""")]
    [InlineData("read_file", """{"path":"x","path":"other"}""")]
    [InlineData("read_file", """{"path":"x","content":"extra"}""")]
    [InlineData("write_file", """{"path":"x"}""")]
    [InlineData("write_file", """{"path":"x","content":"x","overwrite":"true"}""")]
    [InlineData("write_file", """{"path":"x","content":"\u0000"}""")]
    [InlineData("edit_file", """{"path":"x","old_text":"","new_text":"x"}""")]
    [InlineData("edit_file", """{"path":"x","old_text":"x"}""")]
    public void InvalidArgumentsAreRejectedBeforeApproval(string name, string json)
    {
        var tool = new[] { TextFileTools.Read, TextFileTools.Write, TextFileTools.Edit }.Single(tool => tool.Declaration.Name == name);
        Assert.False(tool.Accepts(JsonElement.Parse(json)));
    }

    [Theory]
    [InlineData(".")]
    [InlineData("../outside.txt")]
    [InlineData("sub/../../outside.txt")]
    [InlineData("note.txt:extra")]
    [InlineData("//other/path")]
    public void TargetsMustBeFilesWithinTheWorkspace(string file)
    {
        Assert.Throws<UnauthorizedAccessException>(() => WorkspacePath.Resolve(_root, file));
    }

    [Fact]
    public void CancellationDuringSaveLeavesTheOriginalAndRemovesTheTemporaryFile()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        File.WriteAllText(FilePath, "Before");
        Assert.Throws<OperationCanceledException>(() => WorkspacePath.Publish(_root, FilePath, true, temp =>
        {
            File.WriteAllText(temp, "After");
            cancellation.Cancel();
            return true;
        }, cancellation.Token));
        Assert.Equal("Before", File.ReadAllText(FilePath));
        Assert.Equal(FilePath, Assert.Single(Directory.EnumerateFileSystemEntries(_root)));
    }

    [Fact]
    public void ConcurrentExternalEditsAreNotReplaced()
    {
        File.WriteAllText(FilePath, "Before");
        Assert.Throws<InvalidOperationException>(() => WorkspacePath.Publish(_root, FilePath, true, temp =>
        {
            File.WriteAllText(temp, "After");
            File.WriteAllText(FilePath, "External edit");
            return true;
        }, Token));
        Assert.Equal("External edit", File.ReadAllText(FilePath));
        Assert.Equal(FilePath, Assert.Single(Directory.EnumerateFileSystemEntries(_root)));
    }

    private ToolResult Run(BuiltInTool tool, string json)
    {
        var args = JsonElement.Parse(json);
        Assert.True(tool.Accepts(args));
        return tool.Execute(_root, args, Token);
    }
}
