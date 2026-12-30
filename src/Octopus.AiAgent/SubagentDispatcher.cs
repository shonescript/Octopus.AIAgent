using System.Text;
using Octopus.FreeHand;
using Octopus.InProcessAgents;

namespace Octopus.AiAgent;

// A dispatcher belongs to one turn. The model may request several independent tasks, processed in tool-call order.
internal sealed class SubagentDispatcher(string endpoint, string? apiKey, FreeHandTurn parent, string instructions,
    int maxRounds, Func<IAiAgentTurnHost, IFreeHandTurnHost> bindTools)
{
    private const int MaxTasks = 4;
    private readonly InProcessLoop _loop = new(Math.Min(8, maxRounds), ToolSchema.Prepare);
    private int _tasks;
    private TurnUsage _usage = new(0, 0, 0);

    internal TurnUsage IncludeUsage(TurnUsage usage) => new(
        checked(usage.Input + _usage.Input), checked(usage.Output + _usage.Output), checked(usage.CachedInput + _usage.CachedInput));

    internal Task<string> DispatchAsync(IAiAgentTurnHost host, AgentToolRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (++_tasks > MaxTasks) return Task.FromResult("Denied: subagent task limit reached for this turn.");

        var task = request.Arguments.GetProperty("task").GetString() ?? throw new InvalidDataException();
        return host.InvokeSubagentAsync(request, async (childHost, token) =>
        {
            token.ThrowIfCancellationRequested();
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            // A fresh in-memory transcript must never open the parent's journal, announce a second user turn or inherit its history.
            var id = Guid.NewGuid();
            var child = new FreeHandTurn($"subagent-{id:N}", id, parent.Model, task, [], parent.BashAvailable)
            {
                Protocol = parent.Protocol,
                UseBearerToken = parent.UseBearerToken,
                Headers = parent.Headers,
                WorkingDirectory = parent.WorkingDirectory,
                SimulateBash = parent.SimulateBash,
                LocalTools = parent.LocalTools.Remove(BuiltInTools.Subagent),
                Tools = parent.Tools,
                SanitizeToolText = parent.SanitizeToolText,
                AdditionalInstructions = instructions,
            };
            var output = new ChildHost(bindTools(childHost), parent.TurnId);
            var usage = await _loop.RunAsync(endpoint, apiKey, child, output, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            _usage = IncludeUsage(usage);
            return output.Report;
        }, cancellationToken);
    }

    private sealed class ChildHost(IFreeHandTurnHost host, Guid turnId) : IFreeHandTurnHost
    {
        private readonly StringBuilder _report = new();
        private string? _messageId;

        internal string Report => _report.ToString();

        public ValueTask WriteTextAsync(string messageId, string delta, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_messageId != messageId) _report.Clear();
            _messageId = messageId;
            _report.Append(delta);
            return ValueTask.CompletedTask;
        }

        // The desktop authorizes requests against the parent turn. Independent model streams may reuse provider call IDs.
        public Task<BashResult> InvokeBashAsync(BashRequest request, CancellationToken cancellationToken) =>
            host.InvokeBashAsync(request with { TurnId = turnId, CallId = $"child-{Guid.NewGuid():N}" }, cancellationToken);

        public Task<string> InvokeToolAsync(AgentToolRequest request, CancellationToken cancellationToken) =>
            host.InvokeToolAsync(request with { TurnId = turnId, CallId = $"child-{Guid.NewGuid():N}" }, cancellationToken);
    }
}
