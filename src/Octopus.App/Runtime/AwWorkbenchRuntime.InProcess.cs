using System.Collections.Concurrent;
using AwAUI.UI;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.InProcess;
using Octopus.App.AgentGui.Live;
using Octopus.App.Common.Icons;
using Octopus.App.Localization;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;

namespace Octopus.App.Runtime;

public sealed partial class AwWorkbenchRuntime
{
    private readonly ConcurrentDictionary<string, Task> _closingInProcessTabs = new(StringComparer.Ordinal);

    internal InProcessBackendResolver? InProcessBackend { get; init; }

    internal IAgentCatalog ExternalAgentCatalog => (_agentCatalog as DesktopAgentCatalog)?.Inner ?? _agentCatalog;

    internal bool CanUseInProcess(string? workspaceId = null, string agentId = InProcessAgent.FreeHandId) =>
        _projects.Current is { } project && !SidebarState.IsBotMode
        && InProcessBackend is { } resolver && resolver.UnavailableReason(project, workspaceId, null, agentId: agentId) is null;

    private bool RefuseInProcessLaunch(string agentId, Project project, string? workspaceId, string? workingDirectory, AgentLaunchOptions? launch)
    {
        var reason = InProcessBackend is null ? AppLangResourceKind.FreeHandDisabled
            : SidebarState.IsBotMode ? AppLangResourceKind.FreeHandLocalOnly
            : InProcessBackend.UnavailableReason(project, workspaceId, workingDirectory, launch, agentId);
        if (reason is null) return false;
        ExplainInProcessRestriction(reason.Value);
        return true;
    }

    private void ExplainInProcessRestriction(AppLangResourceKind reason) =>
        _ = Dialogs.ConfirmAsync("Octopus", AppLangResources.Get(reason), AppLangResources.Get(AppLangResourceKind.RemoteOk));

    private AgentLaunchOptions InProcessLaunch(string agentId, Project project, AgentLaunchOptions? launch)
    {
        var profile = _settings.Current.Agents.ProfileOf(agentId);
        var backend = launch?.BackendRef ?? InProcessBackendResolver.PreferredBackend(project, profile, agentId);
        var policy = InProcessBackend?.PolicyFor(agentId, project) ?? default;
        return new()
        {
            Surface = AgentSurface.Gui,
            BackendRef = backend,
            Model = launch?.Model ?? policy.ForcedModel ?? InProcessBackendResolver.PreferredModel(backend, profile)
                ?? (InProcessAgent.IsAiAgent(agentId) ? ActiveAiAgent.PreferredModel : null),
            SessionId = launch?.SessionId,
            Prompt = string.IsNullOrWhiteSpace(launch?.SessionId) ? launch?.Prompt : null,
            DraftText = launch?.DraftText,
            Permission = policy.Permission(launch?.Permission),
            McpServers = InProcessAgent.IsAiAgent(agentId) ? launch?.McpServers : [],
        };
    }

    private IAwTabContent CreateInProcessTabContent(Project project, ProjectItem item)
    {
        var reason = InProcessBackend is null ? AppLangResourceKind.FreeHandDisabled : InProcessBackend.ItemUnavailableReason(project, item);
        if (reason is null) return CreateAgentTabContent(project, item);

        // This also handles old terminal-shaped items when the feature is disabled. Never fall through to the CLI.
        Text CreateNotice() => new(AppLangResources.Get(reason.Value)) { Style = "padding:16px;color:var(--arc-foreground);" };
        return new AwTabContentHandle(item.Id, item.Kind, CreateNotice(), viewFactory: CreateNotice);
    }

    private void RefreshInProcessPicker(AwAcpSessionController controller, string? preview = null)
    {
        var policy = InProcessBackend?.PolicyFor(controller.AgentId, _projects.FindProjectOf(controller.ItemId)) ?? default;
        if (controller.InProcess is { } binding) binding.Approval.FullAllowed = policy.FullAllowed;
        PopulateInProcessEngine(controller.State, controller.InProcess?.BackendRef,
            controller.ConfiguredInitialModelId ?? controller.ActiveModelId, policy, preview);
    }

    private void PopulateInProcessEngine(
        AwAgentGuiTabState state, string? backendRef, string? modelId, InProcessPolicy policy, string? preview = null)
    {
        var composer = state.Composer;
        var picker = composer.EnginePicker;
        var providers = InProcessBackend?.ListProviders() ?? [];
        var current = providers.FirstOrDefault(p => AgentBackendRefs.Provider(p.Id) == backendRef);
        var selected = providers.FirstOrDefault(p => AgentBackendRefs.Provider(p.Id) == preview) ?? current;
        if (selected is null && providers.Count == 1) selected = providers[0];
        var label = current?.Name ?? string.Empty;
        var model = modelId ?? policy.ForcedModel ?? string.Empty;
        var restriction = policy.Restriction;
        if (model.Length > 0 && !policy.AllowsModel(model)) restriction ??= AppLangResourceKind.AiAgentTeamModelRestricted;
        var ready = restriction is null && current is not null && InProcessBackendResolver.CanSelectModel(current, model);
        composer.SetInProcessFullAllowed(policy.FullAllowed);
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
            foreach (var choice in policy.Models(selected))
            {
                picker.Models.Add(new AwEngineModelItem(choice.Id, state.AgentId, choice.Label, choice.Note, selected.Name,
                    ModelIcons.KeyFor(choice.Id), _settings.Current.Agents.IsModelPinned(state.AgentId, choice.Id),
                    IsSelected: current == selected && choice.Id == model));
            }
        }

        composer.RunningBackendRef = backendRef ?? string.Empty;
        composer.RunningBackendLabel = label;
        composer.AccountBadgeLabel = label;
        composer.InProcessModelReady = ready;
        composer.SetSelectedModel(model, ready ? current?.Models.Find(m => m.Id == model)?.EffectiveLabel ?? model
            : AppLangResources.Get(restriction ?? AppLangResourceKind.FreeHandSelectModel),
            ModelIcons.KeyFor(model) ?? state.AgentId, suppressTransportSync: true);
        picker.SelectedModelId = current == selected ? model : string.Empty;
        composer.ShowModelSelector = true;
        composer.ShowEffortSelector = false;
        composer.ShowFastToggle = false;
        composer.ShowThinkingToggle = false;
        composer.ShowPermissionSelector = true;
        picker.ShowProviderLock = !ready || (current is not null && selected != current);
        picker.ProviderLockText = AppLangResources.Get(restriction ?? (ready ? AppLangResourceKind.FreeHandNewProviderSession
            : providers.Count == 0 || current is null && !string.IsNullOrEmpty(backendRef) ? AppLangResourceKind.FreeHandProviderUnavailable
            : AppLangResourceKind.FreeHandSelectModel));
    }

    private async Task SwitchInProcessModelAsync(AwAcpSessionController controller, string? modelId, CancellationToken cancellationToken)
    {
        if (controller.InProcess is not { } binding || InProcessBackend is not { } resolver
            || _projects.FindItem(controller.ItemId) is not { } item)
        {
            return;
        }

        var state = controller.State;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var policy = resolver.ValidateBinding(_projects, binding, controller.AgentId, state.WorkingDirectory);
            if (controller.IsBusy || state.IsConnecting)
            {
                throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.AgentGuiToolRunning));
            }

            var target = resolver.Resolve(state.Composer.EnginePicker.SelectedBackendRef, modelId, controller.AgentId, policy);
            if (target.BackendRef != binding.BackendRef
                && (controller.IsConnected || controller.ConfiguredResumeSessionId is not null || state.Messages.Count > 0))
            {
                // Provider changes start an independent conversation, never forwarding the previous transcript or draft.
                RunOnUi(() =>
                {
                    if (_projects.Current?.Id == binding.ProjectId)
                    {
                        OpenAgentTab(controller.AgentId, workspaceId: item.WorkspaceId,
                            launch: new() { BackendRef = target.BackendRef, Model = target.ModelId });
                    }
                    RefreshInProcessPicker(controller);
                });
                return;
            }

            await controller.SelectModelAsync(target.ModelId, cancellationToken).ConfigureAwait(false);
            if (target.BackendRef != binding.BackendRef)
            {
                controller.InProcess = binding with { BackendRef = target.BackendRef };
            }
            controller.ConfiguredBackendRef = target.BackendRef;
            RunOnUi(() =>
            {
                item.Launch ??= new() { Surface = AgentSurface.Gui };
                item.Launch.Model = target.ModelId;
                _projects.SetItemBackendRef(item.Id, target.BackendRef);
                state.ErrorBanner = null;
                RefreshInProcessPicker(controller);
                if (_projects.FindProjectOf(item.Id) is { } project) SyncSingleProjectSessions(project);
            });
        }
        catch (InvalidOperationException error)
        {
            RunOnUi(() =>
            {
                RefreshInProcessPicker(controller);
                state.ErrorBanner = error.Message;
            });
        }
    }

    private bool CanOpenInProcessAlongside(ProjectItem item, string agentId) =>
        _projects.FindProjectOf(item.Id) is { } owner && item.ParentItemId is null
        && InProcessBackend is { } resolver && resolver.UnavailableReason(owner, item.WorkspaceId, item.WorkingDirectory, agentId: agentId) is null;

    private void OpenInProcessAlongside(AwAcpSessionController controller, string agentId)
    {
        if (_projects.FindItem(controller.ItemId) is { } item && _projects.FindProjectOf(item.Id) == _projects.Current
            && CanOpenInProcessAlongside(item, agentId))
        {
            OpenAgentTab(agentId, workspaceId: item.WorkspaceId);
        }
    }

    private static bool AddInProcessEngine(AwEnginePickerState picker, AgentDefinition definition)
    {
        if (!InProcessAgent.IsBuiltIn(definition.Id)) return false;
        picker.Engines.Add(new AwEngineTabItem(definition.Id, definition.Name, definition.Id, IsRunning: true));
        return true;
    }

    private void ConfigureInProcessActions(AwAgentGuiTabView view, AwAcpSessionController controller, ProjectItem item)
    {
        view.OnHistoryScopeChanged = null;
        view.OnLogout = null;
        if (InProcessAgent.IsFreeHand(controller.AgentId))
        {
            view.OnOpenMcpSettings = null;
            view.OnToggleSessionMcp = null;
            view.OnApplySessionMcpChanges = null;
            view.OnEditCustomAgent = null;
            view.OnCreateCustomAgent = null;
            view.OnConfigureCustomAgents = null;
        }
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
        view.OnNewSession = () => OpenAgentTab(controller.AgentId, workspaceId: item.WorkspaceId, launch: new()
        {
            BackendRef = controller.InProcess?.BackendRef,
            Model = controller.ActiveModelId,
        });
        view.OnReconnect = null;
        view.OnContinueInTerminal = null;
    }

    private async Task ReleaseInProcessTabAsync(AwAcpSessionController controller)
    {
        // The sidebar can reopen a tab before its last job has drained. Keep earlier releases in the
        // chain even if the user closes the new view again while it is still connecting.
        var id = controller.ItemId;
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = _closingInProcessTabs.AddOrUpdate(id, released.Task, (_, prior) => Task.WhenAll(prior, released.Task));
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
            _closingInProcessTabs.TryRemove(new KeyValuePair<string, Task>(id, closing));
        }
    }

    private async Task PrepareInProcessBackendAsync(AwAcpSessionController controller, CancellationToken cancellationToken)
    {
        if (_closingInProcessTabs.TryGetValue(controller.ItemId, out var closing))
        {
            await closing.WaitAsync(cancellationToken).ConfigureAwait(false);
            ObjectDisposedException.ThrowIf(_disposed || controller.IsDisposed, controller);
        }
        var resolver = InProcessBackend ?? throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.FreeHandDisabled));
        var policy = resolver.ValidateBinding(_projects, controller.InProcess, controller.AgentId, controller.State.WorkingDirectory);
        controller.SetProviderLease(null);
        controller.AccountEnvironment = null;
        controller.UnsetEnvironment = null;
        controller.ModelPrefix = null;
        controller.BackendExtraArgs = null;
        controller.ForceUnsetEnvironment = null;
        controller.FollowsTakeover = false;
        var model = controller.ConfiguredInitialModelId ?? controller.ActiveModelId ?? policy.ForcedModel;
        var backend = resolver.Resolve(controller.InProcess?.BackendRef, model, controller.AgentId, policy);
        if (controller.InProcess is { } binding) binding.EndpointId = backend.EndpointId;
        controller.ConfiguredBackendRef = backend.BackendRef;
        controller.ConfiguredInitialModelId = backend.ModelId;
    }
}
