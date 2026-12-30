using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Octopus.Acp.Process;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.InProcess;
using Octopus.App.AgentGui.Live;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.FreeHand.Tests;
using Octopus.Platform;
using Octopus.Runtime;
using Xunit;

namespace Octopus.App.Tests;

public sealed class FreeHandDesktopTests
{
    private sealed class TestLocator : IBashLocator
    {
        public string FindBash() => typeof(TestLocator).Assembly.Location;
    }

    [Theory]
    [InlineData(InProcessAgent.FreeHandId, false)]
    [InlineData(InProcessAgent.AiAgentId, true)]
    public async Task In_process_agents_send_Claude_messages_using_the_configured_route_and_authentication(string agentId, bool bearer)
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(ct, static services =>
            services.AddSingleton(static sp => new DesktopAgentCatalog(sp.GetRequiredService<IAgentCatalog>(), enabled: true)));
        await host.Runtime.AddProjectAsync(host.Root, cancellationToken: ct);
        var apiKeySent = false;
        var bearerSent = false;
        await using var server = new LocalSseFixture(LocalSseFixture.AnthropicText("CLAUDE_ANSWER"))
        {
            RequestPath = bearer ? "/gateway/messages" : "/gateway/v1/messages",
            OnHeader = line =>
            {
                apiKeySent |= line.Equals("x-api-key: fake-key", StringComparison.OrdinalIgnoreCase);
                bearerSent |= line.Equals("Authorization: Bearer fake-key", StringComparison.OrdinalIgnoreCase);
            },
        };
        var provider = await AwAppHost.Get<IModelProviderService>().SaveAsync(new()
        {
            Name = "Claude",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = new Uri(server.Endpoint).GetLeftPart(UriPartial.Authority) + (bearer ? "/gateway/messages" : "/gateway"),
            AuthEnvPreference = bearer ? "ANTHROPIC_AUTH_TOKEN" : "ANTHROPIC_API_KEY",
            Models = [new() { Id = "claude-test" }],
        }, "fake-key", ct);
        var pane = host.Runtime.OpenAgentTab(agentId, launch: new() { BackendRef = AgentBackendRefs.Provider(provider.Id), Model = "claude-test" });
        Assert.NotNull(pane);
        var controller = Assert.IsType<AwAcpSessionController>(host.Runtime.FindAgentSession(pane.Id));
        await controller.SendPromptAsync("check messages", cancellationToken: ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(bearer, bearerSent);
        Assert.Equal(!bearer, apiKeySent);
        var request = Assert.Single(server.Requests);
        Assert.Equal("claude-test", request.GetProperty("model").GetString());
        Assert.Contains("check messages", request.GetProperty("messages").GetRawText(), StringComparison.Ordinal);
        Assert.Contains(controller.State.Messages, static m => m.Kind == AwTimelineItemKind.Assistant && m.MarkdownText == "CLAUDE_ANSWER");
    }

    [Theory]
    [InlineData(ProviderProtocol.OpenAIResponses)]
    [InlineData(ProviderProtocol.OpenAIChat)]
    public async Task Worktree_uses_custom_OpenAI_endpoint_without_an_external_session_or_remote_attachment(ProviderProtocol protocol)
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new CollabHeadlessAttachRegressionTests.RecordingAcpSessionFactory();
        using var host = await LiveRuntimeTestHost.StartAsync(ct, services =>
        {
            services.AddSingleton<IAcpSessionFactory>(external);
            services.AddSingleton<IBashLocator>(new TestLocator());
            services.AddSingleton(static sp => new DesktopAgentCatalog(sp.GetRequiredService<IAgentCatalog>(), enabled: true));
        });
        var runtime = host.Runtime;
        var authenticated = false;
        var chat = protocol == ProviderProtocol.OpenAIChat;
        await using var server = new LocalSseFixture(
            chat ? LocalSseFixture.Call(id: "call_a") + LocalSseFixture.Finish("tool_calls") : LocalSseFixture.ResponseCall("call_a", "pwd"),
            chat ? LocalSseFixture.Text("第一个") + LocalSseFixture.Text("回答") + LocalSseFixture.Finish("stop")
                : LocalSseFixture.ResponseText("第一个", "回答"),
            chat ? LocalSseFixture.Text("第二个回答") + LocalSseFixture.Finish("stop") : LocalSseFixture.ResponseText("第二个回答"))
        {
            RequestPath = chat ? "/v1/custom/chat/completions" : "/v1/custom/responses",
            OnHeader = line => authenticated |= line.Equals("Authorization: Bearer fake-key", StringComparison.OrdinalIgnoreCase),
        };
        var providers = AwAppHost.Get<IModelProviderService>();
        var provider = await providers.SaveAsync(new()
        {
            Name = "Custom OpenAI",
            Protocol = protocol,
            BaseUrl = server.Endpoint + (chat ? "/custom/chat/completions/" : "/custom"),
            Models = [new() { Id = "first-model" }, new() { Id = "second-model" }],
        }, "fake-key", ct);
        var backend = AgentBackendRefs.Provider(provider.Id);
        var root = Directory.CreateDirectory(Path.Combine(host.Root, "project")).FullName;
        var project = await runtime.AddProjectAsync(root, cancellationToken: ct);
        var worktree = runtime.ProjectService.AddWorkspace(project, new ProjectWorkspace
        {
            Branch = "feature",
            Path = Directory.CreateDirectory(Path.Combine(host.Root, "分支 worktree")).FullName,
        });
        runtime.Settings.Update(static s => s.Agents.DefaultPermission = PermissionModes.Full);
        Assert.Null(AwAppHost.Get<IAgentCatalog>().Find("freehand"));
        Assert.True(runtime.CanUseInProcess(worktree.Id));
        var pane = runtime.OpenAgentTab("FreeHAND", workspaceId: worktree.Id, launch: new()
        {
            Model = "first-model",
            BackendRef = backend,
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
        Assert.Equal(backend, controller.LaunchedBackendRef);
        Assert.Equal(backend, Assert.Single(view.State.Composer.EnginePicker.Backends).BackendRef);
        Assert.True(view.State.Composer.InProcessModelReady);
        Assert.True(view.State.Composer.ShowModelSelector);
        Assert.Equal(PermissionModes.Default, view.State.Composer.SelectedPermissionId);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.FreeHandAskEveryTime), view.State.Composer.SelectedPermissionStop.Label);
        Assert.False(view.State.Composer.ShowAgentPicker);
        Assert.NotNull(view.OnOpenHistory);
        Assert.NotNull(view.OnSelectHistorySession);
        Assert.NotNull(view.OnRefreshHistorySessions);
        Assert.NotNull(view.OnLoadMoreHistory);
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
        var file = Path.Combine(worktree.Path, "本地 file.txt");
        await File.WriteAllTextAsync(file, "PRIVATE_FILE_CONTENT", ct);
        await File.WriteAllTextAsync(Path.Combine(worktree.Path, "AGENTS.md"), "WORKTREE_GUIDANCE", ct);
        await File.WriteAllTextAsync(Path.Combine(worktree.Path, "CLAUDE.md"), "EXCLUDED_GUIDANCE", ct);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Bridge.OnActivityChanged += activity =>
        {
            if (activity == ItemActivity.Waiting) waiting.TrySetResult();
        };
        var turn = controller.SendPromptAsync("第一个问题", [new("file", "file.txt", file)], cancellationToken: ct);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        var card = Assert.Single(controller.Bridge.PendingApprovals);
        Assert.Equal("pwd", card.ToolArguments);
        Assert.Contains(worktree.Path, card.Description);
        Assert.True(controller.Bridge.TryReject(card.Id));
        var result = await turn.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal("end_turn", result.StopReason);
        Assert.True(authenticated);
        Assert.Equal(38, result.Usage?.TotalTokens);
        Assert.Equal(8, result.Usage?.CachedReadTokens);
        Assert.False(view.State.IsBusy);
        Assert.Equal("第一个问题", view.State.Messages[0].VisibleUserText);
        var replies = view.State.Messages.Where(static m => m.Kind == AwTimelineItemKind.Assistant).ToArray();
        var text = string.Concat(replies.Select(static m => m.MarkdownText));
        Assert.Contains("第一个回答", text, StringComparison.Ordinal);
        Assert.True(Assert.Single(replies.SelectMany(static m => m.ToolCalls)).IsFailed);
        Assert.Contains("Denied", server.Requests[1].GetRawText(), StringComparison.Ordinal);
        await runtime.SwitchAgentOnTabAsync(item.Id, "freehand", "second-model", ct);
        Assert.Equal("second-model", controller.ActiveModelId);
        Assert.Equal("second-model", Assert.Single(runtime.SidebarState.GetAllSessions(project.Id)).ModelName);
        await controller.SendPromptAsync("第二个问题", cancellationToken: ct);
        Assert.Equal(3, server.Requests.Count);
        Assert.Equal("first-model", server.Requests[0].GetProperty("model").GetString());
        Assert.Equal("second-model", server.Requests[2].GetProperty("model").GetString());
        var request = server.Requests[2];
        var body = string.Join('\n', Strings(request));
        Assert.Contains("第一个问题", body);
        Assert.Contains("第一个回答", body);
        Assert.Contains("第二个问题", body);
        Assert.Contains(file, body);
        Assert.Contains("WORKTREE_GUIDANCE", body);
        Assert.DoesNotContain("EXCLUDED_GUIDANCE", body);
        Assert.DoesNotContain("PRIVATE_FILE_CONTENT", body);
        Assert.False(request.TryGetProperty("previous_response_id", out _));
        if (chat)
        {
            var messages = request.GetProperty("messages").EnumerateArray();
            var denied = Assert.Single(messages, static m => m.GetProperty("role").ValueEquals("tool"));
            Assert.Equal("call_a", denied.GetProperty("tool_call_id").GetString());
            Assert.Contains("Denied", denied.GetProperty("content").GetString());
        }
        else
        {
            Assert.False(request.GetProperty("store").GetBoolean());
        }
        var transcript = Assert.Single(Directory.GetFiles(host.Root, "transcript.json", SearchOption.AllDirectories));
        var saved = await File.ReadAllTextAsync(transcript, ct);
        Assert.DoesNotContain("fake-key", saved);
        Assert.Contains("call_a", saved);
        Assert.Equal(0, external.CreateCount);

        worktree.Device = new() { HostId = "other" };
        Assert.False(runtime.CanUseInProcess(worktree.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.SendPromptAsync("stale", cancellationToken: ct));
        Assert.Equal(0, external.CreateCount);
        Assert.Equal(3, server.Requests.Count);
    }

    [Fact]
    public async Task History_focuses_the_open_tab_and_rejects_other_worktrees_before_dropping_the_current_session()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(ct, static services =>
            services.AddSingleton(static sp => new DesktopAgentCatalog(sp.GetRequiredService<IAgentCatalog>(), enabled: true)));
        var runtime = host.Runtime;
        var project = await runtime.AddProjectAsync(host.Root, cancellationToken: ct);
        var worktree = runtime.ProjectService.AddWorkspace(project, new ProjectWorkspace
        {
            Path = Directory.CreateDirectory(Path.Combine(host.Root, "side")).FullName,
            Branch = "side",
        });
        await using var server = new LocalSseFixture(LocalSseFixture.ResponseText("FIRST_REPLY"), LocalSseFixture.ResponseText("SECOND_REPLY"))
        {
            RequestPath = "/v1/responses",
        };
        var backend = await SaveProviderAsync(server, ct);
        async Task<AwAcpSessionController> OpenAsync(string? workspaceId, CancellationToken cancellationToken)
        {
            var pane = runtime.OpenAgentTab("freehand", workspaceId: workspaceId, launch: new() { BackendRef = backend, Model = "m" });
            Assert.NotNull(pane);
            var controller = Assert.IsType<AwAcpSessionController>(runtime.FindAgentSession(pane.Id));
            await controller.EnsureStartedAsync(cancellationToken: cancellationToken);
            return controller;
        }

        var first = await OpenAsync(null, ct);
        var firstId = first.SessionId;
        Assert.NotNull(firstId);
        await first.SendPromptAsync("FIRST_PROMPT", cancellationToken: ct);
        var other = await OpenAsync(worktree.Id, ct);
        var otherId = other.SessionId;
        Assert.NotNull(otherId);
        var second = await OpenAsync(null, ct);
        var secondId = second.SessionId;
        Assert.NotNull(secondId);
        await second.SendPromptAsync("SECOND_PROMPT", cancellationToken: ct);
        Assert.DoesNotContain("FIRST_PROMPT", server.Requests[1].GetRawText());
        await runtime.RefreshAgentSessionHistoryAsync(second.ItemId, ct);
        var entries = second.State.SessionHistoryEntries;
        Assert.Equal(2, entries.Count);
        Assert.Contains(entries, e => e.SessionId == firstId && !e.IsCurrent);
        Assert.Contains(entries, e => e.SessionId == secondId && e.IsCurrent);
        Assert.True(await runtime.LoadAgentHistorySessionAsync(second.ItemId, firstId, ct));
        Assert.Equal(first.ItemId, project.ActiveItemId);
        Assert.Equal(secondId, second.SessionId);
        Assert.False(await runtime.LoadAgentHistorySessionAsync(second.ItemId, otherId, ct));
        Assert.False(await runtime.LoadAgentHistorySessionAsync(second.ItemId, "../foreign", ct));
        Assert.NotNull(second.State.ErrorBanner);
        Assert.Equal(secondId, second.SessionId);
        Assert.Single(second.State.Messages, static m => m.VisibleUserText == "SECOND_PROMPT");

        await first.ResetForFreshSessionAsync(ct);
        Assert.True(await runtime.LoadAgentHistorySessionAsync(second.ItemId, firstId, ct));
        Assert.Equal(firstId, second.SessionId);
        Assert.Equal(firstId, runtime.ProjectService.FindItem(second.ItemId)?.AcpSessionId);
        Assert.Single(second.State.Messages, static m => m.VisibleUserText == "FIRST_PROMPT");
        Assert.DoesNotContain(second.State.Messages, static m => m.VisibleUserText == "SECOND_PROMPT");
        Assert.Empty(second.Bridge.PendingApprovals);
        Assert.Equal(2, server.Requests.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_respects_the_resume_setting_and_keeps_old_history_available_for_explicit_selection(bool resume)
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(ct, static services =>
            services.AddSingleton(static sp => new DesktopAgentCatalog(sp.GetRequiredService<IAgentCatalog>(), enabled: true)));
        var runtime = host.Runtime;
        runtime.Settings.Update(settings =>
        {
            settings.Terminal.RestoreItemsOnStartup = true;
            settings.Terminal.ResumeAgentsOnRestart = resume;
        });
        await using var server = new LocalSseFixture(LocalSseFixture.ResponseText("reply")) { RequestPath = "/v1/responses" };
        var backend = await SaveProviderAsync(server, ct);
        await runtime.AddProjectAsync(host.Root, cancellationToken: ct);
        var pane = runtime.OpenAgentTab("freehand", launch: new() { BackendRef = backend, Model = "m" });
        Assert.NotNull(pane);
        var original = Assert.IsType<AwAcpSessionController>(runtime.FindAgentSession(pane.Id));
        await original.EnsureStartedAsync(cancellationToken: ct);
        var savedId = original.SessionId;
        Assert.NotNull(savedId);
        await original.SendPromptAsync("saved prompt", cancellationToken: ct);
        await original.SelectPermissionAsync(PermissionModes.Full, ct);
        await runtime.ProjectService.FlushAsync();
        await runtime.TabRegistry.ReleaseAsync(pane.Id);
        await runtime.ProjectService.LoadAsync();
        Assert.True(runtime.ProjectService.WasRestored(pane.Id));
        var project = runtime.ProjectService.Current;
        Assert.NotNull(project);
        var item = Assert.Single(project.Items);
        runtime.TabRegistry.GetOrCreate(project, item);
        var reopened = Assert.IsType<AwAcpSessionController>(runtime.FindAgentSession(pane.Id));
        Assert.NotSame(original, reopened);
        await reopened.EnsureStartedAsync(cancellationToken: ct);
        Assert.Equal("bypassPermissions", reopened.State.Composer.SelectedPermissionId);
        Assert.Equal(resume, savedId == reopened.SessionId);
        if (!resume)
        {
            Assert.Empty(reopened.State.Messages);
            var entries = await runtime.ListAgentHistorySessionsAsync(item.Id, ct);
            Assert.Contains(entries, entry => entry.SessionId == savedId);
            Assert.True(await runtime.LoadAgentHistorySessionAsync(item.Id, savedId, ct));
        }

        Assert.Equal(savedId, reopened.SessionId);
        Assert.Single(reopened.State.Messages, static m => m.VisibleUserText == "saved prompt");
        Assert.Single(server.Requests);
    }

    private static async Task<string> SaveProviderAsync(LocalSseFixture server, CancellationToken cancellationToken)
    {
        var provider = await AwAppHost.Get<IModelProviderService>().SaveAsync(new()
        {
            Name = "local",
            Protocol = ProviderProtocol.OpenAIResponses,
            BaseUrl = server.Endpoint,
            Models = [new() { Id = "m" }],
        }, cancellationToken: cancellationToken);
        return AgentBackendRefs.Provider(provider.Id);
    }

    private static IEnumerable<string?> Strings(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Array => value.EnumerateArray().SelectMany(Strings),
        JsonValueKind.Object => value.EnumerateObject().SelectMany(p => Strings(p.Value)),
        JsonValueKind.String => [value.GetString()],
        _ => [],
    };

    [Fact]
    public async Task Missing_provider_keeps_the_draft_and_switching_services_never_transfers_context()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(ct, static services =>
            services.AddSingleton(static sp => new DesktopAgentCatalog(sp.GetRequiredService<IAgentCatalog>(), enabled: true)));
        var runtime = host.Runtime;
        var project = await runtime.AddProjectAsync(host.Root, cancellationToken: ct);
        var pane = runtime.OpenAgentTab("freehand", launch: new() { Prompt = "draft", BackendRef = "provider:removed", Model = "m" });
        Assert.NotNull(pane);
        var controller = Assert.IsType<AwAcpSessionController>(runtime.FindAgentSession(pane.Id));
        var composer = controller.State.Composer;
        Assert.False(controller.IsConnected);
        Assert.False(composer.CanSend);
        Assert.Equal("draft", composer.InputText);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.FreeHandProviderUnavailable), composer.EnginePicker.ProviderLockText);
        Assert.False(composer.HasEffectiveCapsuleBadge);
        await using var server = new LocalSseFixture(LocalSseFixture.ResponseText("original"), LocalSseFixture.ResponseText("new"))
        {
            RequestPath = "/v1/responses",
        };
        var providers = AwAppHost.Get<IModelProviderService>();
        async Task<string> AddProviderAsync(string name, CancellationToken cancellationToken)
        {
            var record = await providers.SaveAsync(new()
            {
                Name = name,
                Protocol = ProviderProtocol.OpenAIResponses,
                BaseUrl = server.Endpoint,
                Models = [new() { Id = "m" }],
            }, cancellationToken: cancellationToken);
            return AgentBackendRefs.Provider(record.Id);
        }

        var first = await AddProviderAsync("one", ct);
        var second = await AddProviderAsync("two", ct);
        Assert.Equal(2, composer.EnginePicker.Backends.Count);
        Assert.False(composer.CanSend);
        runtime.PreviewEngineInPicker(pane.Id, "freehand", first);
        await runtime.SwitchAgentOnTabAsync(pane.Id, "freehand", "m", ct);
        Assert.True(composer.CanSend);
        await controller.SendPromptAsync("provider-one-only", cancellationToken: ct);
        runtime.PreviewEngineInPicker(pane.Id, "freehand", second);
        runtime.CancelEnginePickerPreview(pane.Id);
        Assert.Equal(first, composer.EnginePicker.SelectedBackendRef);
        runtime.PreviewEngineInPicker(pane.Id, "freehand", second);
        await runtime.SwitchAgentOnTabAsync(pane.Id, "freehand", "m", ct);
        var other = Assert.Single(project.Items, i => i.Id != pane.Id);
        var newController = Assert.IsType<AwAcpSessionController>(runtime.FindAgentSession(other.Id));
        await newController.SendPromptAsync("provider-two", cancellationToken: ct);
        Assert.Equal(second, newController.LaunchedBackendRef);
        Assert.DoesNotContain("provider-one-only", server.Requests[1].GetRawText());
        Assert.Equal(newController.SessionId, Assert.Single(await runtime.ListAgentHistorySessionsAsync(other.Id, ct)).SessionId);
        Assert.NotNull(controller.SessionId);
        Assert.False(await runtime.LoadAgentHistorySessionAsync(other.Id, controller.SessionId, ct));
        Assert.True(AgentBackendRefs.TryParseProvider(first, out var providerId));
        providers.SetEnabled(providerId, false);
        Assert.False(composer.InProcessModelReady);
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.SendPromptAsync("blocked", cancellationToken: ct));
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task Changing_the_API_on_the_same_provider_and_URL_isolates_live_and_saved_conversations()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(ct, static services =>
            services.AddSingleton(static sp => new DesktopAgentCatalog(sp.GetRequiredService<IAgentCatalog>(), enabled: true)));
        var runtime = host.Runtime;
        await runtime.AddProjectAsync(host.Root, cancellationToken: ct);
        await using var server = new LocalSseFixture(LocalSseFixture.ResponseText("saved")) { RequestPath = "/v1/responses" };
        var backend = await SaveProviderAsync(server, ct);
        var pane = runtime.OpenAgentTab("freehand", launch: new() { BackendRef = backend, Model = "m" });
        Assert.NotNull(pane);
        var controller = Assert.IsType<AwAcpSessionController>(runtime.FindAgentSession(pane.Id));
        await controller.SendPromptAsync("only for Responses", cancellationToken: ct);
        var savedId = controller.SessionId;
        Assert.NotNull(savedId);

        var providers = AwAppHost.Get<IModelProviderService>();
        Assert.True(AgentBackendRefs.TryParseProvider(backend, out var id));
        var provider = providers.Find(id);
        Assert.NotNull(provider);
        provider.Protocol = ProviderProtocol.OpenAIChat;
        await providers.SaveAsync(provider, cancellationToken: ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.SendPromptAsync("stale", cancellationToken: ct));
        await controller.ResetForFreshSessionAsync(ct);
        var chatId = controller.SessionId;
        Assert.NotNull(chatId);
        Assert.NotEqual(savedId, chatId);
        Assert.Equal(chatId, Assert.Single(await runtime.ListAgentHistorySessionsAsync(pane.Id, ct)).SessionId);
        Assert.False(await controller.LoadHistorySessionAsync(savedId, cancellationToken: ct));
        Assert.Equal(chatId, controller.SessionId);
        Assert.Empty(controller.State.Messages);

        provider.Protocol = ProviderProtocol.OpenAIResponses;
        await providers.SaveAsync(provider, cancellationToken: ct);
        Assert.True(await controller.LoadHistorySessionAsync(savedId, cancellationToken: ct));
        Assert.Single(controller.State.Messages, static m => m.VisibleUserText == "only for Responses");
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Stopping_a_stream_does_not_replay_partial_output_or_block_the_next_request()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(ct, static services =>
            services.AddSingleton(static sp => new DesktopAgentCatalog(sp.GetRequiredService<IAgentCatalog>(), enabled: true)));
        var runtime = host.Runtime;
        var project = await runtime.AddProjectAsync(host.Root, cancellationToken: ct);
        var streaming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = LocalSseFixture.ResponseText("partial-answer");
        var incomplete = reply[..reply.IndexOf("event: response.completed", StringComparison.Ordinal)];
        await using var server = new LocalSseFixture(incomplete, LocalSseFixture.ResponseText("final-answer"))
        {
            RequestPath = "/v1/responses",
            AfterFirstReplyAsync = token =>
            {
                streaming.TrySetResult();
                return release.Task.WaitAsync(token);
            },
        };
        var providers = AwAppHost.Get<IModelProviderService>();
        var record = await providers.SaveAsync(new()
        {
            Name = "local",
            Protocol = ProviderProtocol.OpenAIResponses,
            BaseUrl = new Uri(server.Endpoint).GetLeftPart(UriPartial.Authority),
            Models = [new() { Id = "m" }],
        }, cancellationToken: ct);
        runtime.ProjectService.SetProjectAgentBackend(project.Id, "freehand", AgentBackendRefs.Provider(record.Id));
        var pane = runtime.OpenAgentTab("freehand", launch: new() { Model = "m" });
        Assert.NotNull(pane);
        var controller = Assert.IsType<AwAcpSessionController>(runtime.FindAgentSession(pane.Id));
        await controller.EnsureStartedAsync(cancellationToken: ct);
        var first = controller.SendPromptAsync("first", cancellationToken: ct);
        await streaming.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        await controller.CancelTurnAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        release.TrySetResult();
        var next = await controller.SendPromptAsync("second", cancellationToken: ct);
        Assert.Equal("end_turn", next.StopReason);
        Assert.Equal(2, server.Requests.Count);
        Assert.DoesNotContain("partial-answer", server.Requests[1].GetRawText());
        Assert.Contains("second", server.Requests[1].GetRawText());
        Assert.False(controller.IsBusy);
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
        var request = new AwAgentTransportStartRequest(item.AgentId, project.Path) { InProcess = new(project.Id, null, item.Id) };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => transport.StartAsync(request, new(), ct));
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.FreeHandDisabled), error.Message);
    }
}
