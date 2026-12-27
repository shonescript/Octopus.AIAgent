using AwAUI.UI;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.FreeHand;
using Octopus.App.AgentGui.Live;
using Octopus.App.Localization;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;

namespace Octopus.App.Runtime;

public sealed partial class AwWorkbenchRuntime
{
    internal FreeHandBackendResolver? FreeHandBackend { get; init; }

    internal IAgentCatalog ExternalAgentCatalog => (_agentCatalog as DesktopAgentCatalog)?.Inner ?? _agentCatalog;

    internal bool CanUseFreeHand(string? workspaceId = null) =>
        _projects.Current is { } project && !SidebarState.IsBotMode
        && FreeHandBackend is { } resolver && resolver.UnavailableReason(project, workspaceId, null) is null;

    private bool RefuseFreeHandLaunch(Project project, string? workspaceId, string? workingDirectory, AgentLaunchOptions? launch)
    {
        var reason = FreeHandBackend is null ? AppLangResourceKind.FreeHandDisabled
            : SidebarState.IsBotMode ? AppLangResourceKind.FreeHandLocalOnly
            : FreeHandBackend.UnavailableReason(project, workspaceId, workingDirectory, launch);
        if (reason is null) return false;
        ExplainFreeHandRestriction(reason.Value);
        return true;
    }

    private void ExplainFreeHandRestriction(AppLangResourceKind reason) =>
        _ = Dialogs.ConfirmAsync("FreeHand", AppLangResources.Get(reason), AppLangResources.Get(AppLangResourceKind.RemoteOk));

    private static AgentLaunchOptions PreviewLaunch(AgentLaunchOptions? launch) => new()
    {
        Surface = AgentSurface.Gui,
        Prompt = launch?.Prompt,
        DraftText = launch?.DraftText,
        Permission = launch?.Permission == PermissionModes.Full ? PermissionModes.Full : PermissionModes.Default,
        McpServers = [],
    };

    private IAwTabContent CreateFreeHandTabContent(Project project, ProjectItem item)
    {
        var reason = FreeHandBackend is null ? AppLangResourceKind.FreeHandDisabled : FreeHandBackend.ItemUnavailableReason(project, item);
        if (reason is null) return CreateAgentTabContent(project, item);

        // This also handles old terminal-shaped items when the feature is disabled. Never fall through to the CLI.
        Text CreateNotice() => new(AppLangResources.Get(reason.Value)) { Style = "padding:16px;color:var(--arc-foreground);" };
        return new AwTabContentHandle(item.Id, item.Kind, CreateNotice(), viewFactory: CreateNotice);
    }

    private static void PopulateFreeHandEngine(AwAgentGuiTabState state)
    {
        var composer = state.Composer;
        var picker = composer.EnginePicker;
        picker.Engines.Clear();
        picker.Engines.Add(new AwEngineTabItem(state.AgentId, state.AgentName, state.AgentId, IsRunning: true));
        picker.SelectedEngineId = state.AgentId;
        composer.SetSelectedModel(string.Empty, state.AgentName, state.AgentId, suppressTransportSync: true);
        composer.ShowModelSelector = false;
        composer.ShowEffortSelector = false;
        composer.ShowFastToggle = false;
        composer.ShowThinkingToggle = false;
        composer.ShowPermissionSelector = true;
        composer.AccountBadgeLabel = AppLangResources.Get(AppLangResourceKind.FreeHandBuiltIn);
    }

    private bool CanOpenFreeHandAlongside(ProjectItem item) =>
        _projects.FindProjectOf(item.Id) is { } owner && item.ParentItemId is null
        && FreeHandBackend is { } resolver && resolver.UnavailableReason(owner, item.WorkspaceId, item.WorkingDirectory) is null;

    private void OpenFreeHandAlongside(AwAcpSessionController controller)
    {
        if (_projects.FindItem(controller.ItemId) is { } item && _projects.FindProjectOf(item.Id) == _projects.Current
            && CanOpenFreeHandAlongside(item))
        {
            OpenAgentTab(FreeHandDefinition.Id, workspaceId: item.WorkspaceId);
        }
    }

    private static bool AddFreeHandEngine(AwEnginePickerState picker, AgentDefinition definition)
    {
        if (!FreeHandDefinition.IsFreeHand(definition.Id)) return false;
        picker.Engines.Add(new AwEngineTabItem(definition.Id, definition.Name, definition.Id, IsRunning: true));
        return true;
    }

    private static void LimitFreeHandPreviewActions(AwAgentGuiTabView view)
    {
        view.OnOpenHistory = null;
        view.OnRefreshHistorySessions = null;
        view.OnHistoryScopeChanged = null;
        view.OnLoadMoreHistory = null;
        view.OnSelectHistorySession = null;
        view.OnLogout = null;
        view.OnOpenMcpSettings = null;
        view.OnToggleSessionMcp = null;
        view.OnApplySessionMcpChanges = null;
        view.OnOpenCollab = null;
        view.OnOpenFanOutDispatch = null;
        view.OnOpenPlan = null;
        view.OnForkSession = null;
        view.OnForkTurn = null;
        view.OnRetryTurn = null;
        view.OnEditTurnSubmitted = null;
        view.OnSideQuest = null;
        view.OnEnhancePrompt = null;
        view.OnRefreshModels = null;
        view.OnReconnect = null;
        view.OnSwitchAgent = null;
        view.OnContinueInTerminal = null;
        view.OnEditCustomAgent = null;
        view.OnCreateCustomAgent = null;
        view.OnConfigureCustomAgents = null;
    }

    private void PrepareFreeHandBackend(AwAcpSessionController controller)
    {
        var resolver = FreeHandBackend ?? throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.FreeHandDisabled));
        resolver.ValidateBinding(_projects, controller.FreeHand, controller.AgentId, controller.State.WorkingDirectory);
        controller.SetProviderLease(null);
        controller.AccountEnvironment = null;
        controller.UnsetEnvironment = null;
        controller.ModelPrefix = null;
        controller.BackendExtraArgs = null;
        controller.ForceUnsetEnvironment = null;
        controller.FollowsTakeover = false;
        controller.ConfiguredBackendRef = null;
    }
}
