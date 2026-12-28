using Octopus.AiAgent;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.AiAgent;
using Octopus.App.AgentGui.Live;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Plugins;
using Octopus.Core.Projects;
using Octopus.Runtime.AiAgent;
using Octopus.Storage;

namespace Octopus.App.Runtime;

public sealed partial class AwWorkbenchRuntime
{
    internal AiAgentResources? AgentResources { get; init; }
    internal AiAgentDefinition ActiveAiAgent { get; init; } = AiAgentDefinition.Default;

    internal string? SettingsWorkspaceRoot
    {
        get
        {
            if (_projects.Current is not { } project || !ProjectLocation.IsOnThisComputer(project)) return null;
            var active = project.Items.FirstOrDefault(i => i.Id == project.ActiveItemId);
            var workspace = ExecutionTargets.FindWorkspace(project, active?.WorkspaceId);
            return ExecutionTargets.For(project, workspace).IsLocal ? workspace?.Path ?? project.Path : null;
        }
    }

    internal IReadOnlyList<AiAgentMcpServer> AiAgentMcpChoices(string? workspaceId)
    {
        if (_projects.Current is not { } project || !CanUseInProcess(workspaceId, AgentGui.InProcess.InProcessAgent.AiAgentId)) return [];
        var directory = ExecutionTargets.FindWorkspace(project, workspaceId)?.Path ?? project.Path;
        return AiAgentMcpSession.Candidates(project, directory, _settings, ResolveTeamConfigService(), AwAppHost.TryGetExisting<PluginMcpServer>());
    }

    private void ConfigureAiAgent(AwAcpSessionController controller, Project project, ProjectItem item, string directory)
    {
        if (controller.InProcess is not { } binding || AgentResources is not { } resources) return;
        binding.DefinitionId = ActiveAiAgent.Id == AiAgentDefinition.Default.Id ? null : ActiveAiAgent.Id;
        var state = controller.State;
        var team = ResolveTeamConfigService();
        var plugins = AwAppHost.TryGetExisting<PluginMcpServer>();
        var pluginState = AwAppHost.TryGetExisting<IPluginStateStore>();
        state.Composer.ClearCustomAgentSelection();
        binding.McpServers = item.Launch?.McpServers;
        if (binding.McpServers is not null) binding.PendingMcpSessionId = item.AcpSessionId;
        var generation = 0;
        var resourceRevision = 0;
        binding.RestoreSelection = (role, names) => RunOnUi(() =>
        {
            if (_disposed || controller.IsDisposed) return;
            controller.SessionMcpServerNames = names;
            controller.SelectCustomAgent(role);
            item.Launch ??= new();
            item.Launch.McpServers = names?.ToList();
        });
        binding.CreateServices = names =>
        {
            var session = Interlocked.Increment(ref generation);
            var client = new AiAgentMcpSession(project, directory, item.Id, _settings, team, plugins, names, pluginState);
            void UpdateServers()
            {
                var servers = client.Servers;
                RunOnUi(() =>
                {
                    if (!_disposed && !controller.IsDisposed && session == Volatile.Read(ref generation)) ShowAiAgentServers(state, servers);
                });
            }
            client.Changed += UpdateServers;
            UpdateServers();
            return new AiAgentSessionServices(resources, directory, client, current => RunOnUi(() =>
            {
                if (_disposed || controller.IsDisposed || session != Volatile.Read(ref generation)) return;
                Interlocked.Increment(ref resourceRevision);
                state.Composer.ApplyAiAgentResources(current);
            }));
        };

        ShowAiAgentServers(state, AiAgentMcpSession.Candidates(project, directory, _settings, team, plugins, binding.McpServers));
        void Refresh(int revision, bool previewOnly)
        {
            if (_disposed || controller.IsDisposed) return;
            // Reopening history previews only the memory sources. Skill discovery waits for the picker or the next send.
            AiAgentResourceSnapshot snapshot;
            if (previewOnly)
            {
                var preview = resources.PreviewMemory(directory);
                snapshot = new(directory, [], preview.Memory) { Notices = preview.Notices };
            }
            else
            {
                snapshot = resources.Discover(directory);
            }
            RunOnUi(() =>
            {
                if (!_disposed && !controller.IsDisposed && revision == Volatile.Read(ref resourceRevision))
                {
                    state.Composer.ApplyAiAgentResources(snapshot);
                }
            });
        }
        void RefreshResources(bool previewOnly)
        {
            var revision = Interlocked.Increment(ref resourceRevision);
            if (IsLiveDesktopPlatform) _ = Task.Run(() => Refresh(revision, previewOnly));
            else Refresh(revision, previewOnly);
        }
        state.Composer.MentionPicker.RefreshAiAgentResources = () => RefreshResources(false);
        RefreshResources(item.Launch?.SessionId is not null || item.AcpSessionId is not null);
    }

    internal static void ShowAiAgentServers(AwAgentGuiTabState state, IReadOnlyList<AiAgentMcpServer> servers)
    {
        state.SessionMcpServers.Clear();
        foreach (var server in servers)
        {
            var source = server.Source switch
            {
                "user" => AppLangResources.Get(AppLangResourceKind.AiAgentMcpSourceUser),
                "project" => AppLangResources.Get(AppLangResourceKind.AiAgentMcpSourceProject),
                "team" => AppLangResources.Get(AppLangResourceKind.AiAgentMcpSourceTeam),
                "team-cloud" => AppLangResources.Get(AppLangResourceKind.AiAgentMcpSourceCloud),
                "legacy" => AppLangResources.Get(AppLangResourceKind.AiAgentMcpSourceLegacy),
                _ => server.Source,
            };
            var reason = server.State == "loaded"
                ? AppLangResources.Format(AppLangResourceKind.AiAgentMcpReady, source, server.ToolCount)
                : source;
            state.SessionMcpServers.Add(new(server.Name, server.Transport, server.Selected ? server.State : "disabled", reason, server.Selected));
        }
        state.McpServerCount = servers.Count(static s => s.State == "loaded");
        state.HasMcpIssues = servers.Any(static s => s.State == "failed");
        state.HasPendingSessionMcpChanges = false;
    }
}
