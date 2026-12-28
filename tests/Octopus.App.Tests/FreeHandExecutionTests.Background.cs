using System.Text.Json;
using Octopus.App.AgentGui.Live;
using Octopus.App.Localization;
using Octopus.App.Plugins.Live;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.FreeHand;
using Xunit;
using static Octopus.FreeHand.Tests.LocalSseFixture;

namespace Octopus.App.Tests;

public sealed partial class FreeHandExecutionTests
{
    private static string Background(string command) => ResponseStart
        + ResponseFunction(0, "same", $$"""{"command":"{{command}}","background":true,"timeout_s":45}""", out var item)
        + ResponseCompleted(item);

    private static async Task<BashResult> RunUntilStoppedAsync(BashRequest request, CancellationToken cancellationToken)
    {
        Assert.True(request.Background);
        await Task.Delay(Timeout.Infinite, cancellationToken);
        throw new InvalidOperationException();
    }

    [Fact]
    public async Task Background_jobs_across_turns_block_idle_until_stopped_and_replay_without_execution()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = Responses(Background("first"), ResponseText("launched"), Background("second"),
            ResponseText("another"), ResponseText("after"));
        var shell = new RecordingShell { ExecuteAsync = RunUntilStoppedAsync };
        using var host = await StartAsync(shell, ct);
        var controller = await OpenAsync(host, server, ct);
        var original = controller.SessionId;
        Assert.NotNull(original);
        var first = controller.SendPromptAsync("background", cancellationToken: ct);
        var card = await WaitForCardAsync(controller.Bridge, first, ct);
        Assert.Contains(AppLangResources.Format(AppLangResourceKind.FreeHandBackgroundDetail, controller.State.WorkingDirectory, 45),
            card.Description);
        Assert.True(controller.Bridge.TryApprove(card.Id));
        await first.WaitAsync(TimeSpan.FromSeconds(10), ct);
        var jobs = controller.State.ActivityTray.BackgroundShells;
        var one = Assert.Single(jobs);
        Assert.True(one.CanStop);
        Assert.True(File.Exists(one.OutputFilePath));
        var result = server.Requests[1].GetRawText();
        Assert.Contains("BackgroundStarted", result);
        Assert.Contains(one.Id, result);
        Assert.False(controller.CanSuspendForIdle());
        Assert.False(await controller.TrySuspendForIdleAsync(TimeSpan.FromTicks(1), ct));

        await controller.SelectPermissionAsync(PermissionModes.Full, ct);
        await controller.SendPromptAsync("another", cancellationToken: ct);
        Assert.Equal(2, jobs.Count);
        var two = Assert.Single(jobs, job => job.Id != one.Id);
        Assert.True(two.CanStop);
        Assert.True(await controller.StopInProcessJobAsync(one.Id));
        Assert.False(await controller.StopInProcessJobAsync(one.Id));
        Assert.True(Assert.Single(jobs, job => job.Id == one.Id).IsStopped);
        Assert.True(Assert.Single(jobs, job => job.Id == two.Id).CanStop);
        Assert.False(controller.CanSuspendForIdle());
        var decisions = Approvals(host);
        Assert.Contains(decisions, e => Has(e, "jobId", one.Id) && Has(e, "source", "User") && Has(e, "status", "Stopped"));
        Assert.Contains(decisions, e => Has(e, "jobId", two.Id) && Has(e, "source", "Full") && Has(e, "kind", "started"));
        Assert.DoesNotContain(decisions, e => Has(e, "jobId", two.Id) && Has(e, "kind", "finished"));

        await controller.ResetForFreshSessionAsync(ct);
        Assert.Empty(jobs);
        Assert.False(await controller.StopInProcessJobAsync(two.Id));
        Assert.NotNull(two.OutputFilePath);
        using (File.Open(two.OutputFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Assert.True(await controller.LoadHistorySessionAsync(original, cancellationToken: ct));
        Assert.Equal(2, jobs.Count);
        Assert.All(jobs, job => Assert.True(job.IsStopped));
        Assert.True(controller.CanSuspendForIdle());
        Assert.Empty(controller.Bridge.PendingApprovals);
        Assert.Equal(2, controller.State.Messages.SelectMany(static m => m.ToolCalls).Count());
        Assert.True(controller.DismissBackgroundShell(one.Id));
        controller.State.SetHostVisible(false);
        Assert.True(await controller.TrySuspendForIdleAsync(TimeSpan.FromTicks(1), ct));
        controller.State.SetHostVisible(true);
        await controller.SendPromptAsync("continue", cancellationToken: ct);
        Assert.Equal(two.Id, Assert.Single(jobs).Id);
        Assert.Equal(2, shell.Calls.Count);
        Assert.DoesNotContain("Stopped", server.Requests[4].GetRawText());
    }

    [Fact]
    public async Task Reopening_from_the_sidebar_waits_for_the_last_job_to_release_the_session()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = Responses(Background("closing"), ResponseText("started"));
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shell = new RecordingShell
        {
            ExecuteAsync = async (request, token) =>
            {
                try
                {
                    return await RunUntilStoppedAsync(request, token);
                }
                finally
                {
                    stopping.TrySetResult();
                    await drained.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                }
            },
        };
        using var host = await StartAsync(shell, ct);
        var original = await OpenAsync(host, server, ct);
        await original.SelectPermissionAsync(PermissionModes.Full, ct);
        await original.SendPromptAsync("launch", cancellationToken: ct);
        var session = original.SessionId;
        var runtime = host.Runtime;
        var project = Assert.IsType<Project>(runtime.ProjectService.Current);
        var dock = runtime.ActiveProjectDock;
        Assert.NotNull(dock);
        var close = dock.CloseTabAsync(original.ItemId);
        AwAcpSessionController reopened;
        Task start;
        try
        {
            await stopping.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            var row = Assert.Single(runtime.SidebarState.GetAllSessions(project.Id), item => item.Id == original.ItemId);
            runtime.SidebarState.ActivateSession(row);
            reopened = Assert.IsType<AwAcpSessionController>(runtime.FindAgentSession(original.ItemId));
            start = reopened.EnsureStartedAsync(cancellationToken: ct);
            await Assert.ThrowsAsync<TimeoutException>(() => start.WaitAsync(TimeSpan.FromMilliseconds(150), ct));
        }
        finally
        {
            drained.TrySetResult();
            Assert.True(await close.WaitAsync(TimeSpan.FromSeconds(10), ct));
        }

        await start.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(session, reopened.SessionId);
        Assert.Null(reopened.State.ErrorBanner);
        Assert.True(Assert.Single(reopened.State.ActivityTray.BackgroundShells).IsStopped);
        Assert.Single(shell.Calls);
    }

    [Fact]
    public async Task Closing_a_tab_waits_for_its_jobs_and_keeps_the_other_worktree_alive()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = Responses(Background("main"), ResponseText("one"), Background("side"), ResponseText("two"));
        var shell = new RecordingShell { ExecuteAsync = RunUntilStoppedAsync };
        using var host = await StartAsync(shell, ct);
        var main = await OpenAsync(host, server, ct);
        var runtime = host.Runtime;
        var project = Assert.IsType<Project>(runtime.ProjectService.Current);
        var side = runtime.ProjectService.AddWorkspace(project, new ProjectWorkspace
        {
            Path = Directory.CreateDirectory(Path.Combine(host.Root, "side", "project")).FullName,
            Branch = "side",
        });
        await main.SelectPermissionAsync(PermissionModes.Full, ct);
        await main.SendPromptAsync("start", cancellationToken: ct);
        var job = Assert.Single(main.State.ActivityTray.BackgroundShells);
        var pane = runtime.OpenAgentTab("freehand", workspaceId: side.Id, launch: new() { BackendRef = main.LaunchedBackendRef, Model = "m" });
        Assert.NotNull(pane);
        var other = Assert.IsType<AwAcpSessionController>(runtime.FindAgentSession(pane.Id));
        await other.EnsureStartedAsync(cancellationToken: ct);
        await other.SelectPermissionAsync(PermissionModes.Full, ct);
        await other.SendPromptAsync("start", cancellationToken: ct);
        var second = Assert.Single(other.State.ActivityTray.BackgroundShells);
        Assert.False(await other.StopInProcessJobAsync(job.Id));
        Assert.False(await main.StopInProcessJobAsync(second.Id));
        var dock = runtime.ActiveProjectDock;
        Assert.NotNull(dock);
        var id = main.SessionId;
        Assert.True(await dock.CloseTabAsync(main.ItemId));
        Assert.Null(runtime.FindAgentSession(main.ItemId));
        Assert.NotNull(job.OutputFilePath);
        using (File.Open(job.OutputFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Assert.True(Assert.Single(other.State.ActivityTray.BackgroundShells).CanStop);
        var row = Assert.Single(runtime.SidebarState.GetAllSessions(project.Id), item => item.Id == main.ItemId);
        runtime.SidebarState.ActivateSession(row);
        var reopened = Assert.IsType<AwAcpSessionController>(runtime.FindAgentSession(main.ItemId));
        await reopened.EnsureStartedAsync(cancellationToken: ct);
        Assert.Equal(id, reopened.SessionId);
        var stopped = Assert.Single(reopened.State.ActivityTray.BackgroundShells);
        Assert.Equal(job.Id, stopped.Id);
        Assert.True(stopped.IsStopped);
        Assert.True(await other.StopInProcessJobAsync(second.Id));
        Assert.Equal(2, shell.Calls.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stopping_a_turn_cancels_only_its_own_jobs_even_with_reused_call_ids(bool cardCancelledFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = Responses(Background("old"), ResponseText("done"), Background("new"), ResponseCall("pending", "ask"));
        var shell = new RecordingShell { ExecuteAsync = RunUntilStoppedAsync };
        using var host = await StartAsync(shell, ct);
        var controller = await OpenAsync(host, server, ct);
        await controller.SelectPermissionAsync(PermissionModes.Full, ct);
        await controller.SendPromptAsync("one", cancellationToken: ct);
        var jobs = controller.State.ActivityTray.BackgroundShells;
        var old = Assert.Single(jobs);
        await controller.SelectPermissionAsync(PermissionModes.Default, ct);
        var turn = controller.SendPromptAsync("two", cancellationToken: ct);
        var launch = await WaitForCardAsync(controller.Bridge, turn, ct);
        Assert.True(controller.Bridge.TryApprove(launch.Id));
        var pending = await WaitForCardAsync(controller.Bridge, turn, ct);
        Assert.Equal("ask", pending.ToolArguments);
        if (cardCancelledFirst) controller.Bridge.CancelAllPendingApprovals();
        else await controller.CancelTurnAsync(ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn);
        Assert.False(controller.Bridge.TryApprove(pending.Id));
        Assert.True(Assert.Single(jobs, job => job.Id != old.Id).IsStopped);
        Assert.True(Assert.Single(jobs, job => job.Id == old.Id).IsRunning);
        Assert.True(await controller.StopInProcessJobAsync(old.Id));
        Assert.Equal(2, shell.Calls.Count);
    }

    [Fact]
    public async Task Job_failure_during_a_later_approval_never_enters_the_new_reply_or_model_context()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = Responses(Background("run"), ResponseText("launched"), Background("decline"), ResponseText("later"));
        var finish = new TaskCompletionSource<BashResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var shell = new RecordingShell { ExecuteAsync = (_, token) => finish.Task.WaitAsync(token) };
        using var host = await StartAsync(shell, ct);
        var controller = await OpenAsync(host, server, ct);
        await controller.SelectPermissionAsync(PermissionModes.Full, ct);
        await controller.SendPromptAsync("one", cancellationToken: ct);
        await controller.SelectPermissionAsync(PermissionModes.Default, ct);
        var turn = controller.SendPromptAsync("two", cancellationToken: ct);
        var card = await WaitForCardAsync(controller.Bridge, turn, ct);
        var jobs = controller.State.ActivityTray.BackgroundShells;
        var job = Assert.Single(jobs);
        finish.SetResult(new(BashStatus.Failed, 17, "JOB_OUTPUT", false));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (jobs[0].IsRunning) await Task.Delay(10, timeout.Token);
        var failed = Assert.Single(jobs);
        Assert.Equal(job.Id, failed.Id);
        Assert.True(failed.IsFailed);
        Assert.Equal(17, failed.ExitCode);
        Assert.Contains(failed.Logs ?? [], line => line.Text == "JOB_OUTPUT");
        Assert.True(controller.Bridge.TryReject(card.Id));
        await turn.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Single(shell.Calls);
        Assert.Contains("Denied", server.Requests[3].GetRawText());
        Assert.DoesNotContain("JOB_OUTPUT", server.Requests[3].GetRawText());
        Assert.DoesNotContain(controller.State.Messages, m => m.MarkdownText.Contains("JOB_OUTPUT", StringComparison.Ordinal));
        Assert.Contains(controller.State.Messages, m => m.MarkdownText == "later");
        var audit = Assert.Single(Approvals(host), e => Has(e, "jobId", job.Id) && Has(e, "kind", "finished"));
        Assert.Equal(17, audit.GetProperty("exitCode").GetInt32());
        var file = Assert.Single(Directory.GetFiles(host.Root, "events.jsonl", SearchOption.AllDirectories));
        var records = File.ReadLines(file).Select(static line => JsonElement.Parse(line)).ToArray();
        var outcome = Assert.Single(records, e => Has(e, "kind", "job"));
        Assert.Equal(shell.Calls[0].TurnId, outcome.GetProperty("turnId").GetGuid());
        Assert.True(controller.CanSuspendForIdle());
    }

    [Fact]
    public async Task Approvals_show_original_arguments_while_job_files_and_tool_context_mask_credentials()
    {
        var ct = TestContext.Current.CancellationToken;
        const string command = "echo API_KEY=synthetic-value";
        await using var server = Responses(Background(command), ResponseText("accepted"));
        var shell = new RecordingShell
        {
            ExecuteAsync = (_, _) => Task.FromResult(new BashResult(BashStatus.Completed, 0,
                "Authorization: Basic synthetic-header\nTEST_TOKEN='synthetic-value with spaces'\nvisible", false)),
        };
        using var host = await StartAsync(shell, ct);
        var controller = await OpenAsync(host, server, ct);
        var turn = controller.SendPromptAsync("mask output", cancellationToken: ct);
        var card = await WaitForCardAsync(controller.Bridge, turn, ct);
        Assert.Equal(command, card.ToolArguments);
        Assert.True(controller.Bridge.TryApprove(card.Id));
        await turn.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(command, Assert.Single(shell.Calls).Command);
        Assert.DoesNotContain("synthetic-", server.Requests[1].GetRawText());
        var jobs = controller.State.ActivityTray.BackgroundShells;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (jobs[0].IsRunning) await Task.Delay(10, timeout.Token);
        var path = Assert.Single(jobs).OutputFilePath;
        Assert.NotNull(path);
        Assert.Contains("visible", await File.ReadAllTextAsync(path, ct));
        foreach (var name in new[] { "transcript.json", "last-good.json", "events.jsonl", "decisions.jsonl", Path.GetFileName(path) })
        {
            var file = Assert.Single(Directory.GetFiles(host.Root, name, SearchOption.AllDirectories));
            Assert.DoesNotContain("synthetic-", await File.ReadAllTextAsync(file, ct));
        }
    }

    [Fact]
    public async Task Plugin_can_block_background_in_full_mode_before_a_log_or_job_is_created()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = Responses(Background("blocked"), ResponseText("denied"));
        var shell = new RecordingShell();
        using var host = await StartAsync(shell, ct);
        var controller = await OpenAsync(host, server, ct);
        await controller.SelectPermissionAsync(PermissionModes.Full, ct);
        controller.Bridge.EvaluateToolMiddlewareBeforeAsync = (tool, _) =>
        {
            Assert.True(tool.IsBackground);
            Assert.True(tool.RawInput?.GetProperty("background").GetBoolean());
            return Task.FromResult(new AwPluginToolVerdict("deny", "test", "policy"));
        };
        await controller.SendPromptAsync("one", cancellationToken: ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Empty(shell.Calls);
        Assert.Empty(controller.State.ActivityTray.BackgroundShells);
        Assert.Empty(Directory.GetDirectories(host.Root, "jobs", SearchOption.AllDirectories));
        Assert.Contains(Approvals(host), e => Has(e, "source", "Plugin") && Has(e, "status", "Denied"));
    }
}
