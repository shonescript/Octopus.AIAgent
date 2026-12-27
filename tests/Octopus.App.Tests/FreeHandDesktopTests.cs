using Microsoft.Extensions.DependencyInjection;
using Octopus.Acp.Process;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.FreeHand;
using Octopus.App.AgentGui.Live;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Runtime;
using Xunit;

namespace Octopus.App.Tests;

public sealed class FreeHandDesktopTests
{
    [Fact]
    public async Task Worktree_preview_uses_the_desktop_controller_without_an_external_session_or_remote_attachment()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new CollabHeadlessAttachRegressionTests.RecordingAcpSessionFactory();
        using var host = await LiveRuntimeTestHost.StartAsync(ct, services =>
        {
            services.AddSingleton<IAcpSessionFactory>(external);
            services.AddSingleton(static sp => new DesktopAgentCatalog(sp.GetRequiredService<IAgentCatalog>(), enabled: true));
        });
        var runtime = host.Runtime;
        var root = Directory.CreateDirectory(Path.Combine(host.Root, "project")).FullName;
        var project = await runtime.AddProjectAsync(root, cancellationToken: ct);
        var worktree = runtime.ProjectService.AddWorkspace(project, new ProjectWorkspace
        {
            Branch = "feature",
            Path = Directory.CreateDirectory(Path.Combine(host.Root, "分支 worktree")).FullName,
        });
        runtime.Settings.Update(static s => s.Agents.DefaultPermission = PermissionModes.Full);
        Assert.Null(AwAppHost.Get<IAgentCatalog>().Find("freehand"));
        Assert.True(runtime.CanUseFreeHand(worktree.Id));
        var pane = runtime.OpenAgentTab("FreeHAND", workspaceId: worktree.Id, launch: new()
        {
            Model = "ignored",
            BackendRef = "account:external",
            McpServers = ["external"],
            Env = new() { ["EXTERNAL"] = "ignored" },
        });
        Assert.NotNull(pane);
        var view = Assert.IsType<AwAgentGuiTabView>(pane.Content);
        var controller = Assert.IsType<AwAcpSessionController>(runtime.FindAgentSession(pane.Id));
        var started = await controller.EnsureStartedAsync(cancellationToken: ct);
        var item = Assert.Single(project.Items);
        Assert.StartsWith("fh-", started.SessionId, StringComparison.Ordinal);
        Assert.Equal(started.SessionId, item.AcpSessionId);
        Assert.Equal(worktree.Path, view.State.WorkingDirectory);
        Assert.Null(controller.AccountEnvironment);
        Assert.Null(controller.LaunchedBackendRef);
        Assert.Empty(view.State.Composer.EnginePicker.Backends);
        Assert.Equal(PermissionModes.Default, view.State.Composer.SelectedPermissionId);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.FreeHandAskEveryTime), view.State.Composer.SelectedPermissionStop.Label);
        Assert.False(view.State.Composer.ShowAgentPicker);
        Assert.Null(view.OnOpenHistory);
        Assert.Null(view.OnSelectHistorySession);
        Assert.Null(view.OnContinueInTerminal);
        Assert.Null(view.OnForkSession);
        Assert.Null(view.OnOpenMcpSettings);
        Assert.Null(runtime.CollabBridge?.FindSession(item.Id));
        Assert.DoesNotContain(runtime.CollabBridge?.ListPeers("", "global") ?? [], p => p.ItemId == item.Id);
        var background = AwAppHost.Get<IRuntimeSessionHost>();
        Assert.Null(background.GetOrCreateConversationTarget(project, item));
        Assert.Null(background.GetOrCreateCollabBridge(project, item));
        Assert.Null(background.FindCollabBridge(item.Id));
        using var remote = new AwDesktopConversationHost(() => runtime, runtime.ProjectService);
        Assert.Null(await remote.TryAttachAsync(item.Id, static _ => { }, cancellationToken: ct));
        var result = await controller.SendPromptAsync("桌面预览", cancellationToken: ct);
        Assert.Equal("end_turn", result.StopReason);
        Assert.False(view.State.IsBusy);
        Assert.Equal("桌面预览", view.State.Messages[0].VisibleUserText);
        var replies = view.State.Messages.Where(static m => m.Kind == AwTimelineItemKind.Assistant).ToArray();
        var text = string.Concat(replies.Select(static m => m.MarkdownText));
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.FreeHandPreviewStart), text, StringComparison.Ordinal);
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.FreeHandPreviewEnd), text, StringComparison.Ordinal);
        Assert.True(Assert.Single(replies.SelectMany(static m => m.ToolCalls)).IsDone);
        Assert.Equal(0, external.CreateCount);

        worktree.Device = new() { HostId = "other" };
        Assert.False(runtime.CanUseFreeHand(worktree.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.SendPromptAsync("stale", cancellationToken: ct));
        Assert.Equal(0, external.CreateCount);
    }

    [Fact]
    public async Task Unsupported_targets_are_rejected_before_creating_items_and_never_fall_back_to_terminal()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(ct, static services =>
            services.AddSingleton(static sp => new DesktopAgentCatalog(sp.GetRequiredService<IAgentCatalog>(), enabled: true)));
        var runtime = host.Runtime;
        var project = await runtime.AddProjectAsync(host.Root, cancellationToken: ct);
        Assert.Null(runtime.OpenAgentTerminalTab("FreeHand"));
        Assert.Null(runtime.OpenAgentTab("freehand", launch: new() { Surface = AgentSurface.Terminal }));
        Assert.Null(runtime.OpenAgentTab("freehand", launch: new() { CollabTaskId = "task" }));
        Assert.Null(runtime.OpenAgentTab("freehand", workspaceId: "missing"));
        Assert.Null(runtime.OpenAgentTab("freehand", workingDirectory: Path.GetTempPath()));
        project.Sandbox = new() { Enabled = true };
        Assert.Null(runtime.OpenAgentTab("freehand"));
        project.Sandbox = null;
        project.SshHost = "example";
        Assert.Null(runtime.OpenAgentTab("freehand"));
        project.SshHost = null;
        project.RemoteHost = "other";
        Assert.Null(runtime.OpenAgentTab("freehand"));
        Assert.Null(await runtime.OpenRemoteItemAsync(project, "freehand", cancellationToken: ct));
        Assert.Empty(project.Items);
    }

    [Fact]
    public async Task Disabled_preview_rejects_new_and_restored_tabs_and_forged_transport_bindings()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(ct, static services =>
            services.AddSingleton(static sp => new DesktopAgentCatalog(sp.GetRequiredService<IAgentCatalog>(), enabled: false)));
        var runtime = host.Runtime;
        var project = await runtime.AddProjectAsync(host.Root, cancellationToken: ct);
        Assert.Null(runtime.AgentCatalog.Find("freehand"));
        Assert.Null(runtime.OpenAgentTab("freehand"));
        var item = new ProjectItem { AgentId = "FreeHand", Surface = AgentSurface.Gui, Kind = ProjectItemKind.Agent, AcpSessionId = "old" };
        runtime.ProjectService.AddItem(project, item);
        var blocked = runtime.TabRegistry.GetOrCreate(project, item);
        Assert.IsNotType<AwAgentGuiTabView>(blocked.View);
        Assert.Null(runtime.FindAgentSession(item.Id));
        Assert.Equal("old", item.AcpSessionId);
        await using var transport = AwAppHost.Get<IAwAgentTransportFactory>().Create(item.AgentId);
        var request = new AwAgentTransportStartRequest(item.AgentId, project.Path) { FreeHand = new(project.Id, null, item.Id) };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => transport.StartAsync(request, new(), ct));
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.FreeHandDisabled), error.Message);
    }
}
