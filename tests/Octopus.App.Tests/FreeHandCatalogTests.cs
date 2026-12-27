using AwAUI;
using Microsoft.Extensions.DependencyInjection;
using Octopus.Agents;
using Octopus.App.AgentGui.FreeHand;
using Octopus.App.AgentLauncher;
using Octopus.App.Common.Icons;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Shell;
using Octopus.Core.Agents;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class FreeHandCatalogTests
{
    [Theory]
    [InlineData("launcher-agent-row")]
    [InlineData("launcher-pinned-preset")]
    public async Task Shell_launcher_opens_the_local_preview_without_any_installed_agents(string slot)
    {
        var token = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(token, static services =>
        {
            services.AddSingleton<IAgentScanner>(new EmptyScanner());
            services.AddSingleton(static sp => new DesktopAgentCatalog(sp.GetRequiredService<IAgentCatalog>(), enabled: true));
        });
        var runtime = host.Runtime;
        var directory = Directory.CreateDirectory(Path.Combine(host.Root, "project"));
        var project = await runtime.AddProjectAsync(directory.FullName, cancellationToken: token);
        runtime.Settings.Update(static settings => settings.Agents.DefaultSurface = AgentSurface.Terminal);
        AwAppHost.Get<IProviderStore>().Update(static document => document.PinnedPresets.Add(new()
        {
            Id = "preview",
            AgentId = "FreeHand",
            BackendRef = FreeHandDefinition.PreviewBackend,
        }));

        using var session = AwTestApp.Fresh();
        runtime.OpenLauncher();
        var shell = new OctopusAwShell { Runtime = runtime, ThemeService = runtime.ThemeService };
        using var mounted = session.MountNode(shell, new Size(1280, 800));
        session.PumpFrames(10);
        var row = mounted.FindByAttribute("data-slot", "launcher-agent-row");
        Assert.Equal("freehand", row?.GetAttribute("data-agent-id"));
        Assert.NotNull(mounted.FindByAttribute("data-slot", "launcher-pinned-preset"));
        mounted.ClickAttribute("data-slot", slot);

        var item = Assert.Single(project.Items);
        Assert.Equal("freehand", item.AgentId);
        Assert.Equal(AgentSurface.Gui, item.Surface);
        Assert.Null(item.Launch?.BackendRef);
        Assert.Null(item.Launch?.AccountId);
        Assert.NotNull(runtime.FindAgentSession(item.Id)?.FreeHand);
    }

    [Fact]
    public void Desktop_adds_one_in_process_definition_and_leaves_the_shared_catalog_unchanged()
    {
        using var session = AwTestApp.Fresh();
        var shared = new AgentCatalog(session.Paths);
        using var desktop = new DesktopAgentCatalog(shared, enabled: true);

        Assert.Null(shared.Find("freehand"));
        Assert.Equal(shared.Definitions.Count + 1, desktop.Definitions.Count);
        Assert.Same(shared.Find("codex"), desktop.Find("codex"));
        Assert.Same(shared.FindBuiltIn("codex"), desktop.FindBuiltIn("codex"));
        var agent = Assert.Single(desktop.Definitions, static d => d.Id == "freehand");
        Assert.Same(agent, desktop.Find("FreeHand"));
        Assert.Same(agent, desktop.FindBuiltIn("FREEHAND"));
        Assert.Equal("F", AgentIcon.ResolveFallbackTile(agent.Id).Letter);
        Assert.Empty(agent.Detect.Executables);
        Assert.Empty(agent.Detect.InstallHints);
        Assert.False(agent.Capabilities.ExtraArgs);
        Assert.Null(agent.CliMcp);
        Assert.Null(agent.Accounts);
        Assert.NotNull(agent.Capabilities.Prompt);
        Assert.True(agent.Capabilities.Model?.AllowCustom);
        Assert.Null(agent.Capabilities.Model?.Discover);
        Assert.Equal(AcpPermissionStrategy.ClientApproval, agent.Acp?.PermissionStrategy);
        Assert.Equal(PermissionModes.Default, agent.Capabilities.Permission?.Default);
        Assert.Equal([PermissionModes.Default, PermissionModes.Full], agent.GuiPermissionModes());
    }

    [Fact]
    public void Reload_reserves_the_id_even_when_disabled_and_stops_forwarding_changes_after_disposal()
    {
        using var session = AwTestApp.Fresh();
        var shared = new AgentCatalog(session.Paths);
        using var disabled = new DesktopAgentCatalog(shared, enabled: false);
        var changes = 0;
        using (var desktop = new DesktopAgentCatalog(shared, enabled: true))
        {
            desktop.Changed += (_, _) => changes++;
            var agents = Directory.CreateDirectory(Path.Combine(session.Paths.DataDirectory, "agents"));
            File.WriteAllText(Path.Combine(agents.FullName, "custom.json"), """{"id":"FreeHand","name":"Custom CLI"}""");
            File.WriteAllText(Path.Combine(agents.FullName, "other.json"), """{"id":"other","name":"Other"}""");
            desktop.Reload();

            Assert.Equal(1, changes);
            Assert.True(desktop.HasFreeHandConflict);
            Assert.Equal("Custom CLI", shared.Find("freehand")?.Name);
            Assert.Equal("FreeHand", desktop.Find("freehand")?.Name);
            Assert.Single(desktop.Definitions, static d => FreeHandDefinition.IsFreeHand(d.Id));
            Assert.Contains(desktop.Definitions, static d => d.Id == "other");
            Assert.Null(disabled.Find("freehand"));
            Assert.Null(disabled.FindBuiltIn("freehand"));
            Assert.DoesNotContain(disabled.Definitions, static d => FreeHandDefinition.IsFreeHand(d.Id));

            var menu = new AwLauncherMenuView { AgentCatalog = desktop, Agents = [new("freehand", "FreeHand", true)] };
            using var mounted = session.MountNode(menu, new Size(800, 640));
            Assert.NotNull(mounted.FindByAttribute("data-slot", "launcher-freehand-conflict"));
        }

        shared.Reload();
        Assert.Equal(1, changes);
    }

    [Fact]
    public void Launch_panel_exposes_only_preview_controls_and_never_uses_terminal_or_account_defaults()
    {
        using var session = AwTestApp.Fresh();
        using var desktop = new DesktopAgentCatalog(new AgentCatalog(session.Paths), enabled: true);
        session.Settings.Update(static settings =>
        {
            settings.Agents.DefaultSurface = AgentSurface.Terminal;
            settings.Agents.DefaultPermission = PermissionModes.Full;
        });
        AwAgentLaunchSpec? submitted = null;
        PinnedLaunchPreset? pinned = null;
        var panel = new AwAgentLaunchPanel
        {
            SelectedAgentId = "freehand",
            AgentCatalog = desktop,
            DefaultSurface = AgentSurface.Terminal,
            SettingsStore = session.Settings,
            AvailableMcpServers = [new() { Name = "unused", Command = "unused" }],
            OnLaunchSpecRequested = spec => submitted = spec,
            OnPinPreset = preset => pinned = preset,
        };
        using var mounted = session.MountNode(panel, new Size(460, 640));

        Assert.NotNull(mounted.FindByAttribute("data-slot", "launcher-freehand-preview"));
        Assert.NotNull(mounted.FindByAttribute("data-slot", "launcher-prompt-section"));
        Assert.Null(mounted.FindByAttribute("data-action", "launch-terminal"));
        Assert.Null(mounted.FindByAttribute("data-slot", "launcher-model-section"));
        Assert.Null(mounted.FindByAttribute("data-slot", "launcher-backend-section"));
        Assert.Empty(panel.CurrentBackendOptions);
        Assert.Empty(panel.CurrentMcpChoices);
        Assert.Equal([PermissionModes.Default, PermissionModes.Full], panel.CurrentPermissionOptions.Select(static option => option.Value));
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.FreeHandAskEveryTime), panel.CurrentSelectedPermissionLabel);
        panel.SelectPermission(PermissionModes.Auto);
        Assert.Equal(PermissionModes.Default, panel.CurrentSelectedPermission);
        panel.LaunchSurface(AgentSurface.Terminal);
        Assert.Null(submitted);

        mounted.ClickAttribute("data-action", "pin-preset");
        Assert.Equal(FreeHandDefinition.PreviewBackend, pinned?.BackendRef);
        panel.SelectPermission(PermissionModes.Full);
        session.PumpFrames(2);
        mounted.ClickAttribute("data-action", "launch-gui");
        Assert.NotNull(submitted);
        Assert.Equal(AgentSurface.Gui, submitted.Surface);
        Assert.Equal(PermissionModes.Full, submitted.Permission);
        Assert.Null(submitted.AccountId);
        Assert.Null(submitted.BackendRef);
        Assert.Null(submitted.EnabledMcpServerIds);
        Assert.Null(submitted.ModelId);

        panel.SelectedAgentId = "codex";
        session.PumpFrames(2);
        Assert.NotNull(mounted.FindByAttribute("data-action", "launch-terminal"));
        Assert.NotNull(mounted.FindByAttribute("data-slot", "launcher-backend-section"));
    }

    private sealed class EmptyScanner : IAgentScanner
    {
        public AgentScanResult Current { get; } = new();
        public bool IsScanning => false;
        public event EventHandler? Changed { add { } remove { } }
        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public AgentInstallation? Find(string agentId) => null;
    }
}
