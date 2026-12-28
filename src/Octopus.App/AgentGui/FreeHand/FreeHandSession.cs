using System.Text;
using System.Text.Json;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;
using Octopus.App.Localization;
using Octopus.FreeHand;
using Octopus.FreeHand.Sessions;
using Octopus.FreeHand.Shell;
using Octopus.Platform;

namespace Octopus.App.AgentGui.FreeHand;

internal sealed record FreeHandSubmission(Guid TurnId, string VisibleText, string WirePrompt, IReadOnlyList<string> SelectedPaths)
{
    internal static FreeHandSubmission Create(string visibleText, string wirePrompt, IReadOnlyList<AcpPromptAttachment>? attachments)
    {
        if (attachments?.Any(static item => item.Kind != "file" || !Path.IsPathFullyQualified(item.Path)
            || item.Path.StartsWith(@"\\", StringComparison.Ordinal) || item.Path.StartsWith("//", StringComparison.Ordinal)
            || item.Base64Data is not null || item.TextContent is not null) == true)
        {
            throw new NotSupportedException(AppLangResources.Get(AppLangResourceKind.FreeHandUnsupportedAttachment));
        }

        return new(Guid.NewGuid(), visibleText, wirePrompt, attachments?.Select(static item => item.Path).ToArray() ?? []);
    }
}

internal interface IFreeHandPromptSession
{
    Task<AcpPromptResult> SubmitAsync(FreeHandSubmission submission, Action? onPromptWritten, CancellationToken cancellationToken);
}

internal sealed class FreeHandSession(
    FreeHandBackend initialBackend,
    string directory,
    string projectDirectory,
    Func<string?, FreeHandBackend> resolveModel,
    Func<FreeHandBackend, CancellationToken, Task<string?>> readSecretAsync,
    IFreeHandLoop loop,
    FreeHandBinding? binding = null,
    IBashLocator? locator = null,
    IFreeHandShell? shell = null) : IAcpSession, IFreeHandPromptSession
{
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _active;
    private Task _idle = Task.CompletedTask;
    private FreeHandBackend _backend = initialBackend;
    private bool _closed;
    private readonly FreeHandSessionStore _store = new(projectDirectory, binding is null
        ? new FreeHandScope(Path.GetFileName(projectDirectory), null, directory, initialBackend.BackendRef)
        : FreeHandHistory.Scope(binding, directory));
    private FreeHandSessionLease? _lease;
    private FreeHandReplay? _replay;
    private Task? _closing;

    internal bool ContextDamaged => _lease?.ContextDamaged == true;

    internal FreeHandReplay? TakeReplay() => Interlocked.Exchange(ref _replay, null);

    private string? DetectBash()
    {
        var path = shell is not null && binding?.Approval.DecideAsync is not null ? locator?.FindBash() : null;
        binding?.BashAvailabilityChanged?.Invoke(path is not null);
        return path;
    }

    public event Action<AcpRuntimeEvent>? EventReceived;

    public string? SessionId { get; private set; }
    public bool IsConnected { get { lock (_gate) return !_closed && SessionId is not null; } }
    public bool IsAwaitingIdle { get { lock (_gate) return _active is not null; } }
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
            lock (_gate)
            {
                _lease = lease;
                ObjectDisposedException.ThrowIf(_closed, this);
                SessionId = lease.Metadata.SessionId;
            }
            _ = DetectBash();
            foreach (var item in lease.Replay)
            {
                cancellationToken.ThrowIfCancellationRequested();
                (_replay ??= new()).Include(item);
                if (FreeHandHistory.Replay(item, SessionId, directory) is { } evt) EventReceived?.Invoke(evt);
            }
            lease.ReleaseReplayBuffer();
            if (lease.IncompleteTail) Notice(AppLangResourceKind.FreeHandIncompleteTail);
            return new() { SessionId = SessionId, Kind = resumeSessionId is null ? "new" : "load", Models = Models };
        }
        catch (Exception error) when (FreeHandHistory.IsStorageError(error))
        {
            throw FreeHandHistory.StorageError(error);
        }
        finally
        {
            opening.TrySetResult();
        }
    }

    private void Notice(AppLangResourceKind message) =>
        EventReceived?.Invoke(new AcpSessionNoticeEvent(new() { Title = AppLangResources.Get(message) }) { SessionId = SessionId });

    public async Task<AcpSessionListResult> ListSessionsAsync(
        string? workingDirectory = null, string? cursor = null, CancellationToken cancellationToken = default)
    {
        if (workingDirectory is not null && Path.GetRelativePath(directory, workingDirectory) != ".") return new();
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        return FreeHandHistory.Page(_store, cursor, cancellationToken);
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
        SubmitAsync(FreeHandSubmission.Create(text, text, attachments), onPromptWritten, cancellationToken);

    public async Task<AcpPromptResult> SubmitAsync(FreeHandSubmission submission, Action? onPromptWritten, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var active = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FreeHandBackend backend;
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
            var executable = DetectBash();
            var accepted = false;
            var turn = new FreeHandTurn(sessionId, submission.TurnId, current.ModelId, submission.WirePrompt, submission.SelectedPaths)
            {
                Protocol = FreeHandProtocol.Responses,
                Headers = current.Headers,
                WorkingDirectory = directory,
                ContextDirectory = lease.DirectoryPath,
                RequireExistingContext = true,
                BashAvailable = executable is not null,
                OnInvalidContextEdit = () => Notice(AppLangResourceKind.FreeHandInvalidEdit),
                OnAccepted = () =>
                {
                    if (accepted) return;
                    accepted = true;
                    onPromptWritten?.Invoke();
                },
                SimulateBash = false,
            };
            var host = new TurnHost(this, turn, lease, binding?.Approval, shell, executable, token);
            try
            {
                lease.BeginTurn(turn.TurnId, current.ModelId, FreeHandHistory.Clean(submission.VisibleText),
                    submission.SelectedPaths.Select(FreeHandHistory.Clean).ToArray());
                TurnUsage? usage = null;
                try
                {
                    usage = await loop.RunAsync(current.Endpoint, key, turn, host, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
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
                idle.TrySetResult();
            }
        }
    }

    private sealed class TurnHost(FreeHandSession owner, FreeHandTurn turn, FreeHandSessionLease lease, FreeHandApprovalBridge? approval,
        IFreeHandShell? executor, string? executable, CancellationToken token) : IFreeHandTurnHost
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
            lease.History(new(turn.TurnId, "text") { Text = FreeHandHistory.Clean(_text.ToString()), MessageId = _messageId });
            _text.Clear();
        }

        public async Task<BashResult> InvokeBashAsync(BashRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            if (request.TurnId != turn.TurnId || string.IsNullOrWhiteSpace(request.CallId)
                || request.TimeoutSeconds is < 1 or > 86400 || string.IsNullOrWhiteSpace(request.Command) || request.Command.Contains('\0')
                || Interlocked.Exchange(ref _executing, 1) != 0)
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
                    Command = FreeHandHistory.Clean(request.Command),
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
                        owner.Emit(FreeHandHistory.Tool(item, turn.SessionId, lease.Metadata.Scope.WorkingDirectory), token);
                    }
                }

                Report(pending);
                BashResult result;
                try
                {
                    if (approval is null || executor is null || executable is null || request.Background)
                    {
                        var reason = request.Background ? AppLangResourceKind.FreeHandBackgroundUnsupported : AppLangResourceKind.FreeHandBashDenied;
                        result = new(BashStatus.Denied, null, AppLangResources.Get(reason), false);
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
                        result = await approval.RunAsync(lease, request, pending, executable, executor,
                            () => owner.ValidateExecution(turn, token), Report, token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    Report(pending with { EventId = Guid.NewGuid(), Status = "Cancelled", RequestId = requestId, Source = source });
                    throw;
                }
                var output = FreeHandHistory.Clean(result.Output);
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
                Volatile.Write(ref _executing, 0);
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

    private FreeHandBackend ResolveForSession(string modelId, FreeHandBackend expected)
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
        FreeHandBackend previous;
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
            return _active is null ? Task.CompletedTask : Task.WhenAll(_active.CancelAsync(), _idle);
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
        if (cancellation is not null) await cancellation.ConfigureAwait(false);
        await idle.ConfigureAwait(false);
        if (_lease is not null) await _lease.DisposeAsync().ConfigureAwait(false);
        _exited.TrySetResult();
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
