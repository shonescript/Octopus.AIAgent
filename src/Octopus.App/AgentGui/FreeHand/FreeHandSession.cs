using System.Text.Json;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;
using Octopus.App.Localization;
using Octopus.FreeHand;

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
    IFreeHandLoop loop) : IAcpSession, IFreeHandPromptSession
{
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _active;
    private Task _idle = Task.CompletedTask;
    private FreeHandBackend _backend = initialBackend;
    private bool _closed;

    public event Action<AcpRuntimeEvent>? EventReceived;

    public string? SessionId { get; private set; }
    public bool IsConnected { get { lock (_gate) return !_closed && SessionId is not null; } }
    public bool IsAwaitingIdle { get { lock (_gate) return _active is not null; } }
    public Task ProcessExited => _exited.Task;
    public AcpInitializeResult Initialized { get; } = new();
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

    public Task<AcpSessionStartResult> StartAsync(
        string workingDirectory,
        IReadOnlyList<string>? additionalDirectories = null,
        string? resumeSessionId = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(resumeSessionId))
        {
            throw new NotSupportedException(AppLangResources.Get(AppLangResourceKind.FreeHandResumeUnsupported));
        }

        if (workingDirectory != directory || !Directory.Exists(workingDirectory) || additionalDirectories is { Count: > 0 })
        {
            throw Unsupported();
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (SessionId is not null) throw Unsupported();

            SessionId = $"fh-{Guid.NewGuid():N}";
            return Task.FromResult(new AcpSessionStartResult { SessionId = SessionId, Models = Models });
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
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            sessionId = SessionId ?? throw Unsupported();
            if (_active is not null) throw new AcpPriorTurnNotIdleException();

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
            var accepted = false;
            var turn = new FreeHandTurn(sessionId, submission.TurnId, current.ModelId, submission.WirePrompt, submission.SelectedPaths)
            {
                Protocol = FreeHandProtocol.Responses,
                Headers = current.Headers,
                WorkingDirectory = directory,
                ContextDirectory = Path.Combine(projectDirectory, sessionId),
                OnAccepted = () =>
                {
                    if (accepted) return;
                    accepted = true;
                    onPromptWritten?.Invoke();
                },
                SimulateBash = true,
            };
            var host = new TurnHost(this, turn, token);
            try
            {
                var usage = await loop.RunAsync(current.Endpoint, key, turn, host, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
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

    private sealed class TurnHost(FreeHandSession owner, FreeHandTurn turn, CancellationToken token) : IFreeHandTurnHost
    {
        public ValueTask WriteTextAsync(string messageId, string delta, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            owner.Emit(new AcpTextDeltaEvent("assistant", delta, messageId) { SessionId = turn.SessionId }, token);
            return ValueTask.CompletedTask;
        }

        public Task<BashResult> InvokeBashAsync(BashRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.TurnId != turn.TurnId) throw Unsupported();

            // Keep model requests visible while no approval gate or executable shell is installed.
            var reason = AppLangResources.Get(AppLangResourceKind.FreeHandBashDenied);
            var callId = $"{turn.SessionId}/{turn.TurnId:N}/{request.CallId}";
            var command = AwSessionTranscriptExporter.SanitizeText(request.Command, maskHomeDirectory: false);
            void EmitTool(bool denied) => owner.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
            {
                ToolCallId = callId,
                Title = reason,
                Name = "bash",
                Kind = "execute",
                Command = command,
                WorkingDirectory = turn.WorkingDirectory,
                Status = denied ? "failed" : "pending",
                Stderr = denied ? reason : null,
            })
            { SessionId = turn.SessionId, IsToolCallUpdate = denied }, token);

            EmitTool(denied: false);
            EmitTool(denied: true);
            return Task.FromResult(new BashResult(BashStatus.Denied, null, reason, Truncated: false));
        }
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

    public async Task CloseSessionAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate) _closed = true;
        await CancelAsync().ConfigureAwait(false);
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
