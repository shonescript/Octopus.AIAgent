using System.Text.Json;
using Octopus.InProcessAgents;

namespace Octopus.FreeHand.Tests;

public sealed class OfficeHelpTests
{
    [Fact]
    public void GeneralHelpDescribesTheHostedCommandsAndTheirArguments()
    {
        var usage = OfficeHelp.Run(["--help"]);
        Assert.Equal(usage, OfficeHelp.Run(["help"]));
        Assert.Equal(usage, OfficeHelp.Run(["-h"]));
        Assert.Equal(usage, OfficeHelp.Run([]));
        Assert.Equal(usage, JsonElement.Parse(OfficeHelp.Run(["help", "--json"])).GetProperty("usage").GetString());
        Assert.Contains("office view report.docx text", usage);
        Assert.Contains("--prop key=value", usage);
        Assert.Contains("--commands JSON | --input FILE", OfficeHelp.Run(["help", "batch"]));
        Assert.DoesNotContain("officecli", usage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void VerbFilterSelectsElementsAndTheirWritableProperties()
    {
        var listing = JsonElement.Parse(OfficeHelp.Run(["help", "word", "add", "--json"]));
        Assert.Equal("docx", listing.GetProperty("format").GetString());
        var elements = listing.GetProperty("elements").EnumerateArray().Select(element => element.GetString()).ToArray();
        Assert.Contains("paragraph", elements);
        Assert.DoesNotContain("body", elements);
        var writable = OfficeHelp.Run(["help", "docx", "set", "p"]);
        Assert.Contains("/body/p[N]", writable);
        Assert.Contains("--prop text=", writable);
        Assert.Contains("lineRule (enum)", writable);
        Assert.DoesNotContain("effective.bold (bool)", writable);
        Assert.Contains("effective.bold (bool)", OfficeHelp.Run(["help", "docx", "get", "paragraph"]));
    }

    [Fact]
    public void ElementSchemaCombinesFormatAndSharedProperties()
    {
        var schema = JsonElement.Parse(OfficeHelp.Run(["help", "ppt", "chart", "--json"]));
        Assert.Equal("pptx", schema.GetProperty("format").GetString());
        Assert.False(schema.TryGetProperty("extends", out _));
        var properties = schema.GetProperty("properties");
        foreach (var name in new[] { "direction", "areafill", "radarstyle", "anchor" })
        {
            Assert.True(properties.TryGetProperty(name, out _), name);
        }
    }

    [Theory]
    [InlineData("word", "document")]
    [InlineData("excel", "workbook")]
    [InlineData("powerpoint", "presentation")]
    public void RootAliasResolvesAndExamplesUseTheHostedCommand(string format, string root)
    {
        var schema = JsonElement.Parse(OfficeHelp.Run(["help", format, "/", "--json"]));
        Assert.Equal(root, schema.GetProperty("element").GetString());
        var text = OfficeHelp.Run(["help", format, "raw"]);
        Assert.Contains("office raw ", text);
        Assert.DoesNotContain("officecli", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("officecli", OfficeHelp.Run(["help", format, "raw", "--json"]), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("help pdf")]
    [InlineData("help docx add body")]
    [InlineData("help xlsx bogus cell")]
    [InlineData("help pptx get unknown")]
    [InlineData("help docx ../_shared/run")]
    [InlineData("help docx paragraph --unknown")]
    [InlineData("help docx add paragraph extra")]
    public void UnsupportedTopicsFail(string command) => Assert.Throws<ArgumentException>(() => OfficeHelp.Run(command.Split(' ')));
}
