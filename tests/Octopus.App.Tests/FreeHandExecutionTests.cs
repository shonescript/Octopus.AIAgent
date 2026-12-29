using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.InProcess;
using Octopus.App.AgentGui.Live;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Plugins.Live;
using Octopus.Core.Agents;
using Octopus.FreeHand;
using Octopus.FreeHand.Shell;
using Octopus.FreeHand.Tests;
using Octopus.Platform;
using Xunit;
using static Octopus.FreeHand.Tests.LocalSseFixture;

namespace Octopus.App.Tests;

public sealed partial class FreeHandExecutionTests
{
    [Fact]
    public async Task A_missing_shell_keeps_text_working_and_the_next_turn_probes_again()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = Responses(ResponseText("text only"), ResponseCall("one", "echo ready"), ResponseText("done"));
        var shell = new RecordingShell { Available = false };
        using var host = await StartAsync(shell, ct);
        var controller = await OpenAsync(host, server, ct);
        await controller.SelectPermissionAsync(PermissionModes.Full, ct);
        await controller.SendPromptAsync("first", cancellationToken: ct);
        var first = Assert.Single(server.Requests);
        Assert.True(controller.State.Composer.InProcessBashMissing);
        Assert.Equal("bash", Assert.Single(controller.State.Composer.SelectedBuiltInTools));
        Assert.Empty(DeclaredTools(first));
        Assert.Empty(shell.Calls);

        shell.Available = true;
        await controller.SendPromptAsync("second", cancellationToken: ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.False(controller.State.Composer.InProcessBashMissing);
        Assert.Equal("bash", Assert.Single(DeclaredTools(server.Requests[1])));
        Assert.Equal("one", Assert.Single(shell.Calls).CallId);
        Assert.Contains("SHELL_OUTPUT", server.Requests[2].GetRawText());
    }

    [Fact]
    public async Task Read_file_uses_the_submitted_selection_and_history_survives_deselecting_all_tools()
    {
        var ct = TestContext.Current.CancellationToken;
        var request = ResponseStart
            + ResponseFunction(0, "inspect", """{"path":"notes.txt"}""", out var item, "read_file")
            + ResponseCompleted(item);
        await using var server = Responses(request, ResponseText("done"), ResponseText("remembered"));
        var shell = new RecordingShell();
        using var host = await StartAsync(shell, ct);
        var controller = await OpenAsync(host, server, ct);
        var composer = controller.State.Composer;
        composer.SetBuiltInTool("bash", false);
        composer.SetBuiltInTool("read_file", true);
        await File.WriteAllTextAsync(Path.Combine(host.Root, "project", "notes.txt"), "APPROVED_FILE_CONTENT", ct);
        var turn = controller.SendPromptAsync("inspect my notes", cancellationToken: ct);
        var card = await WaitForCardAsync(controller.Bridge, turn, ct);
        Assert.Equal("read_file", card.ToolName);
        Assert.Contains("notes.txt", card.ToolArguments, StringComparison.Ordinal);
        Assert.DoesNotContain("APPROVED_FILE_CONTENT", Assert.Single(server.Requests).GetRawText(), StringComparison.Ordinal);

        composer.SetBuiltInTool("read_file", false);
        Assert.True(controller.Bridge.TryApprove(card.Id));
        await turn.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.All(server.Requests, body => Assert.Equal("read_file", Assert.Single(DeclaredTools(body))));
        Assert.Contains("APPROVED_FILE_CONTENT", server.Requests[1].GetRawText(), StringComparison.Ordinal);

        await controller.SendPromptAsync("recall my notes", cancellationToken: ct);
        var next = server.Requests[2];
        Assert.Empty(DeclaredTools(next));
        Assert.Contains("APPROVED_FILE_CONTENT", next.GetProperty("input").GetRawText(), StringComparison.Ordinal);
        Assert.Empty(shell.Calls);
        Assert.True(Has(Assert.Single(Approvals(host), e => Has(e, "kind", "started")), "toolName", "read_file"));
    }

    [Fact]
    public async Task Unselected_Bash_rejects_the_whole_batch_even_with_full_access()
    {
        var ct = TestContext.Current.CancellationToken;
        var request = ResponseStart
            + ResponseFunction(0, "create", """{"path":"draft.txt","content":"draft"}""", out var first, "write_file")
            + ResponseFunction(1, "shell", """{"command":"echo unexpected"}""", out var second)
            + ResponseCompleted(first, second);
        await using var server = Responses(request);
        var shell = new RecordingShell();
        using var host = await StartAsync(shell, ct);
        var controller = await OpenAsync(host, server, ct);
        controller.State.Composer.SetBuiltInTool("bash", false);
        controller.State.Composer.SetBuiltInTool("write_file", true);
        await controller.SelectPermissionAsync(PermissionModes.Full, ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.SendPromptAsync("check", cancellationToken: ct));
        Assert.Equal("write_file", Assert.Single(DeclaredTools(Assert.Single(server.Requests))));
        Assert.Empty(shell.Calls);
        Assert.Empty(Approvals(host));
        Assert.False(File.Exists(Path.Combine(host.Root, "project", "draft.txt")));
    }

    [Fact]
    public async Task Office_requires_approval_without_Bash_and_records_only_the_approved_creation()
    {
        var ct = TestContext.Current.CancellationToken;
        const string rejected = """{"command":"office create denied.docx"}""";
        const string accepted = """{"command":"office create report.docx"}""";
        var batch = ResponseStart
            + ResponseFunction(0, "reject", rejected, out var first, "office")
            + ResponseFunction(1, "approve", accepted, out var second, "office")
            + ResponseCompleted(first, second);
        await using var server = Responses(batch, ResponseText("done"));
        var shell = new RecordingShell { Available = false };
        using var host = await StartAsync(shell, ct);
        var controller = await OpenAsync(host, server, ct);
        controller.State.Composer.SetBuiltInTool("office", true);
        var denied = Path.Combine(host.Root, "project", "denied.docx");
        var report = Path.Combine(host.Root, "project", "report.docx");
        var turn = controller.SendPromptAsync("create documents", cancellationToken: ct);
        var card = await WaitForCardAsync(controller.Bridge, turn, ct);
        Assert.Equal("office", card.ToolName);
        Assert.Equal("office create denied.docx", card.ToolArguments);
        Assert.False(File.Exists(denied));
        Assert.True(controller.Bridge.TryReject(card.Id));
        var approved = await WaitForCardAsync(controller.Bridge, turn, ct);
        Assert.NotEqual(card.Id, approved.Id);
        Assert.Equal("office create report.docx", approved.ToolArguments);
        Assert.False(File.Exists(report));
        Assert.True(controller.Bridge.TryApprove(approved.Id));
        await turn.WaitAsync(TimeSpan.FromSeconds(30), ct);
        Assert.False(File.Exists(denied));
        using var document = ZipFile.OpenRead(report);
        Assert.NotNull(document.GetEntry("word/document.xml"));
        Assert.Empty(shell.Calls);
        Assert.Contains("Denied", server.Requests[1].GetRawText(), StringComparison.Ordinal);
        Assert.Contains("Completed", server.Requests[1].GetRawText(), StringComparison.Ordinal);
        var audit = Approvals(host);
        Assert.All(audit, entry =>
        {
            Assert.True(Has(entry, "toolName", "office"));
            Assert.True(Has(entry, "toolSource", "Octopus"));
            Assert.False(string.IsNullOrWhiteSpace(entry.GetProperty("argumentsHash").GetString()));
            Assert.False(entry.TryGetProperty("arguments", out _));
        });
        Assert.Contains(audit, e => Has(e, "callId", "reject") && Has(e, "status", "Denied"));
        Assert.True(Has(Assert.Single(audit, e => Has(e, "kind", "started")), "callId", "approve"));
        Assert.Contains(audit, e => Has(e, "kind", "finished") && Has(e, "status", "Completed"));
    }

    [Fact]
    public async Task Failure_to_persist_the_decision_prevents_execution()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = Responses(ResponseCall("one", "echo blocked"));
        var shell = new RecordingShell();
        using var host = await StartAsync(shell, ct);
        var controller = await OpenAsync(host, server, ct);
        var turn = controller.SendPromptAsync("check", cancellationToken: ct);
        var card = await WaitForCardAsync(controller.Bridge, turn, ct);
        var file = Assert.Single(Directory.GetFiles(host.Root, "decisions.jsonl", SearchOption.AllDirectories));
        Assert.Single(Approvals(host));
        await File.AppendAllTextAsync(file, "changed while waiting", ct);
        Assert.True(controller.Bridge.TryApprove(card.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => turn.WaitAsync(TimeSpan.FromSeconds(10), ct));
        Assert.Empty(shell.Calls);
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData(ProviderProtocol.OpenAIResponses)]
    [InlineData(ProviderProtocol.OpenAIChat)]
    public async Task Full_never_runs_a_background_call_from_a_truncated_stream(ProviderProtocol protocol)
    {
        var ct = TestContext.Current.CancellationToken;
        const string arguments = """{"command":"echo blocked","background":true}""";
        await using var server = protocol == ProviderProtocol.OpenAIChat
            ? new LocalSseFixture(Call(arguments: arguments) + Delta("{}", "\"tool_calls\""))
            : Responses(ResponseStart + ResponseFunction(0, "one", arguments, out _));
        var shell = new RecordingShell();
        using var host = await StartAsync(shell, ct);
        var controller = await OpenAsync(host, server, protocol, ct);
        await controller.SelectPermissionAsync(PermissionModes.Full, ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.SendPromptAsync("check", cancellationToken: ct));
        Assert.Empty(shell.Calls);
        Assert.Empty(Approvals(host));
        Assert.Empty(controller.Bridge.PendingApprovals);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Ask_requires_a_new_card_per_call_and_stopping_does_not_resume_the_model()
    {
        var ct = TestContext.Current.CancellationToken;
        var batch = ResponseStart
            + ResponseFunction(0, "one", """{"command":"echo first"}""", out var first)
            + ResponseFunction(1, "two", """{"command":"echo second"}""", out var second)
            + ResponseCompleted(first, second);
        await using var server = Responses(batch, ResponseText("done"), ResponseCall("one", "echo third"));
        var shell = new RecordingShell();
        using var host = await StartAsync(shell, ct);
        var controller = await OpenAsync(host, server, ct);
        var bridge = controller.Bridge;
        var turn = controller.SendPromptAsync("batch", cancellationToken: ct);
        var firstCard = await WaitForCardAsync(bridge, turn, ct);
        Assert.Equal("echo first", firstCard.ToolArguments);
        Assert.Empty(controller.State.Messages.SelectMany(static message => message.ToolCalls));
        host.Runtime.HandleCollabApprovalDecision(new(firstCard.Id, "Bash", "freehand", ""), approve: true);
        Assert.False(firstCard.IsResolved);
        await controller.SelectPermissionAsync(PermissionModes.Full, ct);
        Assert.False(firstCard.IsResolved);
        Assert.Empty(shell.Calls);
        await controller.SelectPermissionAsync(PermissionModes.Default, ct);
        Assert.True(bridge.TryReject(firstCard.Id));

        var secondCard = await WaitForCardAsync(bridge, turn, ct);
        Assert.Equal("echo second", secondCard.ToolArguments);
        Assert.NotEqual(firstCard.Id, secondCard.Id);
        Assert.False(bridge.TryApprove(firstCard.Id));
        Assert.Empty(shell.Calls);
        Assert.True(bridge.TryApprove(secondCard.Id));
        await turn.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal("two", Assert.Single(shell.Calls).CallId);
        Assert.Contains("Denied", server.Requests[1].GetRawText());
        Assert.Contains("SHELL_OUTPUT", server.Requests[1].GetRawText());

        var cancelled = controller.SendPromptAsync("stop", cancellationToken: ct);
        var thirdCard = await WaitForCardAsync(bridge, cancelled, ct);
        Assert.NotEqual(firstCard.Id, thirdCard.Id);
        await controller.CancelTurnAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.False(bridge.TryApprove(thirdCard.Id));
        Assert.Empty(bridge.PendingApprovals);
        Assert.Single(shell.Calls);
        Assert.Equal(3, server.Requests.Count);
        var decisions = Approvals(host);
        Assert.Contains(decisions, e => Has(e, "callId", "one") && Has(e, "source", "User") && Has(e, "status", "Denied"));
        Assert.Contains(decisions, e => Has(e, "callId", "one") && Has(e, "source", "Cancelled"));
        var events = File.ReadLines(Assert.Single(Directory.GetFiles(host.Root, "events.jsonl", SearchOption.AllDirectories)))
            .Select(static line => JsonElement.Parse(line)).Where(e => Has(e, "kind", "tool") && Has(e, "callId", "one")
                && !Has(e, "status", "Pending")).ToArray();
        Assert.Equal(2, events.Length);
        Assert.All(events, evt => Assert.Contains(decisions, decision =>
            Has(decision, "kind", "decision") && Has(decision, "requestId", evt.GetProperty("requestId").GetString() ?? "")));
    }

    [Fact]
    public async Task Revoking_full_while_middleware_is_running_requires_a_new_manual_decision()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = Responses(ResponseCall("one", "echo gated"), ResponseText("done"));
        var shell = new RecordingShell();
        using var host = await StartAsync(shell, ct);
        var controller = await OpenAsync(host, server, ct);
        await controller.SelectPermissionAsync("bypassPermissions", ct);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<AwPluginToolVerdict>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Bridge.EvaluateToolMiddlewareBeforeAsync = (tool, token) =>
        {
            Assert.Equal("echo gated", tool.RawInput?.GetProperty("command").GetString());
            Assert.Equal(120, tool.RawInput?.GetProperty("timeout_s").GetInt32());
            Assert.False(tool.RawInput?.GetProperty("background").GetBoolean());
            entered.TrySetResult();
            return release.Task.WaitAsync(token);
        };

        var turn = controller.SendPromptAsync("check", cancellationToken: ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        controller.State.Composer.SelectPermission("default");
        release.SetResult(AwPluginToolVerdict.None);
        var card = await WaitForCardAsync(controller.Bridge, turn, ct);
        Assert.Empty(shell.Calls);
        Assert.True(controller.Bridge.TryReject(card.Id));
        await turn.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Empty(shell.Calls);
        Assert.Contains("Denied", server.Requests[1].GetRawText());
    }

    [Theory]
    [InlineData(ProviderProtocol.OpenAIResponses)]
    [InlineData(ProviderProtocol.OpenAIChat)]
    public async Task Full_persists_approval_before_execution_and_reopening_preserves_history_without_restoring_deleted_context(
        ProviderProtocol protocol)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = protocol == ProviderProtocol.OpenAIChat
            ? new LocalSseFixture(Text("OLD_REPLY") + Finish("stop"), Call(id: "compact", arguments: """{"command":"edit context"}""")
                + Finish("tool_calls"), Text("NEW_REPLY") + Finish("stop"), Text("RESUMED_REPLY") + Finish("stop"))
            : Responses(ResponseText("OLD_REPLY"), ResponseCall("compact", "edit context"), ResponseText("NEW_REPLY"), ResponseText("RESUMED_REPLY"));
        var shell = new RecordingShell();
        using var host = await StartAsync(shell, ct);
        var controller = await OpenAsync(host, server, protocol, ct);
        var id = controller.SessionId;
        Assert.NotNull(id);
        var path = Path.Combine(host.Root, "example.txt");
        await controller.SendPromptAsync("OLD_PROMPT", [new("file", "example.txt", path)], cancellationToken: ct);
        await controller.SelectPermissionAsync(PermissionModes.Full, ct);
        shell.OnStart = () =>
        {
            Assert.Contains(Approvals(host), e => Has(e, "source", "Full") && Has(e, "status", "Allowed"));
            var transcript = Assert.Single(Directory.GetFiles(host.Root, "transcript.json", SearchOption.AllDirectories));
            var document = JsonNode.Parse(File.ReadAllText(transcript));
            Assert.NotNull(document);
            var items = Assert.IsType<JsonArray>(document["items"]);
            Assert.Equal(3, items.Count);
            items.RemoveAt(0);
            items.RemoveAt(0);
            File.WriteAllText(transcript, document.ToJsonString());
        };
        await controller.SendPromptAsync("NEW_PROMPT", cancellationToken: ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal("compact", Assert.Single(shell.Calls).CallId);
        Assert.Empty(controller.Bridge.PendingApprovals);
        Assert.DoesNotContain(controller.State.Messages, static m => m.Kind == AwTimelineItemKind.Approval);
        Assert.DoesNotContain("OLD_", server.Requests[2].GetRawText());
        var decisions = Approvals(host);
        Assert.Contains(decisions, e => Has(e, "callId", "compact") && Has(e, "status", "Completed"));
        var history = Assert.Single(Directory.GetFiles(host.Root, "events.jsonl", SearchOption.AllDirectories));
        Assert.Contains("OLD_PROMPT", await File.ReadAllTextAsync(history, ct));

        await controller.ResetForFreshSessionAsync(ct);
        Assert.NotNull(controller.SessionId);
        Assert.NotEqual(id, controller.SessionId);
        var page = await controller.ListHistoryPageAsync(null, static _ => true, null, null, ct);
        Assert.Contains(page.Sessions, session => session.SessionId == id);
        var hooks = 0;
        controller.Bridge.OnToolMiddlewareAfter = (_, _, _, _, _) => hooks++;
        Assert.True(await controller.LoadHistorySessionAsync(id, cancellationToken: ct));
        Assert.Equal(0, hooks);
        Assert.Equal(id, controller.SessionId);
        Assert.Empty(controller.Bridge.PendingApprovals);
        var old = Assert.Single(controller.State.Messages, static m => m.VisibleUserText == "OLD_PROMPT");
        var firstRecord = JsonElement.Parse(File.ReadLines(history).First());
        Assert.Equal(firstRecord.GetProperty("timestamp").GetDateTimeOffset(), old.TimestampUtc);
        Assert.Equal(path, Assert.Single(old.Attachments).FullPath);
        Assert.Equal(57, controller.State.SessionTotalTokens);
        var tool = Assert.Single(controller.State.Messages.SelectMany(static m => m.ToolCalls));
        Assert.Contains("SHELL_OUTPUT", tool.TerminalOutput);
        Assert.Equal(0, tool.ExitCode);
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.PermissionFull), tool.Title);
        Assert.Single(shell.Calls);
        Assert.Equal(3, server.Requests.Count);
        await controller.SendPromptAsync("resume", cancellationToken: ct);
        Assert.Single(shell.Calls);
        var resumed = server.Requests[3].GetRawText();
        Assert.DoesNotContain("OLD_", resumed);
        Assert.Contains("NEW_PROMPT", resumed);
        Assert.Contains("NEW_REPLY", resumed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Damaged_context_preserves_history_and_requires_explicit_restoration_from_a_valid_backup(bool validBackup)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = Responses(ResponseText("SAVED_REPLY"), ResponseText("CONTINUED_REPLY"));
        var shell = new RecordingShell();
        using var host = await StartAsync(shell, ct);
        var controller = await OpenAsync(host, server, ct);
        var id = controller.SessionId;
        Assert.NotNull(id);
        await controller.SendPromptAsync("SAVED_PROMPT", cancellationToken: ct);
        var transcript = Assert.Single(Directory.GetFiles(host.Root, "transcript.json", SearchOption.AllDirectories));
        var backup = Assert.Single(Directory.GetFiles(host.Root, "last-good.json", SearchOption.AllDirectories));
        await controller.ResetForFreshSessionAsync(ct);
        await File.WriteAllTextAsync(transcript, "{broken", ct);
        if (!validBackup) await File.WriteAllTextAsync(backup, "{bad backup", ct);

        Assert.True(await controller.LoadHistorySessionAsync(id, cancellationToken: ct));
        var state = controller.State;
        state.Composer.InputText = "CONTINUE";
        Assert.True(state.Composer.InProcessReadOnly);
        Assert.False(state.Composer.CanSend);
        Assert.NotNull(state.Composer.RestoreInProcessBackup);
        Assert.Single(state.Messages, static m => m.VisibleUserText == "SAVED_PROMPT");
        Assert.Contains(state.Messages, static m => m.Kind == AwTimelineItemKind.Assistant && m.MarkdownText == "SAVED_REPLY");
        Assert.Equal("{broken", await File.ReadAllTextAsync(transcript, ct));

        await Task.WhenAll(controller.RestoreInProcessBackupAsync(ct), controller.RestoreInProcessBackupAsync(ct));
        Assert.Equal(id, controller.SessionId);
        Assert.Single(server.Requests);
        Assert.Empty(shell.Calls);
        Assert.Single(state.Messages, static m => m.VisibleUserText == "SAVED_PROMPT");
        if (!validBackup)
        {
            Assert.True(state.Composer.InProcessReadOnly);
            Assert.False(state.Composer.CanSend);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.FreeHandRestoreFailed), state.ErrorBanner);
            Assert.Equal("{broken", await File.ReadAllTextAsync(transcript, ct));
            return;
        }

        Assert.False(state.Composer.InProcessReadOnly);
        Assert.True(state.Composer.CanSend);
        Assert.Null(state.ErrorBanner);
        await controller.SendPromptAsync(state.Composer.InputText, cancellationToken: ct);
        Assert.Equal(2, server.Requests.Count);
        var resumed = server.Requests[1].GetRawText();
        Assert.Contains("SAVED_PROMPT", resumed);
        Assert.Contains("SAVED_REPLY", resumed);
        Assert.Contains("CONTINUE", resumed);
        Assert.Single(state.Messages, static m => m.VisibleUserText == "SAVED_PROMPT");
        Assert.Contains(state.Messages, static m => m.Kind == AwTimelineItemKind.Assistant && m.MarkdownText == "CONTINUED_REPLY");
    }

    [Fact]
    public async Task Deleting_the_active_context_never_restarts_silently_or_sends_the_failed_prompt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = Responses(ResponseText("saved"), ResponseText("new reply"));
        using var host = await StartAsync(new RecordingShell(), ct);
        var controller = await OpenAsync(host, server, ct);
        await controller.SendPromptAsync("saved question", cancellationToken: ct);
        var transcript = Assert.Single(Directory.GetFiles(host.Root, "transcript.json", SearchOption.AllDirectories));
        File.Delete(transcript);
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.SendPromptAsync("lost question", cancellationToken: ct));
        Assert.True(controller.State.Composer.InProcessReadOnly);
        Assert.False(controller.CanSuspendForIdle());
        Assert.Single(server.Requests);
        await controller.RestoreInProcessBackupAsync(ct);
        Assert.False(controller.State.Composer.InProcessReadOnly);
        await controller.SendPromptAsync("later", cancellationToken: ct);
        Assert.Contains("saved question", server.Requests[1].GetRawText());
        Assert.DoesNotContain("lost question", server.Requests[1].GetRawText());
    }

    private static LocalSseFixture Responses(params string[] replies) => new(replies) { RequestPath = "/v1/responses" };

    private static IEnumerable<string?> DeclaredTools(JsonElement body) =>
        body.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array
            ? tools.EnumerateArray().Select(static tool => tool.GetProperty("name").GetString()) : [];

    private static async Task<LiveRuntimeTestHost> StartAsync(RecordingShell shell, CancellationToken cancellationToken)
    {
        var host = await LiveRuntimeTestHost.StartAsync(cancellationToken, services =>
        {
            services.AddSingleton(static sp => new DesktopAgentCatalog(sp.GetRequiredService<IAgentCatalog>(), enabled: true));
            services.AddSingleton<IBashLocator>(shell);
            services.AddSingleton<IFreeHandShell>(shell);
        });
        shell.Executable = Path.Combine(host.Root, "test-bash");
        await File.WriteAllTextAsync(shell.Executable, "", cancellationToken);
        return host;
    }

    private static Task<AwAcpSessionController> OpenAsync(
        LiveRuntimeTestHost host, LocalSseFixture server, CancellationToken cancellationToken) =>
        OpenAsync(host, server, ProviderProtocol.OpenAIResponses, cancellationToken);

    private static async Task<AwAcpSessionController> OpenAsync(
        LiveRuntimeTestHost host, LocalSseFixture server, ProviderProtocol protocol, CancellationToken cancellationToken)
    {
        var runtime = host.Runtime;
        var directory = Directory.CreateDirectory(Path.Combine(host.Root, "project")).FullName;
        await runtime.AddProjectAsync(directory, cancellationToken: cancellationToken);
        var provider = await AwAppHost.Get<IModelProviderService>().SaveAsync(new()
        {
            Name = "local",
            Protocol = protocol,
            BaseUrl = server.Endpoint,
            Models = [new() { Id = "m" }],
        }, cancellationToken: cancellationToken);
        var pane = runtime.OpenAgentTab("freehand", launch: new() { Model = "m", BackendRef = AgentBackendRefs.Provider(provider.Id) });
        Assert.NotNull(pane);
        var controller = Assert.IsType<AwAcpSessionController>(runtime.FindAgentSession(pane.Id));
        await controller.EnsureStartedAsync(cancellationToken: cancellationToken);
        return controller;
    }

    private static async Task<AwApprovalCardState> WaitForCardAsync(
        AwAgentTurnBridge bridge, Task turn, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (bridge.PendingApprovals.Count == 0 && !turn.IsCompleted) await Task.Delay(10, timeout.Token);
        if (turn.IsCompleted) await turn;
        return Assert.Single(bridge.PendingApprovals);
    }

    private static JsonElement[] Approvals(LiveRuntimeTestHost host)
    {
        var path = Assert.Single(Directory.GetFiles(host.Root, "decisions.jsonl", SearchOption.AllDirectories));
        return File.ReadLines(path).Select(static line => JsonElement.Parse(line)).ToArray();
    }

    private static bool Has(JsonElement record, string key, string value) =>
        record.TryGetProperty(key, out var property) && property.GetString() == value;

    private sealed class RecordingShell : IBashLocator, IFreeHandShell
    {
        internal List<BashRequest> Calls { get; } = [];
        internal Action? OnStart { get; set; }
        internal Func<BashRequest, CancellationToken, Task<BashResult>>? ExecuteAsync { get; init; }
        internal bool Available { get; set; } = true;
        internal string? Executable { get; set; }

        public string? FindBash() => Available ? Executable : null;

        public Task<BashResult> RunAsync(string executable, string workingDirectory, BashRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(FindBash(), executable);
            Assert.Equal("project", Path.GetFileName(workingDirectory));
            OnStart?.Invoke();
            Calls.Add(request);
            if (ExecuteAsync is not null) return ExecuteAsync(request, cancellationToken);
            return Task.FromResult(new BashResult(BashStatus.Completed, 0, "SHELL_OUTPUT", false));
        }
    }
}
