using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui.Live;
using Octopus.App.Localization;
using Octopus.Core.Agents;
using Octopus.FreeHand;
using Octopus.FreeHand.Sessions;
using Octopus.FreeHand.Shell;

namespace Octopus.App.AgentGui.FreeHand;

internal sealed class FreeHandApprovalBridge
{
    private readonly Lock _gate = new();
    private string _mode = PermissionModes.Default;
    private long _revision;

    internal Func<AcpPermissionRequest, bool, CancellationToken, Task<FreeHandCardDecision>>? DecideAsync { get; set; }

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
            var next = mode == PermissionModes.Full ? PermissionModes.Full : PermissionModes.Default;
            if (_mode == next) return;
            _mode = next;
            _revision++;
        }
    }

    internal async Task<BashResult> RunAsync(FreeHandSessionLease lease, BashRequest request, FreeHandEvent pending,
        string executable, IFreeHandShell shell, BackgroundJobRegistry jobs, Action validate, Action<FreeHandEvent> report,
        Action<FreeHandEvent> reportJob, CancellationToken cancellationToken)
    {
        var meta = lease.Metadata;
        var directory = meta.Scope.WorkingDirectory;
        var decide = DecideAsync ?? throw new InvalidOperationException();
        var requireManual = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string mode;
            long revision;
            lock (_gate) (mode, revision) = (_mode, _revision);
            var full = mode == PermissionModes.Full && !requireManual;
            var requestId = Guid.NewGuid().ToString("N");
            var allow = requestId + "/allow";
            var reject = requestId + "/reject";
            var tool = FreeHandHistory.Tool(pending, meta.SessionId, directory).Update;
            tool.Command = request.Command;
            tool.RawInput = PluginInput(request);
            var card = new AcpPermissionRequest
            {
                RequestId = requestId,
                SessionId = meta.SessionId,
                ToolCall = tool,
                ActionDetail = string.Format(CultureInfo.CurrentCulture,
                    AppLangResources.Get(request.Background ? AppLangResourceKind.FreeHandBackgroundDetail : AppLangResourceKind.FreeHandBashDetail),
                    directory, request.TimeoutSeconds),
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
            var source = cancellationToken.IsCancellationRequested ? FreeHandDecisionSource.Cancelled : decision.Source;
            var allowed = decision.OptionId == allow && (source == FreeHandDecisionSource.User || (full && source == FreeHandDecisionSource.Full));
            audit = audit with { Source = source.ToString() };
            void Record(string kind, string status, int? exitCode = null) =>
                lease.Approval(audit with { Kind = kind, Status = status, EventId = Guid.NewGuid(), ExitCode = exitCode });

            // An unavailable audit trail prevents execution. The decision is durable before the process can start.
            Record("decision", allowed ? "Allowed" : "Denied");
            report(audit with { Kind = "decision" });
            if (!allowed)
            {
                if (source == FreeHandDecisionSource.Cancelled) throw new OperationCanceledException(cancellationToken);
                var reason = source == FreeHandDecisionSource.Timeout ? AppLangResourceKind.FreeHandApprovalTimeout
                    : source == FreeHandDecisionSource.Plugin ? AppLangResourceKind.FreeHandPluginDenied : AppLangResourceKind.FreeHandBashDenied;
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
                    if (source != FreeHandDecisionSource.Full || revision == _revision)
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
