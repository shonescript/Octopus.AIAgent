using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Octopus.FreeHand.Context;
using Octopus.FreeHand.Model;
using Octopus.FreeHand.Shell;

namespace Octopus.FreeHand;

public sealed class FreeHandLoop(int maxRounds = 32) : IFreeHandLoop
{
    // A declaration lets the model request a command without giving the SDK an executable delegate.
    private static readonly AIFunctionDeclaration Bash = AIFunctionFactory.CreateDeclaration(
        "bash", "Request a Bash command in the working directory. Describe it briefly in the user's language.",
        JsonElement.Parse("""
            {
              "type": "object",
              "properties": {
                "command": { "type": "string", "minLength": 1 },
                "description": { "type": "string", "default": "" },
                "timeout_s": { "type": "integer", "minimum": 1, "maximum": 86400, "default": 120 },
                "background": { "type": "boolean", "default": false, "description": "Start a session job and return its ID without waiting." }
              },
              "required": ["command"],
              "additionalProperties": false
            }
            """));

    public async Task<TurnUsage> RunAsync(
        string endpoint, string? apiKey, FreeHandTurn turn, IFreeHandTurnHost host, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var client = ChatClientFactory.Create(endpoint, apiKey, turn.Model, turn.Protocol, turn.Headers);
        var agent = new ChatClientAgent(client, new ChatClientAgentOptions
        {
            UseProvidedChatClientAsIs = true,
            ChatOptions = new()
            {
                Instructions = await InstructionsAsync(turn, cancellationToken).ConfigureAwait(false),
                Tools = turn.BashAvailable ? [Bash] : null,
            },
        });
        var prompt = turn.SelectedPaths.Count == 0
            ? turn.WirePrompt
            : turn.WirePrompt + "\n\nSelected paths:\n" + string.Join('\n', turn.SelectedPaths);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        var transcript = await FreeHandTranscript.OpenAsync(turn, cancellationToken).ConfigureAwait(false);
        await transcript.BeginTurnAsync(prompt, cancellationToken).ConfigureAwait(false);
        turn.OnAccepted?.Invoke();
        var mapper = new StreamMapper(turn);
        var total = new TurnUsage(0, 0, 0);
        for (var round = 1; round <= maxRounds; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stream = agent.RunStreamingAsync(transcript.Messages(), cancellationToken: cancellationToken);
            var (assistant, requests, usage) = await mapper.ReadAsync(stream, round, host, cancellationToken).ConfigureAwait(false);
            checked
            {
                total = new(total.Input + usage.Input, total.Output + usage.Output, total.CachedInput + usage.CachedInput);
            }

            if (requests.Count == 0)
            {
                await transcript.CommitRoundAsync(new("assistant", assistant), cancellationToken).ConfigureAwait(false);
                return total;
            }
            if (round == maxRounds) break;

            var pairs = new List<ToolPair>();
            foreach (var request in requests)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var result = await host.InvokeBashAsync(request, cancellationToken).ConfigureAwait(false);
                    var text = $"{result.Status} exit={result.ExitCode} job={result.JobId} truncated={result.Truncated}\n{result.Output}";
                    var recorded = turn.SanitizeToolText is { } clean
                        ? request with { Command = clean(request.Command), Description = clean(request.Description) }
                        : request;
                    pairs.Add(new(recorded, text));
                }
                finally
                {
                    // An interrupted command may have rewritten the file. Preserve the results already returned by the host.
                    var item = pairs.Count == 0 ? null : new TranscriptItem("assistant", assistant, [.. pairs]);
                    await transcript.CommitRoundAsync(item, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }

        throw new InvalidOperationException("FreeHand reached the model request limit for this turn.");
    }

    private static async Task<string?> InstructionsAsync(FreeHandTurn turn, CancellationToken cancellationToken)
    {
        if (turn.WorkingDirectory is not { Length: > 0 } root) return null;
        var instructions = $"You are FreeHand, a coding assistant. Working directory: {root}.\n"
            + "Selected paths are references only. Their contents have not been uploaded.\n";
        if (!turn.BashAvailable || turn.SimulateBash)
        {
            instructions += "Shell execution is unavailable. Do not claim to have run a command or retry a denied command.";
        }
        else
        {
            instructions += "Bash runs as the current user with direct filesystem access, in the foreground by default. "
                + "Use background=true for commands that should continue after your reply. BackgroundStarted confirms only launch. "
                + "The user can see output and stop the job in the activity tray. Use foreground commands to edit model context. "
                + "Each command is authorized separately. Check its result and do not retry a denied command.";
            if (turn.ContextDirectory is { } directory)
            {
                var path = FreeHandShell.BashPath(Path.GetFullPath(FreeHandContext.TranscriptPath(directory)));
                instructions += $"\nYou may edit your model context at {path} using Bash. "
                    + "To compact it, edit only the JSON items array. Preserve schemaVersion and sessionId. "
                    + "Each item needs a user or assistant role and string content. Keep Bash request/result pairs together in assistant tools. "
                    + "Valid edits take effect before the next model request. The host appends this round's completed results.";
            }
        }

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
