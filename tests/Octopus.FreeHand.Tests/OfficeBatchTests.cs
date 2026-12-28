using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.InProcessAgents;

namespace Octopus.FreeHand.Tests;

public sealed class OfficeBatchTests : IDisposable
{
    private const string FirstEdit = """{"op":"add","path":"/body","type":"paragraph","props":{"text":"First edit"}}""";
    private const string WithFailure = "[" + FirstEdit + ","
        + """{"op":"set","path":"/body/p[99]","props":{"text":"Missing"}},"""
        + """{"op":"add","path":"/body","type":"paragraph","props":{"text":"Last edit"}}]""";
    private readonly string _sandbox = Directory.CreateTempSubdirectory("octopus batch ").FullName;
    private readonly string _root;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public OfficeBatchTests() => _root = Directory.CreateDirectory(Path.Combine(_sandbox, "project")).FullName;

    public void Dispose() => Directory.Delete(_sandbox, recursive: true);

    [Fact]
    public async Task InputFileReplaysDumpEnvelopeAndReadsSeeTheEditsInOrder()
    {
        await CompleteAsync("office create report.docx", Token);
        await File.WriteAllTextAsync(Path.Combine(_root, "my edits.json"), """
            {"success":true,"data":[
                {"command":"meta","dumpVersion":2},
                {"command":"add","parent":"/body","type":"paragraph","props":["text=Draft","bold=true"]},
                {"op":"view","mode":"text"},
                {"op":"set","path":"/body/p[1]","props":{"text":"Published"}},
                {"op":"view","mode":"text"}
            ]}
            """, Token);
        var output = await CompleteAsync("office batch report.docx --input 'my edits.json' --json", Token);
        var response = JsonElement.Parse(output);
        Assert.True(response.GetProperty("success").GetBoolean());
        var data = response.GetProperty("data");
        var results = data.GetProperty("results");
        Assert.Equal(4, data.GetProperty("summary").GetProperty("succeeded").GetInt32());
        var before = results[1].GetProperty("output").GetRawText();
        var after = results[3].GetProperty("output").GetRawText();
        Assert.Contains("Draft", before, StringComparison.Ordinal);
        Assert.DoesNotContain("Published", before, StringComparison.Ordinal);
        Assert.Contains("Published", after, StringComparison.Ordinal);
        Assert.DoesNotContain("Draft", after, StringComparison.Ordinal);
        var saved = await CompleteAsync("office view report.docx text", Token);
        Assert.Contains("Published", saved, StringComparison.Ordinal);
        Assert.DoesNotContain("Draft", saved, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BestEffortKeepsSuccessfulEditsAndOnlyStopsWhenRequested(bool stop)
    {
        await CompleteAsync("office create report.docx", Token);
        var flags = stop ? "--best-effort --stop-on-error" : "--best-effort";
        var result = await RunAsync($"office batch report.docx --commands '{WithFailure}' {flags} --json", Token);
        Assert.Equal("Failed", result.Status);
        var response = JsonElement.Parse(result.Output);
        Assert.False(response.GetProperty("success").GetBoolean());
        var data = response.GetProperty("data");
        var counts = data.GetProperty("summary");
        Assert.Equal(3, counts.GetProperty("total").GetInt32());
        Assert.Equal(stop ? 2 : 3, counts.GetProperty("executed").GetInt32());
        Assert.Equal(stop ? 1 : 2, counts.GetProperty("succeeded").GetInt32());
        Assert.Equal(1, counts.GetProperty("failed").GetInt32());
        Assert.Equal(stop ? 1 : 0, counts.GetProperty("skipped").GetInt32());
        Assert.False(data.GetProperty("results")[1].GetProperty("success").GetBoolean());

        var saved = await CompleteAsync("office view report.docx text", Token);
        Assert.Contains("First edit", saved, StringComparison.Ordinal);
        if (stop) Assert.DoesNotContain("Last edit", saved, StringComparison.Ordinal);
        else Assert.Contains("Last edit", saved, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("--stop-on-error")]
    [InlineData("--force")]
    public async Task AtomicModeDiscardsAllEditsRegardlessOfWhereExecutionStops(string flags)
    {
        await CompleteAsync("office create report.docx", Token);
        var path = Path.Combine(_root, "report.docx");
        var original = await File.ReadAllBytesAsync(path, Token);
        var result = await RunAsync($"office batch report.docx --commands '{WithFailure}' {flags}", Token);
        Assert.Equal("Failed", result.Status);
        Assert.Equal(original, await File.ReadAllBytesAsync(path, Token));
        Assert.Equal(path, Assert.Single(Directory.GetFileSystemEntries(_root)));
    }

    [Theory]
    [InlineData("""{"op":"batch"}""")]
    [InlineData("""{"command":"unknown"}""")]
    [InlineData("""{"op":"view","command":"get"}""")]
    [InlineData("""{"op":"view","extra":true}""")]
    [InlineData("null")]
    public async Task InvalidItemsRejectTheWholeBatchBeforeBestEffortCanWrite(string invalid)
    {
        await CompleteAsync("office create report.docx", Token);
        var path = Path.Combine(_root, "report.docx");
        var original = await File.ReadAllBytesAsync(path, Token);
        var result = await RunAsync($"office batch report.docx --best-effort --commands '[{FirstEdit},{invalid}]'", Token);
        Assert.Equal("Failed", result.Status);
        Assert.Equal(original, await File.ReadAllBytesAsync(path, Token));
    }

    [Theory]
    [InlineData("")]
    [InlineData("--input edits.json --commands '[]'")]
    [InlineData("--input ../outside.json")]
    public async Task BatchRequiresOneInputSourceInsideTheWorkspace(string args)
    {
        await CompleteAsync("office create report.docx", Token);
        await File.WriteAllTextAsync(Path.Combine(_root, "edits.json"), $"[{FirstEdit}]", Token);
        await File.WriteAllTextAsync(Path.Combine(_sandbox, "outside.json"), $"[{FirstEdit}]", Token);
        var result = await RunAsync($"office batch report.docx {args}", Token);
        Assert.Equal("Failed", result.Status);
        Assert.DoesNotContain("First edit", await CompleteAsync("office view report.docx text", Token), StringComparison.Ordinal);
    }

    [Fact]
    public async Task InputCannotReadCommandsThroughASymbolicLink()
    {
        await CompleteAsync("office create report.docx", Token);
        var target = Path.Combine(_sandbox, "outside.json");
        await File.WriteAllTextAsync(target, $"[{FirstEdit}]", Token);
        try
        {
            File.CreateSymbolicLink(Path.Combine(_root, "edits.json"), target);
        }
        catch (Exception e) when (e is UnauthorizedAccessException || e.HResult == unchecked((int)0x80070522))
        {
            Assert.Skip("The account cannot create symbolic links.");
        }
        var result = await RunAsync("office batch report.docx --input edits.json", Token);
        Assert.Equal("Failed", result.Status);
        Assert.DoesNotContain("First edit", await CompleteAsync("office view report.docx text", Token), StringComparison.Ordinal);
    }

    private async Task<string> CompleteAsync(string command, CancellationToken cancellationToken)
    {
        var result = await RunAsync(command, cancellationToken);
        Assert.Equal("Completed", result.Status);
        return result.Output;
    }

    private Task<OfficeResult> RunAsync(string command, CancellationToken cancellationToken)
    {
        var arguments = JsonElement.Parse(new JsonObject { ["command"] = command }.ToJsonString());
        return OfficeTool.ExecuteAsync(_root, arguments, cancellationToken);
    }
}
