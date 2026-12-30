using System.Text.Json;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.InProcess;
using Octopus.App.AgentGui.Live;
using Octopus.App.Collab;
using Octopus.App.Localization;
using Octopus.Core.Agents;
using Octopus.FreeHand;
using Octopus.InProcessAgents;
using Xunit;

namespace Octopus.App.Tests;

public sealed class FreeHandSessionTests
{
    [Fact]
    public async Task Responses_turn_submits_once_streams_text_around_a_denied_tool_and_reports_usage_once()
    {
        var ct = TestContext.Current.CancellationToken;
        using var app = AwTestApp.Fresh();
        var fixture = new ModelFixture();
        await using var session = fixture.CreateSession(app.Paths.Root);
        await using var transport = new AwAcpAgentTransport((_, _, _) => Task.FromResult<IAcpSession>(session));
        var events = new List<AcpRuntimeEvent>();
        transport.EventReceived += events.Add;
        var request = new AwAgentTransportStartRequest("freehand", app.Paths.Root);
        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.StartAsync(request, new AcpSessionCallbacks(), ct));
        Assert.False(session.IsConnected);
        var start = await transport.StartAsync(request with { InProcess = new("local", null, "tab") }, new AcpSessionCallbacks(), ct);

        Assert.Equal("new", start.Kind);
        Assert.StartsWith("fh-", start.SessionId, StringComparison.Ordinal);
        Assert.True(Guid.TryParseExact(start.SessionId[3..], "N", out _));
        Assert.True(session.Initialized.AgentCapabilities.LoadSession);
        Assert.True(session.Initialized.AgentCapabilities.SessionCapabilities.SupportsList);
        Assert.Null(transport.LaunchEnvironment);
        Assert.Empty(events);

        var accepted = 0;
        var result = await transport.PromptAsync("测试", onPromptWritten: () => accepted++, cancellationToken: ct);
        Assert.Equal(1, fixture.SecretReads);
        Assert.Equal(1, accepted);
        Assert.NotNull(result.Usage);
        Assert.Equal(13, result.Usage.TotalTokens);
        Assert.Equal(4, result.Usage.CachedReadTokens);
        var turn = Assert.Single(fixture.Turns);
        Assert.Equal("测试", turn.WirePrompt);
        Assert.Equal(FreeHandProtocol.Responses, turn.Protocol);
        Assert.Equal(app.Paths.Root, turn.WorkingDirectory);
        Assert.Equal(Path.Combine(app.Paths.Root, start.SessionId), turn.ContextDirectory);
        Assert.False(turn.SimulateBash);
        Assert.False(turn.BashAvailable);
        Assert.False(turn.OfficeAvailable);
        Assert.Equal("end_turn", result.StopReason);
        Assert.False(session.IsAwaitingIdle);
        Assert.All(events, e =>
        {
            Assert.Equal(start.SessionId, e.SessionId);
            Assert.False(e.IsReplay);
        });
        Assert.Equal(4, events.Count);
        var first = Assert.IsType<AcpTextDeltaEvent>(events[0]);
        var pending = Assert.IsType<AcpToolCallEvent>(events[1]);
        var done = Assert.IsType<AcpToolCallEvent>(events[2]);
        var last = Assert.IsType<AcpTextDeltaEvent>(events[3]);
        Assert.Equal("前", first.Text);
        Assert.NotEqual(first.MessageId, last.MessageId);
        Assert.Equal("bash", pending.Update.Name);
        Assert.Equal("pending", pending.Update.Status);
        Assert.Equal(pending.Update.ToolCallId, done.Update.ToolCallId);
        Assert.Equal("failed", done.Update.Status);
        Assert.Null(done.Update.ExitCode);
        Assert.Null(done.Update.Stdout);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.FreeHandBashDenied), done.Update.Stderr);
        Assert.Equal("后", last.Text);
        Assert.False(session.ProcessExited.IsCompleted);
        await session.CloseSessionAsync(ct);
        await session.CloseSessionAsync(ct);
        Assert.True(session.ProcessExited.IsCompletedSuccessfully);
        Assert.False(session.IsConnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FreeHand_host_rejects_unselected_tools_lookalikes_and_unregistered_extensions_before_approval(bool selectAiTools)
    {
        var ct = TestContext.Current.CancellationToken;
        using var app = AwTestApp.Fresh();
        var binding = new InProcessBinding("local", null, "tab") { BackendRef = "provider:p" };
        binding.Approval.DecideAsync = static (_, _, _) => throw new InvalidOperationException("Unexpected approval request.");
        var fixture = new ModelFixture
        {
            InvokeToolsAsync = async (turn, host, token) =>
            {
                Assert.False(turn.OfficeAvailable);
                Assert.DoesNotContain(JavaScriptTool.Name, turn.LocalTools);
                var script = JsonElement.Parse("""{"code":"1+1"}""");
                await Assert.ThrowsAsync<NotSupportedException>(() =>
                    host.InvokeToolAsync(new(turn.TurnId, "script", JavaScriptTool.Declaration, script), token));
                var arguments = JsonElement.Parse("""{"command":"office create unexpected.docx"}""");
                await Assert.ThrowsAsync<NotSupportedException>(() =>
                    host.InvokeToolAsync(new(turn.TurnId, "disabled", OfficeTool.Declaration, arguments), token));
                var copy = OfficeTool.Declaration with { };
                await Assert.ThrowsAsync<NotSupportedException>(() =>
                    host.InvokeToolAsync(new(turn.TurnId, "copy", copy, arguments), token));
                await Assert.ThrowsAsync<NotSupportedException>(() =>
                    host.InvokeToolAsync(new(turn.TurnId, "other", copy with { Name = "other" }, arguments), token));
            },
        };
        await using var session = fixture.CreateSession(app.Paths.Root, binding);
        await session.StartAsync(app.Paths.Root, cancellationToken: ct);
        var submission = InProcessSubmission.Create("check", "check", null);
        if (selectAiTools) submission = submission with { BuiltInSelection = ["office", "javascript"] };
        await session.SubmitAsync(submission, null, ct);
        Assert.False(File.Exists(Path.Combine(app.Paths.Root, "unexpected.docx")));
    }

    [Fact]
    public async Task Stop_blocks_reentry_until_clean_and_another_turn_can_follow()
    {
        var ct = TestContext.Current.CancellationToken;
        using var app = AwTestApp.Fresh();
        var fixture = new ModelFixture { BlockFirstTurn = true };
        await using var session = fixture.CreateSession(app.Paths.Root);
        await session.StartAsync(app.Paths.Root, cancellationToken: ct);
        var events = new List<AcpRuntimeEvent>();
        session.EventReceived += events.Add;
        var active = session.PromptAsync("cancel me", cancellationToken: ct);
        await fixture.FirstToolFinished.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.True(session.IsAwaitingIdle);
        var idle = session.WaitForIdleAsync(ct);
        Assert.False(idle.IsCompleted);
        var accepted = 0;
        await Assert.ThrowsAsync<AcpPriorTurnNotIdleException>(
            () => session.PromptWithSubmissionCallbackAsync("too early", null, () => accepted++, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.SetModelAsync("other", ct));
        await Task.WhenAll(session.CancelAsync(), session.CancelAsync());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active);
        await idle;
        Assert.Equal(0, accepted);
        Assert.False(session.IsAwaitingIdle);
        Assert.DoesNotContain(events, e => e is AcpTextDeltaEvent { Text: "后" });

        await session.SetModelAsync("other", ct);
        var next = await session.PromptWithSubmissionCallbackAsync("next", null, () => accepted++, ct);
        Assert.Equal("end_turn", next.StopReason);
        Assert.Equal("other", fixture.Turns[1].Model);
        Assert.Equal(fixture.Turns[0].SessionId, fixture.Turns[1].SessionId);
        Assert.Equal(2, fixture.SecretReads);
        Assert.Equal(1, accepted);
        Assert.Equal(2, events.OfType<AcpToolCallEvent>().Select(static e => e.Update.ToolCallId).Distinct().Count());
    }

    [Fact]
    public async Task Failed_validation_and_unsupported_attachments_are_rejected_before_acceptance()
    {
        var ct = TestContext.Current.CancellationToken;
        using var app = AwTestApp.Fresh();
        var fixture = new ModelFixture();
        await using var session = fixture.CreateSession(app.Paths.Root);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.StartAsync(app.Paths.Root, resumeSessionId: "old", cancellationToken: ct));
        Assert.False(session.IsConnected);
        await session.StartAsync(app.Paths.Root, cancellationToken: ct);
        var accepted = 0;
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            session.PromptWithSubmissionCallbackAsync("image", [new() { Kind = "image" }], () => accepted++, ct));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            session.PromptWithSubmissionCallbackAsync("network", [new() { Path = "//server/share" }], () => accepted++, ct));
        fixture.Endpoint = "https://changed.example.invalid";
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.PromptWithSubmissionCallbackAsync("changed endpoint", null, () => accepted++, ct));
        Assert.Equal(0, fixture.SecretReads);
        Assert.Empty(fixture.Turns);
        Assert.Equal(0, accepted);
        Assert.False(session.IsAwaitingIdle);
    }

    [Fact]
    public async Task Failed_request_does_not_expose_provider_diagnostics_or_accept_the_turn_twice()
    {
        var ct = TestContext.Current.CancellationToken;
        using var app = AwTestApp.Fresh();
        var fixture = new ModelFixture { FailFirstTurn = true };
        await using var session = fixture.CreateSession(app.Paths.Root);
        await session.StartAsync(app.Paths.Root, cancellationToken: ct);
        var accepted = 0;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.PromptWithSubmissionCallbackAsync("first", null, () => accepted++, ct));
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.FreeHandRequestFailed), error.Message);
        Assert.DoesNotContain("private diagnostic", error.ToString(), StringComparison.Ordinal);
        Assert.Single(fixture.Turns);
        Assert.Equal(1, accepted);
        Assert.False(session.IsAwaitingIdle);
        await session.PromptAsync("second", cancellationToken: ct);
        Assert.Equal(2, fixture.SecretReads);
    }

    [Fact]
    public async Task Controller_passes_visible_text_wire_text_and_selected_paths_without_mcp_environment_or_handoff()
    {
        var ct = TestContext.Current.CancellationToken;
        using var app = AwTestApp.Fresh();
        using var catalog = new DesktopAgentCatalog(new AgentCatalog(app.Paths), enabled: true);
        var state = new AwAgentGuiTabState { AgentId = "freehand", WorkingDirectory = app.Paths.Root };
        var binding = new InProcessBinding("local", null, "tab");
        var recording = new RecordingSession();
        var transport = new AwAcpAgentTransport((request, callbacks, _) =>
        {
            Assert.Same(binding, request.InProcess);
            Assert.Equal(PermissionModes.Default, request.PermissionMode);
            Assert.Null(request.AccountEnvironment);
            Assert.Null(request.ExtraArgs);
            Assert.Empty(callbacks.McpServers);
            Assert.False(callbacks.EnableClientFileSystem);
            Assert.False(callbacks.EnableClientTerminal);
            Assert.False(callbacks.EnableTerminalAuth);
            return Task.FromResult<IAcpSession>(recording);
        });
        await using var controller = new AwAcpSessionController(state, transport, catalog, itemId: binding.ItemId)
        {
            ProjectId = binding.ProjectId,
            AppDataDirectory = app.Paths.Root,
            InProcess = binding,
            ConfiguredInitialPermissionId = PermissionModes.Auto,
            PendingHandoffContext = "do not append",
            BackendExtraArgs = ["--cli-only"],
            AccountEnvironment = new Dictionary<string, string> { ["EXTERNAL"] = "value" },
            ExtraMcpServersProvider = static () => throw new InvalidOperationException(),
            CandidateMcpServersProvider = static () => throw new InvalidOperationException(),
            BotConnectorsProvider = static _ => throw new InvalidOperationException(),
            McpServerResolver = static (_, _) => throw new InvalidOperationException(),
        };
        await controller.StartAsync(cancellationToken: ct);
        Assert.False(controller.CanSuspendForIdle());
        Assert.Equal(["default", "bypassPermissions"], state.Composer.PermissionStops.Select(static p => p.Id));
        await controller.SelectPermissionAsync("bypassPermissions", ct);
        Assert.Equal(PermissionModes.Full, controller.ConfiguredInitialPermissionId);
        Assert.Equal("bypassPermissions", state.Composer.SelectedPermissionId);
        await controller.SelectPermissionAsync(PermissionModes.DontAsk, ct);
        Assert.Equal(PermissionModes.Default, state.Composer.SelectedPermissionId);

        var path = Path.Combine(app.Paths.Root, "路径 with spaces.txt");
        var wire = AwBuiltinSkills.Attach("visible", [AwBuiltinSkills.Plugin]);
        Assert.NotEqual("visible", wire);
        await controller.SendPromptAsync(wire, [new("file", "file", path)], cancellationToken: ct);
        var submission = Assert.Single(recording.Submissions);
        Assert.NotEqual(Guid.Empty, submission.TurnId);
        Assert.Equal("visible", submission.VisibleText);
        Assert.Equal(wire, submission.WirePrompt);
        Assert.Equal([path], submission.SelectedPaths);
        Assert.Equal("bash", Assert.Single(submission.BuiltInSelection));
        Assert.False(File.Exists(AwMultiAgentTimelineLoader.MemoryPathFor(app.Paths.Root, controller.ItemId)));
        Assert.False(await ((ICollabSessionBridge)controller).DeliverCollabPromptAsync("no", cancellationToken: ct));
        await Assert.ThrowsAsync<NotSupportedException>(() => controller.SwitchAgentAsync("codex", ct));
        Assert.Single(recording.Submissions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sending_a_queued_prompt_uses_its_original_tools_even_when_the_selection_was_empty(bool enableRead)
    {
        var ct = TestContext.Current.CancellationToken;
        using var app = AwTestApp.Fresh();
        using var catalog = new DesktopAgentCatalog(new AgentCatalog(app.Paths), enabled: true);
        var state = new AwAgentGuiTabState { AgentId = "freehand", WorkingDirectory = app.Paths.Root };
        var binding = new InProcessBinding("local", null, "tab");
        var recording = new RecordingSession();
        var transport = new AwAcpAgentTransport((_, _, _) => Task.FromResult<IAcpSession>(recording));
        await using var controller = new AwAcpSessionController(state, transport, catalog, itemId: binding.ItemId)
        {
            ProjectId = binding.ProjectId,
            AppDataDirectory = app.Paths.Root,
            InProcess = binding,
        };
        await controller.StartAsync(cancellationToken: ct);
        state.Composer.SetBuiltInTool("bash", false);
        state.Composer.SetBuiltInTool("read_file", enableRead);
        var queued = state.EnqueuePrompt(new("queued", [], "", null, "", PermissionModes.Default, 0, false, false));
        state.Composer.SetBuiltInTool("read_file", false);
        state.Composer.SetBuiltInTool("bash", true);
        state.Composer.SetBuiltInTool("write_file", true);

        await controller.SendQueuedNowAsync(queued.Id, ct);

        var submitted = Assert.Single(recording.Submissions);
        if (enableRead) Assert.Equal("read_file", Assert.Single(submitted.BuiltInSelection));
        else Assert.Empty(submitted.BuiltInSelection);
        Assert.True(state.Composer.SelectedBuiltInTools.SetEquals(["bash", "write_file"]));
    }

    [Fact]
    public async Task Changing_permission_while_loading_preserves_the_new_selection()
    {
        var ct = TestContext.Current.CancellationToken;
        using var app = AwTestApp.Fresh();
        using var catalog = new DesktopAgentCatalog(new AgentCatalog(app.Paths), enabled: true);
        var state = new AwAgentGuiTabState { AgentId = "freehand", WorkingDirectory = app.Paths.Root };
        var connected = new TaskCompletionSource<IAcpSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new AwAcpAgentTransport((_, _, token) =>
        {
            connecting.TrySetResult();
            return connected.Task.WaitAsync(token);
        });
        await using var controller = new AwAcpSessionController(state, transport, catalog, itemId: "tab")
        {
            InProcess = new("local", null, "tab"),
            ConfiguredInitialPermissionId = PermissionModes.Default,
        };
        var starting = controller.StartAsync(cancellationToken: ct);
        await connecting.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await controller.SelectPermissionAsync(PermissionModes.Full, ct);
        connected.SetResult(new RecordingSession());
        await starting;
        Assert.Equal("bypassPermissions", state.Composer.SelectedPermissionId);
        Assert.Equal(PermissionModes.Full, controller.ConfiguredInitialPermissionId);
    }

    private sealed class ModelFixture : IFreeHandLoop
    {
        internal List<FreeHandTurn> Turns { get; } = [];
        internal bool BlockFirstTurn { get; init; }
        internal TaskCompletionSource FirstToolFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool FailFirstTurn { get; init; }
        internal int SecretReads { get; private set; }
        internal string Endpoint { get; set; } = "https://example.invalid";

        internal Func<FreeHandTurn, IFreeHandTurnHost, CancellationToken, Task>? InvokeToolsAsync { get; init; }

        internal InProcessSession CreateSession(string root, InProcessBinding? binding = null) =>
            new(Resolve("model"), root, root, Resolve, ReadSecretAsync, this, binding);

        private InProcessBackend Resolve(string? model) =>
            new(BackendRef: "provider:p", ProviderId: "p", DisplayName: "Provider", Protocol: ProviderProtocol.OpenAIResponses,
                Endpoint: Endpoint, ModelId: model ?? "model",
                Models: [new("model", "Model", null, "Provider"), new("other", "Other", null, "Provider")],
                Headers: new Dictionary<string, string>());

        private Task<string?> ReadSecretAsync(InProcessBackend backend, CancellationToken cancellationToken)
        {
            SecretReads++;
            return Task.FromResult<string?>(null);
        }

        public async Task<TurnUsage> RunAsync(
            string endpoint, string? apiKey, FreeHandTurn turn, IFreeHandTurnHost host, CancellationToken cancellationToken)
        {
            Turns.Add(turn);
            turn.OnAccepted?.Invoke();
            if (InvokeToolsAsync is not null) await InvokeToolsAsync(turn, host, cancellationToken);
            if (FailFirstTurn && Turns.Count == 1) throw new InvalidDataException("private diagnostic");
            await host.WriteTextAsync("first", "前", cancellationToken);
            var result = await host.InvokeBashAsync(new BashRequest(turn.TurnId, "1", "printf test", "", 10, false), cancellationToken);
            Assert.Equal(BashStatus.Denied, result.Status);
            Assert.Null(result.ExitCode);
            FirstToolFinished.TrySetResult();
            if (BlockFirstTurn && Turns.Count == 1) await Task.Delay(Timeout.Infinite, cancellationToken);
            await host.WriteTextAsync("last", "后", cancellationToken);
            return new TurnUsage(10, 3, 4);
        }
    }

    private sealed class RecordingSession : IAcpSession, IInProcessPromptSession
    {
        public List<InProcessSubmission> Submissions { get; } = [];
        public event Action<AcpRuntimeEvent>? EventReceived;
        public bool IsConnected { get; private set; }
        public string SessionId => "recording";
        public AcpInitializeResult Initialized { get; } = new();
        public IAcpDialect Dialect => GenericAcpDialect.Instance;
        public string SourceLabel => "recording";
        public AcpSessionModeState? Modes => null;
        public AcpSessionModelState? Models => null;
        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];
        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];
        public string GetStderrSnapshot() => string.Empty;

        public Task<AcpSessionStartResult> StartAsync(
            string workingDirectory, IReadOnlyList<string>? additionalDirectories, string? resumeSessionId, CancellationToken cancellationToken)
        {
            IsConnected = true;
            return Task.FromResult(new AcpSessionStartResult { SessionId = SessionId });
        }

        public Task<AcpPromptResult> SubmitAsync(InProcessSubmission submission, Action? onPromptWritten, CancellationToken cancellationToken)
        {
            Submissions.Add(submission);
            onPromptWritten?.Invoke();
            EventReceived?.Invoke(new AcpTextDeltaEvent("assistant", "OK", null));
            return Task.FromResult(new AcpPromptResult());
        }

        public Task<AcpPromptResult> PromptAsync(string text, IReadOnlyList<AcpPromptAttachment>? attachments, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task CancelAsync() => Task.CompletedTask;
        public Task SetModeAsync(string modeId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task SetModelAsync(string modelId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
