using System.Text.Json;
using static Octopus.FreeHand.Tests.LocalSseFixture;

namespace Octopus.FreeHand.Tests;

public sealed partial class FreeHandLoopTests
{
    private readonly FreeHandLoop _loop = new();
    private readonly FreeHandTurn _turn = new("session", Guid.NewGuid(), "test-model", "你好", ["a b/中文.txt"]);
    private readonly RecordingHost _host = new();

    [Fact]
    public async Task SharedEngineDoesNotEnableExtensionToolsOrContextInFreeHand()
    {
        var turn = _turn with
        {
            AdditionalInstructions = "EXTRA_CONTEXT",
            Tools = [new("load_skill", "extra tool", JsonElement.Parse("""{"type":"object"}"""), "test")],
            TaskMemory = static _ => "CHECKPOINT",
        };
        await using var server = new LocalSseFixture(Call(name: "load_skill", arguments: "{}") + Finish("tool_calls"));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _loop.RunAsync(server.Endpoint, null, turn, _host, TestContext.Current.CancellationToken));
        var body = Assert.Single(server.Requests);
        Assert.DoesNotContain("EXTRA_CONTEXT", body.GetRawText());
        Assert.DoesNotContain("CHECKPOINT", body.GetRawText());
        var tool = Assert.Single(body.GetProperty("tools").EnumerateArray());
        Assert.Equal("bash", tool.GetProperty("function").GetProperty("name").GetString());
        Assert.Empty(_host.Requests);
    }

    [Fact]
    public async Task ChatStreamsChineseDeltasAndCountsUsageSnapshotOnce()
    {
        await using var server = new LocalSseFixture(Text("你") + Text("好") + Delta("{}", "\"stop\"") + Usage + Usage + Done);
        var usage = await _loop.RunAsync(server.Endpoint, null, _turn, _host, TestContext.Current.CancellationToken);

        Assert.Equal(new TurnUsage(12, 7, 4), usage);
        Assert.Equal(["你", "好"], _host.Deltas.Select(delta => delta.Text));
        Assert.Single(_host.Deltas.Select(delta => delta.Id).Distinct());
        Assert.Empty(_host.Requests);
        var body = Assert.Single(server.Requests);
        Assert.Equal("test-model", body.GetProperty("model").GetString());
        Assert.True(body.GetProperty("stream").GetBoolean());
        var prompt = Assert.Single(body.GetProperty("messages").EnumerateArray()).GetProperty("content").GetString();
        Assert.Contains("你好", prompt);
        Assert.Contains("a b/中文.txt", prompt);
    }

    [Fact]
    public async Task CompleteBatchReachesHostInOrderAndPairsResultsWithCallIds()
    {
        var first = Call(arguments: """{"command":"echo 你好","description":"打招呼","timeout_s":60,"background":true}""");
        await using var server = new LocalSseFixture(
            Text("先检查") + first + Call(1, "second") + Finish("tool_calls"),
            Text("完成") + Finish("stop"));

        var usage = await _loop.RunAsync(server.Endpoint, null, _turn, _host, TestContext.Current.CancellationToken);

        Assert.Equal(new TurnUsage(24, 14, 8), usage);
        Assert.Equal(["先检查", "完成"], _host.Deltas.Select(delta => delta.Text));
        Assert.NotEqual(_host.Deltas[0].Id, _host.Deltas[1].Id);
        Assert.Equal([
            new BashRequest(_turn.TurnId, "first", "echo 你好", "打招呼", 60, true),
            new BashRequest(_turn.TurnId, "second", "pwd", "", 120, false),
        ], _host.Requests);
        Assert.Equal(2, server.Requests.Count);
        var function = Assert.Single(server.Requests[0].GetProperty("tools").EnumerateArray()).GetProperty("function");
        Assert.Equal("bash", function.GetProperty("name").GetString());
        Assert.Equal(["background", "command", "description", "timeout_s"],
            function.GetProperty("parameters").GetProperty("properties").EnumerateObject().Select(p => p.Name).Order());
        var messages = server.Requests[1].GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(["first", "second"], messages.Where(m => m.GetProperty("role").GetString() == "tool")
            .Select(m => m.GetProperty("tool_call_id").GetString()));
        Assert.Contains("Denied", messages[^1].GetProperty("content").GetString());
    }

    [Theory]
    [InlineData("first", "bash", """{"command":"pwd"}""")]
    [InlineData(" ", "bash", """{"command":"pwd"}""")]
    [InlineData("second", "read_file", """{"command":"pwd"}""")]
    [InlineData("second", "bash", """{"command":"pwd" """)]
    [InlineData("second", "bash", """{"command":" "}""")]
    [InlineData("second", "bash", """{"command":1}""")]
    [InlineData("second", "bash", """{"command":"pwd","timeout_s":0}""")]
    [InlineData("second", "bash", """{"command":"pwd","background":"false"}""")]
    [InlineData("second", "bash", """{"command":"pwd","cwd":"elsewhere"}""")]
    public async Task InvalidSecondCallRejectsEntireBatch(string callId, string name, string arguments)
    {
        await using var server = new LocalSseFixture(Call() + Call(1, callId, name, arguments) + Finish("tool_calls"));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _loop.RunAsync(server.Endpoint, null, _turn, _host, TestContext.Current.CancellationToken));

        Assert.Empty(_host.Requests);
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData(Done)]
    [InlineData("length")]
    [InlineData("stop")]
    [InlineData("content_filter")]
    [InlineData("data: {\"error\":{\"message\":\"private-data\"}}\n\n")]
    [InlineData("missing-done")]
    [InlineData("error-then-finish")]
    [InlineData("error-instead-of-done")]
    public async Task TruncatedOrFailedStreamCannotRequestACommand(string ending)
    {
        var suffix = ending switch
        {
            "missing-done" => Delta("{}", "\"tool_calls\""),
            "error-instead-of-done" => Delta("{}", "\"tool_calls\"") + "event: error\n" + Done,
            "error-then-finish" => "data: {\"error\":{\"message\":\"private-data\"}}\n\n" + Finish("tool_calls"),
            "length" or "stop" or "content_filter" => Finish(ending),
            _ => ending,
        };
        await using var server = new LocalSseFixture(Call() + suffix);
        var error = await Record.ExceptionAsync(() =>
            _loop.RunAsync(server.Endpoint, null, _turn, _host, TestContext.Current.CancellationToken));

        Assert.NotNull(error);
        Assert.DoesNotContain("private-data", error.ToString());
        Assert.Empty(_host.Requests);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task DisconnectedProviderCannotRequestACommand()
    {
        await using var server = new LocalSseFixture(Call()) { DisconnectBeforeResponse = true };
        var error = await Record.ExceptionAsync(() =>
            _loop.RunAsync(server.Endpoint, null, _turn, _host, TestContext.Current.CancellationToken));
        Assert.NotNull(error);
        Assert.Single(server.Requests);
        Assert.Empty(_host.Requests);
    }

    [Fact]
    public async Task TextIsDeliveredAndUserCanStopBeforeTheStreamFinishes()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(10));
        var host = new RecordingHost { AfterText = stop.Cancel };
        await using var server = new LocalSseFixture(Text("检查中") + Call()) { WithholdEndOfStream = true };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _loop.RunAsync(server.Endpoint, null, _turn, host, stop.Token));
        Assert.Equal("检查中", Assert.Single(host.Deltas).Text);
        Assert.Single(server.Requests);
        Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task CancellationBetweenCallsStopsTheBatchAndDoesNotRetry()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var host = new RecordingHost { AfterCall = stop.Cancel };
        await using var server = new LocalSseFixture(Call() + Call(1, "second") + Finish("tool_calls"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _loop.RunAsync(server.Endpoint, null, _turn, host, stop.Token));
        Assert.Single(server.Requests);
        Assert.Equal("first", Assert.Single(host.Requests).CallId);
    }

    [Fact]
    public async Task EmptyAnswerFails()
    {
        await using var server = new LocalSseFixture(Text(" ") + Finish("stop"));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _loop.RunAsync(server.Endpoint, null, _turn, _host, TestContext.Current.CancellationToken));
        Assert.Empty(_host.Requests);
    }

    [Fact]
    public async Task TurnWithoutBashOmitsDeclarationAndRejectsUnsolicitedCalls()
    {
        await using var server = new LocalSseFixture(Call() + Finish("tool_calls"));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _loop.RunAsync(server.Endpoint, null, _turn with { BashAvailable = false }, _host, TestContext.Current.CancellationToken));
        Assert.False(Assert.Single(server.Requests).TryGetProperty("tools", out _));
        Assert.Empty(_host.Requests);
    }

    [Theory]
    [InlineData(false, """{"command":"office view report.docx text"}""")]
    [InlineData(true, """{"command":"office view report.docx text"}""")]
    [InlineData(true, "{}")]
    [InlineData(true, """{"command":42}""")]
    public async Task OfficeIsNeverDeclaredOrDispatchedEvenWithTheLegacySwitch(bool available, string arguments)
    {
        var turn = _turn with { OfficeAvailable = available };
        await using var server = new LocalSseFixture(Call() + Call(1, "second", "office", arguments) + Finish("tool_calls"));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _loop.RunAsync(server.Endpoint, null, turn, _host, TestContext.Current.CancellationToken));
        Assert.Empty(_host.Requests);
        Assert.Empty(_host.Tools);
        var tool = Assert.Single(Assert.Single(server.Requests).GetProperty("tools").EnumerateArray());
        Assert.Equal("bash", tool.GetProperty("function").GetProperty("name").GetString());
    }

    [Fact]
    public async Task CallIdsAreUniqueAcrossModelRequestsButScopedToOneUserTurn()
    {
        var tool = Call() + Finish("tool_calls");
        await using var server = new LocalSseFixture(tool, tool, tool, Text("完成") + Finish("stop"));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _loop.RunAsync(server.Endpoint, null, _turn, _host, TestContext.Current.CancellationToken));
        Assert.Single(_host.Requests);

        var next = _turn with { TurnId = Guid.NewGuid() };
        var usage = await _loop.RunAsync(server.Endpoint, null, next, _host, TestContext.Current.CancellationToken);
        Assert.Equal(new TurnUsage(24, 14, 8), usage);
        Assert.Equal([_turn.TurnId, next.TurnId], _host.Requests.Select(call => call.TurnId));
    }

    [Fact]
    public async Task ProviderErrorsDoNotEchoSecretsOrRetry()
    {
        await using var server = new LocalSseFixture();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _loop.RunAsync(server.Endpoint, "test-secret", _turn, _host, TestContext.Current.CancellationToken));
        Assert.Contains("401", error.Message);
        Assert.DoesNotContain("private-data", error.ToString());
        Assert.DoesNotContain("test-secret", error.ToString());
        Assert.Single(server.Requests);
        Assert.Empty(_host.Requests);
    }

    [Theory]
    [InlineData("http://api.example.test/v1", "key")]
    [InlineData("https://api.example.test/v1", null)]
    [InlineData("https://user@api.example.test/v1", "key")]
    [InlineData("https://api.example.test/v1?query", "key")]
    [InlineData("https://api.example.test/v1#fragment", "key")]
    public async Task InvalidEndpointOrMissingCredentialFailsBeforeRequest(string endpoint, string? key)
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _loop.RunAsync(endpoint, key, _turn, _host, TestContext.Current.CancellationToken));
    }

    private sealed class RecordingHost : IFreeHandTurnHost
    {
        internal List<(string Id, string Text)> Deltas { get; } = [];
        internal List<BashRequest> Requests { get; } = [];
        internal List<AgentToolRequest> Tools { get; } = [];
        internal Action? AfterCall { get; init; }
        internal Action? AfterText { get; init; }

        public ValueTask WriteTextAsync(string messageId, string delta, CancellationToken cancellationToken)
        {
            Deltas.Add((messageId, delta));
            AfterText?.Invoke();
            return ValueTask.CompletedTask;
        }

        public Task<BashResult> InvokeBashAsync(BashRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            AfterCall?.Invoke();
            return Task.FromResult(new BashResult(BashStatus.Denied, null, "Declined by test host", false));
        }

        public Task<string> InvokeToolAsync(AgentToolRequest request, CancellationToken cancellationToken)
        {
            Tools.Add(request);
            return Task.FromResult("Declined by test host");
        }
    }
}
