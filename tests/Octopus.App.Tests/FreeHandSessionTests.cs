using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.FreeHand;
using Octopus.App.AgentGui.Live;
using Octopus.App.Collab;
using Octopus.App.Localization;
using Octopus.Core.Agents;
using Xunit;

namespace Octopus.App.Tests;

public sealed class FreeHandSessionTests
{
    [Fact]
    public async Task Preview_submits_once_and_emits_two_text_segments_around_one_simulated_tool()
    {
        var ct = TestContext.Current.CancellationToken;
        using var app = AwTestApp.Fresh();
        var validations = 0;
        await using var session = new FreeHandSession(() => validations++, TimeProvider.System);
        await using var transport = new AwAcpAgentTransport((_, _, _) => Task.FromResult<IAcpSession>(session));
        var events = new List<AcpRuntimeEvent>();
        transport.EventReceived += events.Add;
        var request = new AwAgentTransportStartRequest("freehand", app.Paths.Root);
        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.StartAsync(request, new AcpSessionCallbacks(), ct));
        Assert.False(session.IsConnected);
        var start = await transport.StartAsync(request with { FreeHand = new("local", null, "tab") }, new AcpSessionCallbacks(), ct);

        Assert.Equal("new", start.Kind);
        Assert.StartsWith("fh-", start.SessionId, StringComparison.Ordinal);
        Assert.True(Guid.TryParseExact(start.SessionId[3..], "N", out _));
        Assert.False(session.Initialized.AgentCapabilities.LoadSession);
        Assert.False(session.Initialized.AgentCapabilities.SessionCapabilities.SupportsList);
        Assert.Null(transport.LaunchEnvironment);
        Assert.Empty(events);

        var accepted = 0;
        var result = await transport.PromptAsync("测试", onPromptWritten: () => accepted++, cancellationToken: ct);
        Assert.Equal(1, validations);
        Assert.Equal(1, accepted);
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
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.FreeHandPreviewStart), first.Text);
        Assert.NotEqual(first.MessageId, last.MessageId);
        Assert.Equal("bash", pending.Update.Name);
        Assert.Equal("pending", pending.Update.Status);
        Assert.Equal(pending.Update.ToolCallId, done.Update.ToolCallId);
        Assert.Equal("completed", done.Update.Status);
        Assert.Equal(0, done.Update.ExitCode);
        Assert.Equal("FreeHand", done.Update.Stdout);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.FreeHandPreviewEnd), last.Text);
        Assert.False(session.ProcessExited.IsCompleted);
        await session.CloseSessionAsync(ct);
        await session.CloseSessionAsync(ct);
        Assert.True(session.ProcessExited.IsCompletedSuccessfully);
        Assert.False(session.IsConnected);
    }

    [Fact]
    public async Task Stop_blocks_reentry_until_clean_and_another_turn_can_follow()
    {
        var ct = TestContext.Current.CancellationToken;
        using var app = AwTestApp.Fresh();
        await using var session = new FreeHandSession(static () => { }, TimeProvider.System);
        await session.StartAsync(app.Paths.Root, cancellationToken: ct);
        var events = new List<AcpRuntimeEvent>();
        session.EventReceived += events.Add;
        var active = session.PromptAsync("cancel me", cancellationToken: ct);
        Assert.True(session.IsAwaitingIdle);
        var idle = session.WaitForIdleAsync(ct);
        Assert.False(idle.IsCompleted);
        var accepted = 0;
        await Assert.ThrowsAsync<AcpPriorTurnNotIdleException>(
            () => session.PromptWithSubmissionCallbackAsync("too early", null, () => accepted++, ct));
        await Task.WhenAll(session.CancelAsync(), session.CancelAsync());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active);
        await idle;
        Assert.Equal(0, accepted);
        Assert.False(session.IsAwaitingIdle);
        Assert.DoesNotContain(events, e => e is AcpToolCallEvent { Update.Status: "completed" });

        var next = await session.PromptWithSubmissionCallbackAsync("next", null, () => accepted++, ct);
        Assert.Equal("end_turn", next.StopReason);
        Assert.Equal(1, accepted);
        Assert.Equal(2, events.OfType<AcpToolCallEvent>().Select(static e => e.Update.ToolCallId).Distinct().Count());
    }

    [Fact]
    public async Task Failed_validation_and_unsupported_attachments_are_rejected_before_acceptance()
    {
        var ct = TestContext.Current.CancellationToken;
        using var app = AwTestApp.Fresh();
        await using var session = new FreeHandSession(static () => throw new InvalidOperationException(), TimeProvider.System);
        await Assert.ThrowsAsync<NotSupportedException>(() => session.StartAsync(app.Paths.Root, resumeSessionId: "old", cancellationToken: ct));
        Assert.False(session.IsConnected);
        await session.StartAsync(app.Paths.Root, cancellationToken: ct);
        var accepted = 0;
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            session.PromptWithSubmissionCallbackAsync("image", [new() { Kind = "image" }], () => accepted++, ct));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            session.PromptWithSubmissionCallbackAsync("network", [new() { Path = "//server/share" }], () => accepted++, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.PromptWithSubmissionCallbackAsync("no longer local", null, () => accepted++, ct));
        Assert.Equal(0, accepted);
        Assert.False(session.IsAwaitingIdle);
    }

    [Fact]
    public async Task Controller_passes_visible_text_wire_text_and_selected_paths_without_mcp_environment_or_handoff()
    {
        var ct = TestContext.Current.CancellationToken;
        using var app = AwTestApp.Fresh();
        using var catalog = new DesktopAgentCatalog(new AgentCatalog(app.Paths), enabled: true);
        var state = new AwAgentGuiTabState { AgentId = "freehand", WorkingDirectory = app.Paths.Root };
        var binding = new FreeHandBinding("local", null, "tab");
        var recording = new RecordingSession();
        var transport = new AwAcpAgentTransport((request, callbacks, _) =>
        {
            Assert.Same(binding, request.FreeHand);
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
            FreeHand = binding,
            ConfiguredInitialPermissionId = PermissionModes.Auto,
            PendingHandoffContext = "do not append",
            BackendExtraArgs = ["--cli-only"],
            AccountEnvironment = new Dictionary<string, string> { ["EXTERNAL"] = "value" },
            ExtraMcpServersProvider = static () => throw new InvalidOperationException(),
            CandidateMcpServersProvider = static () => throw new InvalidOperationException(),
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
        Assert.False(File.Exists(AwMultiAgentTimelineLoader.MemoryPathFor(app.Paths.Root, controller.ItemId)));
        Assert.False(await ((ICollabSessionBridge)controller).DeliverCollabPromptAsync("no", cancellationToken: ct));
        await Assert.ThrowsAsync<NotSupportedException>(() => controller.SwitchAgentAsync("codex", ct));
        Assert.Single(recording.Submissions);
    }

    private sealed class RecordingSession : IAcpSession, IFreeHandPromptSession
    {
        public List<FreeHandSubmission> Submissions { get; } = [];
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

        public Task<AcpPromptResult> SubmitAsync(FreeHandSubmission submission, Action? onPromptWritten, CancellationToken cancellationToken)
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
        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
