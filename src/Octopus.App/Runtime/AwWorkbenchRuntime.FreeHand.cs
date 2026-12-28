using System.Collections.Concurrent;
using AwAUI.UI;
using Octopus.Agents;
using Octopus.Agents.Engine;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.FreeHand;
using Octopus.App.AgentGui.Live;
using Octopus.App.Common.Icons;
using Octopus.App.Localization;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;

namespace Octopus.App.Runtime;

public sealed partial class AwWorkbenchRuntime
{
    private readonly ConcurrentDictionary<string, Task> _closingFreeHandTabs = new(StringComparer.Ordinal);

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

    private AgentLaunchOptions FreeHandLaunch(Project project, AgentLaunchOptions? launch)
    {
        var profile = _settings.Current.Agents.ProfileOf(FreeHandDefinition.Id);
        var backend = launch?.BackendRef ?? FreeHandBackendResolver.PreferredBackend(project, profile);
        return new()
        {
            Surface = AgentSurface.Gui,
            BackendRef = backend,
            Model = launch?.Model ?? FreeHandBackendResolver.PreferredModel(backend, profile),
            SessionId = launch?.SessionId,
            Prompt = string.IsNullOrWhiteSpace(launch?.SessionId) ? launch?.Prompt : null,
            DraftText = launch?.DraftText,
            Permission = launch?.Permission == PermissionModes.Full ? PermissionModes.Full : PermissionModes.Default,
            McpServers = [],
        };
    }

    private IAwTabContent CreateFreeHandTabContent(Project project, ProjectItem item)
    {
        var reason = FreeHandBackend is null ? AppLangResourceKind.FreeHandDisabled : FreeHandBackend.ItemUnavailableReason(project, item);
        if (reason is null) return CreateAgentTabContent(project, item);

        // This also handles old terminal-shaped items when the feature is disabled. Never fall through to the CLI.
        Text CreateNotice() => new(AppLangResources.Get(reason.Value)) { Style = "padding:16px;color:var(--arc-foreground);" };
        return new AwTabContentHandle(item.Id, item.Kind, CreateNotice(), viewFactory: CreateNotice);
    }

    private void RefreshFreeHandPicker(AwAcpSessionController controller, string? preview = null) =>
        PopulateFreeHandEngine(controller.State, controller.FreeHand?.BackendRef,
            controller.ConfiguredInitialModelId ?? controller.ActiveModelId, preview);

    private void PopulateFreeHandEngine(AwAgentGuiTabState state, string? backendRef, string? modelId, string? preview = null)
    {
        var composer = state.Composer;
        var picker = composer.EnginePicker;
        var providers = FreeHandBackend?.ListProviders() ?? [];
        var current = providers.FirstOrDefault(p => AgentBackendRefs.Provider(p.Id) == backendRef);
        var selected = providers.FirstOrDefault(p => AgentBackendRefs.Provider(p.Id) == preview) ?? current;
        if (selected is null && providers.Count == 1) selected = providers[0];
        var label = current?.Name ?? string.Empty;
        var model = modelId ?? string.Empty;
        var ready = current is not null && FreeHandBackendResolver.CanSelectModel(current, model);
        picker.Engines.Clear();
        picker.Backends.Clear();
        picker.Models.Clear();
        picker.Engines.Add(new AwEngineTabItem(state.AgentId, state.AgentName, state.AgentId, IsRunning: true));
        picker.SelectedEngineId = state.AgentId;
        foreach (var provider in providers)
        {
            picker.Backends.Add(new AwEngineBackendOption(AgentBackendRefs.Provider(provider.Id), provider.Name));
        }

        picker.SelectedBackendRef = selected is null ? string.Empty : AgentBackendRefs.Provider(selected.Id);
        if (selected is not null)
        {
            foreach (var choice in EngineRules.ProviderModels(selected))
            {
                picker.Models.Add(new AwEngineModelItem(choice.Id, state.AgentId, choice.Label, choice.Note, selected.Name,
                    ModelIcons.KeyFor(choice.Id), _settings.Current.Agents.IsModelPinned(state.AgentId, choice.Id),
                    IsSelected: current == selected && choice.Id == model));
            }
        }

        composer.RunningBackendRef = backendRef ?? string.Empty;
        composer.RunningBackendLabel = label;
        composer.AccountBadgeLabel = label;
        composer.FreeHandModelReady = ready;
        composer.SetSelectedModel(model, ready ? current?.Models.Find(m => m.Id == model)?.EffectiveLabel ?? model
            : AppLangResources.Get(AppLangResourceKind.FreeHandSelectModel), ModelIcons.KeyFor(model) ?? state.AgentId, suppressTransportSync: true);
        picker.SelectedModelId = current == selected ? model : string.Empty;
        composer.ShowModelSelector = true;
        composer.ShowEffortSelector = false;
        composer.ShowFastToggle = false;
        composer.ShowThinkingToggle = false;
        composer.ShowPermissionSelector = true;
        picker.ShowProviderLock = !ready || (current is not null && selected != current);
        picker.ProviderLockText = AppLangResources.Get(ready ? AppLangResourceKind.FreeHandNewProviderSession
            : providers.Count == 0 || current is null && !string.IsNullOrEmpty(backendRef) ? AppLangResourceKind.FreeHandProviderUnavailable
            : AppLangResourceKind.FreeHandSelectModel);
    }

    private async Task SwitchFreeHandModelAsync(AwAcpSessionController controller, string? modelId, CancellationToken cancellationToken)
    {
        if (controller.FreeHand is not { } binding || FreeHandBackend is not { } resolver
            || _projects.FindItem(controller.ItemId) is not { } item)
        {
            return;
        }

        var state = controller.State;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            resolver.ValidateBinding(_projects, binding, controller.AgentId, state.WorkingDirectory);
            if (controller.IsBusy || state.IsConnecting)
            {
                throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.AgentGuiToolRunning));
            }

            var target = resolver.Resolve(state.Composer.EnginePicker.SelectedBackendRef, modelId);
            if (target.BackendRef != binding.BackendRef
                && (controller.IsConnected || controller.ConfiguredResumeSessionId is not null || state.Messages.Count > 0))
            {
                // Provider changes start an independent conversation, never forwarding the previous transcript or draft.
                RunOnUi(() =>
                {
                    if (_projects.Current?.Id == binding.ProjectId)
                    {
                        OpenAgentTab(FreeHandDefinition.Id, workspaceId: item.WorkspaceId,
                            launch: new() { BackendRef = target.BackendRef, Model = target.ModelId });
                    }
                    RefreshFreeHandPicker(controller);
                });
                return;
            }

            await controller.SelectModelAsync(target.ModelId, cancellationToken).ConfigureAwait(false);
            controller.FreeHand = binding with { BackendRef = target.BackendRef };
            controller.ConfiguredBackendRef = target.BackendRef;
            RunOnUi(() =>
            {
                item.Launch ??= new() { Surface = AgentSurface.Gui };
                item.Launch.Model = target.ModelId;
                _projects.SetItemBackendRef(item.Id, target.BackendRef);
                state.ErrorBanner = null;
                PopulateFreeHandEngine(state, target.BackendRef, target.ModelId);
                if (_projects.FindProjectOf(item.Id) is { } project) SyncSingleProjectSessions(project);
            });
        }
        catch (InvalidOperationException error)
        {
            RunOnUi(() =>
            {
                RefreshFreeHandPicker(controller);
                state.ErrorBanner = error.Message;
            });
        }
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

    private void ConfigureFreeHandActions(AwAgentGuiTabView view, AwAcpSessionController controller, ProjectItem item)
    {
        view.OnHistoryScopeChanged = null;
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
        view.OnOpenSettings = () => OpenSettings("providers");
        view.OnNewSession = () => OpenAgentTab(FreeHandDefinition.Id, workspaceId: item.WorkspaceId, launch: new()
        {
            BackendRef = controller.FreeHand?.BackendRef,
            Model = controller.ActiveModelId,
        });
        view.OnReconnect = null;
        view.OnContinueInTerminal = null;
        view.OnEditCustomAgent = null;
        view.OnCreateCustomAgent = null;
        view.OnConfigureCustomAgents = null;
    }

    private async Task ReleaseFreeHandTabAsync(AwAcpSessionController controller)
    {
        // The sidebar can reopen a tab before its last job has drained. Keep earlier releases in the
        // chain even if the user closes the new view again while it is still connecting.
        var id = controller.ItemId;
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = _closingFreeHandTabs.AddOrUpdate(id, released.Task, (_, prior) => Task.WhenAll(prior, released.Task));
        try
        {
            if (_agentSessions.TryRemove(new KeyValuePair<string, AwAcpSessionController>(id, controller)))
            {
                await controller.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            released.TrySetResult();
            await closing.ConfigureAwait(false);
            _closingFreeHandTabs.TryRemove(new KeyValuePair<string, Task>(id, closing));
        }
    }

    private async Task PrepareFreeHandBackendAsync(AwAcpSessionController controller, CancellationToken cancellationToken)
    {
        if (_closingFreeHandTabs.TryGetValue(controller.ItemId, out var closing))
        {
            await closing.WaitAsync(cancellationToken).ConfigureAwait(false);
            ObjectDisposedException.ThrowIf(_disposed || controller.IsDisposed, controller);
        }
        var resolver = FreeHandBackend ?? throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.FreeHandDisabled));
        resolver.ValidateBinding(_projects, controller.FreeHand, controller.AgentId, controller.State.WorkingDirectory);
        controller.SetProviderLease(null);
        controller.AccountEnvironment = null;
        controller.UnsetEnvironment = null;
        controller.ModelPrefix = null;
        controller.BackendExtraArgs = null;
        controller.ForceUnsetEnvironment = null;
        controller.FollowsTakeover = false;
        var backend = resolver.Resolve(controller.FreeHand?.BackendRef, controller.ConfiguredInitialModelId ?? controller.ActiveModelId);
        if (controller.FreeHand is { } binding) binding.EndpointId = backend.EndpointId;
        controller.ConfiguredBackendRef = backend.BackendRef;
        controller.ConfiguredInitialModelId = backend.ModelId;
    }
}
