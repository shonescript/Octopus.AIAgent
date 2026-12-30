using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;
using Octopus.AiAgent;
using Octopus.App.AgentGui.AiAgent;
using Octopus.App.Localization;
using Octopus.FreeHand;
using Octopus.FreeHand.Sessions;
using Octopus.FreeHand.Shell;
using Octopus.InProcessAgents;
using Octopus.Platform;
using Octopus.Plugins.Jaunt;
using Octopus.Runtime.AiAgent;

namespace Octopus.App.AgentGui.InProcess;

internal sealed record InProcessSubmission(Guid TurnId, string VisibleText, string WirePrompt, IReadOnlyList<string> SelectedPaths)
{
    internal ImmutableHashSet<string> BuiltInSelection { get; init; } = BuiltInTools.DefaultSelection;
    internal ImmutableHashSet<string> SkillSelection { get; init; } = [];
    internal IReadOnlyList<string> Skills { get; init; } = [];
    internal string? CustomAgentId { get; init; }
    internal string? RoleInstructions { get; init; }
    internal string? PluginContext { get; init; }
    internal IReadOnlyList<AwWorkflowTaskItem> Tasks { get; init; } = [];

    internal static InProcessSubmission Create(string visibleText, string wirePrompt, IReadOnlyList<AcpPromptAttachment>? attachments,
        ImmutableHashSet<string>? builtInSelection = null, ImmutableHashSet<string>? skillSelection = null)
    {
        if (attachments?.Any(static item => item.Kind != "file" || !Path.IsPathFullyQualified(item.Path)
            || item.Path.StartsWith(@"\\", StringComparison.Ordinal) || item.Path.StartsWith("//", StringComparison.Ordinal)
            || item.Base64Data is not null || item.TextContent is not null) == true)
        {
            throw new NotSupportedException(AppLangResources.Get(AppLangResourceKind.FreeHandUnsupportedAttachment));
        }

        return new(Guid.NewGuid(), visibleText, wirePrompt, attachments?.Select(static item => item.Path).ToArray() ?? [])
        {
            BuiltInSelection = builtInSelection ?? BuiltInTools.DefaultSelection,
            SkillSelection = skillSelection ?? [],
        };
    }
}

internal interface IInProcessPromptSession
{
    Task<AcpPromptResult> SubmitAsync(InProcessSubmission submission, Action? onPromptWritten, CancellationToken cancellationToken);
}

internal sealed class InProcessSession(
    InProcessBackend initialBackend,
    string directory,
    string projectDirectory,
    Func<string?, InProcessBackend> resolveModel,
    Func<InProcessBackend, CancellationToken, Task<string?>> readSecretAsync,
    IFreeHandLoop loop,
    InProcessBinding? binding = null,
    IBashLocator? locator = null,
    IFreeHandShell? shell = null) : IAcpSession, IInProcessPromptSession
{
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _active;
    private Task _idle = Task.CompletedTask;
    private InProcessBackend _backend = initialBackend;
    private bool _closed;
    private readonly FreeHandSessionStore _store = new(projectDirectory, binding is null
        ? new FreeHandScope(Path.GetFileName(projectDirectory), null, directory, initialBackend.BackendRef)
        : InProcessHistory.Scope(binding, directory));
    private FreeHandSessionLease? _lease;
    private readonly Action<FreeHandEvent, string?>? _jobChanged = binding?.JobChanged;
    private BackgroundJobRegistry? _jobs;
    private InProcessReplay? _replay;
    private Task? _closing;
    private AiAgentSessionServices? _services;

    internal void SetMcpSelection(IReadOnlyList<string> names)
    {
        if (binding is null || _services is not { } services) return;
        // Revoke live access even when persisting the change fails.
        services.SetSelection(names);
        lock (binding.SelectionGate)
        {
            if (_lease is not { ContextDamaged: false } lease) return;
            lease.UpdateSelection(lease.Metadata.CustomAgentId, binding.McpServers);
            binding.PendingMcpSessionId = null;
        }
    }

    internal bool ContextDamaged => _lease?.ContextDamaged == true;
    internal bool HasActiveJobs => _jobs?.HasActiveJobs == true;

    internal Task<bool> StopJobAsync(string jobId) => _jobs?.StopAsync(jobId) ?? Task.FromResult(false);

    internal InProcessReplay? TakeReplay() => Interlocked.Exchange(ref _replay, null);

    private string? DetectBash()
    {
        var path = shell is not null && binding?.Approval.DecideAsync is not null ? locator?.FindBash() : null;
        binding?.BashAvailabilityChanged?.Invoke(path is not null);
        return path;
    }

    public event Action<AcpRuntimeEvent>? EventReceived;

    public string? SessionId { get; private set; }
    public bool IsConnected { get { lock (_gate) return !_closed && SessionId is not null; } }
    public bool IsAwaitingIdle { get { lock (_gate) return !_idle.IsCompleted; } }
    public Task ProcessExited => _exited.Task;
    public AcpInitializeResult Initialized { get; } = new()
    {
        AgentCapabilities = new() { LoadSession = true, SessionCapabilities = new() { SupportsList = true, SupportsClose = true } },
    };
    public IAcpDialect Dialect => GenericAcpDialect.Instance;
    public string SourceLabel => AppLangResources.Get(AppLangResourceKind.FreeHandBuiltIn);
    public AcpSessionModeState? Modes => null;
    public AcpSessionModelState Models
    {
        get
        {
            lock (_gate)
            {
                return new AcpSessionModelState
                {
                    CurrentModelId = _backend.ModelId,
                    AvailableModels = _backend.Models.Select(static model => new AcpModelInfo
                    {
                        ModelId = model.Id,
                        Name = model.Label,
                        Description = model.Note,
                    }).ToList(),
                };
            }
        }
    }
    public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];
    public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];
    public string GetStderrSnapshot() => string.Empty;

    public async Task<AcpSessionStartResult> StartAsync(
        string workingDirectory,
        IReadOnlyList<string>? additionalDirectories = null,
        string? resumeSessionId = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (workingDirectory != directory || !Directory.Exists(workingDirectory) || additionalDirectories is { Count: > 0 })
        {
            throw Unsupported();
        }

        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (SessionId is not null || !_idle.IsCompleted) throw Unsupported();
            _idle = opening.Task;
        }

        try
        {
            var lease = await _store.OpenAsync(resumeSessionId, _backend.ModelId, _backend.EndpointId, false, cancellationToken)
                .ConfigureAwait(false);
            _lease = lease;
            if (binding?.CreateServices is { } create && InProcessAgent.IsAiAgent(binding.AgentId))
            {
                bool restoreRole;
                lock (binding.SelectionGate)
                {
                    restoreRole = resumeSessionId is not null && resumeSessionId != binding.SelectionSessionId;
                    // A suspended tab may have revoked a service while no session held the disk lease.
                    if (resumeSessionId is not null && binding.PendingMcpSessionId != resumeSessionId)
                    {
                        binding.McpServers = lease.Metadata.McpServers;
                    }
                    else if (!lease.ContextDamaged)
                    {
                        lease.UpdateSelection(lease.Metadata.CustomAgentId, binding.McpServers);
                        binding.PendingMcpSessionId = null;
                    }
                    binding.SelectionSessionId = lease.Metadata.SessionId;
                }
                if (restoreRole) binding.RestoreSelection?.Invoke(lease.Metadata.CustomAgentId, binding.McpServers);
                _services = create(binding.McpServers);
            }
            _jobs = new(lease.DirectoryPath, InProcessHistory.Clean);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                SessionId = lease.Metadata.SessionId;
            }
            _ = DetectBash();
            foreach (var item in lease.Replay)
            {
                cancellationToken.ThrowIfCancellationRequested();
                (_replay ??= new()).Include(item);
                if (item is { Kind: "job", Status: "Completed" or "Failed" or "Stopped" or "TimedOut" or "Interrupted" })
                {
                    ShowJob(item);
                }
                if (InProcessHistory.Replay(item, SessionId, directory) is { } evt) EventReceived?.Invoke(evt);
            }
            lease.ReleaseReplayBuffer();
            if (lease.IncompleteTail) Notice(AppLangResourceKind.FreeHandIncompleteTail);
            return new() { SessionId = SessionId, Kind = resumeSessionId is null ? "new" : "load", Models = Models };
        }
        catch (Exception error) when (InProcessHistory.IsStorageError(error))
        {
            throw InProcessHistory.StorageError(error);
        }
        finally
        {
            opening.TrySetResult();
        }
    }

    private void Notice(AppLangResourceKind message) =>
        EventReceived?.Invoke(new AcpSessionNoticeEvent(new() { Title = AppLangResources.Get(message) }) { SessionId = SessionId });

    private void ReportJob(FreeHandEvent item)
    {
        if (item.Kind == "job")
        {
            try
            {
                _lease?.FinishJob(item);
            }
            catch (Exception error) when (InProcessHistory.IsStorageError(error))
            {
                Notice(AppLangResourceKind.FreeHandJobHistoryFailed);
            }
        }
        ShowJob(item);
    }

    private void ShowJob(FreeHandEvent item)
    {
        if (_jobChanged is null || _lease is null || item.JobId is not { } id || !Guid.TryParseExact(id, "N", out _)) return;
        string? path = null;
        try
        {
            // A replay record can name a job, but cannot supply a file path or process to attach to.
            var log = BackgroundJobRegistry.LogPath(_lease.DirectoryPath, id);
            if (File.Exists(log)) path = log;
        }
        catch (Exception error) when (InProcessHistory.IsStorageError(error))
        {
            // Job results remain visible when the log has expired or cannot be opened safely.
        }
        _jobChanged(item, path);
    }

    public async Task<AcpSessionListResult> ListSessionsAsync(
        string? workingDirectory = null, string? cursor = null, CancellationToken cancellationToken = default)
    {
        if (workingDirectory is not null && Path.GetRelativePath(directory, workingDirectory) != ".") return new();
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        return InProcessHistory.Page(_store, _backend.EndpointId, cursor, cancellationToken);
    }

    internal async Task RestoreBackupAsync(CancellationToken cancellationToken)
    {
        var restoring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FreeHandSessionLease lease;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (!_idle.IsCompleted || _lease is not { ContextDamaged: true } damaged) return;
            lease = damaged;
            _idle = restoring.Task;
        }
        try
        {
            await lease.RestoreBackupAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            restoring.TrySetResult();
        }
    }

    public Task<AcpPromptResult> PromptAsync(
        string text,
        IReadOnlyList<AcpPromptAttachment>? attachments = null,
        CancellationToken cancellationToken = default) =>
        PromptWithSubmissionCallbackAsync(text, attachments, null, cancellationToken);

    public Task<AcpPromptResult> PromptWithSubmissionCallbackAsync(
        string text,
        IReadOnlyList<AcpPromptAttachment>? attachments,
        Action? onPromptWritten,
        CancellationToken cancellationToken = default) =>
        SubmitAsync(InProcessSubmission.Create(text, text, attachments), onPromptWritten, cancellationToken);

    public async Task<AcpPromptResult> SubmitAsync(InProcessSubmission submission, Action? onPromptWritten, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var active = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        InProcessBackend backend;
        string sessionId;
        FreeHandSessionLease lease;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            sessionId = SessionId ?? throw Unsupported();
            if (!_idle.IsCompleted) throw new AcpPriorTurnNotIdleException();
            lease = _lease ?? throw Unsupported();
            if (lease.ContextDamaged) throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.FreeHandReadOnly));

            backend = _backend;
            _idle = idle.Task;
            _active = active;
        }

        try
        {
            var token = active.Token;
            // Check the live item and provider on every turn. A changed endpoint must never inherit this context.
            var current = ResolveForSession(backend.ModelId, backend);
            var key = await readSecretAsync(current, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // The credential store can display a blocking system prompt while the user edits the provider.
            current = ResolveForSession(backend.ModelId, backend);
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            token.ThrowIfCancellationRequested();
            var definition = loop is AiAgentLoop ai ? ai.Definition : AiAgentDefinition.Default;
            var selected = submission.BuiltInSelection;
            var availableTools = BuiltInTools.ForAgent(InProcessAgent.IsAiAgent(binding?.AgentId));
            var executable = selected.Contains(BuiltInTools.Bash) && definition.AllowsTool(BuiltInTools.Bash) ? DetectBash() : null;
            var context = _services is null ? null : await _services.PrepareAsync(submission, definition,
                () => Notice(AppLangResourceKind.AiAgentContextOmitted), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            current = ResolveForSession(backend.ModelId, backend);
            var accepted = false;
            var turn = new FreeHandTurn(sessionId, submission.TurnId, current.ModelId, submission.WirePrompt, submission.SelectedPaths)
            {
                Protocol = current.RequestProtocol,
                UseBearerToken = current.UseBearerToken,
                AdditionalInstructions = context?.Instructions,
                Tools = context?.Tools ?? [],
                TaskMemory = context is null ? null : messages => AiAgentSessionServices.TaskMemory(messages, submission.Tasks),
                Headers = current.Headers,
                WorkingDirectory = directory,
                ContextDirectory = lease.DirectoryPath,
                RequireExistingContext = true,
                BashAvailable = executable is not null,
                LocalTools = binding?.Approval.DecideAsync is null ? []
                    : selected.Where(name => name != BuiltInTools.Bash && availableTools.Contains(name) && definition.AllowsTool(name))
                        .ToImmutableHashSet(StringComparer.Ordinal),
                OnContextOmitted = _ => Notice(AppLangResourceKind.AiAgentContextOmitted),
                OnInvalidContextEdit = () => Notice(AppLangResourceKind.FreeHandInvalidEdit),
                SanitizeToolText = InProcessHistory.Clean,
                OnAccepted = () =>
                {
                    if (accepted) return;
                    if (context is not null && binding is not null)
                    {
                        lock (binding.SelectionGate)
                        {
                            lease.UpdateSelection(submission.CustomAgentId, binding.McpServers);
                            binding.PendingMcpSessionId = null;
                        }
                    }
                    accepted = true;
                    onPromptWritten?.Invoke();
                },
                SimulateBash = false,
            };
            var host = new TurnHost(this, turn, lease, binding?.Approval, shell, executable, context, token);
            try
            {
                lease.BeginTurn(turn.TurnId, current.ModelId, InProcessHistory.Clean(submission.VisibleText),
                    submission.SelectedPaths.Select(InProcessHistory.Clean).ToArray());
                TurnUsage? usage = null;
                try
                {
                    usage = await loop.RunAsync(current.Endpoint, key, turn, host, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException)
                {
                    // The approval card can resolve as cancelled before the controller signals its token.
                    await active.CancelAsync().ConfigureAwait(false);
                    throw;
                }
                finally
                {
                    host.Flush();
                    lease.EndTurn(turn.TurnId, token.IsCancellationRequested ? "Cancelled" : usage is null ? "Failed" : "Completed", usage);
                }
                return new AcpPromptResult
                {
                    Usage = new AcpUsage
                    {
                        InputTokens = usage.Input,
                        OutputTokens = usage.Output,
                        TotalTokens = checked(usage.Input + usage.Output),
                        CachedReadTokens = usage.CachedInput,
                    },
                };
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                || (!accepted && error is InvalidDataException))
            {
                if (!accepted && error is InvalidDataException)
                {
                    await lease.CheckContextAsync(token).ConfigureAwait(false);
                    if (lease.ContextDamaged) binding?.ContextDamaged?.Invoke();
                }
                throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.FreeHandContextFailed));
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or OverflowException
                or TimeoutException or InvalidDataException or HttpRequestException or FormatException)
            {
                // The SDK and provider may include sensitive headers or request bodies in their diagnostics.
                throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.FreeHandRequestFailed));
            }
        }
        finally
        {
            lock (_gate)
            {
                _active = null;
            }
            try
            {
                if (active.IsCancellationRequested && _jobs is { } jobs)
                {
                    await jobs.StopTurnAsync(submission.TurnId).ConfigureAwait(false);
                }
            }
            finally
            {
                idle.TrySetResult();
            }
        }
    }

    private sealed class TurnHost(InProcessSession owner, FreeHandTurn turn, FreeHandSessionLease lease, InProcessApprovalBridge? approval,
        IFreeHandShell? executor, string? executable, AiAgentTurnContext? context, CancellationToken token) : IAiAgentTurnHost
    {
        private readonly HashSet<string> _calls = new(StringComparer.Ordinal);
        private readonly StringBuilder _text = new();
        private string? _messageId;
        private int _executing;

        public ValueTask WriteTextAsync(string messageId, string delta, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            if (messageId != _messageId || _text.Length >= 8192) Flush();
            _messageId = messageId;
            _text.Append(delta);
            owner.Emit(new AcpTextDeltaEvent("assistant", delta, messageId) { SessionId = turn.SessionId }, token);
            return ValueTask.CompletedTask;
        }

        internal void Flush()
        {
            if (_text.Length == 0) return;
            lease.History(new(turn.TurnId, "text") { Text = InProcessHistory.Clean(_text.ToString()), MessageId = _messageId });
            _text.Clear();
        }

        public Task<string> InvokeToolAsync(AgentToolRequest request, CancellationToken cancellationToken) =>
            InvokeModelToolAsync(request, null, cancellationToken);

        public Task<string> InvokeRegisteredToolAsync(
            AgentToolRequest request, AiAgentToolRegistration registration, CancellationToken cancellationToken) =>
            BuiltInTools.IsReserved(request.Tool.Name) ? throw Unsupported() : InvokeModelToolAsync(request, registration, cancellationToken);

        public Task<string> InvokeSubagentAsync(AgentToolRequest request,
            Func<IAiAgentTurnHost, CancellationToken, Task<string>> runAsync, CancellationToken cancellationToken)
        {
            if (!ReferenceEquals(request.Tool, BuiltInTools.SubagentDeclaration)) throw Unsupported();

            // Keep the parent's operation locked during delegation. The child has its own gate and the same approval policy.
            var registration = new AiAgentToolRegistration(request.Tool, "v1", default, (_, ct) =>
            {
                var child = turn with { LocalTools = turn.LocalTools.Remove(BuiltInTools.Subagent) };
                return runAsync(new TurnHost(owner, child, lease, approval, executor, executable, context, token), ct);
            });
            return InvokeModelToolAsync(request, registration, cancellationToken);
        }

        private async Task<string> InvokeModelToolAsync(AgentToolRequest request, AiAgentToolRegistration? registration,
            CancellationToken cancellationToken)
        {
            var result = await InvokeAsync(request, registration, fromScript: false, cancellationToken).ConfigureAwait(false);
            return $"{result.Status}\n{result.Output}";
        }

        private bool CanInvoke(AgentToolRequest request, AiAgentToolRegistration? registration)
        {
            if (BuiltInTools.IsReserved(request.Tool.Name))
            {
                var delegated = ReferenceEquals(request.Tool, BuiltInTools.SubagentDeclaration);
                return delegated == (registration is not null) && turn.LocalTools.Contains(request.Tool.Name) && BuiltInTools.Accepts(request);
            }
            return context is not null && (registration is null
                ? context.Tools.Contains(request.Tool)
                : ReferenceEquals(request.Tool, registration.Declaration));
        }

        private AiAgentOperation LocalOperation(AgentToolRequest request, bool fromScript)
        {
            var preview = request.Tool.Name switch
            {
                OfficeTool.Name => OfficePreview(request.Arguments.GetProperty("command")),
                JavaScriptTool.Name => InProcessHistory.Clean(request.Arguments.GetProperty("code").GetString() ?? throw Unsupported()),
                _ => AiAgentMcpSession.RedactArguments(request.Arguments.GetRawText()),
            };
            return new(request.Tool.Source, request.Tool.Name, preview, "1", default, async ct =>
            {
                var result = request.Tool.Name == JavaScriptTool.Name
                    ? await JavaScriptTool.ExecuteAsync(turn, request, JauntScript.RunAsync,
                        (child, token) => InvokeAsync(child, null, fromScript: true, token),
                        (bash, token) => RunBashAsync(bash, fromScript: true, token), ct).ConfigureAwait(false)
                    : await BuiltInTools.ExecuteAsync(lease.Metadata.Scope.WorkingDirectory, request, fromScript, ct).ConfigureAwait(false);
                return new(result.Status is "Completed" or "Truncated", result.Status, result.Output);
            });
        }

        private static string OfficePreview(JsonElement command)
        {
            if (command.ValueKind == JsonValueKind.String) return InProcessHistory.Clean(command.GetString() ?? throw Unsupported());
            // Preserve the exact argument boundaries when the caller supplied a pre-tokenized command.
            var preview = new JsonArray();
            foreach (var part in command.EnumerateArray())
            {
                preview.Add(JsonValue.Create(InProcessHistory.Clean(part.GetString() ?? throw Unsupported())));
            }
            return preview.ToJsonString();
        }

        // Keep the outer call exclusive while Jaunt waits for a single, separately approved child operation.
        private bool TryEnter(bool fromScript)
        {
            var expected = fromScript ? 1 : 0;
            return Interlocked.CompareExchange(ref _executing, expected + 1, expected) == expected;
        }

        private async Task<ToolResult> InvokeAsync(
            AgentToolRequest request, AiAgentToolRegistration? registration, bool fromScript, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            if (request.TurnId != turn.TurnId || string.IsNullOrWhiteSpace(request.CallId) || approval is null || !CanInvoke(request, registration)
                || (fromScript && (!BuiltInTools.IsReserved(request.Tool.Name) || request.Tool.Name == JavaScriptTool.Name))
                || !TryEnter(fromScript))
            {
                throw Unsupported();
            }

            try
            {
                if (!_calls.Add(request.CallId)) throw Unsupported();
                Flush();
                owner.ValidateExecution(turn, token);
                var operation = registration is not null ? AiAgentSessionServices.ResolveExtension(request, registration)
                    : BuiltInTools.IsReserved(request.Tool.Name) ? LocalOperation(request, fromScript) : context?.Resolve(request);
                var stamp = $"{request.Tool.Name}\n{operation?.Version}\n{request.Arguments.GetRawText()}";
                var pending = new FreeHandEvent(turn.TurnId, "tool")
                {
                    CallId = request.CallId,
                    ToolSource = operation?.Source ?? request.Tool.Source,
                    ToolName = operation?.Name ?? request.Tool.Name,
                    ArgumentsHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp))),
                    Status = "Pending",
                };
                var latest = pending;
                void Report(FreeHandEvent item)
                {
                    latest = item;
                    if (item.Kind == "decision") return;
                    lease.History(item);
                    if (!token.IsCancellationRequested)
                    {
                        owner.Emit(InProcessHistory.Tool(item, turn.SessionId, lease.Metadata.Scope.WorkingDirectory), token);
                    }
                }

                Report(pending);
                if (operation is null)
                {
                    var reason = AppLangResources.Get(AppLangResourceKind.AiAgentToolFailed);
                    Report(pending with { EventId = Guid.NewGuid(), Status = "Revoked", Text = reason });
                    return new("Revoked", reason);
                }

                try
                {
                    var result = await approval.RunToolAsync(lease, request, pending, operation,
                        () => owner.ValidateExecution(turn, token), Report, fromScript ? cancellationToken : token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    var text = InProcessHistory.Clean(result.Text);
                    var detail = result.Status switch
                    {
                        "Unknown" or "Timeout" => AppLangResources.Get(AppLangResourceKind.AiAgentMcpUnknown),
                        "ToolError" => AppLangResources.Get(AppLangResourceKind.AiAgentMcpToolError),
                        "ProtocolError" => AppLangResources.Get(AppLangResourceKind.AiAgentMcpProtocolError),
                        "InvalidArguments" => AppLangResources.Get(AppLangResourceKind.AiAgentInvalidArguments),
                        "Revoked" => AppLangResources.Get(AppLangResourceKind.AiAgentToolFailed),
                        _ => text,
                    };
                    Report(latest with
                    {
                        Kind = "tool",
                        EventId = Guid.NewGuid(),
                        Status = result.Succeeded ? "Completed" : result.Status,
                        Text = detail,
                        Truncated = result.Status == "Truncated",
                    });
                    return new(result.Status, detail);
                }
                catch (OperationCanceledException)
                {
                    Report(latest with { Kind = "tool", EventId = Guid.NewGuid(), Status = "Cancelled" });
                    throw;
                }
            }
            finally
            {
                Volatile.Write(ref _executing, fromScript ? 1 : 0);
            }
        }

        public Task<BashResult> InvokeBashAsync(BashRequest request, CancellationToken cancellationToken) =>
            RunBashAsync(request, fromScript: false, cancellationToken);

        private async Task<BashResult> RunBashAsync(BashRequest request, bool fromScript, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            if (request.TurnId != turn.TurnId || string.IsNullOrWhiteSpace(request.CallId)
                || request.TimeoutSeconds is < 1 or > 86400 || string.IsNullOrWhiteSpace(request.Command) || request.Command.Contains('\0')
                || !TryEnter(fromScript))
            {
                throw Unsupported();
            }

            try
            {
                if (!_calls.Add(request.CallId)) throw Unsupported();
                Flush();
                var pending = new FreeHandEvent(turn.TurnId, "tool")
                {
                    CallId = request.CallId,
                    Command = InProcessHistory.Clean(request.Command),
                    TimeoutSeconds = request.TimeoutSeconds,
                    Background = request.Background,
                    Status = "Pending",
                };
                string? requestId = null;
                string? source = null;
                void Report(FreeHandEvent item)
                {
                    requestId = item.RequestId;
                    source = item.Source;
                    if (item.Kind == "decision") return;
                    lease.History(item);
                    if (!token.IsCancellationRequested)
                    {
                        owner.Emit(InProcessHistory.Tool(item, turn.SessionId, lease.Metadata.Scope.WorkingDirectory), token);
                    }
                }

                Report(pending);
                BashResult result;
                try
                {
                    if (!turn.BashAvailable || approval is null || executor is null || executable is null || owner._jobs is not { } jobs)
                    {
                        result = new(BashStatus.Denied, null, AppLangResources.Get(AppLangResourceKind.FreeHandBashDenied), false);
                        requestId = Guid.NewGuid().ToString("N");
                        source = "Unavailable";
                        lease.Approval(pending with
                        {
                            Kind = "decision",
                            EventId = Guid.NewGuid(),
                            RequestId = requestId,
                            Status = "Denied",
                            Source = source,
                        });
                    }
                    else
                    {
                        result = await approval.RunAsync(lease, request, pending, executable, executor, jobs,
                            () => owner.ValidateExecution(turn, token), Report, owner.ReportJob, fromScript ? cancellationToken : token)
                            .ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    Report(pending with { EventId = Guid.NewGuid(), Status = "Cancelled", RequestId = requestId, Source = source });
                    throw;
                }
                // The start callback already recorded and displayed this tool before the job could exit.
                if (result.Status == BashStatus.BackgroundStarted) return result;
                var output = InProcessHistory.Clean(result.Output);
                if (result.Status == BashStatus.TimedOut) output = AppLangResources.Get(AppLangResourceKind.FreeHandBashTimeout) + "\n" + output;
                Report(pending with
                {
                    EventId = Guid.NewGuid(),
                    Status = result.Status.ToString(),
                    RequestId = requestId,
                    Source = source,
                    Text = output,
                    ExitCode = result.ExitCode,
                    Truncated = result.Truncated,
                });
                return result with { Output = output };
            }
            finally
            {
                Volatile.Write(ref _executing, fromScript ? 1 : 0);
            }
        }
    }

    private void ValidateExecution(FreeHandTurn turn, CancellationToken token)
    {
        lock (_gate)
        {
            if (_closed || _active?.Token != token || turn.SessionId != SessionId) throw new OperationCanceledException(token);
        }
        _ = ResolveForSession(turn.Model, _backend);
    }

    private void Emit(AcpRuntimeEvent item, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_closed || _active?.Token != token) return;
        }

        EventReceived?.Invoke(item);
    }

    private InProcessBackend ResolveForSession(string modelId, InProcessBackend expected)
    {
        var current = resolveModel(modelId);
        if (current.BackendRef != expected.BackendRef || current.Protocol != expected.Protocol || current.Endpoint != expected.Endpoint
            || current.ModelId != modelId)
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.FreeHandInvalidBinding));
        }

        return current;
    }

    public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        InProcessBackend previous;
        lock (_gate)
        {
            if (_active is not null) throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.AgentGuiToolRunning));
            previous = _backend;
        }

        var current = ResolveForSession(modelId, previous);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (SessionId is null) throw Unsupported();
            if (_active is not null) throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.AgentGuiToolRunning));
            _backend = current;
        }

        return Task.CompletedTask;
    }

    public Task WaitForIdleAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate) return _idle.WaitAsync(cancellationToken);
    }

    public Task CancelAsync()
    {
        lock (_gate)
        {
            return _active is null ? _idle : Task.WhenAll(_active.CancelAsync(), _idle);
        }
    }

    public Task CloseSessionAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _closed = true;
            return _closing ??= CloseCoreAsync(_idle, _active?.CancelAsync());
        }
    }

    private async Task CloseCoreAsync(Task idle, Task? cancellation)
    {
        try
        {
            // Stop earlier turns' jobs immediately, even if the current model stream is slow to cancel.
            var stopping = _jobs?.DisposeAsync().AsTask() ?? Task.CompletedTask;
            await Task.WhenAll(cancellation ?? Task.CompletedTask, idle, stopping).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (_services is not null) await _services.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                if (_lease is not null) await _lease.DisposeAsync().ConfigureAwait(false);
                _exited.TrySetResult();
            }
        }
    }

    public ValueTask DisposeAsync() => new(CloseSessionAsync());

    public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => throw Unsupported();
    public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => throw Unsupported();
    public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => throw Unsupported();
    public Task AuthenticateAsync(string methodId, IReadOnlyDictionary<string, string>? meta = null, CancellationToken cancellationToken = default) =>
        throw Unsupported();
    public Task LogoutAsync(CancellationToken cancellationToken = default) => throw Unsupported();
    public Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default) => throw Unsupported();
    public Task ArchiveSessionAsync(CancellationToken cancellationToken = default) => throw Unsupported();

    private static NotSupportedException Unsupported() => new(AppLangResources.Get(AppLangResourceKind.FreeHandUnsupported));
}
