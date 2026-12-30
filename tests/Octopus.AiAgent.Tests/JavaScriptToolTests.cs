using System.Text.Json;
using Octopus.FreeHand;
using Octopus.InProcessAgents;

namespace Octopus.AiAgent.Tests;

public sealed class JavaScriptToolTests
{
    private readonly FreeHandTurn _turn = new("test", Guid.NewGuid(), "model", "input", [], BashAvailable: false)
    {
        LocalTools = ["javascript", "read_file"],
    };

    [Theory]
    [InlineData("javascript", """["1+1"]""")]
    [InlineData("write_file", """["copy.txt","x"]""")]
    [InlineData("bash", """["pwd"]""")]
    [InlineData("load_skill", """[{"id":"test"}]""")]
    [InlineData("read_file", """[{"path":"a","unknown":true}]""")]
    [InlineData("read_file", """["a",0]""")]
    [InlineData("read_file", """["a",1,3,5]""")]
    public async Task UnavailableFunctionsAndInvalidArgumentsNeverReachTheHost(string name, string args)
    {
        var result = await RunAsync((_, functions, invoke, ct) =>
        {
            Assert.Equal("read_file", Assert.Single(functions));
            return invoke(name, JsonElement.Parse(args), ct);
        }, (_, _) => throw new InvalidOperationException());
        Assert.Equal("Failed", result.Status);
    }

    [Fact]
    public async Task SelectedWebToolsAreScriptFunctionsAndDoNotAllowSubagentDelegation()
    {
        var turn = _turn with { LocalTools = ["javascript", "web_search", "web_fetch", "subagent"] };
        var script = new AgentToolRequest(turn.TurnId, "script", JavaScriptTool.Declaration, JsonElement.Parse("""{"code":"lookup()"}"""));
        var result = await JavaScriptTool.ExecuteAsync(turn, script, async (_, functions, invoke, token) =>
        {
            Assert.Equal(["web_search", "web_fetch"], functions);
            var link = await invoke("web_search", JsonElement.Parse("""["docs",2]"""), token);
            Assert.Equal("https://example.org", link);
            return await invoke("web_fetch", JsonElement.Parse("""[{"url":"https://example.org","max_chars":300}]"""), token);
        }, (request, _) =>
        {
            Assert.True(BuiltInTools.Accepts(request));
            if (request.Tool.Name == "web_search")
            {
                Assert.Equal(2, request.Arguments.GetProperty("max_results").GetInt32());
                return Task.FromResult(new ToolResult("Completed", "https://example.org"));
            }
            Assert.Equal("web_fetch", request.Tool.Name);
            Assert.Equal(300, request.Arguments.GetProperty("max_chars").GetInt32());
            return Task.FromResult(new ToolResult("Completed", "docs"));
        }, (_, _) => throw new InvalidOperationException(), TestContext.Current.CancellationToken);
        Assert.Equal(new ToolResult("Completed", "docs"), result);
    }

    [Fact]
    public async Task TruncatedFileInputStopsTheScriptInsteadOfProvidingPartialData()
    {
        var result = await RunAsync((_, _, invoke, ct) => invoke("read_file", JsonElement.Parse("""["a",2,5]"""), ct),
            (request, _) =>
            {
                Assert.Equal(_turn.TurnId, request.TurnId);
                Assert.True(BuiltInTools.Accepts(request));
                Assert.True(JsonElement.DeepEquals(JsonElement.Parse("""{"path":"a","offset":2,"limit":5}"""), request.Arguments));
                return Task.FromResult(new ToolResult("Truncated", "partial data"));
            });
        Assert.Equal("Failed", result.Status);
        Assert.Contains("truncated", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("partial data", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EveryScriptHasItsOwnCallBudget()
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var args = JsonElement.Parse("""["a"]""");
        for (var run = 1; run <= 2; run++)
        {
            var result = await RunAsync(async (_, _, invoke, ct) =>
            {
                for (var i = 0; i < 65; i++) _ = await invoke("read_file", args, ct);
                return "unexpected";
            }, (request, _) =>
            {
                Assert.True(ids.Add(request.CallId));
                return Task.FromResult(new ToolResult("Completed", "ok"));
            });
            Assert.Equal(run * 64, ids.Count);
            Assert.Equal("Failed", result.Status);
            Assert.Contains("limit", result.Output, StringComparison.Ordinal);
        }
    }

    private Task<ToolResult> RunAsync(JavaScriptEvaluator evaluator, Func<AgentToolRequest, CancellationToken, Task<ToolResult>> host)
    {
        var request = new AgentToolRequest(_turn.TurnId, "script", JavaScriptTool.Declaration, JsonElement.Parse("""{"code":"42"}"""));
        return JavaScriptTool.ExecuteAsync(_turn, request, evaluator, host,
            (_, _) => throw new InvalidOperationException(), TestContext.Current.CancellationToken);
    }
}
