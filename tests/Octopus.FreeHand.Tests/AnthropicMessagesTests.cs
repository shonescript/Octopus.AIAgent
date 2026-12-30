using static Octopus.FreeHand.Tests.LocalSseFixture;

namespace Octopus.FreeHand.Tests;

public sealed class AnthropicMessagesTests
{
    private const string Path = "/v1/messages";
    private const string Arguments = """{"command":"pwd"}""";
    private readonly FreeHandLoop _loop = new();
    private readonly FreeHandTurn _turn = new("session", Guid.NewGuid(), "test-model", "你好", ["a b/中文.txt"])
    {
        Protocol = FreeHandProtocol.AnthropicMessages,
    };
    private readonly Host _host = new();
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeRequestUsesOneAuthModeAndStreamsTextWithCumulativeUsage(bool bearer)
    {
        var directory = Directory.CreateTempSubdirectory("octopus-anthropic-");
        try
        {
            var headers = new List<string>();
            var reply = AnthropicStart + "event: ping\ndata: {\"type\":\"ping\"}\n\n"
                + AnthropicTextBlock(0, "你", "好") + AnthropicFinish("end_turn");
            await using var server = new LocalSseFixture(reply) { RequestPath = Path, OnHeader = headers.Add };
            var turn = _turn with
            {
                UseBearerToken = bearer,
                WorkingDirectory = directory.FullName,
                Headers = new Dictionary<string, string>
                {
                    ["X-Route"] = "route-42",
                    ["X-Api-Key"] = "untrusted",
                    ["Authorization"] = "untrusted",
                    ["Cookie"] = "untrusted",
                    ["X-Invalid"] = "untrusted\r\nInjected: value",
                },
            };
            var usage = await _loop.RunAsync(server.Endpoint, "fake-key", turn, _host, Token);

            Assert.Equal(new TurnUsage(12, 7, 4), usage);
            Assert.Equal(["你", "好"], _host.Deltas);
            Assert.Contains("anthropic-version: 2023-06-01", headers, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("X-Route: route-42", headers, StringComparer.OrdinalIgnoreCase);
            var auth = Assert.Single(headers, h => h.StartsWith("x-api-key:", StringComparison.OrdinalIgnoreCase)
                || h.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(bearer ? "Authorization: Bearer fake-key" : "x-api-key: fake-key", auth, ignoreCase: true);
            Assert.DoesNotContain(headers, h => h.Contains("untrusted", StringComparison.Ordinal));
            var body = Assert.Single(server.Requests);
            Assert.DoesNotContain("fake-key", body.GetRawText());
            Assert.DoesNotContain("route-42", body.GetRawText());
            Assert.Equal(turn.Model, body.GetProperty("model").GetString());
            Assert.True(body.GetProperty("stream").GetBoolean());
            Assert.True(body.GetProperty("max_tokens").GetInt32() > 0);
            Assert.Contains("You are FreeHand", body.GetProperty("system").GetString());
            var message = Assert.Single(body.GetProperty("messages").EnumerateArray());
            Assert.Equal("user", message.GetProperty("role").GetString());
            var prompt = Assert.Single(message.GetProperty("content").EnumerateArray());
            Assert.Equal("text", prompt.GetProperty("type").GetString());
            Assert.Contains("你好", prompt.GetProperty("text").GetString());
            Assert.Contains("a b/中文.txt", prompt.GetProperty("text").GetString());
            var tool = Assert.Single(body.GetProperty("tools").EnumerateArray());
            Assert.Equal("bash", tool.GetProperty("name").GetString());
            Assert.Equal("command", Assert.Single(tool.GetProperty("input_schema").GetProperty("required").EnumerateArray()).GetString());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("/", Path)]
    [InlineData("/proxy/", "/proxy/v1/messages")]
    [InlineData("/proxy/v1", "/proxy/v1/messages")]
    [InlineData("/proxy/messages", "/proxy/messages")]
    [InlineData("/proxy/v1/messages/", "/proxy/v1/messages")]
    public async Task NormalizesApiRootsAndFullEndpointsAndOmitsDisabledTools(string suffix, string expectedPath)
    {
        await using var server = new LocalSseFixture(AnthropicText("answer")) { RequestPath = expectedPath };
        var origin = new Uri(server.Endpoint).GetLeftPart(UriPartial.Authority);
        await _loop.RunAsync(origin + suffix, null, _turn with { BashAvailable = false }, _host, Token);
        Assert.False(Assert.Single(server.Requests).TryGetProperty("tools", out _));
        Assert.Equal("answer", Assert.Single(_host.Deltas));
    }

    [Fact]
    public async Task ResumedTurnReplaysTheSavedCallAndResultWithoutDispatchingAgain()
    {
        var directory = Directory.CreateTempSubdirectory("octopus-anthropic-context-");
        try
        {
            var turn = _turn with { ContextDirectory = directory.FullName };
            await using var server = new LocalSseFixture(AnthropicCall("single", "bash", Arguments), AnthropicText("old"), AnthropicText("new"))
            {
                RequestPath = Path,
            };
            await _loop.RunAsync(server.Endpoint, null, turn, _host, Token);
            var next = turn with { TurnId = Guid.NewGuid(), WirePrompt = "follow-up", RequireExistingContext = true };
            await new FreeHandLoop().RunAsync(server.Endpoint, null, next, _host, Token);
            Assert.Single(_host.Shell);
            Assert.Equal(3, server.Requests.Count);
            var messages = server.Requests[2].GetProperty("messages").EnumerateArray().ToArray();
            Assert.Equal(["user", "assistant", "user", "assistant", "user"], messages.Select(m => m.GetProperty("role").GetString()));
            var call = Assert.Single(messages[1].GetProperty("content").EnumerateArray());
            Assert.Equal("tool_use", call.GetProperty("type").GetString());
            Assert.Equal("single", call.GetProperty("id").GetString());
            var result = Assert.Single(messages[2].GetProperty("content").EnumerateArray());
            Assert.Equal("tool_result", result.GetProperty("type").GetString());
            Assert.Equal("single", result.GetProperty("tool_use_id").GetString());
            Assert.Contains("Denied", result.GetProperty("content").GetString());
            Assert.Equal("old", messages[3].GetProperty("content")[0].GetProperty("text").GetString());
            Assert.Contains("follow-up", messages[4].GetProperty("content")[0].GetProperty("text").GetString());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task GatewayMaySendCompleteInputAndHiddenThinkingBeforeToolUse()
    {
        var reply = AnthropicStart
            + ResponseEvent("content_block_start", """ "index":0,"content_block":{"type":"thinking","thinking":""}""")
            + ResponseEvent("content_block_delta", """ "index":0,"delta":{"type":"thinking_delta","thinking":"internal-only"}""")
            + ResponseEvent("content_block_stop", "\"index\":0")
            + ResponseEvent("content_block_start",
                """ "index":1,"content_block":{"type":"tool_use","id":"lookup","name":"read_file","input":{"path":"docs.txt"}}""")
            + ResponseEvent("content_block_stop", "\"index\":1")
            + AnthropicFinish("tool_use");
        await using var server = new LocalSseFixture(reply, AnthropicText("summary")) { RequestPath = Path };
        await _loop.RunAsync(server.Endpoint, null, _turn with { LocalTools = ["read_file"] }, _host, Token);
        Assert.Equal("docs.txt", Assert.Single(_host.Tools).Arguments.GetProperty("path").GetString());
        Assert.Equal("summary", Assert.Single(_host.Deltas));
        Assert.DoesNotContain("internal-only", server.Requests[1].GetRawText());
    }

    [Fact]
    public async Task MixedToolCallsReassembleJsonFragmentsAndReplayPairedResultsInOneUserMessage()
    {
        var turn = _turn with { LocalTools = ["read_file"] };
        var reply = AnthropicStart + AnthropicTextBlock(0, "检查") +
            AnthropicToolBlock(1, "first", "bash", """{"command":"echo 你好","description":"问候","timeout_s":60,"background":true}""") +
            AnthropicToolBlock(2, "second", "read_file", """{"path":"中文.txt","offset":3}""") + AnthropicFinish("tool_use");
        await using var server = new LocalSseFixture(reply, AnthropicText("完成")) { RequestPath = Path };
        var usage = await _loop.RunAsync(server.Endpoint, null, turn, _host, Token);
        Assert.Equal(new TurnUsage(24, 14, 8), usage);
        Assert.Equal(["检查", "完成"], _host.Deltas);
        Assert.Equal(new BashRequest(turn.TurnId, "first", "echo 你好", "问候", 60, true), Assert.Single(_host.Shell));
        var tool = Assert.Single(_host.Tools);
        Assert.Equal("read_file", tool.Tool.Name);
        Assert.Equal("second", tool.CallId);
        Assert.Equal("中文.txt", tool.Arguments.GetProperty("path").GetString());
        Assert.Equal(3, tool.Arguments.GetProperty("offset").GetInt32());
        Assert.Equal(2, server.Requests.Count);
        var messages = server.Requests[1].GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(["user", "assistant", "user"], messages.Select(m => m.GetProperty("role").GetString()));
        var content = messages[1].GetProperty("content").EnumerateArray().ToArray();
        Assert.Equal(["text", "tool_use", "tool_use"], content.Select(c => c.GetProperty("type").GetString()));
        Assert.Equal("检查", content[0].GetProperty("text").GetString());
        Assert.Equal("first", content[1].GetProperty("id").GetString());
        Assert.Equal("echo 你好", content[1].GetProperty("input").GetProperty("command").GetString());
        Assert.Equal("second", content[2].GetProperty("id").GetString());
        Assert.Equal("中文.txt", content[2].GetProperty("input").GetProperty("path").GetString());
        var results = messages[2].GetProperty("content").EnumerateArray().ToArray();
        Assert.All(results, c => Assert.Equal("tool_result", c.GetProperty("type").GetString()));
        Assert.Equal(["first", "second"], results.Select(c => c.GetProperty("tool_use_id").GetString()));
        Assert.Contains("Denied", results[0].GetProperty("content").GetString());
        Assert.Equal("file result", results[1].GetProperty("content").GetString());
    }

    [Theory]
    [InlineData("first", Arguments)]
    [InlineData("second", """{"command":""")]
    [InlineData("second", """{"command":"pwd","command":"ls"}""")]
    [InlineData("second", """{"command":1}""")]
    public async Task InvalidSecondToolPreventsAllDispatches(string id, string arguments)
    {
        var reply = AnthropicStart + AnthropicToolBlock(0, "first", "bash", Arguments)
            + AnthropicToolBlock(1, id, "bash", arguments) + AnthropicFinish("tool_use");
        await AssertRejectedAsync(reply);
    }

    [Theory]
    [InlineData("missing-stop")]
    [InlineData("missing-delta")]
    [InlineData("wrong-index")]
    [InlineData("malformed")]
    [InlineData("error")]
    [InlineData("end_turn")]
    [InlineData("max_tokens")]
    public async Task IncompleteOrFailedStreamCannotReleaseACompleteCall(string scenario)
    {
        var call = AnthropicCall("first", "bash", Arguments);
        var completeBlock = call[..^AnthropicFinish("tool_use").Length];
        var reply = scenario switch
        {
            "missing-stop" => call[..^AnthropicStop.Length],
            "missing-delta" => completeBlock + AnthropicStop,
            "wrong-index" => AnthropicStart + AnthropicToolBlock(1, "first", "bash", Arguments) + AnthropicFinish("tool_use"),
            "malformed" => completeBlock + "event: message_delta\ndata: {private-data\n\n" + AnthropicFinish("tool_use"),
            "error" => completeBlock + ResponseEvent("error", "\"error\":{\"message\":\"private-data\"}") + AnthropicFinish("tool_use"),
            _ => completeBlock + AnthropicFinish(scenario),
        };
        await AssertRejectedAsync(reply);
    }

    [Fact]
    public async Task TruncatedTextDoesNotCountAsACompleteAnswer() =>
        await AssertRejectedAsync(AnthropicStart + AnthropicTextBlock(0, "partial") + AnthropicFinish("max_tokens"));

    private async Task AssertRejectedAsync(string reply)
    {
        await using var server = new LocalSseFixture(reply) { RequestPath = Path };
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => _loop.RunAsync(server.Endpoint, "fake-key", _turn, _host, Token));
        Assert.DoesNotContain("private-data", error.ToString());
        Assert.DoesNotContain("fake-key", error.ToString());
        Assert.Empty(_host.Shell);
        Assert.Empty(_host.Tools);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task HttpFailureIsRedactedAndNotRetried()
    {
        await using var server = new LocalSseFixture { RequestPath = Path };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _loop.RunAsync(server.Endpoint, "fake-key", _turn, _host, Token));
        Assert.Contains("401", error.Message);
        Assert.DoesNotContain("private-data", error.ToString());
        Assert.DoesNotContain("fake-key", error.ToString());
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task CancellationWhileWaitingForMessageStopDoesNotDispatchOrRetry()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        stop.CancelAfter(TimeSpan.FromSeconds(10));
        var finishedWriting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var partial = AnthropicCall("first", "bash", Arguments)[..^AnthropicStop.Length];
        await using var server = new LocalSseFixture(partial)
        {
            RequestPath = Path,
            AfterFirstReplyAsync = ct =>
            {
                finishedWriting.SetResult();
                return Task.Delay(Timeout.Infinite, ct);
            },
        };
        var running = _loop.RunAsync(server.Endpoint, null, _turn, _host, stop.Token);
        await finishedWriting.Task.WaitAsync(stop.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Empty(_host.Shell);
        Assert.Single(server.Requests);
    }

    private sealed class Host : IFreeHandTurnHost
    {
        internal List<string> Deltas { get; } = [];
        internal List<BashRequest> Shell { get; } = [];
        internal List<AgentToolRequest> Tools { get; } = [];

        public ValueTask WriteTextAsync(string messageId, string delta, CancellationToken cancellationToken)
        {
            Deltas.Add(delta);
            return ValueTask.CompletedTask;
        }

        public Task<BashResult> InvokeBashAsync(BashRequest request, CancellationToken cancellationToken)
        {
            Shell.Add(request);
            return Task.FromResult(new BashResult(BashStatus.Denied, null, "Declined", false));
        }

        public Task<string> InvokeToolAsync(AgentToolRequest request, CancellationToken cancellationToken)
        {
            Tools.Add(request);
            return Task.FromResult("file result");
        }
    }
}
