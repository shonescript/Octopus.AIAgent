using AwAUI;
using AwAUI.UI;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Plugins.Live;
using Xunit;

namespace Octopus.App.Tests;

public sealed class FreeHandApprovalCardTests
{
    [Fact]
    public async Task Ask_exposes_only_this_command_and_rejects_stale_or_unknown_choices()
    {
        var ct = TestContext.Current.CancellationToken;
        using var app = AwTestApp.Fresh();
        var state = new AwAgentGuiTabState();
        using var bridge = new AwAgentTurnBridge(state) { AutoApproveToolCall = static _ => true };
        state.Composer.SelectPermission("bypassPermissions");
        var request = Request();
        var first = bridge.HandleInProcessPermissionAsync(request, false, ct);
        var card = Assert.Single(bridge.PendingApprovals);
        Assert.Equal(request.ToolCall.Command, card.ToolArguments);
        Assert.Equal(request.ActionDetail, card.Description);
        Assert.False(card.SupportsApproveAlways);
        Assert.False(bridge.TryApproveAlways(card.Id));
        Assert.Equal(["yes", "no"], card.ActionOptions.Select(static a => a.Id));

        var item = Assert.Single(state.Messages, static m => m.Kind == AwTimelineItemKind.Approval);
        using var mounted = app.MountNode(new AwAgentTimelineMessageRow { Item = item }, new Size(760, 300));
        app.PumpFrames(2);
        var actions = FindActions(mounted.Root.RootElement);
        Assert.NotNull(actions);
        Assert.Equal(2, actions.Children.Count);
        Assert.All(actions.Children, static child => Assert.Equal("approval-dynamic-option", child.GetAttribute("data-slot")));

        Assert.NotNull(card.OnSelectActionOption);
        card.OnSelectActionOption(card, "YES");
        Assert.False(first.IsCompleted);
        card.OnSelectActionOption(card, "no");
        card.OnSelectActionOption(card, "yes");
        Assert.Equal(new InProcessCardDecision("no", InProcessDecisionSource.User), await first);
        Assert.Equal("Reject once", card.ResolutionText);

        var second = bridge.HandleInProcessPermissionAsync(Request(), false, ct);
        var next = Assert.Single(bridge.PendingApprovals);
        card.OnSelectActionOption(card, "yes");
        Assert.False(second.IsCompleted);
        Assert.True(bridge.TryApprove(next.Id));
        Assert.Equal(new InProcessCardDecision("yes", InProcessDecisionSource.User), await second);
        Assert.Empty(bridge.PendingApprovals);
    }

    [Fact]
    public async Task Full_obeys_plugin_veto_and_manual_review_while_external_ACP_keeps_its_auto_policy()
    {
        var ct = TestContext.Current.CancellationToken;
        using var app = AwTestApp.Fresh();
        using var bridge = new AwAgentTurnBridge(new()) { AutoApproveToolCall = static _ => true };
        var automatic = await bridge.HandleInProcessPermissionAsync(Request(), true, ct);
        Assert.Equal(new InProcessCardDecision("yes", InProcessDecisionSource.Full), automatic);
        Assert.Empty(bridge.PendingApprovals);
        Assert.Equal("yes", await bridge.HandlePermissionRequestAsync(Request(), ct));

        bridge.EvaluateToolMiddlewareBeforeAsync = static (_, _) => Task.FromResult(new AwPluginToolVerdict("deny", "blocked", "guard"));
        var denied = await bridge.HandleInProcessPermissionAsync(Request(), true, ct);
        Assert.Equal(new InProcessCardDecision("no", InProcessDecisionSource.Plugin), denied);
        Assert.Equal("no", await bridge.HandlePermissionRequestAsync(Request(), ct));
        Assert.Empty(bridge.PendingApprovals);

        bridge.EvaluateToolMiddlewareBeforeAsync = static (_, _) => Task.FromResult(new AwPluginToolVerdict("ask", "review", "guard"));
        var manual = bridge.HandleInProcessPermissionAsync(Request(), true, ct);
        var card = Assert.Single(bridge.PendingApprovals);
        Assert.Contains("review", card.WarningMessage);
        Assert.True(bridge.TryApprove(card.Id));
        Assert.Equal(new InProcessCardDecision("yes", InProcessDecisionSource.User), await manual);
    }

    [Fact]
    public async Task Timeout_stop_and_disconnect_return_distinct_reasons_and_remove_the_card()
    {
        var ct = TestContext.Current.CancellationToken;
        using var app = AwTestApp.Fresh();
        using var bridge = new AwAgentTurnBridge(new()) { ApprovalTimeout = TimeSpan.FromMilliseconds(50) };
        var timeout = await bridge.HandleInProcessPermissionAsync(Request(), false, ct);
        Assert.Equal(new InProcessCardDecision(null, InProcessDecisionSource.Timeout), timeout);
        Assert.Empty(bridge.PendingApprovals);

        bridge.ApprovalTimeout = TimeSpan.FromMinutes(10);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var cancelled = bridge.HandleInProcessPermissionAsync(Request(), false, stop.Token);
        var card = Assert.Single(bridge.PendingApprovals);
        await stop.CancelAsync();
        card.OnApprove?.Invoke(card);
        Assert.Equal(new InProcessCardDecision(null, InProcessDecisionSource.Cancelled), await cancelled);
        Assert.Empty(bridge.PendingApprovals);

        var closed = bridge.HandleInProcessPermissionAsync(Request(), false, ct);
        bridge.CancelAllPendingApprovals();
        Assert.Equal(new InProcessCardDecision(null, InProcessDecisionSource.Cancelled), await closed);
        Assert.Empty(bridge.PendingApprovals);
    }

    private static Element? FindActions(Element element)
    {
        if (element.GetAttribute("data-slot") == "approval-actions") return element;
        foreach (var child in element.Children)
        {
            if (FindActions(child) is { } found) return found;
        }

        return null;
    }

    private static AcpPermissionRequest Request() => new()
    {
        SessionId = "session",
        RequestId = Guid.NewGuid().ToString("N"),
        ToolCall = new() { ToolCallId = "tool", Name = "bash", Kind = "execute", Command = "pwd\nprintf 'ok'" },
        ActionDetail = "Worktree, 20s",
        Options =
        [
            new() { OptionId = "yes", Kind = "allow_once", Name = "Allow once" },
            new() { OptionId = "no", Kind = "reject_once", Name = "Reject once" },
        ],
    };
}
