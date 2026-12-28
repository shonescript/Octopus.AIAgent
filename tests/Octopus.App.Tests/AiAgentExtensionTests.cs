using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.AiAgent;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.InProcess;
using Octopus.App.AgentGui.Live;
using Octopus.App.Composition;
using Octopus.Core.Agents;
using Octopus.FreeHand;
using Octopus.FreeHand.Tests;
using Octopus.Platform;
using Xunit;
using static Octopus.FreeHand.Tests.LocalSseFixture;

namespace Octopus.App.Tests;

public sealed class AiAgentExtensionTests
{
    [Fact]
    public async Task InjectedDefinitionAndToolUseTheDesktopApprovalAuditAndRevocationPath()
    {
        var ct = TestContext.Current.CancellationToken;
        using var lifetime = new CancellationTokenSource();
        var source = new ReviewSource(lifetime.Token);
        using var host = await LiveRuntimeTestHost.StartAsync(ct, services =>
        {
            services.AddSingleton(static sp => new DesktopAgentCatalog(sp.GetRequiredService<IAgentCatalog>(), enabled: true));
            services.AddSingleton(new AiAgentDefinition
            {
                Id = "reviewer",
                Instructions = "REVIEW_RULE",
                PreferredModel = "model",
                AllowedTools = new HashSet<string> { "review" },
                AllowedContextSources = new HashSet<string> { source.Source },
            });
            services.AddSingleton<IAiAgentContextProvider>(source);
            services.AddSingleton<IAiAgentToolSource>(source);
        });
        var root = Directory.CreateDirectory(Path.Combine(host.Root, "project")).FullName;
        await File.WriteAllTextAsync(Path.Combine(root, "AGENTS.md"), "EXCLUDED_RULE", ct);
        var project = await host.Runtime.AddProjectAsync(root, cancellationToken: ct);
        var request = Call(name: "review", arguments: """{"topic":"worktree"}""") + Finish("tool_calls");
        var reply = Text("handled") + Finish("stop");
        await using var server = new LocalSseFixture(request, reply, request, reply, request, reply);
        var provider = await AwAppHost.Get<IModelProviderService>().SaveAsync(new()
        {
            Name = "local",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = server.Endpoint,
            Models = [new() { Id = "model" }],
        }, cancellationToken: ct);
        var pane = host.Runtime.OpenAgentTab("aiagent", launch: new() { BackendRef = AgentBackendRefs.Provider(provider.Id) });
        Assert.NotNull(pane);
        var controller = Assert.IsType<AwAcpSessionController>(host.Runtime.FindAgentSession(pane.Id));
        await controller.EnsureStartedAsync(cancellationToken: ct);
        var session = controller.SessionId;
        Assert.NotNull(session);
        var denied = controller.SendPromptAsync("decline", cancellationToken: ct);
        var first = await CardAsync(controller, denied, ct);
        Assert.Empty(source.Executions);
        Assert.True(controller.Bridge.TryReject(first.Id));
        await denied.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Empty(source.Executions);
        Assert.Contains("Denied", server.Requests[1].GetRawText());

        var accepted = controller.SendPromptAsync("approve", cancellationToken: ct);
        var second = await CardAsync(controller, accepted, ct);
        Assert.True(controller.Bridge.TryApprove(second.Id));
        await accepted.WaitAsync(TimeSpan.FromSeconds(10), ct);
        var binding = Assert.Single(source.Executions);
        Assert.Equal("reviewer", binding.DefinitionId);
        Assert.Equal(session, binding.SessionId);
        Assert.Equal(root, binding.WorkingDirectory);
        Assert.Contains("REVIEW_RESULT", server.Requests[3].GetRawText());

        var revoked = controller.SendPromptAsync("withdraw", cancellationToken: ct);
        var last = await CardAsync(controller, revoked, ct);
        await lifetime.CancelAsync();
        await revoked.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.False(controller.Bridge.TryApprove(last.Id));
        Assert.Contains("Revoked", server.Requests[5].GetRawText());
        Assert.Single(source.Executions);
        Assert.All(server.Requests, body =>
        {
            var tool = Assert.Single(body.GetProperty("tools").EnumerateArray());
            Assert.Equal("review", tool.GetProperty("function").GetProperty("name").GetString());
            Assert.Equal("model", body.GetProperty("model").GetString());
            Assert.Contains("REVIEW_RULE", body.GetRawText());
            Assert.Contains("REVIEW_CONTEXT", body.GetRawText());
            Assert.DoesNotContain("EXCLUDED_RULE", body.GetRawText());
        });
        var folder = Path.Combine(AwAppHost.Get<IAppPaths>().DataDirectory, "aiagent", "v1", project.Id, session);
        var meta = JsonElement.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "meta.json"), ct));
        Assert.Equal("reviewer", meta.GetProperty("scope").GetProperty("definitionId").GetString());
        var audit = await File.ReadAllLinesAsync(Path.Combine(folder, "approvals", "decisions.jsonl"), ct);
        Assert.Single(audit, line => JsonElement.Parse(line).GetProperty("kind").ValueEquals("started"));
        await controller.ResetForFreshSessionAsync(ct);
        Assert.True(await controller.LoadHistorySessionAsync(session, cancellationToken: ct));
        Assert.Single(source.Executions);
        Assert.Equal(6, server.Requests.Count);
    }

    private static async Task<AwApprovalCardState> CardAsync(AwAcpSessionController controller, Task turn, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        while (controller.Bridge.PendingApprovals.Count == 0 && !turn.IsCompleted) await Task.Delay(10, timeout.Token);
        if (turn.IsCompleted) await turn;
        return Assert.Single(controller.Bridge.PendingApprovals);
    }

    private sealed class ReviewSource(CancellationToken lifetime) : IAiAgentContextProvider, IAiAgentToolSource
    {
        public string Source => "reviewer";
        internal List<AiAgentBinding> Executions { get; } = [];

        public ValueTask<AiAgentContext?> GetContextAsync(AiAgentBinding binding, CancellationToken cancellationToken) =>
            ValueTask.FromResult<AiAgentContext?>(new("REVIEW_CONTEXT", "project", "1"));

        public ValueTask<IReadOnlyList<AiAgentToolRegistration>> GetToolsAsync(AiAgentBinding binding, CancellationToken cancellationToken)
        {
            var tool = new AgentTool("review", "Review the specified topic.", JsonElement.Parse("""
                {"type":"object","properties":{"topic":{"type":"string"}},"required":["topic"],"additionalProperties":false}
                """), Source);
            return ValueTask.FromResult<IReadOnlyList<AiAgentToolRegistration>>([new(tool, "v1", lifetime, (request, token) =>
            {
                token.ThrowIfCancellationRequested();
                Assert.Equal(binding.TurnId, request.TurnId);
                Assert.Equal("worktree", request.Arguments.GetProperty("topic").GetString());
                Executions.Add(binding);
                return Task.FromResult("REVIEW_RESULT");
            })]);
        }
    }
}
