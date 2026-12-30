using AwAUI;
using Microsoft.Extensions.DependencyInjection;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.AgentGui.InProcess;
using Octopus.App.AgentLauncher;
using Octopus.App.Common.Icons;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Settings.Mcp;
using Octopus.App.Shell;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.FreeHand;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class FreeHandCatalogTests
{
    [Theory]
    [InlineData("launcher-agent-row")]
    [InlineData("launcher-pinned-preset")]
    public async Task Shell_launcher_opens_FreeHand_without_any_installed_agents(string slot)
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
        AwAppHost.Get<IProviderStore>().Update(static document =>
        {
            document.Providers.Add(CreateProvider());
            document.PinnedPresets.Add(new()
            {
                Id = "preset",
                AgentId = "FreeHand",
                BackendRef = "provider:direct",
                ModelId = "model",
            });
        });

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
        if (slot == "launcher-pinned-preset")
        {
            Assert.Equal("provider:direct", item.Launch?.BackendRef);
            Assert.Equal("model", item.Launch?.Model);
        }

        Assert.Null(item.Launch?.AccountId);
        Assert.NotNull(runtime.FindAgentSession(item.Id)?.InProcess);
    }

    [Fact]
    public void Desktop_adds_two_in_process_definitions_and_leaves_the_shared_catalog_unchanged()
    {
        using var session = AwTestApp.Fresh();
        var shared = new AgentCatalog(session.Paths);
        using var desktop = new DesktopAgentCatalog(shared, enabled: true);

        Assert.Null(shared.Find("freehand"));
        Assert.Equal(shared.Definitions.Count + 2, desktop.Definitions.Count);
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
        Assert.Equal([ProviderProtocolNames.OpenAIResponses, ProviderProtocolNames.OpenAIChat, ProviderProtocolNames.Anthropic],
            agent.ProviderSupport?.Protocols);
        Assert.NotNull(agent.Capabilities.Prompt);
        Assert.True(agent.Capabilities.Model?.AllowCustom);
        Assert.Null(agent.Capabilities.Model?.Discover);
        Assert.Equal(AcpPermissionStrategy.ClientApproval, agent.Acp?.PermissionStrategy);
        Assert.Equal(PermissionModes.Default, agent.Capabilities.Permission?.Default);
        Assert.Equal([PermissionModes.Default, PermissionModes.Full], agent.GuiPermissionModes());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Both_desktop_ids_are_reserved_and_only_enabled_AIAgent_receives_MCP_assignments(bool freeHand, bool aiAgent)
    {
        using var session = AwTestApp.Fresh();
        var agents = Directory.CreateDirectory(Path.Combine(session.Paths.DataDirectory, "agents"));
        File.WriteAllText(Path.Combine(agents.FullName, "custom.json"), """{"id":"AiAgEnT","name":"External CLI"}""");
        var shared = new AgentCatalog(session.Paths);
        using var desktop = new DesktopAgentCatalog(shared, freeHand, aiAgent);
        desktop.Reload();
        Assert.True(desktop.HasAiAgentConflict);
        Assert.Equal("External CLI", shared.Find("aiagent")?.Name);
        Assert.Equal(freeHand, desktop.Find("FREEHAND") is not null);
        Assert.Equal(aiAgent ? "AIAgent" : null, desktop.Find("AiAgent")?.Name);
        Assert.Equal(aiAgent, desktop.FindBuiltIn("aiagent") is not null);
        Assert.Equal(aiAgent ? 1 : 0, desktop.Definitions.Count(d => InProcessAgent.IsAiAgent(d.Id)));
        var choices = AwMcpWorkbenchLogic.BuildAgentChoices(desktop, null);
        Assert.DoesNotContain(choices, c => c.Id == "freehand");
        Assert.Equal(aiAgent, choices.Any(c => c.Id == "aiagent" && c.IsInstalled && !c.SupportsCli));
        Assert.DoesNotContain(AwMcpWorkbenchLogic.BuildAgentChoices(shared, null), c => InProcessAgent.IsAiAgent(c.Id));
    }

    [Fact]
    public void AiAgent_launcher_preserves_inherited_disabled_and_explicit_service_selections()
    {
        using var session = AwTestApp.Fresh();
        using var desktop = new DesktopAgentCatalog(new AgentCatalog(session.Paths), enabled: false, aiAgentEnabled: true);
        using var store = new JsonProviderStore(session.Paths);
        store.Update(static document => document.Providers.Add(CreateProvider()));
        using var providers = new ModelProviderService(store, new MemorySecretStore());
        var submitted = new List<AwAgentLaunchSpec>();
        var panel = new AwAgentLaunchPanel
        {
            SelectedAgentId = "aiagent",
            AgentCatalog = desktop,
            ProviderStore = store,
            ProviderService = providers,
            SettingsStore = session.Settings,
            AiAgentMcpProvider = static () =>
            [
                new("docs", "http", "user", "selected", true),
                new("issues", "stdio", "project", "configured", false),
            ],
            OnLaunchSpecRequested = submitted.Add,
        };
        using var mounted = session.MountNode(panel, new Size(460, 640));
        Assert.Null(mounted.FindByAttribute("data-action", "launch-terminal"));
        Assert.Equal(["docs", "issues"], panel.CurrentMcpChoices.Select(c => c.Id));
        panel.SelectBackend("provider:direct");
        panel.LaunchSurface(AgentSurface.Gui);
        panel.ToggleMcpChoice("docs");
        panel.LaunchSurface(AgentSurface.Gui);
        panel.ToggleMcpChoice("issues");
        panel.LaunchSurface(AgentSurface.Gui);
        Assert.Equal(3, submitted.Count);
        Assert.Null(submitted[0].EnabledMcpServerIds);
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<string>>(submitted[1].EnabledMcpServerIds));
        Assert.Equal(["issues"], submitted[2].EnabledMcpServerIds);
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
            Assert.Single(desktop.Definitions, static d => InProcessAgent.IsFreeHand(d.Id));
            Assert.Contains(desktop.Definitions, static d => d.Id == "other");
            Assert.Null(disabled.Find("freehand"));
            Assert.Null(disabled.FindBuiltIn("freehand"));
            Assert.DoesNotContain(disabled.Definitions, static d => InProcessAgent.IsFreeHand(d.Id));

            var menu = new AwLauncherMenuView { AgentCatalog = desktop, Agents = [new("freehand", "FreeHand", true)] };
            using var mounted = session.MountNode(menu, new Size(800, 640));
            Assert.NotNull(mounted.FindByAttribute("data-slot", "launcher-freehand-conflict"));
        }

        shared.Reload();
        Assert.Equal(1, changes);
    }

    [Fact]
    public void Launch_panel_lists_direct_providers_without_terminal_or_account_defaults()
    {
        using var session = AwTestApp.Fresh();
        using var desktop = new DesktopAgentCatalog(new AgentCatalog(session.Paths), enabled: true);
        using var store = new JsonProviderStore(session.Paths);
        using var providers = new ModelProviderService(store, new MemorySecretStore());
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
            ProviderStore = store,
            ProviderService = providers,
            DefaultSurface = AgentSurface.Terminal,
            SettingsStore = session.Settings,
            AvailableMcpServers = [new() { Name = "unused", Command = "unused" }],
            OnLaunchSpecRequested = spec => submitted = spec,
            OnPinPreset = preset => pinned = preset,
        };
        using var mounted = session.MountNode(panel, new Size(460, 640));

        Assert.NotNull(mounted.FindByAttribute("data-slot", "launcher-freehand-notice"));
        Assert.NotNull(mounted.FindByAttribute("data-slot", "launcher-prompt-section"));
        Assert.Null(mounted.FindByAttribute("data-action", "launch-terminal"));
        Assert.Null(mounted.FindByAttribute("data-slot", "launcher-model-section"));
        Assert.NotNull(mounted.FindByAttribute("data-slot", "launcher-backend-section"));
        Assert.Empty(panel.CurrentBackendOptions);
        panel.LaunchSurface(AgentSurface.Gui);
        Assert.Null(submitted);
        store.Update(static doc => doc.Providers.AddRange([
            CreateProvider("chat", ProviderProtocol.OpenAIChat),
            CreateProvider("off", enabled: false),
            CreateProvider("claude", ProviderProtocol.Anthropic),
            CreateProvider("unsupported", ProviderProtocol.Gemini),
            CreateProvider(CoWorkProviderIds.Anthropic, ProviderProtocol.Anthropic),
            CreateProvider(CoWorkProviderIds.OpenAIResponses),
            CreateProvider(CoWorkProviderIds.OpenAIChat, ProviderProtocol.OpenAIChat),
            CreateProvider(TeamProviderIds.Anthropic("team"), ProviderProtocol.Anthropic),
            CreateProvider(TeamProviderIds.OpenAIResponses("team")),
            CreateProvider(TeamProviderIds.OpenAIChat("team"), ProviderProtocol.OpenAIChat),
            CreateProvider(),
        ]));
        session.PumpFrames(2);
        Assert.Equal(["provider:chat", "provider:claude", "provider:direct"],
            panel.CurrentBackendOptions.Select(static item => item.Value).Order(StringComparer.Ordinal));
        panel.SelectBackend("tunnel:direct");
        panel.LaunchSurface(AgentSurface.Gui);
        Assert.Null(submitted);
        panel.SelectBackend("provider:direct");
        Assert.Equal("model", Assert.Single(panel.CurrentModels).Id);
        panel.SetModelQuery("custom-model");
        session.PumpFrames(2);
        mounted.ClickAttribute("data-model-id", "custom-model");
        Assert.Equal("custom-model", panel.CurrentSelectedModelId);
        Assert.Empty(panel.CurrentMcpChoices);
        Assert.Equal([PermissionModes.Default, PermissionModes.Full], panel.CurrentPermissionOptions.Select(static option => option.Value));
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.FreeHandAskEveryTime), panel.CurrentSelectedPermissionLabel);
        panel.SelectPermission(PermissionModes.Auto);
        Assert.Equal(PermissionModes.Default, panel.CurrentSelectedPermission);
        panel.LaunchSurface(AgentSurface.Terminal);
        Assert.Null(submitted);

        mounted.ClickAttribute("data-action", "pin-preset");
        Assert.Equal("provider:direct", pinned?.BackendRef);
        Assert.Equal("custom-model", pinned?.ModelId);
        panel.SelectPermission(PermissionModes.Full);
        session.PumpFrames(2);
        mounted.ClickAttribute("data-action", "launch-gui");
        Assert.NotNull(submitted);
        Assert.Equal(AgentSurface.Gui, submitted.Surface);
        Assert.Equal(PermissionModes.Full, submitted.Permission);
        Assert.Null(submitted.AccountId);
        Assert.Equal("provider:direct", submitted.BackendRef);
        Assert.Null(submitted.EnabledMcpServerIds);
        Assert.Equal("custom-model", submitted.ModelId);

        submitted = null;
        store.Update(static doc =>
        {
            doc.Providers.Add(CreateProvider("other"));
            doc.Providers.RemoveAll(static p => p.Id == "direct");
        });
        session.PumpFrames(2);
        Assert.NotNull(mounted.FindByAttribute("data-slot", "launcher-freehand-notice"));
        panel.LaunchSurface(AgentSurface.Gui);
        Assert.Null(submitted);
        panel.SelectBackend("provider:other");
        panel.LaunchSurface(AgentSurface.Gui);
        Assert.Equal("provider:other", submitted?.BackendRef);

        panel.SelectedAgentId = "codex";
        session.PumpFrames(2);
        Assert.NotNull(mounted.FindByAttribute("data-action", "launch-terminal"));
        Assert.NotNull(mounted.FindByAttribute("data-slot", "launcher-backend-section"));
    }

    [Fact]
    public void Launch_panel_requires_a_choice_between_providers_and_does_not_carry_models_between_them()
    {
        using var session = AwTestApp.Fresh();
        using var desktop = new DesktopAgentCatalog(new AgentCatalog(session.Paths), enabled: true);
        using var store = new JsonProviderStore(session.Paths);
        store.Update(static document => document.Providers.AddRange([CreateProvider(), CreateProvider("other", ProviderProtocol.OpenAIChat)]));
        var panel = new AwAgentLaunchPanel
        {
            SelectedAgentId = "freehand",
            AgentCatalog = desktop,
            ProviderStore = store,
            SettingsStore = session.Settings,
        };
        using var mounted = session.MountNode(panel, new Size(460, 640));
        Assert.Empty(panel.CurrentSelectedBackend);
        Assert.NotNull(mounted.FindByAttribute("data-slot", "launcher-freehand-notice"));

        panel.SelectBackend("provider:direct");
        panel.SetModelQuery("custom-model");
        session.PumpFrames(2);
        mounted.ClickAttribute("data-model-id", "custom-model");
        Assert.Equal("custom-model", panel.CurrentSelectedModelId);
        panel.SelectBackend("provider:other");
        Assert.Equal("model", panel.CurrentSelectedModelId);
    }

    [Theory]
    [InlineData(InProcessAgent.FreeHandId)]
    [InlineData(InProcessAgent.AiAgentId)]
    public void In_process_picker_and_requests_use_the_same_enabled_provider_protocol(string agentId)
    {
        using var session = AwTestApp.Fresh();
        using var desktop = new DesktopAgentCatalog(new AgentCatalog(session.Paths), enabled: true);
        using var store = new JsonProviderStore(session.Paths);
        using var providers = new ModelProviderService(store, new MemorySecretStore());
        var resolver = new InProcessBackendResolver(desktop, providers);
        var direct = CreateProvider(protocol: ProviderProtocol.Anthropic);
        direct.Headers["shared"] = "provider";
        direct.Headers["route"] = "default";
        direct.Endpoints =
        [
            new() { Protocol = ProviderProtocol.Anthropic, BaseUrl = "https://other.invalid", AuthEnvPreference = "ANTHROPIC_AUTH_TOKEN" },
            new() { Protocol = ProviderProtocol.OpenAIChat, BaseUrl = "https://chat.invalid/v1/chat/completions", Headers = { ["route"] = "chat" } },
            new() { Protocol = ProviderProtocol.OpenAIResponses, BaseUrl = "https://responses.invalid/v1", Enabled = false },
        ];
        direct.Models.Add(new() { Id = "responses-only", Protocols = [ProviderProtocol.OpenAIResponses] });
        direct.Models.Add(new() { Id = "claude-only", Protocols = [ProviderProtocol.Anthropic] });
        store.Update(doc => doc.Providers.Add(direct));

        var policy = resolver.PolicyFor(agentId, null);
        var provider = Assert.Single(resolver.ListProviders());
        Assert.Equal("model", Assert.Single(policy.Models(provider)).Id);
        Assert.False(InProcessBackendResolver.CanSelectModel(provider, "responses-only"));
        Assert.Throws<InvalidOperationException>(() => resolver.Resolve("provider:direct", "responses-only", agentId, policy));
        var chat = resolver.Resolve("provider:direct", "custom", agentId, policy);
        Assert.Equal(ProviderProtocol.OpenAIChat, chat.Protocol);
        Assert.Equal("https://chat.invalid/v1", chat.Endpoint);
        Assert.Equal("provider", chat.Headers["shared"]);
        Assert.Equal("chat", chat.Headers["route"]);
        Assert.False(chat.UseBearerToken);

        store.Update(doc => doc.Providers.Single().Endpoints[2].Enabled = true);
        var responses = resolver.Resolve("provider:direct", "responses-only", agentId, policy);
        Assert.Equal(ProviderProtocol.OpenAIResponses, responses.Protocol);
        Assert.Equal("https://responses.invalid/v1", responses.Endpoint);
        Assert.Equal("default", responses.Headers["route"]);

        store.Update(doc => doc.Providers.Single().AuthKind = ProviderAuthKind.OAuthSubscription);
        Assert.Empty(resolver.ListProviders());
        Assert.Throws<InvalidOperationException>(() => resolver.Resolve("provider:direct", "responses-only", agentId, policy));

        store.Update(doc => doc.Providers.Single().AuthKind = ProviderAuthKind.ApiKey);
        store.Update(doc => doc.Providers.Single().Endpoints.ForEach(ep => ep.Enabled = ep.Protocol == ProviderProtocol.Anthropic));
        var claude = resolver.Resolve("provider:direct", "claude-only", agentId, policy);
        Assert.Equal(FreeHandProtocol.AnthropicMessages, claude.RequestProtocol);
        Assert.Equal("https://other.invalid/v1", claude.Endpoint);
        Assert.True(claude.UseBearerToken);
        Assert.Equal(["model", "claude-only"], claude.Models.Select(m => m.Id));
        Assert.Throws<InvalidOperationException>(() => resolver.Resolve("provider:direct", "responses-only", agentId, policy));

        store.Update(doc => doc.Providers.Single().Endpoints.ForEach(ep => ep.Enabled = false));
        Assert.Empty(resolver.ListProviders());
        Assert.Throws<InvalidOperationException>(() => resolver.Resolve("provider:direct", "custom", agentId, policy));
    }

    [Theory]
    [InlineData("", "https://api.anthropic.com/v1")]
    [InlineData("https://gateway.invalid", "https://gateway.invalid/v1")]
    [InlineData("https://gateway.invalid/proxy/", "https://gateway.invalid/proxy/v1")]
    [InlineData("https://gateway.invalid/proxy/v1/", "https://gateway.invalid/proxy/v1")]
    [InlineData("https://gateway.invalid/proxy/v1/messages/", "https://gateway.invalid/proxy/v1")]
    [InlineData("https://gateway.invalid/proxy/messages", "https://gateway.invalid/proxy/messages")]
    public void Anthropic_endpoints_preserve_custom_routes_and_isolate_history_by_protocol(string url, string expected)
    {
        using var session = AwTestApp.Fresh();
        using var desktop = new DesktopAgentCatalog(new AgentCatalog(session.Paths), enabled: true);
        using var store = new JsonProviderStore(session.Paths);
        using var providers = new ModelProviderService(store, new MemorySecretStore());
        var direct = CreateProvider(protocol: ProviderProtocol.Anthropic);
        direct.BaseUrl = url;
        store.Update(doc => doc.Providers.Add(direct));
        var backend = new InProcessBackendResolver(desktop, providers).Resolve("provider:direct", "model");
        Assert.Equal(expected, backend.Endpoint);
        Assert.False(backend.UseBearerToken);
        Assert.NotEqual(backend.EndpointId, (backend with { Protocol = ProviderProtocol.OpenAIChat }).EndpointId);
        Assert.NotEqual(backend.EndpointId, (backend with { Protocol = ProviderProtocol.OpenAIResponses }).EndpointId);
    }

    [Theory]
    [InlineData(ProviderProtocol.OpenAIResponses)]
    [InlineData(ProviderProtocol.OpenAIChat)]
    [InlineData(ProviderProtocol.Anthropic)]
    public async Task Backend_revalidates_provider_and_model_and_requires_credentials_outside_loopback(ProviderProtocol protocol)
    {
        var token = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        using var desktop = new DesktopAgentCatalog(new AgentCatalog(session.Paths), enabled: true);
        using var store = new JsonProviderStore(session.Paths);
        using var providers = new ModelProviderService(store, new MemorySecretStore());
        var resolver = new InProcessBackendResolver(desktop, providers);
        var direct = CreateProvider(protocol: protocol);
        var profile = new AgentProfile { DefaultBackend = "provider:other", Model = "other-model" };
        var project = new Project { AgentBackends = { ["freehand"] = "provider:direct" } };
        Assert.Equal("provider:direct", InProcessBackendResolver.PreferredBackend(project, profile));
        Assert.Equal("provider:other", InProcessBackendResolver.PreferredBackend(null, profile));
        Assert.Null(InProcessBackendResolver.PreferredModel("provider:direct", profile));
        Assert.Equal("other-model", InProcessBackendResolver.PreferredModel("provider:other", profile));
        await providers.SaveAsync(direct, cancellationToken: token);

        var backend = resolver.Resolve("provider:direct", "model");
        Assert.Equal("http://127.0.0.1:9999/v1", backend.Endpoint);
        Assert.Equal(protocol, backend.Protocol);
        Assert.Equal("model", Assert.Single(backend.Models).Id);
        Assert.Null(await resolver.ReadSecretAsync(backend, token));
        Assert.Throws<InvalidOperationException>(() => resolver.Resolve("provider:direct", "disabled"));
        Assert.Throws<InvalidOperationException>(() => resolver.Resolve("account:default", "model"));
        Assert.Throws<InvalidOperationException>(() => resolver.Resolve("tunnel:direct", "model"));
        providers.SetEnabled("direct", false);
        Assert.Throws<InvalidOperationException>(() => resolver.Resolve("provider:direct", "model"));

        direct.Enabled = true;
        direct.BaseUrl = "http://example.invalid/v1";
        await providers.SaveAsync(direct, cancellationToken: token);
        Assert.Throws<InvalidOperationException>(() => resolver.Resolve("provider:direct", "model"));
        foreach (var other in new[] { ProviderProtocol.OpenAIChat, ProviderProtocol.OpenAIResponses, ProviderProtocol.Anthropic })
        {
            if (other == protocol) continue;
            direct.BaseUrl = CreateProvider(protocol: other).BaseUrl;
            await providers.SaveAsync(direct, cancellationToken: token);
            Assert.Throws<InvalidOperationException>(() => resolver.Resolve("provider:direct", "model"));
        }
        direct.BaseUrl = "https://example.invalid";
        await providers.SaveAsync(direct, cancellationToken: token);
        var remote = resolver.Resolve("provider:direct", "custom-model");
        Assert.Equal("https://example.invalid/v1", remote.Endpoint);
        Assert.Equal("custom-model", remote.ModelId);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => resolver.ReadSecretAsync(remote, token));
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.FreeHandMissingKey), error.Message);
        await providers.RemoveAsync("direct", token);
        Assert.Throws<InvalidOperationException>(() => resolver.Resolve("provider:direct", "model"));
    }

    private static ModelProviderRecord CreateProvider(
        string id = "direct", ProviderProtocol protocol = ProviderProtocol.OpenAIResponses, bool enabled = true) => new()
        {
            Id = id,
            Name = id,
            Protocol = protocol,
            Enabled = enabled,
            BaseUrl = "http://127.0.0.1:9999/v1/" + (protocol switch
            {
                ProviderProtocol.OpenAIChat => "chat/completions/",
                ProviderProtocol.Anthropic => "messages",
                _ => "responses",
            }),
            Models = [new() { Id = "model" }, new() { Id = "disabled", Enabled = false }],
        };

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
