using System.Text.Json;
using static Octopus.FreeHand.Tests.LocalSseFixture;

namespace Octopus.FreeHand.Tests;

public sealed partial class FreeHandLoopTests
{
    private FreeHandTurn ResponsesTurn => _turn with { Protocol = FreeHandProtocol.Responses };

    [Fact]
    public async Task ResponsesForwardsCustomHeadersWithoutOverridingAuthenticationOrExposingThemToTheModel()
    {
        var turn = ResponsesTurn with
        {
            Headers = new Dictionary<string, string>
            {
                ["X-Route"] = "route-42",
                ["X-Invalid"] = "untrusted\r\nInjected: value",
                ["Authorization"] = "replaced",
                ["Host"] = "untrusted",
                ["Cookie"] = "untrusted",
                ["X-Api-Key"] = "untrusted",
            },
        };
        var routed = false;
        var authenticated = false;
        var invalid = false;
        await using var server = new LocalSseFixture(ResponseText("收到"))
        {
            RequestPath = "/v1/responses",
            OnHeader = line =>
            {
                routed |= line.Equals("X-Route: route-42", StringComparison.OrdinalIgnoreCase);
                authenticated |= line.Equals("Authorization: Bearer fake-key", StringComparison.OrdinalIgnoreCase);
                invalid |= line.Contains("untrusted", StringComparison.Ordinal) || line.Contains("replaced", StringComparison.Ordinal);
            },
        };
        await _loop.RunAsync(server.Endpoint, "fake-key", turn, _host, TestContext.Current.CancellationToken);
        Assert.True(routed);
        Assert.True(authenticated);
        Assert.False(invalid);
        var request = Assert.Single(server.Requests).GetRawText();
        Assert.DoesNotContain("fake-key", request);
        Assert.DoesNotContain("route-42", request);
    }

    [Fact]
    public async Task CustomResponsesEndpointStreamsDeltasWithoutPersistingServerState()
    {
        await using var server = new LocalSseFixture(ResponseText("你", "好")) { RequestPath = "/v1/custom/responses" };
        var usage = await _loop.RunAsync(server.Endpoint + "/custom", null, ResponsesTurn, _host, TestContext.Current.CancellationToken);

        Assert.Equal(new TurnUsage(12, 7, 4), usage);
        Assert.Equal(["你", "好"], _host.Deltas.Select(delta => delta.Text));
        Assert.Empty(_host.Requests);
        var request = Assert.Single(server.Requests);
        AssertStateless(request);
        var tool = Assert.Single(request.GetProperty("tools").EnumerateArray());
        Assert.Equal("bash", tool.GetProperty("name").GetString());
        Assert.Equal("function", tool.GetProperty("type").GetString());
    }

    [Fact]
    public async Task ResponsesUsesOnlyLocalTranscriptForTheNextTurn()
    {
        var directory = Directory.CreateTempSubdirectory("octopus-responses-");
        try
        {
            var turn = ResponsesTurn with { ContextDirectory = directory.FullName, WirePrompt = "original-context" };
            await using var server = new LocalSseFixture(ResponseText("old-reply"), ResponseText("new-reply"))
            {
                RequestPath = "/v1/responses",
            };
            var token = TestContext.Current.CancellationToken;
            await _loop.RunAsync(server.Endpoint, null, turn, _host, token);
            var transcript = Path.Combine(directory.FullName, "model", "transcript.json");
            var saved = await File.ReadAllTextAsync(transcript, token);
            Assert.Contains("original-context", saved);
            var edited = saved.Replace("original-context", "updated-context", StringComparison.Ordinal);
            await File.WriteAllTextAsync(transcript, edited, token);
            var next = turn with { TurnId = Guid.NewGuid(), WirePrompt = "follow-up" };
            await _loop.RunAsync(server.Endpoint, null, next, _host, token);
            Assert.Equal(2, server.Requests.Count);
            Assert.All(server.Requests, AssertStateless);
            var input = server.Requests[1].GetProperty("input").GetRawText();
            Assert.Contains("updated-context", input);
            Assert.Contains("old-reply", input);
            Assert.Contains("follow-up", input);
            Assert.DoesNotContain("original-context", input);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ResponsesMapsMultipleCallsToTheirOriginalCallIdsAcrossRequests()
    {
        var calls = ResponseStart +
            ResponseFunction(0, "first", """{"command":"echo 你好","description":"问候","timeout_s":80,"background":true}""", out var first) +
            ResponseFunction(1, "second", """{"command":"pwd"}""", out var second) +
            ResponseCompleted(first, second);
        await using var server = new LocalSseFixture(calls, ResponseText("完成")) { RequestPath = "/v1/responses" };
        var usage = await _loop.RunAsync(server.Endpoint, null, ResponsesTurn, _host, TestContext.Current.CancellationToken);

        Assert.Equal(new TurnUsage(24, 14, 8), usage);
        Assert.Equal([
            new BashRequest(_turn.TurnId, "first", "echo 你好", "问候", 80, true),
            new BashRequest(_turn.TurnId, "second", "pwd", "", 120, false),
        ], _host.Requests);
        Assert.Equal(2, server.Requests.Count);
        Assert.All(server.Requests, AssertStateless);
        var input = server.Requests[1].GetProperty("input").EnumerateArray().ToArray();
        Assert.Equal(["first", "second"], input.Where(i => i.GetProperty("type").ValueEquals("function_call"))
            .Select(i => i.GetProperty("call_id").GetString()));
        Assert.Equal(["first", "second"], input.Where(i => i.GetProperty("type").ValueEquals("function_call_output"))
            .Select(i => i.GetProperty("call_id").GetString()));
        Assert.Contains("Denied", input[^1].GetProperty("output").GetString());
    }

    [Theory]
    [InlineData("first", "bash", """{"command":"pwd"}""")]
    [InlineData("second", "unknown", """{"command":"pwd"}""")]
    [InlineData("second", "bash", """{"command":""")]
    [InlineData("second", "bash", """{"command":"pwd","background":1}""")]
    public async Task InvalidResponsesBatchCannotDispatchFirstTool(string id, string name, string arguments)
    {
        var reply = ResponseStart +
            ResponseFunction(0, "first", """{"command":"pwd"}""", out var first) +
            ResponseFunction(1, id, arguments, out var second, name) + ResponseCompleted(first, second);
        await using var server = new LocalSseFixture(reply) { RequestPath = "/v1/responses" };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _loop.RunAsync(server.Endpoint, null, ResponsesTurn, _host, TestContext.Current.CancellationToken));
        Assert.Empty(_host.Requests);
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData(Done)]
    [InlineData("error")]
    [InlineData("response.failed")]
    [InlineData("response.incomplete")]
    [InlineData("response.cancelled")]
    [InlineData("response.completed")]
    public async Task FailedOrIncompleteResponsesStreamDoesNotExposeErrorsOrDispatchTools(string ending)
    {
        var reply = ResponseStart + ResponseFunction(0, "first", """{"command":"pwd"}""", out _);
        reply += ending is "" or Done
            ? ending
            : ResponseEvent(ending, "\"response\":{\"status\":\"incomplete\",\"error\":{\"message\":\"private-data\"}}");

        await using var server = new LocalSseFixture(reply) { RequestPath = "/v1/responses" };
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            _loop.RunAsync(server.Endpoint, "fake-key", ResponsesTurn, _host, TestContext.Current.CancellationToken));
        Assert.DoesNotContain("private-data", error.ToString());
        Assert.DoesNotContain("fake-key", error.ToString());
        Assert.Empty(_host.Requests);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task ResponsesFailureEventCannotReleaseToolsEvenWithACompletedPayload()
    {
        var reply = ResponseCall("first", "pwd").Replace("event: response.completed", "event: response.failed", StringComparison.Ordinal);
        await using var server = new LocalSseFixture(reply) { RequestPath = "/v1/responses" };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _loop.RunAsync(server.Endpoint, null, ResponsesTurn, _host, TestContext.Current.CancellationToken));
        Assert.Empty(_host.Requests);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task ResponsesCanBeCancelledAfterTheFirstDelta()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(10));
        var host = new RecordingHost { AfterText = stop.Cancel };
        var reply = ResponseText("处理中");
        await using var server = new LocalSseFixture(reply[..reply.IndexOf("event: response.completed", StringComparison.Ordinal)])
        {
            RequestPath = "/v1/responses",
            WithholdEndOfStream = true,
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _loop.RunAsync(server.Endpoint, null, ResponsesTurn, host, stop.Token));
        Assert.Equal("处理中", Assert.Single(host.Deltas).Text);
        Assert.Empty(host.Requests);
        Assert.Single(server.Requests);
    }

    private static void AssertStateless(JsonElement request)
    {
        Assert.Equal("test-model", request.GetProperty("model").GetString());
        Assert.True(request.GetProperty("stream").GetBoolean());
        Assert.False(request.GetProperty("store").GetBoolean());
        Assert.False(request.TryGetProperty("previous_response_id", out _));
        Assert.False(request.TryGetProperty("conversation", out _));
    }
}
