using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Octopus.InProcessAgents;

namespace Octopus.FreeHand.Tests;

public sealed class OfficeReadTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("office read ").FullName;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task WordTextWindowAndSummaryViewsReturnStructuredData()
    {
        await CreateWordAsync(Token);
        var text = await DataAsync("view notes.docx text --start 2 --max-lines 1", Token);
        var paragraph = Assert.Single(text.GetProperty("elements").EnumerateArray());
        Assert.Equal("Second note", paragraph.GetProperty("text").GetString());
        Assert.Equal("paragraph", paragraph.GetProperty("type").GetString());
        var stats = await DataAsync("view notes.docx stats", Token);
        Assert.Equal(2, stats.GetProperty("paragraphs").GetInt32());
        var outline = await DataAsync("view notes.docx outline", Token);
        Assert.Equal("notes.docx", outline.GetProperty("fileName").GetString());
        var issues = await DataAsync("view notes.docx issues --limit 1", Token);
        Assert.Equal(issues.GetProperty("issues").GetArrayLength(), issues.GetProperty("count").GetInt32());
        var validation = await DataAsync("validate notes.docx", Token);
        Assert.Equal(0, validation.GetProperty("count").GetInt32());
        Assert.Empty(validation.GetProperty("errors").EnumerateArray());
    }

    [Fact]
    public async Task ValidateJsonReportsSchemaErrorsInAReadablePackage()
    {
        await CompleteAsync("create invalid.docx", Token);
        var file = Path.Combine(_root, "invalid.docx");
        using (var package = ZipFile.Open(file, ZipArchiveMode.Update))
        {
            var entry = package.GetEntry("word/document.xml");
            Assert.NotNull(entry);
            using var stream = entry.Open();
            var document = XElement.Load(stream);
            var word = document.Name.Namespace;
            var body = document.Element(word + "body");
            Assert.NotNull(body);
            // A text node is valid inside a run but cannot be a direct child of the document body.
            body.AddFirst(new XElement(word + "t", "misplaced"));
            stream.SetLength(0);
            document.Save(stream);
        }
        var result = await RunAsync("validate invalid.docx --json", Token);
        Assert.Equal("Failed", result.Status);
        var envelope = JsonElement.Parse(result.Output);
        Assert.False(envelope.GetProperty("success").GetBoolean());
        var data = envelope.GetProperty("data");
        var errors = data.GetProperty("errors");
        Assert.Equal(errors.GetArrayLength(), data.GetProperty("count").GetInt32());
        Assert.NotEmpty(errors.EnumerateArray());
        Assert.False(string.IsNullOrWhiteSpace(errors[0].GetProperty("description").GetString()));
    }

    [Fact]
    public async Task GetAndFilteredQueryShareTheNodeShapeAndHonorDepth()
    {
        await CreateWordAsync(Token);
        var get = await DataAsync("get notes.docx /body/p[1] --depth 0", Token);
        Assert.Equal(1, get.GetProperty("matches").GetInt32());
        var node = Assert.Single(get.GetProperty("results").EnumerateArray());
        Assert.Equal("First note", node.GetProperty("text").GetString());
        Assert.True(node.GetProperty("childCount").GetInt32() > 0);
        Assert.Empty(node.GetProperty("children").EnumerateArray());

        var query = await DataAsync("query notes.docx paragraph --find FIRST", Token);
        Assert.Equal(1, query.GetProperty("matches").GetInt32());
        var match = Assert.Single(query.GetProperty("results").EnumerateArray());
        Assert.Equal(node.GetProperty("path").GetString(), match.GetProperty("path").GetString());
        Assert.Equal("First note", match.GetProperty("text").GetString());
        Assert.NotEmpty(match.GetProperty("children").EnumerateArray());
        var noMatches = await DataAsync("query notes.docx paragraph --find Missing", Token);
        Assert.Equal(0, noMatches.GetProperty("matches").GetInt32());
        Assert.Empty(noMatches.GetProperty("results").EnumerateArray());

        var compact = await CompleteAsync("query notes.docx paragraph --find Second --compact", Token);
        Assert.Contains("\"Second note\"", compact);
        Assert.EndsWith("total: 1 of 2 elements", compact, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExcelTextJsonCombinesRowRangeAndColumnFilter()
    {
        await CompleteAsync("create sales.xlsx", Token);
        await CompleteAsync("set sales.xlsx /Sheet1/A1 --prop value=Header", Token);
        await CompleteAsync("set sales.xlsx /Sheet1/A2 --prop value=Other", Token);
        await CompleteAsync("set sales.xlsx /Sheet1/B2 --prop value=123", Token);
        var view = await DataAsync("view sales.xlsx text --range 'Sheet1!A2:B2' --cols b", Token);
        var sheet = Assert.Single(view.GetProperty("sheets").EnumerateArray());
        var row = Assert.Single(sheet.GetProperty("rows").EnumerateArray());
        Assert.Equal(2, row.GetProperty("row").GetInt32());
        var cell = Assert.Single(row.GetProperty("cells").EnumerateObject());
        Assert.Equal("B2", cell.Name);
        Assert.Equal("123", cell.Value.GetString());
    }

    [Fact]
    public async Task RawXmlAndDumpPreserveTheSourceAndTheExportedSubtreeCanBeReplayed()
    {
        await CreateWordAsync(Token);
        var file = Path.Combine(_root, "notes.docx");
        var original = await File.ReadAllBytesAsync(file, Token);
        var xml = await CompleteAsync("raw notes.docx /document", Token);
        Assert.Equal("document", XElement.Parse(xml).Name.LocalName);
        Assert.Contains("First note", xml);
        Assert.Equal(xml, (await DataAsync("raw notes.docx /document", Token)).GetString());

        const string dump = "dump notes.docx /body/p[1] --format batch";
        var batch = await DataAsync(dump, Token);
        Assert.Equal("meta", batch[0].GetProperty("command").GetString());
        Assert.Equal(2, batch[0].GetProperty("dumpVersion").GetInt32());
        Assert.True(JsonElement.DeepEquals(batch, JsonElement.Parse(await CompleteAsync(dump, Token))));
        await CompleteAsync(dump + " --out commands.json --json", Token);
        var saved = await File.ReadAllTextAsync(Path.Combine(_root, "commands.json"), Token);
        Assert.True(JsonElement.DeepEquals(batch, JsonElement.Parse(saved)));
        await CompleteAsync("create copy.docx", Token);
        await CompleteAsync("batch copy.docx --input commands.json", Token);
        var copied = await CompleteAsync("view copy.docx text", Token);
        Assert.Contains("First note", copied);
        Assert.DoesNotContain("Second note", copied);
        Assert.Equal(original, await File.ReadAllBytesAsync(file, Token));
    }

    [Theory]
    [InlineData("-o")]
    [InlineData("--out")]
    public async Task HtmlExportWritesACompletePreviewAndReturnsThePath(string option)
    {
        await CreateWordAsync(Token);
        var message = await DataAsync($"view notes.docx html {option} 'my preview.html'", Token);
        Assert.Contains("my preview.html", message.GetString());
        var html = await File.ReadAllTextAsync(Path.Combine(_root, "my preview.html"), Token);
        Assert.Contains("<html", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("First note", html);
        Assert.Contains("Second note", html);
        Assert.EndsWith("</html>", html.TrimEnd(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PowerPointSvgExportsOnlyTheSelectedSlide()
    {
        await CompleteAsync("create deck.pptx", Token);
        await CompleteAsync("add deck.pptx / --type slide --prop title=Excluded", Token);
        await CompleteAsync("add deck.pptx / --type slide --prop title=Selected", Token);
        await CompleteAsync("view deck.pptx svg --page 2 --out page.svg", Token);
        var svg = XElement.Parse(await File.ReadAllTextAsync(Path.Combine(_root, "page.svg"), Token));
        Assert.Equal("svg", svg.Name.LocalName);
        Assert.Contains("Selected", svg.Value);
        Assert.DoesNotContain("Excluded", svg.Value);
        var invalid = await RunAsync("view deck.pptx svg --page 1-2 --out invalid.svg --json", Token);
        Assert.Equal("Failed", invalid.Status);
        Assert.False(JsonElement.Parse(invalid.Output).GetProperty("success").GetBoolean());
        Assert.False(File.Exists(Path.Combine(_root, "invalid.svg")));
    }

    private async Task CreateWordAsync(CancellationToken token)
    {
        await CompleteAsync("create notes.docx", token);
        await CompleteAsync("add notes.docx /body --type paragraph --prop text='First note' --prop bold=true", token);
        await CompleteAsync("add notes.docx /body --type paragraph --prop text='Second note'", token);
    }

    private async Task<JsonElement> DataAsync(string command, CancellationToken token)
    {
        var envelope = JsonElement.Parse(await CompleteAsync(command + " --json", token));
        Assert.True(envelope.GetProperty("success").GetBoolean(), envelope.ToString());
        return envelope.GetProperty("data");
    }

    private async Task<string> CompleteAsync(string command, CancellationToken token)
    {
        var result = await RunAsync(command, token);
        Assert.True(result.Status == "Completed", $"{command} returned {result.Status}: {result.Output}");
        return result.Output;
    }

    private Task<OfficeResult> RunAsync(string command, CancellationToken token)
    {
        var args = JsonElement.Parse(new JsonObject { ["command"] = $"office {command}" }.ToJsonString());
        return OfficeTool.ExecuteAsync(_root, args, token);
    }
}
