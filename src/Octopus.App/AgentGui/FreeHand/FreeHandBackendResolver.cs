using Octopus.App.Bots;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;

namespace Octopus.App.AgentGui.FreeHand;

// The preview has no provider credentials. Keep admission independent of CLI profiles and materialization.
internal sealed class FreeHandBackendResolver(DesktopAgentCatalog catalog, ITeamConfigService? teamConfig = null)
{
    internal AppLangResourceKind? UnavailableReason(
        Project project, string? workspaceId, string? workingDirectory, AgentLaunchOptions? launch = null)
    {
        if (!catalog.Enabled) return AppLangResourceKind.FreeHandDisabled;

        var workspace = ExecutionTargets.FindWorkspace(project, workspaceId);
        if (!ExecutionTargets.For(project, workspace).IsLocal
            || workspace?.Device is not null || workspace?.OriginDeviceId is not null
            || project.Sandbox?.Enabled == true || workspace?.Sandbox is not null
            || project.Id.StartsWith(BotService.BackingProjectPrefix, StringComparison.Ordinal)
            || launch?.Surface is AgentSurface.Terminal
            || launch?.CollabTaskId is not null || launch?.CollabThreadId is not null || launch?.CollabDeliveryId is not null
            || launch?.DraftSourceItemId is not null || launch?.ForkedTimelineSeedId is not null)
        {
            return AppLangResourceKind.FreeHandLocalOnly;
        }

        if (teamConfig?.ResolveEnforcedPolicy(project)?.EnforceTeamProvider == true) return AppLangResourceKind.FreeHandTeamPolicy;

        var root = workspace?.Path ?? project.Path;
        if ((!string.IsNullOrEmpty(workspaceId) && workspace is null)
            || !IsLocalDirectory(project.Path) || !IsLocalDirectory(root)
            || (!string.IsNullOrWhiteSpace(workingDirectory) && !MatchesRoot(root, workingDirectory)))
        {
            return AppLangResourceKind.FreeHandInvalidBinding;
        }

        return launch is { Resume: true } || !string.IsNullOrWhiteSpace(launch?.SessionId)
            ? AppLangResourceKind.FreeHandResumeUnsupported
            : null;
    }

    internal AppLangResourceKind? ItemUnavailableReason(Project project, ProjectItem item)
    {
        var reason = UnavailableReason(project, item.WorkspaceId, item.WorkingDirectory, item.Launch);
        if (reason is not null) return reason;

        return item.Kind == ProjectItemKind.Agent && item.Surface == AgentSurface.Gui && FreeHandDefinition.IsFreeHand(item.AgentId)
            && item.ParentItemId is null && item.CollabOriginDeviceId is null && item.CollabIsolation is null
            && item.RemoteHostId is null && item.AgentSegments is not { Count: > 1 }
            ? null
            : AppLangResourceKind.FreeHandLocalOnly;
    }

    internal void ValidateBinding(IProjectService projects, FreeHandBinding? binding, string agentId, string workingDirectory)
    {
        // A tab can outlive a workspace relocation or a switch to an isolated execution target.
        if (binding is null || !FreeHandDefinition.IsFreeHand(agentId)
            || projects.FindProjectOf(binding.ItemId) is not { } project || project.Id != binding.ProjectId
            || projects.FindItem(binding.ItemId) is not { } item || item.WorkspaceId != binding.WorkspaceId)
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.FreeHandInvalidBinding));
        }

        if (ItemUnavailableReason(project, item) is { } reason)
        {
            throw new InvalidOperationException(AppLangResources.Get(reason));
        }

        var root = ExecutionTargets.FindWorkspace(project, item.WorkspaceId)?.Path ?? project.Path;
        if (!MatchesRoot(root, workingDirectory))
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.FreeHandInvalidBinding));
        }
    }

    private static bool IsLocalDirectory(string path) =>
        Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal)
        && !path.StartsWith("//", StringComparison.Ordinal) && Directory.Exists(path);

    private static bool MatchesRoot(string root, string path) =>
        IsLocalDirectory(path) && Path.GetRelativePath(root, path) == ".";
}
