using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Octopus.FreeHand.Context;
using Octopus.FreeHand.Model;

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
                "background": { "type": "boolean", "default": false }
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
        var messages = transcript.Messages();
        messages.Add(new(ChatRole.User, prompt));
        await transcript.AppendAsync(new("user", prompt), cancellationToken).ConfigureAwait(false);
        turn.OnAccepted?.Invoke();
        var mapper = new StreamMapper(turn);
        var total = new TurnUsage(0, 0, 0);
        for (var round = 1; round <= maxRounds; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stream = agent.RunStreamingAsync(messages, cancellationToken: cancellationToken);
            var (assistant, requests, usage) = await mapper.ReadAsync(stream, round, host, cancellationToken).ConfigureAwait(false);
            checked
            {
                total = new(total.Input + usage.Input, total.Output + usage.Output, total.CachedInput + usage.CachedInput);
            }

            if (requests.Count == 0)
            {
                await transcript.AppendAsync(new("assistant", assistant.Text), cancellationToken).ConfigureAwait(false);
                return total;
            }
            if (round == maxRounds) break;

            messages.Add(assistant);
            var pairs = new List<ToolPair>();
            foreach (var request in requests)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await host.InvokeBashAsync(request, cancellationToken).ConfigureAwait(false);
                var text = $"{result.Status} exit={result.ExitCode} job={result.JobId} truncated={result.Truncated}\n{result.Output}";
                messages.Add(new(ChatRole.Tool, [new FunctionResultContent(request.CallId, text)]));
                // A stop between commands must preserve results that the host has already returned.
                pairs.Add(new(request, text));
                if (pairs.Count == 1)
                {
                    await transcript.AppendAsync(new("assistant", assistant.Text, pairs), CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    await transcript.SaveAsync(CancellationToken.None).ConfigureAwait(false);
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
