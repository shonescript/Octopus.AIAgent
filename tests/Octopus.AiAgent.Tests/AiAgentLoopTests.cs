using System.Text.Json;
using Octopus.FreeHand;
using Octopus.FreeHand.Tests;
using Octopus.InProcessAgents;
using static Octopus.FreeHand.Tests.LocalSseFixture;

namespace Octopus.AiAgent.Tests;

public sealed class AiAgentLoopTests : IDisposable
{
    private static readonly AgentTool Lookup = new("mcp_docs_lookup", "Look up a document.", JsonElement.Parse("""
        {
          "type": "object",
          "$defs": { "tag": { "type": "string", "enum": ["one","two"] } },
          "properties": {
            "document": { "type": "string", "minLength": 1 },
            "tags": { "type": "array", "items": { "$ref": "#/$defs/tag" }, "minItems": 1 },
            "metadata": { "type": "object" }
          },
          "required": ["document"],
          "additionalProperties": false
        }
        """), "docs");

    private static readonly AgentTool Skill = new("load_skill", "Read skill text.", JsonElement.Parse("""
        {"type":"object","properties":{"id":{"type":"string"}},"required":["id"],"additionalProperties":false}
        """), "skills");

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("octopus-aiagent-");
    private readonly RecordingHost _host = new();
    private string Transcript => Path.Combine(_root.FullName, "model", "transcript.json");
    private FreeHandTurn Turn => new("ai-" + Guid.NewGuid().ToString("N"), Guid.NewGuid(), "model", "first-message", ["folder/file.md"])
    {
        ContextDirectory = _root.FullName,
        WorkingDirectory = _root.FullName,
        Tools = [Skill, Lookup],
        AdditionalInstructions = "global-memory\nrole-instructions",
        SanitizeToolText = static text => text.Replace("sensitive-value", "[clean]", StringComparison.Ordinal),
    };

    [Theory]
    [InlineData(FreeHandProtocol.ChatCompletions)]
    [InlineData(FreeHandProtocol.Responses)]
    public async Task MixedBatchPreservesIdsAndRefreshesOnlyDynamicSourcesOnNextTurn(FreeHandProtocol protocol)
    {
        var token = TestContext.Current.CancellationToken;
        var turn = Turn with { Protocol = protocol };
        const string lookup = """
            {"document":"sensitive-value","tags":["two"],"metadata":{"token":"hidden-key","items":[null,4,true,"sensitive-value"]}}
            """;
        var calls = Batch(protocol, ("read", "load_skill", """{"id":"editor"}"""), ("search", "mcp_docs_lookup", lookup),
            ("local", "bash", """{"command":"pwd"}"""));
        await using var server = Server(protocol, calls, Reply(protocol, "answer"), Reply(protocol, "next"));
        var usage = await new AiAgentLoop().RunAsync(server.Endpoint, null, turn, _host, token);
        Assert.Equal(new TurnUsage(24, 14, 8), usage);
        Assert.Equal(["read", "search", "local"], _host.Ids);
        var second = _host.Extensions[1];
        Assert.Equal(turn.TurnId, second.TurnId);
        Assert.Equal(Lookup, second.Tool);
        Assert.Equal("hidden-key", second.Arguments.GetProperty("metadata").GetProperty("token").GetString());
        Assert.Equal("sensitive-value", second.Arguments.GetProperty("document").GetString());
        Assert.Equal(2, server.Requests.Count);
        foreach (var request in server.Requests)
        {
            Assert.Equal(3, request.GetProperty("tools").GetArrayLength());
            var declaration = request.GetProperty("tools")[2];
            if (protocol == FreeHandProtocol.ChatCompletions) declaration = declaration.GetProperty("function");
            Assert.True(JsonElement.DeepEquals(Lookup.Schema, declaration.GetProperty("parameters")), declaration.GetRawText());
            Assert.Equal(2, request.GetRawText().Split("role-instructions", StringSplitOptions.None).Length);
            Assert.Contains("global-memory", request.GetRawText());
            if (protocol == FreeHandProtocol.Responses)
            {
                Assert.False(request.GetProperty("store").GetBoolean());
                Assert.False(request.TryGetProperty("previous_response_id", out _));
            }
        }
        Assert.Contains("folder/file.md", server.Requests[0].GetRawText());
        Assert.DoesNotContain("skill-body", server.Requests[0].GetRawText());
        var transcript = await File.ReadAllTextAsync(Transcript, token);
        Assert.DoesNotContain("global-memory", transcript);
        Assert.DoesNotContain("role-instructions", transcript);
        Assert.DoesNotContain("hidden-key", transcript);
        Assert.DoesNotContain("sensitive-value", transcript);
        var saved = JsonElement.Parse(transcript).GetProperty("items")[1].GetProperty("tools");
        Assert.Equal(3, saved.GetArrayLength());
        var arguments = saved[1].GetProperty("tool").GetProperty("arguments");
        Assert.Equal("[clean]", arguments.GetProperty("document").GetString());
        Assert.Equal("[REDACTED]", arguments.GetProperty("metadata").GetProperty("token").GetString());
        Assert.True(arguments.GetProperty("metadata").GetProperty("items")[2].GetBoolean());

        var next = turn with { TurnId = Guid.NewGuid(), WirePrompt = "continue", AdditionalInstructions = "new-memory", Tools = [] };
        await new AiAgentLoop().RunAsync(server.Endpoint, null, next, _host, token);
        Assert.Equal(["read", "search", "local"], _host.Ids);
        var last = server.Requests[2];
        Assert.DoesNotContain("role-instructions", last.GetRawText());
        Assert.DoesNotContain("global-memory", last.GetRawText());
        Assert.Contains("new-memory", last.GetRawText());
        Assert.Equal(1, last.GetProperty("tools").GetArrayLength());
        Assert.All(server.Requests.Skip(1), request =>
        {
            var items = request.GetProperty(protocol == FreeHandProtocol.Responses ? "input" : "messages");
            var text = items.GetRawText();
            Assert.Contains("skill-body", text);
            Assert.Contains("Denied", text);
            Assert.DoesNotContain("sensitive-value", text);
            Assert.DoesNotContain("hidden-key", text);
            var ids = protocol == FreeHandProtocol.Responses
                ? items.EnumerateArray().Where(i => i.GetProperty("type").ValueEquals("function_call_output"))
                    .Select(i => i.GetProperty("call_id").GetString())
                : items.EnumerateArray().Where(i => i.GetProperty("role").ValueEquals("tool"))
                    .Select(i => i.GetProperty("tool_call_id").GetString());
            Assert.Equal(["read", "search", "local"], ids);
        });
    }

    [Theory]
    [InlineData(FreeHandProtocol.ChatCompletions, "bad", "mcp_docs_lookup", """{"document":"x","tags":["bad"]}""")]
    [InlineData(FreeHandProtocol.Responses, "bad", "mcp_docs_lookup", """{"document":"x","extra":true}""")]
    [InlineData(FreeHandProtocol.ChatCompletions, "bad", "mcp_docs_lookup", """{"document":4}""")]
    [InlineData(FreeHandProtocol.Responses, "bad", "mcp_docs_lookup", """{"document":""}""")]
    [InlineData(FreeHandProtocol.Responses, "first", "load_skill", """{"id":"editor"}""")]
    [InlineData(FreeHandProtocol.ChatCompletions, "bad", "unknown_tool", "{}")]
    [InlineData(FreeHandProtocol.ChatCompletions, "bad", "load_skill", "{}")]
    public async Task InvalidSecondRequestPreventsAllDispatch(FreeHandProtocol protocol, string id, string name, string arguments)
    {
        var calls = Batch(protocol, ("first", "bash", """{"command":"pwd"}"""), (id, name, arguments));
        await using var server = Server(protocol, calls);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new AiAgentLoop().RunAsync(server.Endpoint, null, Turn with { Protocol = protocol }, _host, TestContext.Current.CancellationToken));
        Assert.Empty(_host.Ids);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task InvalidOrExternalSchemasAreOmittedWithoutBlockingOtherTools()
    {
        var invalid = Lookup with { Name = "invalid", Schema = JsonElement.Parse("""{"type":"object","properties":42}""") };
        var remote = Lookup with
        {
            Name = "remote",
            Schema = JsonElement.Parse("""{"type":"object","properties":{"q":{"$ref":"https://example.invalid/schema"}}}"""),
        };
        var broken = Lookup with
        {
            Name = "broken",
            Schema = JsonElement.Parse("""{"type":"object","properties":{"q":{"$ref":"#/$defs/missing"}}}"""),
        };
        var duplicate = Lookup with
        {
            Name = "duplicate",
            Schema = JsonElement.Parse("""{"type":"object","properties":{},"properties":{"id":{"type":"string"}}}"""),
        };
        var omitted = new List<string>();
        var turn = Turn with { BashAvailable = false, Tools = [invalid, remote, broken, duplicate, Skill], OnContextOmitted = omitted.Add };
        await using var server = new LocalSseFixture(Text("ok") + Finish("stop"));
        await new AiAgentLoop().RunAsync(server.Endpoint, null, turn, _host, TestContext.Current.CancellationToken);
        var entry = Assert.Single(Assert.Single(server.Requests).GetProperty("tools").EnumerateArray());
        Assert.Equal("load_skill", entry.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal(["invalid", "remote", "broken", "duplicate"], omitted);
    }

    [Theory]
    [InlineData(FreeHandProtocol.ChatCompletions)]
    [InlineData(FreeHandProtocol.Responses)]
    public async Task ServersWithTheSameSchemaIdValidateAgainstTheirOwnDefinitions(FreeHandProtocol protocol)
    {
        var first = """
            {
              "type":"object","$id":"https://example.invalid/input","$defs":{"id":{"const":"one"}},
              "properties":{"id":{"$ref":"#/$defs/id"}},"required":["id"]
            }
            """;
        var one = Lookup with { Name = "first", Schema = JsonElement.Parse(first) };
        var two = Lookup with
        {
            Name = "second",
            Source = "other",
            Schema = JsonElement.Parse(first.Replace("one", "two", StringComparison.Ordinal)),
        };
        var turn = Turn with { BashAvailable = false, Tools = [one, two], Protocol = protocol };
        var valid = Batch(protocol, ("first", one.Name, """{"id":"one","extra":true}"""), ("next", two.Name, """{"id":"two"}"""));
        var invalid = Batch(protocol, ("other", two.Name, """{"id":"one"}"""));
        await using var server = Server(protocol, valid, Reply(protocol, "ok"), invalid);
        var token = TestContext.Current.CancellationToken;
        var loop = new AiAgentLoop();
        await loop.RunAsync(server.Endpoint, null, turn, _host, token);
        var declaration = server.Requests[0].GetProperty("tools")[0];
        if (protocol == FreeHandProtocol.ChatCompletions) declaration = declaration.GetProperty("function");
        Assert.True(declaration.GetProperty("parameters").GetProperty("additionalProperties").GetBoolean());
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            loop.RunAsync(server.Endpoint, null, turn with { TurnId = Guid.NewGuid() }, _host, token));
        Assert.Equal([one, two], _host.Extensions.Select(request => request.Tool));
    }

    [Theory]
    [InlineData("bash")]
    [InlineData("office")]
    [InlineData("javascript")]
    [InlineData("web_search")]
    [InlineData("web_fetch")]
    [InlineData("subagent")]
    [InlineData("write_file")]
    [InlineData("glob")]
    [InlineData("load_skill")]
    [InlineData("unusable tool name")]
    public async Task NamesCannotTakeOverAnotherTool(string name)
    {
        var turn = Turn with { Tools = [Skill, Lookup with { Name = name }] };
        await using var server = new LocalSseFixture();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new AiAgentLoop().RunAsync(server.Endpoint, null, turn, _host, TestContext.Current.CancellationToken));
        Assert.Empty(server.Requests);
        Assert.Empty(_host.Ids);
    }

    [Theory]
    [InlineData(FreeHandProtocol.ChatCompletions)]
    [InlineData(FreeHandProtocol.Responses)]
    [InlineData(FreeHandProtocol.AnthropicMessages)]
    public async Task DelegationSharesTheApprovedToolSnapshotAndUsageButKeepsIndependentHistory(FreeHandProtocol protocol)
    {
        var token = TestContext.Current.CancellationToken;
        var source = new Source();
        var allowed = new HashSet<string> { "subagent", "bash", "web_search", source.Tool.Name };
        var loop = new AiAgentLoop(new() { AllowedTools = allowed }, toolSources: [source]);
        var accepted = 0;
        var turn = Turn with
        {
            LocalTools = ["subagent", "web_search", "web_fetch", "write_file"],
            Protocol = protocol,
            OnAccepted = () => accepted++,
            TaskMemory = static _ => "parent-checkpoint",
        };
        var host = new RecordingHost { Approve = true };
        var dispatch = Batch(protocol, ("one", "subagent", """{"task":"Review the documentation"}"""),
            ("two", "subagent", """{"task":"Check the directory"}"""));
        var child = Batch(protocol, ("one", source.Tool.Name, """{"document":"reference"}"""), ("two", "bash", """{"command":"pwd"}"""));
        await using var server = Server(protocol, dispatch, child, Reply(protocol, "child-one sensitive-value"),
            Reply(protocol, "child-two"), Reply(protocol, "parent-report"));

        var usage = await loop.RunAsync(server.Endpoint, null, turn, host, token);
        Assert.Equal(new TurnUsage(60, 35, 20), usage);
        Assert.Equal(1, accepted);
        Assert.Equal(1, source.Executions);
        Assert.Equal(4, host.Ids.Distinct().Count());
        Assert.Equal(5, server.Requests.Count);
        foreach (var request in server.Requests.Skip(1).Take(3))
        {
            var raw = request.GetRawText();
            Assert.DoesNotContain("first-message", raw);
            Assert.DoesNotContain("parent-checkpoint", raw);
            Assert.DoesNotContain("folder/file.md", raw);
            Assert.DoesNotContain("transcript.json", raw);
            Assert.Contains("role-instructions", raw);
            var functions = request.GetProperty("tools").GetRawText();
            Assert.Contains("web_search", functions);
            Assert.DoesNotContain("web_fetch", functions);
            Assert.DoesNotContain("write_file", functions);
            Assert.DoesNotContain("subagent", functions);
        }
        Assert.Contains("custom-result", server.Requests[2].GetRawText());
        Assert.DoesNotContain("custom-result", server.Requests[3].GetRawText());
        Assert.DoesNotContain("Review the documentation", server.Requests[3].GetRawText());
        var parent = server.Requests[4].GetRawText();
        Assert.Contains("child-one [clean]", parent);
        Assert.Contains("child-two", parent);
        var saved = await File.ReadAllTextAsync(Transcript, token);
        Assert.DoesNotContain("custom-result", saved);
        Assert.DoesNotContain("pwd-result", saved);
        Assert.DoesNotContain("sensitive-value", saved);
        Assert.Contains("parent-report", saved);
    }

    [Theory]
    [InlineData("""{"task":""}""")]
    [InlineData("""{"task":"   "}""")]
    [InlineData("""{"task":"test","tools":["bash"]}""")]
    [InlineData("""{"task":"test","model":"different"}""")]
    public async Task InvalidDelegationCannotStartAnEarlierCommandInTheSameBatch(string args)
    {
        var turn = Turn with { LocalTools = ["subagent"] };
        await using var server = Server(turn.Protocol, Batch(turn.Protocol, ("shell", "bash", """{"command":"pwd"}"""),
            ("plan", "subagent", args)));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new AiAgentLoop().RunAsync(server.Endpoint, null, turn, _host, TestContext.Current.CancellationToken));
        Assert.Empty(_host.Ids);
    }

    [Fact]
    public async Task DelegationCannotRecurseAndIsBoundedPerTurn()
    {
        var token = TestContext.Current.CancellationToken;
        var turn = Turn with { LocalTools = ["subagent"], BashAvailable = false, Tools = [] };
        var host = new RecordingHost { Approve = true };
        var calls = Enumerable.Range(1, 5).Select(i => Call(i - 1, $"child{i}", "subagent", """{"task":"Review"}"""));
        var answer = Reply(turn.Protocol, "ok");
        await using var server = Server(turn.Protocol, string.Concat(calls) + Finish("tool_calls"), answer, answer, answer, answer, answer);
        await new AiAgentLoop().RunAsync(server.Endpoint, null, turn, host, token);
        Assert.Equal(4, host.Ids.Count);
        Assert.Equal(6, server.Requests.Count);
        Assert.Contains("task limit", server.Requests[^1].GetRawText());
        Assert.All(server.Requests.Skip(1).Take(4), request => Assert.False(request.TryGetProperty("tools", out _)));
    }

    [Fact]
    public async Task CancellingAChildDoesNotPublishAPartialReportOrContinueTheParent()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var turn = Turn with { LocalTools = ["subagent", "read_file"] };
        var host = new RecordingHost { Approve = true, BeforeTool = _ => stop.Cancel() };
        await using var server = Server(turn.Protocol,
            Batch(turn.Protocol, ("delegate", "subagent", """{"task":"read"}""")),
            Batch(turn.Protocol, ("read", "read_file", """{"path":"item"}""")));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new AiAgentLoop().RunAsync(server.Endpoint, null, turn, host, stop.Token));
        Assert.Equal(2, server.Requests.Count);
        var saved = await File.ReadAllTextAsync(Transcript, TestContext.Current.CancellationToken);
        Assert.DoesNotContain("delegate", saved);
        Assert.Contains("first-message", saved);
    }

    [Theory]
    [InlineData(FreeHandProtocol.ChatCompletions)]
    [InlineData(FreeHandProtocol.Responses)]
    public async Task OfficeOnlyDefinitionDelegatesEachCallToTheTurnHost(FreeHandProtocol protocol)
    {
        var token = TestContext.Current.CancellationToken;
        var turn = Turn with { Protocol = protocol, OfficeAvailable = true };
        var definition = new AiAgentDefinition { AllowedTools = new HashSet<string> { "office" } };
        var create = Batch(protocol, ("write", "office", """{"command":"office create report.docx"}"""));
        await using var server = Server(protocol, create, Reply(protocol, "done"));
        await new AiAgentLoop(definition).RunAsync(server.Endpoint, null, turn, _host, token);

        var request = Assert.Single(_host.Extensions);
        Assert.Same(OfficeTool.Declaration, request.Tool);
        Assert.Equal("office create report.docx", request.Arguments.GetProperty("command").GetString());
        Assert.Equal("write", Assert.Single(_host.Ids));
        Assert.All(server.Requests, body =>
        {
            var declaration = Assert.Single(body.GetProperty("tools").EnumerateArray());
            if (protocol == FreeHandProtocol.ChatCompletions) declaration = declaration.GetProperty("function");
            Assert.Equal("office", declaration.GetProperty("name").GetString());
        });
        Assert.Contains("Denied", server.Requests[1].GetRawText());
        Assert.False(File.Exists(Path.Combine(_root.FullName, "report.docx")));
    }

    [Theory]
    [InlineData(FreeHandProtocol.ChatCompletions)]
    [InlineData(FreeHandProtocol.Responses)]
    public async Task LocalToolsAreLimitedToTheIntersectionOfSelectionAndDefinition(FreeHandProtocol protocol)
    {
        var turn = Turn with { Protocol = protocol, LocalTools = ["read_file", "write_file", "grep", "javascript"] };
        var definition = new AiAgentDefinition { AllowedTools = new HashSet<string> { "read_file", "glob" } };
        var batch = Batch(protocol, ("read", "read_file", """{"path":"README.md"}"""));
        await using var server = Server(protocol, batch, Reply(protocol, "done"));
        await new AiAgentLoop(definition).RunAsync(server.Endpoint, null, turn, _host, TestContext.Current.CancellationToken);
        Assert.Equal("read_file", Assert.Single(_host.Extensions).Tool.Name);
        Assert.All(server.Requests, body =>
        {
            var declaration = Assert.Single(body.GetProperty("tools").EnumerateArray());
            if (protocol == FreeHandProtocol.ChatCompletions) declaration = declaration.GetProperty("function");
            Assert.Equal("read_file", declaration.GetProperty("name").GetString());
        });
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"code":true}""")]
    [InlineData("""{"code":"  "}""")]
    [InlineData("""{"code":"42","other":true}""")]
    public async Task InvalidJavaScriptArgumentsRejectTheWholeBatchBeforeTheFirstTool(string input)
    {
        var turn = Turn with { LocalTools = ["javascript", "write_file"] };
        var batch = Batch(turn.Protocol, ("file", "write_file", """{"path":"a.txt","content":"x"}"""), ("js", "javascript", input));
        await using var server = Server(turn.Protocol, batch);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new AiAgentLoop().RunAsync(server.Endpoint, null, turn, _host, TestContext.Current.CancellationToken));
        Assert.Empty(_host.Ids);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task OfficeRequiresBothHostCapabilityAndDefinitionPermission(bool available, bool allowed)
    {
        var turn = Turn with { OfficeAvailable = available };
        var definition = new AiAgentDefinition { AllowedTools = new HashSet<string> { allowed ? "office" : "bash" } };
        var request = Call(name: "office", arguments: """{"command":"office view report.docx text"}""") + Finish("tool_calls");
        await using var server = new LocalSseFixture(request);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new AiAgentLoop(definition).RunAsync(server.Endpoint, null, turn, _host, TestContext.Current.CancellationToken));
        Assert.Empty(_host.Ids);
        var body = Assert.Single(server.Requests);
        if (body.TryGetProperty("tools", out var tools)) Assert.DoesNotContain("\"office\"", tools.GetRawText());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RegisteredExtensionsCannotClaimOfficeEvenWhenUnavailable(bool available)
    {
        var source = new Source { Tool = Lookup with { Name = "office" } };
        var loop = new AiAgentLoop(toolSources: [source]);
        var turn = Turn with { OfficeAvailable = available };
        await using var server = new LocalSseFixture();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            loop.RunAsync(server.Endpoint, null, turn, _host, TestContext.Current.CancellationToken));
        Assert.Empty(server.Requests);
        Assert.Equal(0, source.Executions);
    }

    [Fact]
    public async Task CancellationBetweenToolsKeepsOnlyCompletedPairsAndContextDeletionInvalidatesTaskSummary()
    {
        var token = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var turn = Turn with
        {
            TaskMemory = static items => items.Any(item => item.Content.Contains("first-message", StringComparison.Ordinal))
                ? "old-task-checkpoint" : null,
        };
        var host = new RecordingHost { BeforeTool = request => { if (request.CallId == "interrupted") stop.Cancel(); } };
        await using var server = new LocalSseFixture(
            Call(name: Skill.Name, arguments: """{"id":"one"}""")
            + Call(1, "interrupted", Lookup.Name, """{"document":"two"}""") + Finish("tool_calls"),
            Text("ok") + Finish("stop"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new AiAgentLoop().RunAsync(server.Endpoint, null, turn, host, stop.Token));
        var saved = await File.ReadAllTextAsync(Transcript, token);
        Assert.DoesNotContain("interrupted", saved);
        Assert.Contains("skill-body", saved);
        Assert.DoesNotContain("old-task-checkpoint", saved);
        await File.WriteAllTextAsync(Transcript, saved.Replace("first-message", "summary", StringComparison.Ordinal), token);
        await new AiAgentLoop().RunAsync(server.Endpoint, null, turn with { TurnId = Guid.NewGuid(), WirePrompt = "continue" }, _host, token);
        Assert.Contains("old-task-checkpoint", server.Requests[0].GetRawText());
        var followUp = server.Requests[1].GetRawText();
        Assert.DoesNotContain("old-task-checkpoint", followUp);
        Assert.DoesNotContain("first-message", followUp);
        Assert.DoesNotContain("interrupted", followUp);
        Assert.Contains("skill-body", followUp);
        Assert.Empty(_host.Ids);
    }

    [Fact]
    public async Task NarrowDefinitionAdmitsOnlySelectedProviderAndToolDuringEveryFollowup()
    {
        var token = TestContext.Current.CancellationToken;
        var source = new Source();
        var definition = new AiAgentDefinition
        {
            Id = "review",
            PreferredModel = "selected-model",
            AllowedContextSources = new HashSet<string> { "reviewer" },
            AllowedTools = new HashSet<string> { source.Tool.Name },
        };

        var provider = new Provider("reviewer", "review-instructions");
        var hidden = new Provider("other", "hidden-instructions");
        var loop = new AiAgentLoop(definition, [provider, provider, hidden], [source]);
        var turn = Turn with { Tools = [Skill], Model = "" };
        await using var server = new LocalSseFixture(
            Call(name: source.Tool.Name, arguments: """{"document":"x"}""") + Finish("tool_calls"),
            Text("ok") + Finish("stop"), Call() + Finish("tool_calls"));
        await loop.RunAsync(server.Endpoint, null, turn, _host, token);
        Assert.Equal(1, provider.Count);
        Assert.Equal(0, hidden.Count);
        Assert.All(server.Requests, request =>
        {
            var text = request.GetRawText();
            Assert.Equal(2, text.Split("review-instructions", StringSplitOptions.None).Length);
            Assert.DoesNotContain("hidden-instructions", text);
            Assert.DoesNotContain("role-instructions", text);
            Assert.Equal("selected-model", request.GetProperty("model").GetString());
            var function = Assert.Single(request.GetProperty("tools").EnumerateArray()).GetProperty("function");
            Assert.Equal(source.Tool.Name, function.GetProperty("name").GetString());
        });
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            loop.RunAsync(server.Endpoint, null, turn with { TurnId = Guid.NewGuid() }, _host, token));
        Assert.Single(_host.Extensions);
        Assert.Single(_host.Ids);
        Assert.Equal(0, source.Executions);
        Assert.Contains("Denied", server.Requests[1].GetRawText());
    }

    [Fact]
    public async Task RegisteredExtensionsPreserveTheTurnBindingAndRequireAHostDecision()
    {
        var token = TestContext.Current.CancellationToken;
        using var lifetime = new CancellationTokenSource();
        var source = new Source(lifetime.Token);
        var loop = new AiAgentLoop(new() { Id = "editor" }, toolSources: [source]);
        var turn = Turn with { BashAvailable = false, Tools = [] };
        var host = new RecordingHost { Approve = true };
        var request = Call(name: source.Tool.Name, arguments: """{"document":"x"}""") + Finish("tool_calls");
        var invalid = Call(name: source.Tool.Name, arguments: """{"document":null}""") + Finish("tool_calls");
        await using var server = new LocalSseFixture(invalid, request, Text("ok") + Finish("stop"), request);
        await Assert.ThrowsAsync<InvalidDataException>(() => loop.RunAsync(server.Endpoint, null, turn, host, token));
        Assert.Empty(host.Ids);
        Assert.Equal(0, source.Executions);
        var next = turn with { TurnId = Guid.NewGuid() };
        await loop.RunAsync(server.Endpoint, null, next, host, token);
        Assert.Equal(new AiAgentBinding("editor", turn.SessionId, next.TurnId, turn.WorkingDirectory), source.LastBinding);
        Assert.Equal(1, source.Executions);
        Assert.Contains("custom-result", server.Requests[2].GetRawText());
        await lifetime.CancelAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            loop.RunAsync(server.Endpoint, null, turn with { TurnId = Guid.NewGuid() }, host, token));
        Assert.Equal(1, source.Executions);
        Assert.Single(host.Ids);
    }

    [Fact]
    public async Task OptionalContextYieldsToRequiredPartsAndRequiredOverflowIsRejectedBeforeAcceptance()
    {
        var optional = new Provider("optional", new string('x', 5000));
        var required = new Provider("required", "required-context", true);
        var omitted = new List<string>();
        var accepted = 0;
        var turn = Turn with
        {
            OnContextOmitted = omitted.Add,
            OnAccepted = () => accepted++,
            TaskMemory = static _ => new string('y', 5_000),
        };
        await using var server = new LocalSseFixture(Text("ok") + Finish("stop"));
        var loop = new AiAgentLoop(new() { InstructionBudget = 3000 }, [optional, required]);
        var token = TestContext.Current.CancellationToken;
        await loop.RunAsync(server.Endpoint, null, turn, _host, token);
        Assert.Equal(["optional", "tasks"], omitted);
        Assert.Contains("required-context", Assert.Single(server.Requests).GetRawText());
        var limited = new AiAgentLoop(new() { InstructionBudget = 5 }, [required]);
        await Assert.ThrowsAsync<InvalidDataException>(() => limited.RunAsync(server.Endpoint, null, turn, _host, token));
        Assert.Equal(1, accepted);
        Assert.Single(server.Requests);
    }

    private sealed class Provider(string source, string text, bool required = false) : IAiAgentContextProvider
    {
        public string Source => source;
        public int Count { get; private set; }

        public ValueTask<AiAgentContext?> GetContextAsync(AiAgentBinding binding, CancellationToken cancellationToken)
        {
            Count++;
            return ValueTask.FromResult<AiAgentContext?>(new(text, "project", "v1", required));
        }
    }

    private sealed class Source(CancellationToken lifetime = default) : IAiAgentToolSource
    {
        string IAiAgentToolSource.Source => Lookup.Source;

        internal AgentTool Tool { get; init; } = Lookup with { Name = "docs_lookup" };
        internal AiAgentBinding? LastBinding { get; private set; }
        internal int Executions { get; private set; }

        public ValueTask<IReadOnlyList<AiAgentToolRegistration>> GetToolsAsync(AiAgentBinding binding, CancellationToken cancellationToken)
        {
            LastBinding = binding;
            return ValueTask.FromResult<IReadOnlyList<AiAgentToolRegistration>>([new(Tool, "v1", lifetime, (request, token) =>
            {
                token.ThrowIfCancellationRequested();
                Assert.Equal(binding.TurnId, request.TurnId);
                Executions++;
                return Task.FromResult("custom-result");
            })]);
        }
    }

    private static LocalSseFixture Server(FreeHandProtocol protocol, params string[] replies) => new(replies)
    {
        RequestPath = protocol switch
        {
            FreeHandProtocol.Responses => "/v1/responses",
            FreeHandProtocol.AnthropicMessages => "/v1/messages",
            _ => "/v1/chat/completions",
        },
    };

    private static string Reply(FreeHandProtocol protocol, string text) => protocol switch
    {
        FreeHandProtocol.Responses => ResponseText(text),
        FreeHandProtocol.AnthropicMessages => AnthropicText(text),
        _ => Text(text) + Finish("stop"),
    };

    private static string Batch(FreeHandProtocol protocol, params (string Id, string Name, string Arguments)[] calls)
    {
        if (protocol == FreeHandProtocol.AnthropicMessages)
        {
            return AnthropicStart + string.Concat(calls.Select((call, i) => AnthropicToolBlock(i, call.Id, call.Name, call.Arguments)))
                + AnthropicFinish("tool_use");
        }
        if (protocol == FreeHandProtocol.ChatCompletions)
        {
            return string.Concat(calls.Select((call, i) => Call(i, call.Id, call.Name, call.Arguments))) + Finish("tool_calls");
        }

        var events = ResponseStart;
        var items = new string[calls.Length];
        for (var i = 0; i < calls.Length; i++)
        {
            events += ResponseFunction(i, calls[i].Id, calls[i].Arguments, out items[i], calls[i].Name);
        }
        return events + ResponseCompleted(items);
    }

    private sealed class RecordingHost : IAiAgentTurnHost
    {
        internal bool Approve { get; init; }
        internal List<string> Ids { get; } = [];
        internal List<AgentToolRequest> Extensions { get; } = [];
        internal Action<AgentToolRequest>? BeforeTool { get; init; }

        public ValueTask WriteTextAsync(string messageId, string delta, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public Task<BashResult> InvokeBashAsync(BashRequest request, CancellationToken cancellationToken)
        {
            Ids.Add(request.CallId);
            return Task.FromResult(new BashResult(BashStatus.Completed, 0, "pwd-result sensitive-value", false));
        }

        public Task<string> InvokeToolAsync(AgentToolRequest request, CancellationToken cancellationToken)
        {
            BeforeTool?.Invoke(request);
            cancellationToken.ThrowIfCancellationRequested();
            Extensions.Add(request);
            Ids.Add(request.CallId);
            return Task.FromResult(request.Tool.Name == Skill.Name ? "skill-body" : "Denied");
        }

        public Task<string> InvokeRegisteredToolAsync(
            AgentToolRequest request, AiAgentToolRegistration registration, CancellationToken cancellationToken)
        {
            Assert.Same(request.Tool, registration.Declaration);
            Assert.Equal("v1", registration.Version);
            if (!Approve || registration.Revoked.IsCancellationRequested) return InvokeToolAsync(request, cancellationToken);
            Ids.Add(request.CallId);
            return registration.ExecuteAsync(request, cancellationToken);
        }
    }

    public void Dispose() => _root.Delete(recursive: true);
}
