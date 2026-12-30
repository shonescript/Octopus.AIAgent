using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.AiAgent;
using Octopus.App.AgentGui.InProcess;
using Octopus.App.AgentGui.Live;
using Octopus.App.Composition;
using Octopus.App.Plugins.Live;
using Octopus.Core.Agents;
using Octopus.Core.Mcp;
using Octopus.Core.Projects;
using Octopus.FreeHand.Tests;
using Octopus.Platform;
using Xunit;
using static Octopus.FreeHand.Tests.LocalSseFixture;

namespace Octopus.App.Tests;

public sealed class AiAgentIntegrationTests
{
    private const string AgentId = "aiagent";

    [Theory]
    [InlineData(ProviderProtocol.OpenAIChat)]
    [InlineData(ProviderProtocol.OpenAIResponses)]
    [InlineData(ProviderProtocol.Anthropic)]
    public async Task SubagentRequiresApprovalAndReturnsOnlyItsAnswerFromAnIsolatedConversation(ProviderProtocol protocol)
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(ct, bashMissing: true);
        var worktree = AddWorktree(host, await ProjectAsync(host, ct));
        await File.WriteAllTextAsync(Path.Combine(worktree.Path, "input.txt"), "CHILD_FILE_CONTENT", ct);
        var chat = protocol == ProviderProtocol.OpenAIChat;
        var anthropic = protocol == ProviderProtocol.Anthropic;
        string Request(string id, string tool, string args) => anthropic ? AnthropicCall(id, tool, args) : Function(chat, id, tool, args);
        string Answer(string text) => anthropic ? AnthropicText(text) : Reply(chat, text);
        const string task = """{"task":"Summarize input.txt"}""";
        await using var server = new LocalSseFixture(
            Request("declined", "subagent", task), Answer("PARENT_FIRST_REPLY"),
            Request("delegated", "subagent", task),
            Request("child-read", "read_file", """{"path":"input.txt"}"""), Answer("CHILD_SUMMARY"),
            Answer("PARENT_FINAL_REPLY"))
        {
            RequestPath = anthropic ? "/v1/messages" : chat ? "/v1/chat/completions" : "/v1/responses",
        };
        var (controller, _) = await OpenAsync(host, server, protocol, worktree.Id, ct);
        var composer = controller.State.Composer;
        composer.SetBuiltInTool("subagent", true);
        composer.SetBuiltInTool("read_file", true);

        var declined = controller.SendPromptAsync("PARENT_FIRST_PROMPT", cancellationToken: ct);
        var first = await CardAsync(controller, declined, ct);
        Assert.Equal("subagent", first.ToolName);
        Assert.Single(server.Requests);
        Assert.True(controller.Bridge.TryReject(first.Id));
        await declined.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(2, server.Requests.Count);
        Assert.Contains("Denied", ToolOutput(server.Requests[1], "declined"), StringComparison.Ordinal);

        var turn = controller.SendPromptAsync("PARENT_PRIVATE_PROMPT", cancellationToken: ct);
        var outer = await CardAsync(controller, turn, ct);
        Assert.Equal("subagent", outer.ToolName);
        Assert.Contains("Summarize input.txt", outer.ToolArguments, StringComparison.Ordinal);
        Assert.Equal(3, server.Requests.Count);
        Assert.True(controller.Bridge.TryApprove(outer.Id));
        var read = await CardAsync(controller, turn, ct);
        Assert.Equal("read_file", read.ToolName);
        Assert.Contains("input.txt", read.ToolArguments, StringComparison.Ordinal);
        Assert.Equal(4, server.Requests.Count);
        var child = server.Requests[3];
        Assert.Equal("read_file", Assert.Single(ToolNames(child)));
        Assert.Equal("m", child.GetProperty("model").GetString());
        Assert.Contains("Summarize input.txt", child.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("PARENT_", child.GetRawText(), StringComparison.Ordinal);
        Assert.True(controller.Bridge.TryApprove(read.Id));
        await turn.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Empty(controller.Bridge.PendingApprovals);
        Assert.Equal(6, server.Requests.Count);
        Assert.Contains("CHILD_FILE_CONTENT", ToolOutput(server.Requests[4], "child-read"), StringComparison.Ordinal);
        var parent = server.Requests[5];
        Assert.Contains("CHILD_SUMMARY", ToolOutput(parent, "delegated"), StringComparison.Ordinal);
        Assert.DoesNotContain("CHILD_FILE_CONTENT", parent.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("PARENT_FIRST_REPLY", parent.GetRawText(), StringComparison.Ordinal);
        var replies = controller.State.Messages.Where(static m => m.Kind == AwTimelineItemKind.Assistant);
        var text = string.Concat(replies.Select(static m => m.MarkdownText));
        Assert.Contains("PARENT_FINAL_REPLY", text, StringComparison.Ordinal);
        Assert.DoesNotContain("CHILD_SUMMARY", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancellingAChildApprovalStopsTheTurnAndAllowsTheNextDispatch()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(ct, bashMissing: true);
        var worktree = AddWorktree(host, await ProjectAsync(host, ct));
        const string task = """{"task":"Summarize the project"}""";
        await using var server = new LocalSseFixture(
            Function(true, "delegate", "subagent", task), Function(true, "child", "list_directory", "{}"),
            Function(true, "retry", "subagent", task), Reply(true, "CHILD_REPORT"), Reply(true, "done"));
        var (controller, _) = await OpenAsync(host, server, ProviderProtocol.OpenAIChat, worktree.Id, ct);
        controller.State.Composer.SetBuiltInTool("subagent", true);
        controller.State.Composer.SetBuiltInTool("list_directory", true);
        var turn = controller.SendPromptAsync("cancel", cancellationToken: ct);
        var outer = await CardAsync(controller, turn, ct);
        Assert.True(controller.Bridge.TryApprove(outer.Id));
        var inner = await CardAsync(controller, turn, ct);
        Assert.Equal("list_directory", inner.ToolName);
        await controller.CancelTurnAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn);
        Assert.Empty(controller.Bridge.PendingApprovals);
        Assert.False(controller.Bridge.TryApprove(inner.Id));
        Assert.Equal(2, server.Requests.Count);

        await controller.SelectPermissionAsync(PermissionModes.Full, ct);
        await controller.SendPromptAsync("try again", cancellationToken: ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Contains("CHILD_REPORT", ToolOutput(server.Requests[4], "retry"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WebToolsRequireOptInAndDenialPreventsExecution()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(ct, bashMissing: true);
        var worktree = AddWorktree(host, await ProjectAsync(host, ct));
        await using var server = new LocalSseFixture(
            Reply(true, "ready"),
            Function(true, "search", "web_search", """{"query":"public documentation"}"""),
            Function(true, "fetch", "web_fetch", """{"url":"https://example.org/docs"}"""),
            Reply(true, "stopped"));
        var (controller, _) = await OpenAsync(host, server, ProviderProtocol.OpenAIChat, worktree.Id, ct);
        await controller.SendPromptAsync("hello", cancellationToken: ct);
        Assert.Empty(ToolNames(Assert.Single(server.Requests)));
        controller.State.Composer.SetBuiltInTool("web_search", true);
        controller.State.Composer.SetBuiltInTool("web_fetch", true);
        var turn = controller.SendPromptAsync("look up the docs", cancellationToken: ct);
        var search = await CardAsync(controller, turn, ct);
        Assert.Equal(new[] { "web_search", "web_fetch" }, ToolNames(server.Requests[1]));
        Assert.Equal("web_search", search.ToolName);
        Assert.Contains("public documentation", search.ToolArguments, StringComparison.Ordinal);
        Assert.True(controller.Bridge.TryReject(search.Id));
        var fetch = await CardAsync(controller, turn, ct);
        Assert.Equal("web_fetch", fetch.ToolName);
        Assert.Contains("example.org/docs", fetch.ToolArguments, StringComparison.Ordinal);
        Assert.True(controller.Bridge.TryReject(fetch.Id));
        await turn.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Empty(controller.Bridge.PendingApprovals);
        Assert.Contains("Denied", ToolOutput(server.Requests[2], "search"), StringComparison.Ordinal);
        Assert.Contains("Denied", ToolOutput(server.Requests[3], "fetch"), StringComparison.Ordinal);
        var audit = Assert.Single(Directory.GetFiles(host.Root, "decisions.jsonl", SearchOption.AllDirectories));
        Assert.DoesNotContain(File.ReadLines(audit), line => JsonElement.Parse(line).GetProperty("kind").ValueEquals("started"));
    }

    [Theory]
    [InlineData(ProviderProtocol.OpenAIChat)]
    [InlineData(ProviderProtocol.OpenAIResponses)]
    public async Task JavaScriptIsOptInAndFullPermissionStillRequiresSelectingTheFileTool(ProviderProtocol protocol)
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(ct, bashMissing: true);
        var project = await ProjectAsync(host, ct);
        var worktree = AddWorktree(host, project);
        await File.WriteAllTextAsync(Path.Combine(worktree.Path, "input.txt"), "WORKTREE_FILE_BODY", ct);
        var chat = protocol == ProviderProtocol.OpenAIChat;
        const string read = """{"code":"read_file('input.txt')"}""";
        await using var server = new LocalSseFixture(
            Reply(chat, "ready"),
            Function(chat, "math", "javascript", """{"code":"console.log('sum-' + (17 + 25)); 'product-' + (13 * 7)"}"""), Reply(chat, "calculated"),
            Function(chat, "unavailable", "javascript", read), Reply(chat, "unavailable"),
            Function(chat, "selected", "javascript", read), Reply(chat, "read"))
        {
            RequestPath = chat ? "/v1/chat/completions" : "/v1/responses",
        };
        var (controller, _) = await OpenAsync(host, server, protocol, worktree.Id, ct);
        await controller.SendPromptAsync("hello", cancellationToken: ct);
        Assert.DoesNotContain("javascript", ToolNames(Assert.Single(server.Requests)));

        var composer = controller.State.Composer;
        composer.SetBuiltInTool("javascript", true);
        await controller.SelectPermissionAsync(PermissionModes.Full, ct);
        await controller.SendPromptAsync("calculate", cancellationToken: ct).WaitAsync(TimeSpan.FromSeconds(15), ct);
        Assert.Equal("javascript", Assert.Single(ToolNames(server.Requests[1])));
        var math = ToolOutput(server.Requests[2], "math");
        Assert.Contains("sum-42", math, StringComparison.Ordinal);
        Assert.Contains("product-91", math, StringComparison.Ordinal);

        await controller.SendPromptAsync("try reading", cancellationToken: ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        var unavailable = ToolOutput(server.Requests[4], "unavailable");
        Assert.Contains("Failed", unavailable, StringComparison.Ordinal);
        Assert.DoesNotContain("WORKTREE_FILE_BODY", unavailable, StringComparison.Ordinal);

        composer.SetBuiltInTool("read_file", true);
        await controller.SendPromptAsync("read with access", cancellationToken: ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Contains("WORKTREE_FILE_BODY", ToolOutput(server.Requests[6], "selected"), StringComparison.Ordinal);
        Assert.Empty(controller.Bridge.PendingApprovals);
    }

    [Fact]
    public async Task JavaScriptRequiresSeparateApprovalsForTheScriptAndEachFileOperation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(ct, bashMissing: true);
        var project = await ProjectAsync(host, ct);
        var worktree = AddWorktree(host, project);
        const string contents = "First line\r\n第二行\n";
        await File.WriteAllTextAsync(Path.Combine(worktree.Path, "input.txt"), contents, ct);
        var output = Path.Combine(worktree.Path, "copy.txt");
        const string script = """{"code":"const text = read_file('input.txt'); write_file('copy.txt', text)"}""";
        await using var server = new LocalSseFixture(
            Function(true, "declined", "javascript", script), Reply(true, "declined"),
            Function(true, "accepted", "javascript", script), Reply(true, "saved"));
        var (controller, _) = await OpenAsync(host, server, ProviderProtocol.OpenAIChat, worktree.Id, ct);
        var composer = controller.State.Composer;
        composer.SetBuiltInTool("javascript", true);
        composer.SetBuiltInTool("read_file", true);
        composer.SetBuiltInTool("write_file", true);

        foreach (var allow in new[] { false, true })
        {
            var turn = controller.SendPromptAsync(allow ? "approve this copy" : "copy the file", cancellationToken: ct);
            var outer = await CardAsync(controller, turn, ct);
            Assert.Equal("javascript", outer.ToolName);
            Assert.Contains("write_file", outer.ToolArguments, StringComparison.Ordinal);
            Assert.True(controller.Bridge.TryApprove(outer.Id));
            var read = await CardAsync(controller, turn, ct);
            Assert.Equal("read_file", read.ToolName);
            Assert.Contains("input.txt", read.ToolArguments, StringComparison.Ordinal);
            Assert.True(controller.Bridge.TryApprove(read.Id));
            var write = await CardAsync(controller, turn, ct);
            Assert.Equal("write_file", write.ToolName);
            Assert.Contains("copy.txt", write.ToolArguments, StringComparison.Ordinal);
            Assert.False(File.Exists(output));
            Assert.True(allow ? controller.Bridge.TryApprove(write.Id) : controller.Bridge.TryReject(write.Id));
            await turn.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(allow, File.Exists(output));
            Assert.Empty(controller.Bridge.PendingApprovals);
        }
        Assert.Contains("Failed", ToolOutput(server.Requests[1], "declined"), StringComparison.Ordinal);
        Assert.Contains("Completed", ToolOutput(server.Requests[3], "accepted"), StringComparison.Ordinal);
        Assert.Equal(contents, await File.ReadAllTextAsync(output, ct));
        Assert.False(File.Exists(Path.Combine(project.Path, "copy.txt")));
    }

    [Fact]
    public async Task JavaScriptCombinesFileSearchAndOfficeFunctionsWithSeparateAuditEntries()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(ct, bashMissing: true);
        var worktree = AddWorktree(host, await ProjectAsync(host, ct));
        const string code = """
            write_file('amount.json', '{"amount":14}');
            edit_file('amount.json', '14', '21');
            if (!list_directory().includes('amount.json')) throw Error('list failed');
            if (!glob('*.json').includes('amount.json')) throw Error('glob failed');
            if (!grep({pattern:'amount', path:'amount.json'}).includes('21')) throw Error('grep failed');
            const answer = JSON.parse(read_file({path:'amount.json'})).amount * 2;
            office(['office','create','report.docx']);
            office('office add report.docx /body --type paragraph --prop text=Total-' + answer);
            office('office view report.docx text')
            """;
        var input = new JsonObject { ["code"] = code }.ToJsonString();
        await using var server = new LocalSseFixture(Function(true, "script", "javascript", input), Reply(true, "done"));
        var (controller, _) = await OpenAsync(host, server, ProviderProtocol.OpenAIChat, worktree.Id, ct);
        var names = new[] { "javascript", "write_file", "edit_file", "list_directory", "glob", "grep", "read_file", "office" };
        foreach (var name in names) controller.State.Composer.SetBuiltInTool(name, true);
        await controller.SelectPermissionAsync(PermissionModes.Full, ct);
        await controller.SendPromptAsync("create a report", cancellationToken: ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
        Assert.Contains("Total-42", ToolOutput(server.Requests[1], "script"), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(worktree.Path, "report.docx")));
        var audit = Assert.Single(Directory.GetFiles(host.Root, "decisions.jsonl", SearchOption.AllDirectories));
        var starts = File.ReadLines(audit).Select(line => JsonElement.Parse(line)).Where(e => e.GetProperty("kind").ValueEquals("started")).ToArray();
        Assert.Equal([.. names, "office", "office"], starts.Select(e => e.GetProperty("toolName").GetString()));
        Assert.Distinct(starts.Select(e => e.GetProperty("callId").GetString()));
        Assert.All(starts, e => Assert.False(e.TryGetProperty("arguments", out _)));
    }

    [Fact]
    public async Task CancellingNestedBashApprovalEndsTheScriptAndTheNextTurnCanRun()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(ct);
        Assert.SkipWhen(AwAppHost.Get<IBashLocator>().FindBash() is null, "Requires Bash for the host callback.");
        var worktree = AddWorktree(host, await ProjectAsync(host, ct));
        const string script = """{"code":"bash('echo hello').toUpperCase()"}""";
        await using var server = new LocalSseFixture(
            Function(true, "cancel", "javascript", script), Function(true, "retry", "javascript", script), Reply(true, "done"));
        var (controller, _) = await OpenAsync(host, server, ProviderProtocol.OpenAIChat, worktree.Id, ct);
        controller.State.Composer.SetBuiltInTool("javascript", true);
        var turn = controller.SendPromptAsync("cancel at the shell", cancellationToken: ct);
        var outer = await CardAsync(controller, turn, ct);
        Assert.True(controller.Bridge.TryApprove(outer.Id));
        var shell = await CardAsync(controller, turn, ct);
        Assert.Contains("echo hello", shell.ToolArguments, StringComparison.Ordinal);
        await controller.CancelTurnAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn);
        Assert.Empty(controller.Bridge.PendingApprovals);
        Assert.False(controller.Bridge.TryApprove(shell.Id));
        await controller.SelectPermissionAsync(PermissionModes.Full, ct);
        await controller.SendPromptAsync("try again", cancellationToken: ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Contains("HELLO", ToolOutput(server.Requests[2], "retry"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ProviderProtocol.OpenAIChat)]
    [InlineData(ProviderProtocol.OpenAIResponses)]
    public async Task SystemSkillsRequireOptInAndDisablingThemIgnoresStaleSkillIds(ProviderProtocol protocol)
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(ct, bashMissing: true);
        var project = await ProjectAsync(host, ct);
        var worktree = AddWorktree(host, project);
        var skillId = await ResourcesAsync(worktree.Path, ct);
        var chat = protocol == ProviderProtocol.OpenAIChat;
        await using var server = new LocalSseFixture(Reply(chat, "one"), Reply(chat, "two"), Reply(chat, "three"))
        {
            RequestPath = chat ? "/v1/chat/completions" : "/v1/responses",
        };
        var (controller, _) = await OpenAsync(host, server, protocol, worktree.Id, ct);
        var composer = controller.State.Composer;
        Assert.Empty(composer.SelectedAgentSkills);
        await controller.SendPromptAsync("first turn", cancellationToken: ct);
        AssertOnlyMemory(Assert.Single(server.Requests));

        composer.SetAgentSkill(AwComposerState.SystemSkills, true);
        var payload = new AwComposerSendPayload("use my selection", [], "default", null, "m", PermissionModes.Default,
            0, false, false, Skills: [skillId]);
        await controller.SendPromptAsync(payload, cancellationToken: ct);
        var enabled = server.Requests[1];
        Assert.Equal("load_skill", Assert.Single(ToolNames(enabled)));
        Assert.Contains("Test editor skill", enabled.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("SELECTED_SKILL_BODY", enabled.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("ON_DEMAND_RESOURCE", enabled.GetRawText(), StringComparison.Ordinal);

        composer.SetAgentSkill(AwComposerState.SystemSkills, false);
        // A restored draft can carry both a still-valid skill and an ID whose source has since disappeared.
        await controller.SendPromptAsync(payload with { Text = "without skills", Skills = [skillId, "missing-skill"] }, cancellationToken: ct);
        AssertOnlyMemory(server.Requests[2]);

        static void AssertOnlyMemory(JsonElement request)
        {
            Assert.Empty(ToolNames(request));
            var body = request.GetRawText();
            Assert.Contains("WORKTREE_MEMORY", body, StringComparison.Ordinal);
            Assert.Contains("WORKTREE_RULE", body, StringComparison.Ordinal);
            Assert.DoesNotContain("load_skill", body, StringComparison.Ordinal);
            Assert.DoesNotContain("Test editor skill", body, StringComparison.Ordinal);
            Assert.DoesNotContain("SELECTED_SKILL_BODY", body, StringComparison.Ordinal);
            Assert.DoesNotContain("office create sales.xlsx", body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task InlineOfficeGuidesFollowTheSubmittedSelectionWithoutGrantingToolAccess()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(ct, bashMissing: true);
        var project = await ProjectAsync(host, ct);
        var worktree = AddWorktree(host, project);
        await using var server = new LocalSseFixture(Reply(true, "one"), Reply(true, "two"), Reply(true, "three"));
        var (controller, _) = await OpenAsync(host, server, ProviderProtocol.OpenAIChat, worktree.Id, ct);
        var composer = controller.State.Composer;
        composer.SetAgentSkill("office-xlsx", true);
        var queued = controller.State.EnqueuePrompt(new("explain a workbook", [], "default", null, "m", PermissionModes.Default, 0, false, false));
        composer.SetAgentSkill("office-financial-model", true);
        composer.SetBuiltInTool("office", true);

        composer.SetAgentSkill(AwComposerState.SystemSkills, true);
        await controller.SendQueuedNowAsync(queued.Id, ct);
        Assert.True(composer.SystemSkillsEnabled);
        Assert.NotEmpty(composer.MentionPicker.AiAgentSkills ?? []);
        composer.SetAgentSkill(AwComposerState.SystemSkills, false);
        var advice = Assert.Single(server.Requests);
        Assert.Empty(ToolNames(advice));
        Assert.Contains("office create sales.xlsx", advice.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("office tool is disabled", advice.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("office create forecast.xlsx", advice.GetRawText(), StringComparison.Ordinal);

        await controller.SendPromptAsync("plan a forecast", cancellationToken: ct);
        var combined = server.Requests[1];
        Assert.Equal("office", Assert.Single(ToolNames(combined)));
        Assert.Contains("office create sales.xlsx", combined.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("office create forecast.xlsx", combined.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("office create metrics.xlsx", combined.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("office tool is disabled", combined.GetRawText(), StringComparison.Ordinal);

        composer.SetAgentSkill("office-xlsx", false);
        composer.SetAgentSkill("office-financial-model", false);
        await controller.SendPromptAsync("continue without guides", cancellationToken: ct);
        var toolsOnly = server.Requests[2];
        Assert.Equal("office", Assert.Single(ToolNames(toolsOnly)));
        Assert.DoesNotContain("office create sales.xlsx", toolsOnly.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("office create forecast.xlsx", toolsOnly.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OfficeCreatesDocumentsInTheSelectedWorktreeWithoutBash()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(ct, bashMissing: true);
        var project = await ProjectAsync(host, ct);
        var worktree = AddWorktree(host, project);
        var request = Function(true, "create", "office", """{"command":["office","create","draft report.docx"]}""");
        await using var server = new LocalSseFixture(request, Reply(true, "created"));
        var (controller, _) = await OpenAsync(host, server, ProviderProtocol.OpenAIChat, worktree.Id, ct);
        controller.State.Composer.SetBuiltInTool("office", true);
        controller.State.Composer.SetAgentSkill("office-docx", true);
        var turn = controller.SendPromptAsync("draft a report", cancellationToken: ct);
        var card = await CardAsync(controller, turn, ct);
        var initial = Assert.Single(server.Requests);
        Assert.Equal("office", Assert.Single(ToolNames(initial)));
        Assert.Contains("office create readiness.docx", initial.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("office create sales.xlsx", initial.GetRawText(), StringComparison.Ordinal);
        Assert.Equal("office", card.ToolName);
        Assert.Equal("""["office","create","draft report.docx"]""", card.ToolArguments);
        Assert.True(controller.Bridge.TryApprove(card.Id));
        await turn.WaitAsync(TimeSpan.FromSeconds(30), ct);
        Assert.Contains("Completed", server.Requests[1].GetRawText(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(host.Root, "primary", "draft report.docx")));
        using var document = ZipFile.OpenRead(Path.Combine(worktree.Path, "draft report.docx"));
        Assert.NotNull(document.GetEntry("word/document.xml"));
    }

    [Fact]
    public async Task SelectedFileToolsCoexistWithSkillsAndOnlyApprovedWritesReachTheWorktree()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(ct);
        var project = await ProjectAsync(host, ct);
        var worktree = AddWorktree(host, project);
        _ = await ResourcesAsync(worktree.Path, ct);
        const string arguments = """{"path":"report.txt","content":"Approved draft"}""";
        await using var server = new LocalSseFixture(
            Function(true, "denied", "write_file", arguments), Reply(true, "declined"),
            Function(true, "approved", "write_file", arguments), Reply(true, "saved"));
        var (controller, _) = await OpenAsync(host, server, ProviderProtocol.OpenAIChat, worktree.Id, ct);
        var composer = controller.State.Composer;
        Assert.Equal("bash", Assert.Single(composer.SelectedBuiltInTools));
        composer.SetAgentSkill(AwComposerState.SystemSkills, true);
        composer.SetBuiltInTool("bash", false);
        composer.SetBuiltInTool("read_file", true);
        composer.SetBuiltInTool("write_file", true);

        var output = Path.Combine(worktree.Path, "report.txt");
        var first = controller.SendPromptAsync("save my draft", cancellationToken: ct);
        var denied = await CardAsync(controller, first, ct);
        Assert.Equal("write_file", denied.ToolName);
        Assert.Contains("report.txt", denied.ToolArguments, StringComparison.Ordinal);
        var tools = ToolNames(Assert.Single(server.Requests));
        Assert.Contains("read_file", tools);
        Assert.Contains("write_file", tools);
        Assert.Contains("load_skill", tools);
        Assert.DoesNotContain("bash", tools);
        Assert.DoesNotContain("office", tools);
        Assert.True(controller.Bridge.TryReject(denied.Id));
        await first.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.False(File.Exists(output));
        Assert.Contains("Denied", server.Requests[1].GetRawText(), StringComparison.Ordinal);

        var second = controller.SendPromptAsync("save the approved draft", cancellationToken: ct);
        var approved = await CardAsync(controller, second, ct);
        Assert.False(File.Exists(output));
        Assert.True(controller.Bridge.TryApprove(approved.Id));
        await second.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal("Approved draft", await File.ReadAllTextAsync(output, ct));
        Assert.False(File.Exists(Path.Combine(project.Path, "report.txt")));
    }

    [Theory]
    [InlineData(ProviderProtocol.OpenAIChat)]
    [InlineData(ProviderProtocol.OpenAIResponses)]
    public async Task WorktreeUsesSharedResourcesAndApprovalsWithRealBashAndAStatefulMcpService(ProviderProtocol protocol)
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(ct);
        var bash = AwAppHost.Get<IBashLocator>().FindBash();
        Assert.SkipWhen(bash is null, "Requires Bash for the local command and stdio service.");
        var runtime = host.Runtime;
        var project = await ProjectAsync(host, ct);
        var item = AddWorktree(host, project);
        var root = item.Path;
        var skillId = await ResourcesAsync(root, ct);
        var path = Path.Combine(root, "attached.md");
        await File.WriteAllTextAsync(path, "UNSENT_FILE_BODY", ct);
        await File.WriteAllTextAsync(Path.Combine(root, "unselected.txt"), "READ_WITH_APPROVAL", ct);
        var calls = Path.Combine(root, "mcp-calls.log");
        var connections = Path.Combine(root, "mcp-connections.log");
        runtime.Settings.Update(settings => settings.Agents.McpServers = [DocsServer(bash)]);
        var chat = protocol == ProviderProtocol.OpenAIChat;
        await using var server = new LocalSseFixture
        {
            RequestPath = chat ? "/v1/chat/completions" : "/v1/responses",
            ReplyForRequest = (index, body) => index switch
            {
                0 => Function(chat, "skill", "load_skill", $$"""{"id":"{{skillId}}","resource":"notes.txt"}"""),
                1 => Function(chat, "docs", McpName(body), """{"query":"release-summary"}"""),
                2 => Function(chat, "write", "bash", """{"command":"cat unselected.txt && printf UPDATED > attached.md"}"""),
                3 => Function(chat, "job", "bash", """{"command":"echo started; sleep 45","background":true}"""),
                4 => Reply(chat, "FIRST_REPLY"),
                5 => Reply(chat, "UPDATED_SOURCES"),
                6 => Reply(chat, "AFTER_REOPEN"),
                _ => null,
            },
        };
        var (controller, view) = await OpenAsync(host, server, protocol, item.Id, ct);
        controller.State.Composer.SetAgentSkill(AwComposerState.SystemSkills, true);
        var sessionId = controller.SessionId;
        Assert.NotNull(sessionId);
        Assert.StartsWith("ai-", sessionId, StringComparison.Ordinal);
        Assert.Equal(root, controller.State.WorkingDirectory);
        Assert.False(File.Exists(connections));
        Assert.Equal("selected", Assert.Single(controller.State.SessionMcpServers).State);
        Assert.Contains(controller.State.Composer.CustomAgentChoices, c => c.Id == "writer");
        var payload = new AwComposerSendPayload(
            "INITIAL_PROMPT", [new("file", "attached.md", path)], "default", "writer", "m", PermissionModes.Default,
            0, false, false, Skills: [skillId]);
        var first = controller.SendPromptAsync(payload, cancellationToken: ct);

        var skill = await CardAsync(controller, first, ct);
        var initial = Assert.Single(server.Requests).GetRawText();
        Assert.Contains("attached.md", initial);
        Assert.DoesNotContain("UNSENT_FILE_BODY", initial);
        Assert.DoesNotContain("READ_WITH_APPROVAL", initial);
        Assert.DoesNotContain("ON_DEMAND_RESOURCE", initial);
        Assert.DoesNotContain("WRONG_ROOT", initial);
        Assert.DoesNotContain("UNSELECTED_RULES", initial);
        Assert.DoesNotContain("MCP_TEST_VALUE", initial);
        Assert.DoesNotContain("SYNTHETIC_SERVICE_SECRET", initial);
        Assert.False(File.Exists(calls));
        Assert.True(controller.Bridge.TryApprove(skill.Id));

        var docs = await CardAsync(controller, first, ct);
        Assert.Contains("ON_DEMAND_RESOURCE", server.Requests[1].GetRawText());
        Assert.False(File.Exists(calls));
        Assert.False(controller.Bridge.TryApprove(skill.Id));
        Assert.True(controller.Bridge.TryApprove(docs.Id));

        var write = await CardAsync(controller, first, ct);
        var rpc = JsonElement.Parse(Assert.Single(await File.ReadAllLinesAsync(calls, ct)));
        Assert.Equal("lookup", rpc.GetProperty("params").GetProperty("name").GetString());
        Assert.Equal("release-summary", rpc.GetProperty("params").GetProperty("arguments").GetProperty("query").GetString());
        Assert.Contains("MCP_ANSWER", server.Requests[2].GetRawText());
        Assert.Equal("UNSENT_FILE_BODY", await File.ReadAllTextAsync(path, ct));
        Assert.True(controller.Bridge.TryApprove(write.Id));

        var background = await CardAsync(controller, first, ct);
        Assert.Equal("UPDATED", await File.ReadAllTextAsync(path, ct));
        Assert.Contains("READ_WITH_APPROVAL", server.Requests[3].GetRawText());
        Assert.True(controller.Bridge.TryApprove(background.Id));
        await first.WaitAsync(TimeSpan.FromSeconds(15), ct);
        Assert.Equal(5, server.Requests.Count);
        Assert.All(server.Requests, request =>
        {
            var text = request.GetRawText();
            Assert.Equal(2, text.Split("ROLE_MARKER", StringSplitOptions.None).Length);
            Assert.Contains("SELECTED_SKILL_BODY", text);
            Assert.Contains("WORKTREE_RULE", text);
            Assert.Contains("WORKTREE_MEMORY", text);
            Assert.Contains("SHARED_GLOBAL", text);
            Assert.Contains("SETTINGS_MEMORY", text);
            Assert.DoesNotContain("SYNTHETIC_SERVICE_SECRET", text);
        });
        var job = Assert.Single(controller.State.ActivityTray.BackgroundShells);
        Assert.True(job.CanStop);
        Assert.Contains(job.Id, server.Requests[4].GetRawText());
        Assert.False(controller.CanSuspendForIdle());
        var folder = Path.Combine(AwAppHost.Get<IAppPaths>().DataDirectory, AgentId, "v1", project.Id, sessionId);
        var context = await File.ReadAllTextAsync(Path.Combine(folder, "model", "transcript.json"), ct);
        Assert.DoesNotContain("ROLE_MARKER", context);
        Assert.DoesNotContain("SHARED_GLOBAL", context);
        Assert.DoesNotContain("SELECTED_SKILL_BODY", context);
        Assert.DoesNotContain("SYNTHETIC_SERVICE_SECRET", context);
        var approvals = await File.ReadAllLinesAsync(Path.Combine(folder, "approvals", "decisions.jsonl"), ct);
        var decisions = approvals.Select(static line => JsonElement.Parse(line)).Where(e => e.GetProperty("kind").ValueEquals("decision")).ToList();
        Assert.Equal(["skill", "docs", "write", "job"], decisions.Select(e => e.GetProperty("callId").GetString()));
        Assert.All(decisions, e => Assert.Equal("User", e.GetProperty("source").GetString()));

        Assert.NotNull(view.OnToggleSessionMcp);
        await runtime.SwitchAgentOnTabAsync(controller.ItemId, AgentId, "m2", ct);
        Assert.Equal("m2", controller.ActiveModelId);
        view.OnToggleSessionMcp("docs", false);
        if (controller.State.HasPendingSessionMcpChanges) await controller.ApplySessionMcpChangesAsync(ct);
        Assert.Equal(sessionId, controller.SessionId);
        Assert.True(Assert.Single(controller.State.ActivityTray.BackgroundShells).CanStop);
        await File.WriteAllTextAsync(Path.Combine(root, ".octopus", "memory.md"), "CHANGED_MEMORY", ct);
        await controller.SendPromptAsync("second turn", cancellationToken: ct);
        var updated = server.Requests[5];
        Assert.Equal("m2", updated.GetProperty("model").GetString());
        Assert.DoesNotContain("mcp_", updated.GetProperty("tools").GetRawText());
        Assert.Contains("CHANGED_MEMORY", updated.GetRawText());
        Assert.DoesNotContain("WORKTREE_MEMORY", updated.GetRawText());
        Assert.Contains("ROLE_MARKER", updated.GetRawText());
        Assert.DoesNotContain("SELECTED_SKILL_BODY", updated.GetRawText());
        Assert.True(await controller.StopInProcessJobAsync(job.Id));
        Assert.True(Assert.Single(controller.State.ActivityTray.BackgroundShells).IsStopped);

        await controller.ResetForFreshSessionAsync(ct);
        Assert.True(await controller.LoadHistorySessionAsync(sessionId, cancellationToken: ct));
        Assert.Equal(6, server.Requests.Count);
        Assert.Single(await File.ReadAllLinesAsync(connections, ct));
        Assert.Single(await File.ReadAllLinesAsync(calls, ct));
        Assert.Empty(controller.Bridge.PendingApprovals);
        Assert.Contains(controller.State.Messages, message => message.VisibleUserText == "INITIAL_PROMPT");
        Assert.True(Assert.Single(controller.State.ActivityTray.BackgroundShells).IsStopped);
        Assert.Equal(4, controller.State.Messages.SelectMany(m => m.ToolCalls).Count());
        await controller.SendPromptAsync("continue", cancellationToken: ct);
        var after = server.Requests[6];
        Assert.DoesNotContain("mcp_", after.GetProperty("tools").GetRawText());
        Assert.Contains("ROLE_MARKER", after.GetRawText());
        Assert.Contains("FIRST_REPLY", after.GetRawText());
        Assert.Single(await File.ReadAllLinesAsync(connections, ct));
        Assert.Single(await File.ReadAllLinesAsync(calls, ct));
        Assert.True(Assert.Single(runtime.Settings.Current.Agents.McpServers).Enabled);
    }

    [Fact]
    public async Task RoleEditsAndExplicitClearingChangeTheNextRequestAndMissingRolesPreserveTheDraft()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(ct);
        var project = await ProjectAsync(host, ct);
        var root = AddWorktree(host, project);
        var id = await ResourcesAsync(root.Path, ct);
        var roles = Path.Combine(root.Path, ".github", "agents");
        var writer = Path.Combine(roles, "writer.agent.md");
        await File.WriteAllTextAsync(Path.Combine(roles, "reader.agent.md"), "READER_INSTRUCTIONS", ct);
        await using var server = new LocalSseFixture(Reply(true, "one"), Reply(true, "two"), Reply(true, "three"), Reply(true, "four"));
        var (controller, _) = await OpenAsync(host, server, ProviderProtocol.OpenAIChat, root.Id, ct);
        controller.State.Composer.SetAgentSkill(AwComposerState.SystemSkills, true);
        var input = new AwComposerSendPayload("check the notes", [], "default", "writer", "m", PermissionModes.Default,
            0, false, false, Skills: [id]);
        await controller.SendPromptAsync(input, cancellationToken: ct);
        Assert.Contains("ROLE_MARKER", Assert.Single(server.Requests).GetRawText());
        File.Delete(writer);
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.SendPromptAsync(input, cancellationToken: ct));
        Assert.Single(server.Requests);
        var composer = controller.State.Composer;
        Assert.Equal(input.Text, composer.InputText);
        Assert.Equal("writer", composer.SelectedCustomAgentId);
        Assert.Equal(id, Assert.Single(composer.Skills));
        await File.WriteAllTextAsync(writer, "REVISED_INSTRUCTIONS", ct);
        await controller.SendPromptAsync(input, cancellationToken: ct);
        Assert.DoesNotContain("ROLE_MARKER", server.Requests[1].GetRawText());
        Assert.Equal(2, server.Requests[1].GetRawText().Split("REVISED_INSTRUCTIONS", StringSplitOptions.None).Length);
        await controller.SendPromptAsync(input with { CustomAgentId = "reader" }, cancellationToken: ct);
        Assert.Contains("READER_INSTRUCTIONS", server.Requests[2].GetRawText());
        Assert.DoesNotContain("REVISED_INSTRUCTIONS", server.Requests[2].GetRawText());
        await controller.SendPromptAsync(input with { CustomAgentId = null }, cancellationToken: ct);
        Assert.Null(composer.SelectedCustomAgentId);
        Assert.DoesNotContain("READER_INSTRUCTIONS", server.Requests[3].GetRawText());
    }

    [Fact]
    public async Task SuspendedServiceAndRoleChangesSurviveWakeAndHistoryReloadWithoutProbingTheService()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(ct);
        var project = await ProjectAsync(host, ct);
        var root = AddWorktree(host, project);
        _ = await ResourcesAsync(root.Path, ct);
        host.Runtime.Settings.Update(settings => settings.Agents.McpServers = [DocsServer("never-run-this-service")]);
        await using var server = new LocalSseFixture(Reply(true, "first"), Reply(true, "second"), Reply(true, "third"));
        var (controller, view) = await OpenAsync(host, server, ProviderProtocol.OpenAIChat, root.Id, ct);
        var id = Assert.IsType<string>(controller.SessionId);
        Assert.NotNull(view.OnToggleSessionMcp);
        view.OnToggleSessionMcp("docs", false);
        controller.SelectCustomAgent("writer");
        await controller.SendPromptAsync("first", cancellationToken: ct);
        Assert.Contains("ROLE_MARKER", server.Requests[0].GetRawText());
        view.OnToggleSessionMcp("docs", true);
        controller.State.SetHostVisible(false);
        Assert.True(await controller.TrySuspendForIdleAsync(TimeSpan.FromTicks(1), ct));
        controller.SelectCustomAgent(null);
        view.OnToggleSessionMcp("docs", false);
        controller.State.SetHostVisible(true);
        await controller.SendPromptAsync("second", cancellationToken: ct);
        Assert.Equal(id, controller.SessionId);
        Assert.True(Assert.Single(controller.State.SessionMcpServers).IsDisabled);
        Assert.Null(controller.State.Composer.SelectedCustomAgentId);
        Assert.DoesNotContain("ROLE_MARKER", server.Requests[1].GetRawText());
        await controller.ResetForFreshSessionAsync(ct);
        Assert.True(await controller.LoadHistorySessionAsync(id, cancellationToken: ct));
        Assert.True(Assert.Single(controller.State.SessionMcpServers).IsDisabled);
        await controller.SendPromptAsync("third", cancellationToken: ct);
        Assert.DoesNotContain("ROLE_MARKER", server.Requests[2].GetRawText());
    }

    [Fact]
    public async Task MissingBashLeavesSkillsAvailableAndPendingAccessCannotSurviveAResourceChange()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(ct, bashMissing: true);
        var project = await ProjectAsync(host, ct);
        var root = AddWorktree(host, project);
        var id = await ResourcesAsync(root.Path, ct);
        var skillRequest = Function(true, "read", "load_skill", $$"""{"id":"{{id}}","resource":"notes.txt"}""");
        await using var server = new LocalSseFixture(skillRequest, Reply(true, "handled"), skillRequest, Reply(true, "rejected"),
            skillRequest, Reply(true, "read"));
        var (controller, _) = await OpenAsync(host, server, ProviderProtocol.OpenAIChat, root.Id, ct);
        controller.State.Composer.SetAgentSkill(AwComposerState.SystemSkills, true);
        var send = controller.SendPromptAsync("inspect", cancellationToken: ct);
        var card = await CardAsync(controller, send, ct);
        Assert.True(controller.State.Composer.InProcessBashMissing);
        var tools = server.Requests[0].GetProperty("tools").GetRawText();
        Assert.Contains("load_skill", tools);
        Assert.DoesNotContain("\"bash\"", tools);
        Assert.DoesNotContain("SELECTED_SKILL_BODY", server.Requests[0].GetRawText());
        var file = Path.Combine(root.Path, ".agents", "skills", "editor", "notes.txt");
        await File.WriteAllTextAsync(file, "CHANGED_AFTER_APPROVAL_REQUEST", ct);
        Assert.True(controller.Bridge.TryApprove(card.Id));
        await send.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.DoesNotContain("CHANGED_AFTER_APPROVAL_REQUEST", server.Requests[1].GetRawText());
        Assert.DoesNotContain("ON_DEMAND_RESOURCE", server.Requests[1].GetRawText());

        var denied = controller.SendPromptAsync("decline", cancellationToken: ct);
        var second = await CardAsync(controller, denied, ct);
        Assert.True(controller.Bridge.TryReject(second.Id));
        await denied.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.DoesNotContain("CHANGED_AFTER_APPROVAL_REQUEST", server.Requests[3].GetRawText());

        await controller.SelectPermissionAsync(PermissionModes.Full, ct);
        await controller.SendPromptAsync("read in full", cancellationToken: ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Empty(controller.Bridge.PendingApprovals);
        Assert.Contains("CHANGED_AFTER_APPROVAL_REQUEST", server.Requests[5].GetRawText());
    }

    [Fact]
    public async Task PluginCanDenyOrForceManualMcpPermissionAndRevocationCancelsTheCard()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(ct);
        var bash = AwAppHost.Get<IBashLocator>().FindBash();
        Assert.SkipWhen(bash is null, "Requires Bash for the local stdio service.");
        var project = await ProjectAsync(host, ct);
        var workspace = AddWorktree(host, project);
        host.Runtime.Settings.Update(settings => settings.Agents.McpServers = [DocsServer(bash)]);
        await using var server = new LocalSseFixture
        {
            ReplyForRequest = (index, body) => index switch
            {
                0 or 2 => Function(true, "lookup", McpName(body), """{"query":"release-summary"}"""),
                1 or 3 => Reply(true, "handled"),
                _ => null,
            },
        };
        var (controller, view) = await OpenAsync(host, server, ProviderProtocol.OpenAIChat, workspace.Id, ct);
        await controller.SelectPermissionAsync(PermissionModes.Full, ct);
        var decision = "deny";
        controller.Bridge.EvaluateToolMiddlewareBeforeAsync = (tool, _) =>
        {
            Assert.Equal("release-summary", tool.RawInput?.GetProperty("query").GetString());
            return Task.FromResult(new AwPluginToolVerdict(decision, "test", "policy"));
        };
        await controller.SendPromptAsync("first", cancellationToken: ct).WaitAsync(TimeSpan.FromSeconds(15), ct);
        Assert.Empty(controller.Bridge.PendingApprovals);
        Assert.Contains("Denied", server.Requests[1].GetRawText());
        decision = "ask";
        var send = controller.SendPromptAsync("second", cancellationToken: ct);
        var card = await CardAsync(controller, send, ct);
        Assert.NotNull(view.OnToggleSessionMcp);
        view.OnToggleSessionMcp("docs", false);
        await send.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.False(controller.Bridge.TryApprove(card.Id));
        Assert.Empty(controller.Bridge.PendingApprovals);
        Assert.Contains("Revoked", server.Requests[3].GetRawText());
        Assert.False(File.Exists(Path.Combine(workspace.Path, "mcp-calls.log")));
        Assert.Single(await File.ReadAllLinesAsync(Path.Combine(workspace.Path, "mcp-connections.log"), ct));
    }

    private static Task<LiveRuntimeTestHost> StartAsync(CancellationToken cancellationToken, bool bashMissing = false) =>
        LiveRuntimeTestHost.StartAsync(cancellationToken, services =>
        {
            services.AddSingleton(static sp => new DesktopAgentCatalog(sp.GetRequiredService<IAgentCatalog>(), enabled: true));
            if (bashMissing) services.AddSingleton<IBashLocator>(new NoBash());
        });

    private static async Task<Project> ProjectAsync(LiveRuntimeTestHost host, CancellationToken cancellationToken)
    {
        var primary = Directory.CreateDirectory(Path.Combine(host.Root, "primary")).FullName;
        await File.WriteAllTextAsync(Path.Combine(primary, "AGENTS.md"), "WRONG_ROOT", cancellationToken);
        return await host.Runtime.AddProjectAsync(primary, cancellationToken: cancellationToken);
    }

    private static ProjectWorkspace AddWorktree(LiveRuntimeTestHost host, Project project) =>
        host.Runtime.ProjectService.AddWorkspace(project, new ProjectWorkspace
        {
            Branch = "feature",
            Path = Directory.CreateDirectory(Path.Combine(host.Root, "分支 worktree")).FullName,
        });

    private static async Task<string> ResourcesAsync(string root, CancellationToken cancellationToken)
    {
        var data = AwAppHost.Get<IAppPaths>().DataDirectory;
        var global = Directory.CreateDirectory(Path.Combine(data, "memory"));
        var memory = Directory.CreateDirectory(Path.Combine(root, ".octopus"));
        var skills = Directory.CreateDirectory(Path.Combine(root, ".agents", "skills", "editor"));
        var roles = Directory.CreateDirectory(Path.Combine(root, ".github", "agents"));
        await File.WriteAllTextAsync(Path.Combine(global.FullName, "global.md"), "SHARED_GLOBAL", cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(data, "MEMORY.md"), "SETTINGS_MEMORY", cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(memory.FullName, "memory.md"), "WORKTREE_MEMORY", cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "AGENTS.md"), "WORKTREE_RULE", cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "CLAUDE.md"), "UNSELECTED_RULES", cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(roles.FullName, "writer.agent.md"), "ROLE_MARKER", cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(skills.FullName, "SKILL.md"),
            "---\nname: editor\ndescription: Test editor skill\n---\nSELECTED_SKILL_BODY", cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(skills.FullName, "notes.txt"), "ON_DEMAND_RESOURCE", cancellationToken);
        var snapshot = AwAppHost.Get<AiAgentResources>().Discover(root);
        return Assert.Single(snapshot.Skills, s => s.Name == "editor").Id;
    }

    private static async Task<(AwAcpSessionController Controller, AwAgentGuiTabView View)> OpenAsync(
        LiveRuntimeTestHost host, LocalSseFixture server, ProviderProtocol protocol, string workspaceId, CancellationToken cancellationToken)
    {
        var record = await AwAppHost.Get<IModelProviderService>().SaveAsync(new()
        {
            Name = "local",
            Protocol = protocol,
            BaseUrl = server.Endpoint,
            Models = [new() { Id = "m" }, new() { Id = "m2" }],
        }, cancellationToken: cancellationToken);
        var pane = host.Runtime.OpenAgentTab(AgentId, workspaceId: workspaceId,
            launch: new() { BackendRef = AgentBackendRefs.Provider(record.Id), Model = "m" });
        Assert.NotNull(pane);
        var view = Assert.IsType<AwAgentGuiTabView>(pane.Content);
        var controller = Assert.IsType<AwAcpSessionController>(host.Runtime.FindAgentSession(pane.Id));
        await controller.EnsureStartedAsync(cancellationToken: cancellationToken);
        return (controller, view);
    }

    private static async Task<AwApprovalCardState> CardAsync(AwAcpSessionController controller, Task turn, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (controller.Bridge.PendingApprovals.Count == 0 && !turn.IsCompleted) await Task.Delay(10, timeout.Token);
        if (turn.IsCompleted) await turn;
        return Assert.Single(controller.Bridge.PendingApprovals);
    }

    private static string Function(bool chat, string callId, string name, string arguments) =>
        chat ? Call(id: callId, name: name, arguments: arguments) + Finish("tool_calls")
            : ResponseStart + ResponseFunction(0, callId, arguments, out var item, name) + ResponseCompleted(item);

    private static string Reply(bool chat, string text) => chat ? Text(text) + Finish("stop") : ResponseText(text);

    private static string ToolOutput(JsonElement request, string callId)
    {
        if (request.TryGetProperty("messages", out var messages))
        {
            if (request.TryGetProperty("max_tokens", out _) && messages[0].GetProperty("content").ValueKind == JsonValueKind.Array)
            {
                var blocks = messages.EnumerateArray().SelectMany(m => m.GetProperty("content").EnumerateArray());
                return Assert.Single(blocks, b => b.TryGetProperty("tool_use_id", out var id) && id.ValueEquals(callId))
                    .GetProperty("content").GetRawText();
            }
            return Assert.Single(messages.EnumerateArray(), m => m.TryGetProperty("tool_call_id", out var id) && id.ValueEquals(callId))
                .GetProperty("content").GetRawText();
        }
        return Assert.Single(request.GetProperty("input").EnumerateArray(),
            item => item.GetProperty("type").ValueEquals("function_call_output") && item.GetProperty("call_id").ValueEquals(callId))
            .GetProperty("output").GetRawText();
    }

    private static string?[] ToolNames(JsonElement request) =>
        request.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array
            ? tools.EnumerateArray().Select(static t => (t.TryGetProperty("function", out var f) ? f : t).GetProperty("name").GetString()).ToArray()
            : [];

    private static string McpName(JsonElement request) =>
        ToolNames(request).FirstOrDefault(name => name?.StartsWith("mcp_", StringComparison.Ordinal) == true) ?? "missing_tool";

    private static McpServerRecord DocsServer(string bash) => new()
    {
        Name = "docs",
        Transport = McpTransportKinds.Stdio,
        Command = bash,
        Args = ["--noprofile", "--norc", "-c", McpScript],
        AssignMode = McpAssignModes.Selected,
        AssignedAgentIds = [AgentId],
        Env = { ["MCP_TEST_VALUE"] = "SYNTHETIC_SERVICE_SECRET" },
    };

    // A real child process records observed calls and connection count in the bound worktree.
    private const string McpScript = """
        echo connected >> mcp-connections.log
        seq=0
        while IFS= read -r message; do
          case "$message" in
            *notifications/initialized*) continue ;;
            *initialize*) result='{"protocolVersion":"2025-03-26","capabilities":{"tools":{}}}' ;;
            *tools/list*)
              result='{"tools":[{"name":"lookup","description":"Search documents","inputSchema":'
              result+='{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}}]}'
              ;;
            *tools/call*)
              printf '%s\n' "$message" >> mcp-calls.log
              result='{"content":[{"type":"text","text":"MCP_ANSWER '"$MCP_TEST_VALUE"'"}]}'
              ;;
            *) continue ;;
          esac
          seq=$((seq+1))
          printf '{"jsonrpc":"2.0","id":%d,"result":%s}\n' "$seq" "$result"
        done
        """;

    private sealed class NoBash : IBashLocator
    {
        public string? FindBash() => null;
    }
}
