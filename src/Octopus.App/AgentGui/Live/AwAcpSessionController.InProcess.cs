using System.Text;
using Octopus.App.AgentGui.InProcess;
using Octopus.App.Localization;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Skills;

namespace Octopus.App.AgentGui.Live;

public sealed partial class AwAcpSessionController
{
    private IReadOnlyList<string> SetAiAgentServer(string name, bool enabled)
    {
        if (InProcess is not { } binding) throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.FreeHandInvalidBinding));
        var selected = new List<string>();
        RunOnUi(() =>
        {
            for (var i = 0; i < State.SessionMcpServers.Count; i++)
            {
                var server = State.SessionMcpServers[i];
                if (string.Equals(server.Name, name.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    server = server with
                    {
                        IsEnabled = enabled,
                        State = enabled ? "selected" : "disabled",
                        Reason = AppLangResources.Get(enabled ? AppLangResourceKind.AiAgentMcpSelected : AppLangResourceKind.AiAgentMcpOff),
                    };
                    State.SessionMcpServers[i] = server;
                }
                if (server.IsEnabled) selected.Add(server.Name);
            }
            SessionMcpServerNames = selected;
            lock (binding.SelectionGate)
            {
                binding.McpServers = selected;
                binding.PendingMcpSessionId = SessionId ?? ConfiguredResumeSessionId;
            }
            State.HasPendingSessionMcpChanges = false;
            State.McpServerCount = State.SessionMcpServers.Count(static server => server.IsLoaded);
        });
        try
        {
            (_transport as AwAcpAgentTransport)?.InProcessSession?.SetMcpSelection(selected);
        }
        catch (Exception error) when (InProcessHistory.IsStorageError(error) || error is InvalidOperationException)
        {
            RunOnUi(() => State.ErrorBanner = AppLangResources.Get(AppLangResourceKind.AiAgentMcpSaveFailed));
        }
        return selected;
    }

    private async Task<InProcessSubmission> PrepareAiAgentInputAsync(
        InProcessSubmission submission, AwComposerSendPayload? payload, CancellationToken cancellationToken)
    {
        var roleId = payload is null ? State.Composer.SelectedCustomAgentId : payload.CustomAgentId;
        string? role = null;
        if (!string.IsNullOrWhiteSpace(roleId))
        {
            // Re-resolve the selection after queueing. A deleted or disabled role must not silently fall back.
            var file = RefreshCustomAgents().FirstOrDefault(a => string.Equals(a.Name, roleId, StringComparison.OrdinalIgnoreCase));
            if (file is not null && AgentCustomizationService.ReadBounded(file.SourcePath,
                    file.Scope == SkillInstallScope.ProjectLocal) is { } body)
            {
                role = CustomAgentPromptTracker.BuildActivation(file.DisplayName, body);
            }
            if (role is null)
            {
                throw new InvalidOperationException(AppLangResources.Format(AppLangResourceKind.AgentGuiCustomAgentUnreadable, roleId));
            }
        }

        var context = new StringBuilder();
        if (payload?.PluginContextMentions is { Count: > 0 } mentions && PluginHost is { } plugins)
        {
            foreach (var mention in mentions)
            {
                var text = await plugins.Agents.ResolveContextAsync(mention.ProviderId, mention.ItemId,
                    State.WorkingDirectory, State.AgentId, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(text)) context.AppendLine(text);
            }
        }
        AwWorkflowTaskItem[] tasks = [];
        RunOnUi(() => tasks = [.. State.ActivityTray.WorkflowTasks]);
        return submission with
        {
            Skills = payload?.Skills?.ToArray() ?? [],
            CustomAgentId = roleId,
            RoleInstructions = role,
            PluginContext = context.ToString(),
            Tasks = tasks,
        };
    }

    internal async Task<bool> StopInProcessJobAsync(string jobId)
    {
        if (_disposed || _transport is not AwAcpAgentTransport { InProcessSession: { } session }) return false;
        try
        {
            return await session.StopJobAsync(jobId).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            PostOnUi(() =>
            {
                if (!_disposed && (_transport as AwAcpAgentTransport)?.InProcessSession == session)
                {
                    State.ErrorBanner = AppLangResources.Get(AppLangResourceKind.AgentGuiBgBashStopFailed);
                }
            });
            return false;
        }
    }

    private void RestoreInProcessBackup() => _ = RestoreInProcessBackupAsync(_lifetimeCts.Token);

    internal async Task RestoreInProcessBackupAsync(CancellationToken cancellationToken)
    {
        if (_disposed || _transport is not AwAcpAgentTransport { InProcessSession: { ContextDamaged: true } session }) return;
        try
        {
            await session.RestoreBackupAsync(cancellationToken).ConfigureAwait(false);
            RunOnUi(() =>
            {
                if (session.ContextDamaged || (_transport as AwAcpAgentTransport)?.InProcessSession != session) return;
                State.Composer.InProcessReadOnly = false;
                State.ErrorBanner = null;
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
        {
            RunOnUi(() =>
            {
                if (session.ContextDamaged && (_transport as AwAcpAgentTransport)?.InProcessSession == session)
                {
                    State.ErrorBanner = AppLangResources.Get(AppLangResourceKind.FreeHandRestoreFailed);
                }
            });
        }
    }
}
