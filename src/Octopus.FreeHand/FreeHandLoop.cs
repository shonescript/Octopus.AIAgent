using Octopus.InProcessAgents;

namespace Octopus.FreeHand;

public sealed class FreeHandLoop(int maxRounds = 32) : IFreeHandLoop
{
    private readonly InProcessLoop _loop = new(maxRounds);

    public async Task<TurnUsage> RunAsync(
        string endpoint, string? apiKey, FreeHandTurn turn, IFreeHandTurnHost host, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Filter direct hosts as well as desktop submissions. Old Office calls remain readable in history.
        turn = turn with { LocalTools = turn.LocalTools.Intersect(BuiltInTools.ForAgent(isAiAgent: false)) };
        var instructions = await InstructionsAsync(turn, cancellationToken).ConfigureAwait(false);
        var localTurn = turn with { AdditionalInstructions = instructions, TaskMemory = null, Tools = [] };
        return await _loop.RunAsync(endpoint, apiKey, localTurn, host, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> InstructionsAsync(FreeHandTurn turn, CancellationToken cancellationToken)
    {
        if (turn.WorkingDirectory is not { Length: > 0 } root) return null;
        var instructions = InProcessLoop.LocalInstructions(turn, "You are FreeHand, a coding assistant.");
        foreach (var name in new[] { "AGENTS.md", "CLAUDE.md" })
        {
            var file = new FileInfo(Path.Combine(root, name));
            if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            using var reader = file.OpenText();
            var buffer = new char[32768];
            var count = await reader.ReadBlockAsync(buffer, cancellationToken).ConfigureAwait(false);
            return instructions + $"\nProject instructions ({name}):\n" + new string(buffer, 0, count);
        }

        return instructions;
    }
}
