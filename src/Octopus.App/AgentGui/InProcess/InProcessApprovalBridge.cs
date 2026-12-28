using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui.AiAgent;
using Octopus.App.AgentGui.Live;
using Octopus.App.Localization;
using Octopus.Core.Agents;
using Octopus.FreeHand;
using Octopus.FreeHand.Sessions;
using Octopus.FreeHand.Shell;
using Octopus.Runtime.AiAgent;

namespace Octopus.App.AgentGui.InProcess;

internal sealed class InProcessApprovalBridge
{
    private readonly Lock _gate = new();
    private string _mode = PermissionModes.Default;
    private long _revision;
    private bool _fullAllowed = true;

    internal Func<AcpPermissionRequest, bool, CancellationToken, Task<InProcessCardDecision>>? DecideAsync { get; set; }

    internal bool FullAllowed
    {
        get { lock (_gate) return _fullAllowed; }
        set
        {
            lock (_gate)
            {
                _fullAllowed = value;
                if (value || _mode != PermissionModes.Full) return;
                // An automatic grant must stay expired even if the team later lifts its restriction.
                _mode = PermissionModes.Default;
                _revision++;
            }
        }
    }

    private static JsonElement PluginInput(BashRequest request)
    {
        // Approval hooks receive the original tool arguments. This payload never goes into the journals.
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("command", request.Command);
            json.WriteString("description", request.Description);
            json.WriteNumber("timeout_s", request.TimeoutSeconds);
            json.WriteBoolean("background", request.Background);
            json.WriteEndObject();
        }
        return JsonElement.Parse(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
    }

    internal void SetMode(string mode)
    {
        lock (_gate)
        {
            var next = _fullAllowed && mode == PermissionModes.Full ? PermissionModes.Full : PermissionModes.Default;
            if (_mode == next) return;
            _mode = next;
            _revision++;
        }
    }

    private sealed record Decision(FreeHandEvent Audit, InProcessDecisionSource Source, bool Allowed);

    private async Task<Decision> DecideToolAsync(FreeHandSessionLease lease, FreeHandEvent pending, string command,
        JsonElement arguments, string detail, bool requireManual, Action<FreeHandEvent> report, CancellationToken cancellationToken)
    {
        var meta = lease.Metadata;
        var directory = meta.Scope.WorkingDirectory;
        var decide = DecideAsync ?? throw new InvalidOperationException();
        cancellationToken.ThrowIfCancellationRequested();
        string mode;
        long revision;
        lock (_gate) (mode, revision) = (_mode, _revision);
        var full = mode == PermissionModes.Full && !requireManual;
        var requestId = Guid.NewGuid().ToString("N");
        var allow = requestId + "/allow";
        var reject = requestId + "/reject";
        var tool = InProcessHistory.Tool(pending, meta.SessionId, directory).Update;
        tool.Command = command;
        tool.RawInput = arguments;
        var card = new AcpPermissionRequest
        {
            RequestId = requestId,
            SessionId = meta.SessionId,
            ToolCall = tool,
            ActionDetail = detail,
            RequireManualApproval = !full,
            Options =
            [
                new() { OptionId = allow, Kind = "allow_once", Name = AppLangResources.Get(AppLangResourceKind.FreeHandAllowOnce) },
                new() { OptionId = reject, Kind = "reject_once", Name = AppLangResources.Get(AppLangResourceKind.FreeHandRejectOnce) },
            ],
        };
        var audit = pending with
        {
            Kind = "request",
            RequestId = requestId,
            Mode = mode,
            ModeRevision = revision,
            EventId = Guid.NewGuid(),
        };
        lease.Approval(audit);
        var decision = await decide(card, full, cancellationToken).ConfigureAwait(false);
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var source = cancellationToken.IsCancellationRequested ? InProcessDecisionSource.Cancelled : decision.Source;
        var allowed = decision.OptionId == allow && (source == InProcessDecisionSource.User || (full && source == InProcessDecisionSource.Full));
        audit = audit with { Source = source.ToString() };

        lease.Approval(audit with { Kind = "decision", EventId = Guid.NewGuid(), Status = allowed ? "Allowed" : "Denied" });
        report(audit with { Kind = "decision" });
        if (source == InProcessDecisionSource.Cancelled) throw new OperationCanceledException(cancellationToken);
        return new(audit, source, allowed);
    }

    internal async Task<AiAgentMcpResult> RunToolAsync(FreeHandSessionLease lease, AgentToolRequest request,
        FreeHandEvent pending, AiAgentOperation operation, Action validate, Action<FreeHandEvent> report, CancellationToken cancellationToken)
    {
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, operation.Revoked);
        var token = execution.Token;
        // The card title already identifies the source and tool. Show the target and the sanitized arguments separately.
        var detail = operation.ArgumentsPreview is null ? string.Empty : operation.Detail;
        var command = operation.ArgumentsPreview ?? operation.Detail;
        var manual = false;
        try
        {
            while (true)
            {
                var decision = await DecideToolAsync(lease, pending, command, request.Arguments, detail,
                    manual, report, token).ConfigureAwait(false);
                var audit = decision.Audit;
                void Record(string kind, string status) =>
                    lease.Approval(audit with { Kind = kind, Status = status, EventId = Guid.NewGuid() });
                if (!decision.Allowed)
                {
                    var reason = decision.Source == InProcessDecisionSource.Timeout
                        ? AppLangResourceKind.AiAgentToolTimeout : AppLangResourceKind.AiAgentToolDenied;
                    return new(false, "Denied", AppLangResources.Get(reason));
                }

                bool IsCurrent() => decision.Source != InProcessDecisionSource.Full || audit.ModeRevision == _revision;
                token.ThrowIfCancellationRequested();
                validate();
                bool current;
                lock (_gate) current = IsCurrent();
                Task<AiAgentMcpResult>? running = null;
                if (current)
                {
                    // History writes and UI callbacks can fail or change the policy. Never start an operation before they return.
                    report(audit with { Kind = "tool", Status = "Running", EventId = Guid.NewGuid() });
                    validate();
                    lock (_gate)
                    {
                        token.ThrowIfCancellationRequested();
                        if (IsCurrent())
                        {
                            Record("started", "Running");
                            running = operation.ExecuteAsync(token);
                        }
                    }
                }
                if (running is null)
                {
                    Record("finished", "Expired");
                    manual = true;
                    continue;
                }

                try
                {
                    var result = await running.ConfigureAwait(false);
                    Record("finished", result.Status);
                    return result;
                }
                catch (OperationCanceledException)
                {
                    Record("finished", "Cancelled");
                    throw;
                }
            }
        }
        catch (OperationCanceledException) when (operation.Revoked.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return new(false, "Revoked", AppLangResources.Get(AppLangResourceKind.AiAgentToolFailed));
        }
    }

    internal async Task<BashResult> RunAsync(FreeHandSessionLease lease, BashRequest request, FreeHandEvent pending,
        string executable, IFreeHandShell shell, BackgroundJobRegistry jobs, Action validate, Action<FreeHandEvent> report,
        Action<FreeHandEvent> reportJob, CancellationToken cancellationToken)
    {
        var meta = lease.Metadata;
        var directory = meta.Scope.WorkingDirectory;
        var detail = string.Format(CultureInfo.CurrentCulture,
            AppLangResources.Get(request.Background ? AppLangResourceKind.FreeHandBackgroundDetail : AppLangResourceKind.FreeHandBashDetail),
            directory, request.TimeoutSeconds);
        var requireManual = false;
        while (true)
        {
            var decision = await DecideToolAsync(lease, pending, request.Command, PluginInput(request), detail,
                requireManual, report, cancellationToken).ConfigureAwait(false);
            var audit = decision.Audit;
            var source = decision.Source;
            var revision = audit.ModeRevision;
            var requestId = audit.RequestId;
            void Record(string kind, string status, int? exitCode = null) =>
                lease.Approval(audit with { Kind = kind, Status = status, EventId = Guid.NewGuid(), ExitCode = exitCode });

            if (!decision.Allowed)
            {
                var reason = source == InProcessDecisionSource.Timeout ? AppLangResourceKind.FreeHandApprovalTimeout
                    : source == InProcessDecisionSource.Plugin ? AppLangResourceKind.FreeHandPluginDenied : AppLangResourceKind.FreeHandBashDenied;
                return new(BashStatus.Denied, null, AppLangResources.Get(reason), false);
            }

            using var execution = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task<BashResult>? running = null;
            var spawned = false;
            try
            {
                validate();
                lock (_gate)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // A pending manual card always needs an explicit choice. An automatic grant expires on any mode change.
                    if (source != InProcessDecisionSource.Full || revision == _revision)
                    {
                        if (request.Background)
                        {
                            running = jobs.StartAsync(shell, executable, directory, request, started =>
                            {
                                spawned = true;
                                var launch = audit with { JobId = started.JobId, Status = "Running", EventId = Guid.NewGuid(), Kind = "started" };
                                lease.Approval(launch);
                                report(launch with { Kind = "tool", Status = "BackgroundStarted", EventId = Guid.NewGuid() });
                                reportJob(launch);
                            }, Completion(audit, reportJob), cancellationToken);
                        }
                        else
                        {
                            running = shell.RunAsync(executable, directory, request, execution.Token);
                        }
                    }
                }
                if (running is null)
                {
                    Record("finished", "Expired");
                    requireManual = true;
                    continue;
                }
                if (request.Background) return await running.ConfigureAwait(false);
                try
                {
                    Record("started", "Running");
                    report(pending with { EventId = Guid.NewGuid(), Status = "Running", RequestId = requestId, Source = audit.Source });
                }
                catch
                {
                    await execution.CancelAsync().ConfigureAwait(false);
                    try { await running.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (execution.IsCancellationRequested) { }
                    throw;
                }
                var result = await running.ConfigureAwait(false);
                Record("finished", result.Status.ToString(), result.ExitCode);
                return result;
            }
            catch (OperationCanceledException)
            {
                Record("finished", "Cancelled");
                throw;
            }
            catch (Exception error) when (!spawned && running is null &&
                error is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
            {
                Record("finished", "Failed");
                return new(BashStatus.Failed, null, AppLangResources.Get(AppLangResourceKind.FreeHandBashFailed), false);
            }
        }
    }

    // Retain only the sanitized audit record and a session callback while the job outlives its turn.
    private static Action<BashResult> Completion(FreeHandEvent audit, Action<FreeHandEvent> reportJob) =>
        result => reportJob(audit with
        {
            Kind = "job",
            EventId = Guid.NewGuid(),
            JobId = result.JobId,
            Status = result.Status.ToString(),
            ExitCode = result.ExitCode,
            Truncated = result.Truncated,
        });
}
