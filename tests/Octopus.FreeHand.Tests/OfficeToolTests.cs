using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.InProcessAgents;

namespace Octopus.FreeHand.Tests;

public sealed class OfficeToolTests : IDisposable
{
    private readonly string _sandbox = Directory.CreateTempSubdirectory("octopus office 测试 ").FullName;
    private readonly string _root;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public OfficeToolTests() => _root = Directory.CreateDirectory(Path.Combine(_sandbox, "work")).FullName;

    public void Dispose() => Directory.Delete(_sandbox, recursive: true);

    [Fact]
    public async Task WordEditsPersistAcrossGetQueryAndView()
    {
        await CompleteAsync("office create report.docx", Token);
        await CompleteAsync("office add report.docx /body --type paragraph --prop text=\"Draft version\" --prop bold=true", Token);
        var first = await CompleteAsync("office get report.docx '/body/p[1]' --depth 1", Token);
        Assert.Contains("Draft version", first, StringComparison.Ordinal);

        await CompleteAsync("office set report.docx '/body/p[1]' --prop text=Published", Token);
        await CompleteAsync("office add report.docx /body --type paragraph --prop text=Notes", Token);
        var paragraphs = await CompleteAsync("office query report.docx paragraph", Token);
        Assert.Contains("Published", paragraphs, StringComparison.Ordinal);
        Assert.Contains("Notes", paragraphs, StringComparison.Ordinal);
        Assert.DoesNotContain("Draft version", paragraphs, StringComparison.Ordinal);

        await CompleteAsync("office remove report.docx '/body/p[2]'", Token);
        var text = await CompleteAsync("office view report.docx text", Token);
        Assert.Contains("Published", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Notes", text, StringComparison.Ordinal);
        await CompleteAsync("office validate report.docx", Token);
        AssertPackageContains("report.docx", "word/document.xml");
    }

    [Fact]
    public async Task ExcelBatchWritesMultipleCellsAndViewClipsToTheRequestedRange()
    {
        await CompleteAsync("office create budget.xlsx", Token);
        await CompleteAsync("office set budget.xlsx /Sheet1/A1 --prop value=Sales --prop bold=true", Token);
        await CompleteAsync("office batch budget.xlsx --commands '["
            + """{"op":"set","path":"/Sheet1/B2","props":{"value":"12345"}},"""
            + """{"op":"set","path":"/Sheet1/D2","props":{"value":"OutsideColumn"}},"""
            + """{"op":"set","path":"/Sheet1/A4","props":{"value":"OutsideRow"}}]'""", Token);
        var all = await CompleteAsync("office view budget.xlsx text", Token);
        Assert.Contains("OutsideColumn", all, StringComparison.Ordinal);
        Assert.Contains("OutsideRow", all, StringComparison.Ordinal);
        var selection = await CompleteAsync("office view budget.xlsx text --range 'Sheet1!A1:C3'", Token);
        Assert.Contains("Sales", selection, StringComparison.Ordinal);
        Assert.Contains("12345", selection, StringComparison.Ordinal);
        Assert.DoesNotContain("OutsideColumn", selection, StringComparison.Ordinal);
        Assert.DoesNotContain("OutsideRow", selection, StringComparison.Ordinal);
        AssertPackageContains("budget.xlsx", "xl/workbook.xml");
    }

    [Fact]
    public async Task PowerPointSlideTitleCanBeAddedAndEdited()
    {
        await CompleteAsync("office create 'slide deck.pptx'", Token);
        await CompleteAsync("office add 'slide deck.pptx' / --type slide --prop title=\"First title\"", Token);
        var original = await CompleteAsync("office view 'slide deck.pptx' text", Token);
        Assert.Contains("First title", original, StringComparison.Ordinal);
        await CompleteAsync("office set 'slide deck.pptx' '/slide[1]/shape[1]' --prop text=\"Revised title\"", Token);
        var edited = await CompleteAsync("office view 'slide deck.pptx' text", Token);
        Assert.Contains("Revised title", edited, StringComparison.Ordinal);
        Assert.DoesNotContain("First title", edited, StringComparison.Ordinal);
        AssertPackageContains("slide deck.pptx", "ppt/presentation.xml");
    }

    [Fact]
    public async Task PrefixIsOptionalAndTokenArraysPreserveSpacesAndQuotes()
    {
        await CompleteAsync("create 'meeting notes.docx'", Token);
        var add = JsonElement.Parse("""
            {"command":["office","add","meeting notes.docx","/body","--type","paragraph","--prop","text=Team's weekly notes"]}
            """);
        Assert.True(OfficeTool.Accepts(add));
        Assert.Equal("Completed", (await OfficeTool.ExecuteAsync(_root, add, Token)).Status);

        var view = JsonElement.Parse("""{"command":["office","view","meeting notes.docx","text"]}""");
        Assert.True(OfficeTool.Accepts(view));
        var result = await OfficeTool.ExecuteAsync(_root, view, Token);
        Assert.Equal("Completed", result.Status);
        Assert.Contains("Team's weekly notes", result.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"action":"create","file":"a.docx"}""")]
    [InlineData("""{"command":42}""")]
    [InlineData("""{"command":[]}""")]
    [InlineData("""{"command":["office","get",42]}""")]
    [InlineData("""{"command":"  "}""")]
    [InlineData("""{"command":"office create a.docx","extra":true}""")]
    public void InvalidCommandArgumentsAreRejectedBeforeExecution(string json) => Assert.False(OfficeTool.Accepts(JsonElement.Parse(json)));

    [Theory]
    [InlineData("office create")]
    [InlineData("office create other.docx --unknown")]
    [InlineData("office create other.docx && office create second.docx")]
    [InlineData("office view a.docx unknown")]
    [InlineData("office get a.docx /body --depth invalid")]
    [InlineData("office query a.docx")]
    [InlineData("office set a.docx '/body/p[1]'")]
    [InlineData("office add a.docx /body")]
    [InlineData("office remove a.docx")]
    [InlineData("office remove a.docx '/body/p[1]' --prop text=unexpected")]
    [InlineData("office batch a.docx --commands 'invalid'")]
    [InlineData("office add a.docx /body --type image --prop src=https://example.invalid/image.png")]
    public async Task InvalidCommandsFailWithoutChangingTheDocument(string command)
    {
        await CompleteAsync("office create a.docx", Token);
        await CompleteAsync("office add a.docx /body --type paragraph --prop text=Keep", Token);
        var path = Path.Combine(_root, "a.docx");
        var original = await File.ReadAllBytesAsync(path, Token);
        await FailAsync(command, Token);
        Assert.Equal(original, await File.ReadAllBytesAsync(path, Token));
        Assert.Equal(path, Assert.Single(Directory.GetFileSystemEntries(_root)));
    }

    [Fact]
    public async Task ImageSourcesCannotReadAnExistingFileOutsideTheWorkspace()
    {
        var image = Path.Combine(_sandbox, "outside.png");
        var pixel = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        await File.WriteAllBytesAsync(image, pixel, Token);
        await CompleteAsync("office create report.docx", Token);
        var path = Path.Combine(_root, "report.docx");
        var original = await File.ReadAllBytesAsync(path, Token);
        await FailAsync($"office add report.docx /body --type image --prop src=\"{image.Replace('\\', '/')}\"", Token);
        Assert.Equal(original, await File.ReadAllBytesAsync(path, Token));
    }

    [Fact]
    public async Task RepeatedCreateAndFailedBatchLeaveTheOriginalBytesUntouched()
    {
        const string create = "office create original.docx";
        await CompleteAsync(create, Token);
        await CompleteAsync("office add original.docx /body --type paragraph --prop text=Original", Token);
        var path = Path.Combine(_root, "original.docx");
        var original = await File.ReadAllBytesAsync(path, Token);
        await FailAsync(create, Token);
        Assert.Equal(original, await File.ReadAllBytesAsync(path, Token));

        // The second operation is well formed but addresses a paragraph that does not exist.
        await FailAsync("office batch original.docx --commands '["
            + """{"op":"add","path":"/body","type":"paragraph","props":{"text":"Partial edit"}},"""
            + """{"op":"set","path":"/body/p[99]","props":{"text":"Unreachable"}}]'""", Token);
        Assert.Equal(original, await File.ReadAllBytesAsync(path, Token));
        Assert.Equal(path, Assert.Single(Directory.GetFileSystemEntries(_root)));
    }

    [Fact]
    public async Task ExcelImportsDelimitedFilesAndReplaysInlineCsvWithTheSameCellOptions()
    {
        await CompleteAsync("office create budget --type xlsx", Token);
        await File.WriteAllTextAsync(Path.Combine(_root, "prices.csv"), "Item;Cost\nTea;32,75\n", Token);
        await CompleteAsync("office import budget.xlsx /Sheet1 prices.csv --delimiter ';' --decimal , --header", Token);
        await CompleteAsync("office batch budget.xlsx --commands '[" +
            """{"op":"import","parent":"/Sheet1","text":"Coffee,99","props":{"start-cell":"A3"}}]'""", Token);
        var text = await CompleteAsync("office view budget.xlsx text", Token);
        Assert.Contains("Tea", text, StringComparison.Ordinal);
        Assert.Contains("32.75", text, StringComparison.Ordinal);
        Assert.Contains("Coffee", text, StringComparison.Ordinal);
        await FailAsync("office import budget.xlsx /Sheet1 --file ../outside.csv", Token);
    }

    [Theory]
    [InlineData("docx", "add template.docx /body --type paragraph --prop text=")]
    [InlineData("pptx", "add template.pptx / --type slide --prop title=")]
    [InlineData("xlsx", "set template.xlsx /Sheet1/A1 --prop value=")]
    public async Task MergeResolvesNestedKeysAndPreservesTheTemplate(string extension, string write)
    {
        await CompleteAsync($"office create template.{extension}", Token);
        await CompleteAsync("office " + write + "'Hello {{ person.name }} - {{missing}}'", Token);
        var path = Path.Combine(_root, "template." + extension);
        var original = await File.ReadAllBytesAsync(path, Token);
        var result = await CompleteAsync($"office merge template.{extension} result.{extension} --json --data " +
            """'{"person":{"name":"Ada"}}'""", Token);
        var data = JsonElement.Parse(result).GetProperty("data");
        Assert.Equal(1, data.GetProperty("replacedKeys").GetInt32());
        Assert.Equal("missing", Assert.Single(data.GetProperty("unresolvedPlaceholders").EnumerateArray()).GetString());
        var text = await CompleteAsync($"office view result.{extension} text", Token);
        Assert.Contains("Hello Ada - {{missing}}", text, StringComparison.Ordinal);
        Assert.Equal(original, await File.ReadAllBytesAsync(path, Token));
    }

    [Fact]
    public async Task GetDefaultsToRootAndCopySwapAndMoveRetainNativeIndexSemantics()
    {
        await CompleteAsync("office create report.docx --locale zh-CN", Token);
        await CompleteAsync("office add report.docx /body --type paragraph --prop text=First", Token);
        await CompleteAsync("office add report.docx /body --type paragraph --prop text=Second", Token);
        await CompleteAsync("office add report.docx /body --from /body/p[1]", Token);
        await CompleteAsync("office swap report.docx /body/p[1] /body/p[2]", Token);
        await CompleteAsync("office move report.docx /body/p[3] --index 0", Token);
        var text = await CompleteAsync("office view report.docx text", Token);
        Assert.Matches("First[\\s\\S]+Second[\\s\\S]+First", text);
        var root = await CompleteAsync("office get report.docx --json", Token);
        Assert.True(JsonElement.Parse(root).GetProperty("success").GetBoolean());
        await CompleteAsync("office set report.docx / --find First --replace Updated", Token);
        Assert.DoesNotContain("First", await CompleteAsync("office view report.docx text", Token), StringComparison.Ordinal);
        await CompleteAsync("office create report.docx --force", Token);
        Assert.DoesNotContain("Updated", await CompleteAsync("office view report.docx text", Token), StringComparison.Ordinal);
    }

    [Fact]
    public async Task LocalPictureCanBeEmbeddedAndExtractedByItsDocumentPath()
    {
        var image = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO++p5sAAAAASUVORK5CYII=");
        await File.WriteAllBytesAsync(Path.Combine(_root, "local asset.png"), image, Token);
        await CompleteAsync("office create report.docx", Token);
        await CompleteAsync("office add report.docx /body --type image --prop src='local asset.png' width=2cm height=2cm", Token);
        var query = await CompleteAsync("office query report.docx image --json", Token);
        var result = Assert.Single(JsonElement.Parse(query).GetProperty("data").GetProperty("results").EnumerateArray());
        var path = result.GetProperty("path").GetString();
        await CompleteAsync($"office get report.docx '{path}' --save copy.png", Token);
        Assert.Equal(image, await File.ReadAllBytesAsync(Path.Combine(_root, "copy.png"), Token));
    }

    [Fact]
    public async Task LongStructuredResultsStillContainValidJsonAndReportTruncation()
    {
        await CompleteAsync("office create report.docx", Token);
        var content = new string('x', 46_000);
        await CompleteAsync($"office add report.docx /body --type paragraph --prop text={content}", Token);
        var args = Arguments("office view report.docx text --json");
        var result = await OfficeTool.ExecuteAsync(_root, args, Token);
        Assert.Equal("Truncated", result.Status);
        Assert.True(result.Output.Length <= OfficeTool.OutputLimit);
        Assert.True(JsonElement.Parse(result.Output).GetProperty("truncated").GetBoolean());
        await CompleteAsync("office dump report.docx --out full.json", Token);
        Assert.Contains(content, await File.ReadAllTextAsync(Path.Combine(_root, "full.json"), Token), StringComparison.Ordinal);
    }

    [Fact]
    public async Task HelpUsesTheOfficeNameAndWorksWithoutOpeningADocument()
    {
        var help = await CompleteAsync("office --help", Token);
        Assert.Contains("office create", help, StringComparison.Ordinal);
        var shape = await CompleteAsync("office help pptx shape --json", Token);
        Assert.Equal("shape", JsonElement.Parse(shape).GetProperty("element").GetString());
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public async Task CallerCancellationPreventsFileCreation()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await stop.CancelAsync();
        var args = Arguments("office create cancelled.docx");
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OfficeTool.ExecuteAsync(_root, args, stop.Token));
        Assert.Equal(stop.Token, error.CancellationToken);
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public async Task CreateCannotEscapeToASiblingWithTheSameDirectoryPrefix()
    {
        var outside = Directory.CreateDirectory(Path.Combine(_sandbox, "work-other"));
        await FailAsync("office create ../work-other/escaped.docx", Token);
        Assert.Empty(outside.GetFileSystemInfos());
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public async Task LinksToFilesAndDirectoriesOutsideTheWorkspaceAreRejected()
    {
        await CompleteAsync("office create source.docx", Token);
        var outside = Directory.CreateDirectory(Path.Combine(_sandbox, "outside")).FullName;
        var target = Path.Combine(outside, "source.docx");
        File.Move(Path.Combine(_root, "source.docx"), target);
        var original = await File.ReadAllBytesAsync(target, Token);
        try
        {
            File.CreateSymbolicLink(Path.Combine(_root, "link.docx"), target);
            Directory.CreateSymbolicLink(Path.Combine(_root, "linked"), outside);
        }
        catch (Exception e) when (e is UnauthorizedAccessException || e.HResult == unchecked((int)0x80070522))
        {
            Assert.Skip("The account cannot create symbolic links.");
        }
        await FailAsync("office view link.docx text", Token);
        await FailAsync("office add link.docx /body --type paragraph --prop text=Change", Token);
        await FailAsync("office create linked/escaped.docx", Token);
        Assert.Equal(target, Assert.Single(Directory.GetFileSystemEntries(outside)));
        Assert.Equal(original, await File.ReadAllBytesAsync(target, Token));
    }

    [Fact]
    public async Task CorruptDocumentReturnsFailureWithoutReplacingTheFile()
    {
        var path = Path.Combine(_root, "broken.docx");
        await File.WriteAllTextAsync(path, "incomplete", Token);
        await FailAsync("office view broken.docx text", Token);
        await FailAsync("office add broken.docx /body --type paragraph --prop text=Change", Token);
        Assert.Equal("incomplete", await File.ReadAllTextAsync(path, Token));
        Assert.Equal(path, Assert.Single(Directory.GetFileSystemEntries(_root)));
    }

    private void AssertPackageContains(string file, string entry)
    {
        using var package = ZipFile.OpenRead(Path.Combine(_root, file));
        Assert.NotNull(package.GetEntry(entry));
    }

    private static JsonElement Arguments(string command) => JsonElement.Parse(new JsonObject { ["command"] = command }.ToJsonString());

    private async Task<string> CompleteAsync(string command, CancellationToken cancellationToken)
    {
        var args = Arguments(command);
        Assert.True(OfficeTool.Accepts(args), command);
        var result = await OfficeTool.ExecuteAsync(_root, args, cancellationToken);
        Assert.True(result.Status == "Completed", $"{command} returned {result.Status}: {result.Output}");
        return result.Output;
    }

    private async Task FailAsync(string command, CancellationToken cancellationToken)
    {
        var args = Arguments(command);
        Assert.True(OfficeTool.Accepts(args), command);
        var result = await OfficeTool.ExecuteAsync(_root, args, cancellationToken);
        Assert.Equal("Failed", result.Status);
    }
}
