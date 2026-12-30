using System.Text.Json;
using Octopus.FreeHand.Context;
using Octopus.InProcessAgents;
using static Octopus.FreeHand.Tests.LocalSseFixture;

namespace Octopus.FreeHand.Tests;

public sealed class FreeHandTranscriptTests : IDisposable
{
    private const string EmptyDocument = """{"schemaVersion":1,"sessionId":"session","items":[]}""";
    private const string Request = """
        {"turnId":"684e0631-403b-402f-80f4-4b3168e916be","callId":"call","command":"pwd","description":"","timeoutSeconds":1,"background":false}
        """;
    private const string Pair = """{"request":""" + Request + ""","result":"Completed"}""";

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("octopus-context-");
    private string DirectoryPath => _root.FullName;
    private string Transcript => Path.Combine(DirectoryPath, "model", "transcript.json");
    private string Backup => Path.Combine(DirectoryPath, "model", "last-good.json");
    private FreeHandTurn Turn => new("session", Guid.NewGuid(), "test-model", "original-context", [])
    {
        ContextDirectory = DirectoryPath,
        WorkingDirectory = DirectoryPath,
        RequireExistingContext = true,
    };

    [Theory]
    [InlineData(FreeHandProtocol.ChatCompletions, "read_file", "path", "project-notes.txt")]
    [InlineData(FreeHandProtocol.Responses, "read_file", "path", "project-notes.txt")]
    [InlineData(FreeHandProtocol.ChatCompletions, "web_search", "query", "public-docs")]
    [InlineData(FreeHandProtocol.Responses, "web_search", "query", "public-docs")]
    [InlineData(FreeHandProtocol.ChatCompletions, "web_fetch", "url", "https://example.org/docs")]
    [InlineData(FreeHandProtocol.Responses, "web_fetch", "url", "https://example.org/docs")]
    public async Task SelectedToolUsesTheHostWithoutBashAndHistorySurvivesRestoreWhenDisabled(
        FreeHandProtocol protocol, string name, string parameter, string value)
    {
        var token = TestContext.Current.CancellationToken;
        await FreeHandContext.EnsureAsync(DirectoryPath, "session", create: true, token);
        var turn = Turn with
        {
            Protocol = protocol,
            LocalTools = [name, "office", "javascript", "subagent"],
            BashAvailable = false,
            Tools = [new("load_skill", "Extra tool", JsonElement.Parse("""{"type":"object"}"""), "test")],
            SanitizeToolText = static text => text.Replace("sensitive", "[clean]", StringComparison.Ordinal),
        };
        var args = $$"""{"{{parameter}}":"{{value}}"}""";
        var responses = protocol == FreeHandProtocol.Responses;
        var call = responses
            ? ResponseStart + ResponseFunction(0, "inspect", args, out var item, name) + ResponseCompleted(item)
            : Call(id: "inspect", name: name, arguments: args) + Finish("tool_calls");
        var answer = responses ? ResponseText("done") : Text("done") + Finish("stop");
        await using var server = new LocalSseFixture(call, answer, answer)
        {
            RequestPath = responses ? "/v1/responses" : "/v1/chat/completions",
        };
        var host = new EditingHost((_, _) => Task.CompletedTask);
        await new FreeHandLoop().RunAsync(server.Endpoint, null, turn, host, token);

        var tool = Assert.Single(server.Requests[0].GetProperty("tools").EnumerateArray());
        var declaration = responses ? tool : tool.GetProperty("function");
        Assert.Equal(name, declaration.GetProperty("name").GetString());
        Assert.DoesNotContain("Use the office tool", server.Requests[0].GetRawText());
        var properties = declaration.GetProperty("parameters").GetProperty("properties");
        Assert.Equal("string", properties.GetProperty(parameter).GetProperty("type").GetString());
        var request = Assert.Single(host.Tools);
        Assert.Same(Assert.Single(BuiltInTools.Local, t => t.Declaration.Name == name).Declaration, request.Tool);
        Assert.True(BuiltInTools.Accepts(request));
        Assert.Equal(turn.TurnId, request.TurnId);
        Assert.Equal("inspect", request.CallId);
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse(args), request.Arguments));
        var saved = await File.ReadAllTextAsync(Transcript, token);
        Assert.DoesNotContain("sensitive", saved);
        var recorded = JsonElement.Parse(saved).GetProperty("items")[1].GetProperty("tools")[0].GetProperty("tool");
        Assert.Equal(name, recorded.GetProperty("name").GetString());
        Assert.Equal("Octopus", recorded.GetProperty("source").GetString());
        await File.WriteAllTextAsync(Transcript, "{", token);
        await FreeHandContext.RestoreBackupAsync(DirectoryPath, "session", token);
        await FreeHandContext.EnsureAsync(DirectoryPath, "session", create: false, token);
        Assert.Equal(saved, await File.ReadAllTextAsync(Transcript, token));

        var next = turn with { TurnId = Guid.NewGuid(), WirePrompt = "next", LocalTools = [] };
        await new FreeHandLoop().RunAsync(server.Endpoint, null, next, host, token);
        Assert.Empty(host.Calls);
        Assert.Single(host.Tools);
        Assert.False(server.Requests[2].TryGetProperty("tools", out var tools)
            && tools.ValueKind == JsonValueKind.Array && tools.GetArrayLength() > 0);
        Assert.All(server.Requests.Skip(1), body =>
        {
            var history = body.GetProperty(responses ? "input" : "messages").GetRawText();
            Assert.Contains("inspect", history);
            Assert.Contains(value, history);
            Assert.Contains("result-[clean]", history);
            Assert.DoesNotContain("sensitive", history);
        });
    }

    [Theory]
    [InlineData(FreeHandProtocol.ChatCompletions)]
    [InlineData(FreeHandProtocol.Responses)]
    public async Task HistoricalOfficeResultsRemainReadableWithoutEnablingNewCalls(FreeHandProtocol protocol)
    {
        var token = TestContext.Current.CancellationToken;
        await FreeHandContext.EnsureAsync(DirectoryPath, "session", create: true, token);
        const string items = """
            [{"role":"user","content":"Inspect this report."},{"role":"assistant","content":"","tools":[
              {"tool":{"turnId":"684e0631-403b-402f-80f4-4b3168e916be","callId":"legacy-office","name":"office","source":"Octopus",
                       "arguments":{"command":"office view report.docx text"}},"result":"Original report content"}
            ]}]
            """;
        await File.WriteAllTextAsync(Transcript, EmptyDocument.Replace("[]", items, StringComparison.Ordinal), token);
        var responses = protocol == FreeHandProtocol.Responses;
        await using var server = new LocalSseFixture(responses ? ResponseText("done") : Text("done") + Finish("stop"))
        {
            RequestPath = responses ? "/v1/responses" : "/v1/chat/completions",
        };
        var turn = Turn with { Protocol = protocol, BashAvailable = false, OfficeAvailable = true };
        var host = new EditingHost((_, _) => Task.CompletedTask);
        await new FreeHandLoop().RunAsync(server.Endpoint, null, turn, host, token);

        Assert.Empty(host.Calls);
        Assert.Empty(host.Tools);
        var body = Assert.Single(server.Requests);
        Assert.False(body.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array && tools.GetArrayLength() > 0);
        var history = body.GetProperty(responses ? "input" : "messages").GetRawText();
        Assert.Contains("legacy-office", history);
        Assert.Contains("office view report.docx text", history);
        Assert.Contains("Original report content", history);
        Assert.Contains("legacy-office", await File.ReadAllTextAsync(Backup, token));
    }

    [Theory]
    [InlineData("office", "extension")]
    [InlineData("load_skill", "Octopus")]
    [InlineData("web_search", "extension")]
    [InlineData("web_fetch", "extension")]
    [InlineData("subagent", "Octopus")]
    public async Task FreeHandHistoryStillRejectsOtherExtensionIdentities(string name, string source)
    {
        var token = TestContext.Current.CancellationToken;
        await FreeHandContext.EnsureAsync(DirectoryPath, "session", create: true, token);
        var pair = $$"""
            {"tool":{"turnId":"684e0631-403b-402f-80f4-4b3168e916be","callId":"id","name":"{{name}}","source":"{{source}}",
            "arguments":{"command":"office view report.docx text"} }, "result":"Completed"}
            """;
        var items = """[{"role":"assistant","content":"","tools":[""" + pair + "]}]";
        await File.WriteAllTextAsync(Transcript, EmptyDocument.Replace("[]", items, StringComparison.Ordinal), token);
        await Assert.ThrowsAsync<InvalidDataException>(() => FreeHandContext.EnsureAsync(DirectoryPath, "session", create: false, token));
    }

    [Fact]
    public async Task EditsWithinBatchReplaceModelInputAndSurviveRestartWithoutReplayingCommands()
    {
        var token = TestContext.Current.CancellationToken;
        await FreeHandContext.EnsureAsync(DirectoryPath, "session", create: true, token);
        var turn = Turn with { Protocol = FreeHandProtocol.Responses };
        var batch = ResponseStart +
            ResponseFunction(0, "first", """{"command":"pwd"}""", out var first) +
            ResponseFunction(1, "second", """{"command":"ls"}""", out var second) +
            ResponseCompleted(first, second);
        await using var server = new LocalSseFixture(batch, ResponseText("answer"), ResponseText("next"))
        {
            RequestPath = "/v1/responses",
        };
        var host = new EditingHost(async (request, cancellationToken) =>
        {
            var saved = await File.ReadAllTextAsync(Transcript, cancellationToken);
            if (request.CallId == "first")
            {
                Assert.Contains("original-context", saved);
                await File.WriteAllTextAsync(Transcript, saved.Replace("original-context", "intermediate", StringComparison.Ordinal),
                    cancellationToken);
                return;
            }

            Assert.Contains("intermediate", saved);
            Assert.Contains("first-result", saved);
            Assert.DoesNotContain("second-result", saved);
            var compacted = EmptyDocument.Replace("[]", """[{"role":"user","content":"summary"}]""", StringComparison.Ordinal);
            await File.WriteAllTextAsync(Transcript, compacted, cancellationToken);
        });
        await new FreeHandLoop().RunAsync(server.Endpoint, null, turn, host, token);
        await FreeHandContext.EnsureAsync(DirectoryPath, "session", create: false, token);
        var reopened = turn with { TurnId = Guid.NewGuid(), WirePrompt = "continue" };
        await new FreeHandLoop().RunAsync(server.Endpoint, null, reopened, host, token);

        Assert.Equal(["first", "second"], host.Calls);
        Assert.Equal(3, server.Requests.Count);
        var initial = server.Requests[0].GetRawText();
        Assert.Contains("transcript.json", initial);
        Assert.DoesNotContain("last-good", initial);
        Assert.Contains("foreground", initial);
        Assert.All(server.Requests.Skip(1), request =>
        {
            var input = request.GetProperty("input");
            var text = input.GetRawText();
            Assert.DoesNotContain("original-context", text);
            Assert.DoesNotContain("intermediate", text);
            Assert.Contains("summary", text);
            Assert.False(request.TryGetProperty("previous_response_id", out _));
            Assert.False(request.GetProperty("store").GetBoolean());
            Assert.Equal(["first-result", "second-result"], input.EnumerateArray()
                .Where(item => item.GetProperty("type").ValueEquals("function_call_output"))
                .Select(item => item.GetProperty("output").GetString()?.Split('\n').Last()));
        });
        var backup = await File.ReadAllTextAsync(Backup, token);
        Assert.DoesNotContain("original-context", backup);
        Assert.Equal(await File.ReadAllTextAsync(Transcript, token), backup);
    }

    [Fact]
    public async Task InvalidToolEditShowsDiagnosticAndKeepsOriginalContextWithTheCompletedResult()
    {
        var token = TestContext.Current.CancellationToken;
        var diagnostics = 0;
        var turn = Turn with { OnInvalidContextEdit = () => diagnostics++ };
        await FreeHandContext.EnsureAsync(DirectoryPath, "session", create: true, token);
        await using var server = new LocalSseFixture(Call() + Finish("tool_calls"), Text("reply") + Finish("stop"));
        var host = new EditingHost((_, ct) => File.WriteAllTextAsync(Transcript, """{"bad-edit":""", ct));
        await new FreeHandLoop().RunAsync(server.Endpoint, null, turn, host, token);

        Assert.Equal(1, diagnostics);
        var next = server.Requests[1].GetRawText();
        Assert.Contains("original-context", next);
        Assert.Contains("first-result", next);
        Assert.DoesNotContain("bad-edit", next);
        Assert.DoesNotContain("bad-edit", await File.ReadAllTextAsync(Backup, token));
        await FreeHandContext.EnsureAsync(DirectoryPath, "session", create: false, token);
    }

    [Fact]
    public async Task FinishingAReplyDoesNotRestoreItemsRemovedWhileStreaming()
    {
        var token = TestContext.Current.CancellationToken;
        await FreeHandContext.EnsureAsync(DirectoryPath, "session", create: true, token);
        var host = new EditingHost((_, _) => Task.CompletedTask)
        {
            OnText = ct => File.WriteAllTextAsync(Transcript, EmptyDocument, ct),
        };
        await using var server = new LocalSseFixture(Text("kept-answer") + Finish("stop"));
        await new FreeHandLoop().RunAsync(server.Endpoint, null, Turn, host, token);
        var saved = await File.ReadAllTextAsync(Transcript, token);
        Assert.DoesNotContain("original-context", saved);
        Assert.Contains("kept-answer", saved);
        Assert.Equal(saved, await File.ReadAllTextAsync(Backup, token));
    }

    [Fact]
    public async Task StopBetweenCommandsPreservesOnlyCompletedPairsAcrossRestart()
    {
        var token = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        await FreeHandContext.EnsureAsync(DirectoryPath, "session", create: true, token);
        var host = new EditingHost((_, _) =>
        {
            stop.Cancel();
            return Task.CompletedTask;
        });
        await using var server = new LocalSseFixture(Call() + Call(1, "second") + Finish("tool_calls"), Text("answer") + Finish("stop"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new FreeHandLoop().RunAsync(server.Endpoint, null, Turn, host, stop.Token));
        await new FreeHandLoop().RunAsync(server.Endpoint, null, Turn with { WirePrompt = "follow-up" }, host, token);

        Assert.Equal("first", Assert.Single(host.Calls));
        var messages = server.Requests[1].GetProperty("messages").GetRawText();
        Assert.Contains("first-result", messages);
        Assert.DoesNotContain("second", messages);
        Assert.Contains("follow-up", messages);
    }

    [Fact]
    public async Task InterruptedSecondCommandCannotEraseEarlierResultsOrClaimCompletion()
    {
        var token = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        await FreeHandContext.EnsureAsync(DirectoryPath, "session", create: true, token);
        var host = new EditingHost(async (request, ct) =>
        {
            if (request.CallId == "first") return;
            await File.WriteAllTextAsync(Transcript, EmptyDocument, ct);
            await stop.CancelAsync();
            ct.ThrowIfCancellationRequested();
        });
        await using var server = new LocalSseFixture(Call() + Call(1, "interrupted") + Finish("tool_calls"), Text("ok") + Finish("stop"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new FreeHandLoop().RunAsync(server.Endpoint, null, Turn, host, stop.Token));
        await new FreeHandLoop().RunAsync(server.Endpoint, null, Turn with { WirePrompt = "follow-up" }, host, token);
        var messages = server.Requests[1].GetProperty("messages").GetRawText();
        Assert.Contains("first-result", messages);
        Assert.DoesNotContain("interrupted", messages);
        Assert.DoesNotContain("original-context", messages);
        Assert.Equal(["first", "interrupted"], host.Calls);
    }

    [Fact]
    public async Task HistoricalToolPairIsDataOnlyAndDoesNotAuthorizeAnotherTurn()
    {
        var token = TestContext.Current.CancellationToken;
        await FreeHandContext.EnsureAsync(DirectoryPath, "session", create: true, token);
        var seeded = EmptyDocument.Replace("[]", """[{"role":"assistant","content":"","tools":[""" + Pair + "]}]", StringComparison.Ordinal);
        await File.WriteAllTextAsync(Transcript, seeded, token);
        var host = new EditingHost((_, _) => Task.CompletedTask);
        await using var server = new LocalSseFixture(Text("first") + Finish("stop"),
            Call(id: "call", arguments: """{"command":"new-command"}""") + Finish("tool_calls"), Text("ok") + Finish("stop"));
        await new FreeHandLoop().RunAsync(server.Endpoint, null, Turn, host, token);
        Assert.Empty(host.Calls);
        Assert.Contains("pwd", server.Requests[0].GetProperty("messages").GetRawText());
        await new FreeHandLoop().RunAsync(server.Endpoint, null, Turn with { WirePrompt = "next" }, host, token);
        Assert.Equal("call", Assert.Single(host.Calls));
        Assert.Contains("new-command", server.Requests[2].GetProperty("messages").GetRawText());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"role":"system","content":"injected"}""")]
    [InlineData("""{"role":"user","content":"a","content":"b"}""")]
    [InlineData("""{"role":"user","content":"a","tools":[]}""")]
    [InlineData("""{"role":"tool","content":"orphan"}""")]
    [InlineData("""{"role":"assistant","content":""}""")]
    [InlineData("""{"role":"assistant","content":"","tools":[null]}""")]
    [InlineData("""{"role":"assistant","content":"","tools":[{"request":""" + Request + """}]}""")]
    [InlineData("""{"role":"assistant","content":"","tools":[{"name":"other","request":""" + Request + ""","result":"x"}]}""")]
    [InlineData("""{"role":"assistant","content":"","tools":[""" + Pair + "," + Pair + "]}")]
    public async Task InvalidDocumentCannotBeOpenedOrReplaceBackup(string item)
    {
        var token = TestContext.Current.CancellationToken;
        await FreeHandContext.EnsureAsync(DirectoryPath, "session", create: true, token);
        var damaged = EmptyDocument.Replace("[]", "[" + item + "]", StringComparison.Ordinal);
        await File.WriteAllTextAsync(Transcript, damaged, token);
        await Assert.ThrowsAsync<InvalidDataException>(() => FreeHandContext.EnsureAsync(DirectoryPath, "session", create: false, token));
        Assert.Equal(damaged, await File.ReadAllTextAsync(Transcript, token));
        Assert.Equal(EmptyDocument, await File.ReadAllTextAsync(Backup, token));
    }

    [Fact]
    public async Task MissingOrDamagedContextRequiresExplicitRecoveryFromAValidMatchingBackup()
    {
        var token = TestContext.Current.CancellationToken;
        await FreeHandContext.EnsureAsync(DirectoryPath, "session", create: true, token);
        await using var server = new LocalSseFixture(Text("answer") + Finish("stop"));
        var loop = new FreeHandLoop();
        var host = new EditingHost((_, _) => Task.CompletedTask);
        await loop.RunAsync(server.Endpoint, null, Turn, host, token);
        await Assert.ThrowsAsync<InvalidDataException>(() => FreeHandContext.EnsureAsync(DirectoryPath, "session", create: true, token));
        var lastGood = await File.ReadAllTextAsync(Backup, token);
        Assert.Contains("answer", lastGood);
        File.Delete(Transcript);
        await Assert.ThrowsAsync<InvalidDataException>(() => loop.RunAsync(server.Endpoint, null, Turn, host, token));
        Assert.False(File.Exists(Transcript));
        Assert.Single(server.Requests);
        await Assert.ThrowsAsync<InvalidDataException>(() => FreeHandContext.RestoreBackupAsync(DirectoryPath, "wrong-session", token));
        await FreeHandContext.RestoreBackupAsync(DirectoryPath, "session", token);
        Assert.Equal(lastGood, await File.ReadAllTextAsync(Transcript, token));
        await File.WriteAllTextAsync(Backup, "{", token);
        await Assert.ThrowsAsync<InvalidDataException>(() => FreeHandContext.RestoreBackupAsync(DirectoryPath, "session", token));
        Assert.Equal(lastGood, await File.ReadAllTextAsync(Transcript, token));
        Assert.Empty(Directory.EnumerateFiles(DirectoryPath, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task OversizedModelFileFailsBeforeParsingAndPreservesTheBackup()
    {
        var token = TestContext.Current.CancellationToken;
        await FreeHandContext.EnsureAsync(DirectoryPath, "session", create: true, token);
        await using (var stream = File.OpenWrite(Transcript))
        {
            stream.SetLength(16 * 1024 * 1024 + 1);
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => FreeHandContext.EnsureAsync(DirectoryPath, "session", create: false, token));
        Assert.Equal(EmptyDocument, await File.ReadAllTextAsync(Backup, token));
    }

    private sealed class EditingHost(Func<BashRequest, CancellationToken, Task> edit) : IFreeHandTurnHost
    {
        internal List<string> Calls { get; } = [];
        internal List<AgentToolRequest> Tools { get; } = [];
        internal Func<CancellationToken, Task>? OnText { get; init; }

        public ValueTask WriteTextAsync(string messageId, string delta, CancellationToken cancellationToken) =>
            new(OnText?.Invoke(cancellationToken) ?? Task.CompletedTask);

        public async Task<BashResult> InvokeBashAsync(BashRequest request, CancellationToken cancellationToken)
        {
            Calls.Add(request.CallId);
            await edit(request, cancellationToken);
            return new(BashStatus.Completed, 0, request.CallId + "-result", false);
        }

        public Task<string> InvokeToolAsync(AgentToolRequest request, CancellationToken cancellationToken)
        {
            Tools.Add(request);
            return Task.FromResult("result-sensitive");
        }
    }

    public void Dispose() => _root.Delete(recursive: true);
}
