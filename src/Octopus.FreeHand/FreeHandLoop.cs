using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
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
        using var client = ChatClientFactory.Create(endpoint, apiKey, turn.Model);
        var agent = new ChatClientAgent(client, new ChatClientAgentOptions
        {
            UseProvidedChatClientAsIs = true,
            ChatOptions = new() { Tools = turn.BashAvailable ? [Bash] : null },
        });
        var prompt = turn.SelectedPaths.Count == 0
            ? turn.WirePrompt
            : turn.WirePrompt + "\n\nSelected paths:\n" + string.Join('\n', turn.SelectedPaths);
        var messages = new List<ChatMessage> { new(ChatRole.User, prompt) };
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

            if (requests.Count == 0) return total;
            if (round == maxRounds) break;

            messages.Add(assistant);
            foreach (var request in requests)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await host.InvokeBashAsync(request, cancellationToken).ConfigureAwait(false);
                var text = $"{result.Status} exit={result.ExitCode} job={result.JobId} truncated={result.Truncated}\n{result.Output}";
                messages.Add(new(ChatRole.Tool, [new FunctionResultContent(request.CallId, text)]));
            }
        }

        throw new InvalidOperationException("FreeHand reached the model request limit for this turn.");
    }
}
