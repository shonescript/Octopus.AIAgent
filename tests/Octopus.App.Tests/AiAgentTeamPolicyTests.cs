using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.AgentGui.AiAgent;
using Octopus.App.AgentGui.InProcess;
using Octopus.App.AgentGui.Live;
using Octopus.App.AgentLauncher;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.FreeHand;
using Octopus.FreeHand.Sessions;
using Octopus.Runtime.AiAgent;
using Xunit;

namespace Octopus.App.Tests;

public sealed class AiAgentTeamPolicyTests
{
    [Fact]
    public async Task PlanOnlyPreventsAnAiAgentLaunchAndLeavesFreeHandUnchanged()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(ct);
        var project = new Project { Path = host.Root, TeamId = "team" };
        var team = AwAppHost.Get<ITeamConfigService>();
        team.SetTeamCloudConfig(new("team", 1, null, new() { MaxPermissionMode = " PLAN ", ForcedModel = "restricted" }));
        var resolver = AwAppHost.Get<InProcessBackendResolver>();
        Assert.Equal(AppLangResourceKind.AiAgentTeamPlanOnly, resolver.UnavailableReason(project, null, null, agentId: "aiagent"));
        Assert.Null(resolver.UnavailableReason(project, null, null, agentId: "freehand"));
        var freeHand = resolver.PolicyFor("freehand", project);
        Assert.True(freeHand.FullAllowed);
        Assert.True(freeHand.AllowsModel("other"));
        team.SetTeamCloudConfig(new("team", 2, null, new() { EnforceTeamProvider = true }));
        Assert.Equal(AppLangResourceKind.FreeHandTeamPolicy, resolver.UnavailableReason(project, null, null, agentId: "aiagent"));
    }

    [Theory]
    [InlineData(PermissionModes.Default)]
    [InlineData(PermissionModes.AcceptEdits)]
    public async Task TheBoundProjectRestrictsLaunchAndRevalidatesAConnectedSession(string ceiling)
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(ct);
        var root = Directory.CreateDirectory(Path.Combine(host.Root, "bound")).FullName;
        var project = await host.Runtime.AddProjectAsync(root, cancellationToken: ct);
        project.TeamId = "team";
        var workspace = host.Runtime.ProjectService.AddWorkspace(project, new ProjectWorkspace
        {
            Branch = "feature",
            Path = Directory.CreateDirectory(Path.Combine(host.Root, "worktree")).FullName,
        });
        var team = AwAppHost.Get<ITeamConfigService>();
        team.SetTeamCloudConfig(new("team", 1, null, new() { MaxPermissionMode = ceiling, ForcedModel = " m " }));
        var record = await AwAppHost.Get<IModelProviderService>().SaveAsync(new()
        {
            Name = "local",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "http://127.0.0.1:9999/v1",
            Models = [new() { Id = "m" }, new() { Id = "other" }],
        }, cancellationToken: ct);
        var submitted = new List<AwAgentLaunchSpec>();
        var panel = new AwAgentLaunchPanel
        {
            AgentCatalog = host.Runtime.AgentCatalog,
            ProjectService = host.Runtime.ProjectService,
            ProviderService = AwAppHost.Get<IModelProviderService>(),
            SelectedAgentId = "aiagent",
            OnLaunchSpecRequested = submitted.Add,
        };
        panel.SelectBackend(AgentBackendRefs.Provider(record.Id));
        Assert.Equal("m", Assert.Single(panel.CurrentModels).Id);
        Assert.Equal(PermissionModes.Default, Assert.Single(panel.CurrentPermissionOptions).Value);
        panel.SelectPermission(PermissionModes.Full);
        Assert.Equal(PermissionModes.Default, panel.CurrentSelectedPermission);
        panel.SelectModel("other");
        panel.LaunchSurface(AgentSurface.Gui);
        Assert.Empty(submitted);

        var pane = host.Runtime.OpenAgentTab("aiagent", workspaceId: workspace.Id, launch: new()
        {
            BackendRef = AgentBackendRefs.Provider(record.Id),
            Permission = PermissionModes.Full,
        });
        Assert.NotNull(pane);
        var controller = Assert.IsType<AwAcpSessionController>(host.Runtime.FindAgentSession(pane.Id));
        var composer = controller.State.Composer;
        Assert.Equal(workspace.Path, controller.State.WorkingDirectory);
        Assert.Equal("m", Assert.Single(composer.EnginePicker.Models).Id);
        Assert.Equal(PermissionModes.Default, Assert.Single(composer.PermissionStops).Id);
        await controller.EnsureStartedAsync(cancellationToken: ct);
        await controller.SelectPermissionAsync("bypassPermissions", ct);
        Assert.Equal(PermissionModes.Default, controller.ConfiguredInitialPermissionId);
        Assert.Equal(PermissionModes.Default, composer.SelectedPermissionId);
        var rejected = await Assert.ThrowsAsync<InvalidOperationException>(() => controller.SelectModelAsync("other", ct));
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.AiAgentTeamModelRestricted), rejected.Message);

        team.SetTeamCloudConfig(new("team", 2, null, new()
        {
            AllowedModels = ["M", " Other "],
            BlockedModels = [" m "],
        }));
        Assert.False(composer.InProcessModelReady);
        Assert.Equal("other", Assert.Single(composer.EnginePicker.Models).Id);
        Assert.Equal(PermissionModes.Default, composer.SelectedPermissionId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.SelectModelAsync("m", ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.SelectModelAsync("custom", ct));
        await controller.SelectModelAsync("other", ct);
        Assert.Equal("other", controller.ActiveModelId);
        await controller.SelectPermissionAsync(PermissionModes.Full, ct);
        Assert.Equal("bypassPermissions", composer.SelectedPermissionId);

        team.SetTeamCloudConfig(new("team", 3, null, new() { MaxPermissionMode = PermissionModes.Plan }));
        Assert.Equal(PermissionModes.Default, composer.SelectedPermissionId);
        var plan = await Assert.ThrowsAsync<InvalidOperationException>(() => controller.SelectModelAsync("other", ct));
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.AiAgentTeamPlanOnly), plan.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevokingFullAfterApprovalExpiresTheGrantEvenWhenTheCeilingIsLiftedAgain(bool duringReport)
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempAppPaths();
        await using var lease = await OpenLeaseAsync(paths, ct);
        var attempted = false;
        var (request, pending, operation) = McpRequest(() => attempted = true);
        var bridge = new InProcessApprovalBridge();
        bridge.SetMode(PermissionModes.Full);
        var decisions = new List<bool>();
        bridge.DecideAsync = (card, full, _) =>
        {
            decisions.Add(full);
            return Task.FromResult(full
                ? new InProcessCardDecision(card.Options[0].OptionId, InProcessDecisionSource.Full)
                : new InProcessCardDecision(card.Options[1].OptionId, InProcessDecisionSource.User));
        };
        void Revoke()
        {
            bridge.FullAllowed = false;
            bridge.FullAllowed = true;
        }
        var runningReports = 0;
        var result = await bridge.RunToolAsync(lease, request, pending, operation, () =>
        {
            if (!duringReport) Revoke();
        }, item =>
        {
            if (item.Status != "Running") return;
            runningReports++;
            if (duringReport) Revoke();
        }, ct);
        Assert.Equal([true, false], decisions);
        Assert.Equal(duringReport ? 1 : 0, runningReports);
        Assert.Equal("Denied", result.Status);
        Assert.False(attempted);
    }

    [Fact]
    public async Task AFailedHistoryWriteNeverDispatchesTheToolAndTheCardSeparatesTargetFromSanitizedArguments()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempAppPaths();
        await using var lease = await OpenLeaseAsync(paths, ct);
        var attempted = false;
        var (request, pending, operation) = McpRequest(() => attempted = true);
        var bridge = new InProcessApprovalBridge
        {
            DecideAsync = (card, full, _) =>
            {
                Assert.False(full);
                Assert.Contains("lookup", card.ToolCall.Title);
                Assert.Equal("https://docs.invalid", card.ActionDetail);
                Assert.Equal(operation.ArgumentsPreview, card.ToolCall.Command);
                Assert.DoesNotContain("SYNTHETIC_VALUE", card.ToolCall.Command);
                Assert.Equal("SYNTHETIC_VALUE", card.ToolCall.RawInput?.GetProperty("token").GetString());
                return Task.FromResult(new InProcessCardDecision(card.Options[0].OptionId, InProcessDecisionSource.User));
            },
        };
        await Assert.ThrowsAsync<IOException>(() => bridge.RunToolAsync(lease, request, pending, operation, static () => { }, item =>
        {
            if (item.Status == "Running") throw new IOException("History unavailable");
        }, ct));
        Assert.False(attempted);
        var log = await File.ReadAllTextAsync(Path.Combine(lease.DirectoryPath, "approvals", "decisions.jsonl"), ct);
        Assert.DoesNotContain("SYNTHETIC_VALUE", log);
        Assert.DoesNotContain("started", log);
    }

    private static Task<LiveRuntimeTestHost> StartAsync(CancellationToken cancellationToken) =>
        LiveRuntimeTestHost.StartAsync(cancellationToken, services =>
            services.AddSingleton(static sp => new DesktopAgentCatalog(sp.GetRequiredService<IAgentCatalog>(), enabled: true)));

    private static Task<FreeHandSessionLease> OpenLeaseAsync(TempAppPaths paths, CancellationToken cancellationToken) =>
        new FreeHandSessionStore(FreeHandSessionStore.ProjectDirectory(paths.DataDirectory, "project", "aiagent"),
            new("project", null, paths.Root, "provider:local", "aiagent")).OpenAsync(null, "m", "endpoint", false, cancellationToken);

    private static (AgentToolRequest Request, FreeHandEvent Pending, AiAgentOperation Operation) McpRequest(Action onExecute)
    {
        const string arguments = """{"query":"release","token":"SYNTHETIC_VALUE"}""";
        var tool = new AgentTool("mcp_docs_lookup", "Search", JsonElement.Parse("{}"), "local");
        var request = new AgentToolRequest(Guid.NewGuid(), "call", tool, JsonElement.Parse(arguments));
        var operation = new AiAgentOperation("local docs", "lookup", "https://docs.invalid", "v1", default, _ =>
        {
            onExecute();
            return Task.FromResult(new AiAgentMcpResult(true, "Completed", "result"));
        }, AiAgentMcpSession.RedactArguments(arguments));
        var pending = new FreeHandEvent(request.TurnId, "tool")
        {
            CallId = request.CallId,
            ToolSource = operation.Source,
            ToolName = operation.Name,
            Status = "Pending",
        };
        return (request, pending, operation);
    }
}
