using System.Text.Json;
using Octopus.InProcessAgents;

namespace Octopus.FreeHand.Tests;

public sealed class WebToolsTests
{
    [Fact]
    public void WebToolsAreOptInForBothAgentsAndSubagentIsExclusiveToAiAgent()
    {
        Assert.Equal("bash", Assert.Single(BuiltInTools.DefaultSelection));
        foreach (var name in new[] { "web_search", "web_fetch" })
        {
            Assert.True(BuiltInTools.IsReserved(name));
            Assert.Contains(name, BuiltInTools.ForAgent(isAiAgent: false));
            Assert.Contains(name, BuiltInTools.ForAgent(isAiAgent: true));
        }
        Assert.DoesNotContain("subagent", BuiltInTools.ForAgent(isAiAgent: false));
        Assert.Contains("subagent", BuiltInTools.ForAgent(isAiAgent: true));
    }

    [Theory]
    [InlineData("web_search", """{"query":"public docs","max_results":10}""")]
    [InlineData("web_fetch", """{"url":"https://example.org/news","max_chars":40000,"start_index":0}""")]
    public async Task OnlyTheRegisteredDeclarationCanInvokeAWebTool(string name, string args)
    {
        var tool = name == WebTools.SearchName ? WebTools.Search : WebTools.Fetch;
        var request = new AgentToolRequest(Guid.NewGuid(), "id", tool.Declaration, JsonElement.Parse(args));
        Assert.True(BuiltInTools.Accepts(request));
        var copy = request with { Tool = request.Tool with { } };
        Assert.False(BuiltInTools.Accepts(copy));
        await Assert.ThrowsAsync<ArgumentException>(() => BuiltInTools.ExecuteAsync(".", copy, TestContext.Current.CancellationToken));

        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BuiltInTools.ExecuteAsync(".", request, cancelled.Token));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"max_results":1}""")]
    [InlineData("""{"query":"  "}""")]
    [InlineData("""{"query":"one\ntwo"}""")]
    [InlineData("""{"query":"a","query":"b"}""")]
    [InlineData("""{"query":"a","max_results":0}""")]
    [InlineData("""{"query":"a","max_results":11}""")]
    [InlineData("""{"query":"a","max_results":2.5}""")]
    [InlineData("""{"query":"a","url":"https://example.org"}""")]
    public void SearchValidatesTheQueryAndResultCount(string args) => Assert.False(WebTools.Search.Accepts(JsonElement.Parse(args)));

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"url":"../readme.txt"}""")]
    [InlineData("""{"url":"https://127.0.0.1"}""")]
    [InlineData("""{"url":"https://example.org","headers":{"Authorization":"x"}}""")]
    [InlineData("""{"url":"https://example.org","max_chars":0}""")]
    [InlineData("""{"url":"https://example.org","max_chars":40001}""")]
    [InlineData("""{"url":"https://example.org","start_index":-1}""")]
    [InlineData("""{"url":"https://example.org","start_index":"1"}""")]
    [InlineData("""{"url":"https://example.org","start_index":2147483648}""")]
    public void FetchRejectsInvalidPageRequests(string args) => Assert.False(WebTools.Fetch.Accepts(JsonElement.Parse(args)));

    [Fact]
    public void PagingPreservesWholeUnicodeCharactersAndMakesProgressEvenAtOneCharacterPerPage()
    {
        var page = new WebPage(new Uri("https://example.org/docs"), "text/plain", "A🌐B");
        const string prefix = "Source: https://example.org/docs\n";
        Assert.Equal(new ToolResult("Truncated", prefix + "A\n[Continue with start_index=1]"), WebTools.PageText(page, 0, 2));
        Assert.Equal(new ToolResult("Truncated", prefix + "🌐\n[Continue with start_index=3]"), WebTools.PageText(page, 1, 1));
        Assert.Equal(new ToolResult("Completed", prefix + "🌐B"), WebTools.PageText(page, 2, 3));
        Assert.Equal(new ToolResult("Completed", prefix + "B"), WebTools.PageText(page, 3, 1));
        Assert.Equal("Completed", WebTools.PageText(page, int.MaxValue, 1).Status);
    }

    [Fact]
    public void TheSourceAndContinuationMarkerFitWithinTheToolOutputLimit()
    {
        var page = new WebPage(new Uri("https://example.org/data"), "text/plain", new string('a', BuiltInTool.OutputLimit));
        var result = WebTools.PageText(page, 0, BuiltInTool.OutputLimit);
        Assert.Equal("Truncated", result.Status);
        Assert.InRange(result.Output.Length, 1, BuiltInTool.OutputLimit);
        Assert.Contains("[Continue with start_index=", result.Output, StringComparison.Ordinal);
    }
}
