using System.ClientModel;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Octopus.FreeHand.Model;

internal sealed record ValidatedTool(AgentTool Tool, Func<JsonElement, bool> Accepts);

internal sealed record ToolCall(BashRequest? Bash = null, AgentToolRequest? Extension = null);

internal sealed class StreamMapper(FreeHandTurn turn, IReadOnlyDictionary<string, ValidatedTool> tools)
{
    private readonly HashSet<string> _callIds = new(StringComparer.Ordinal);
    private int _remaining = 262_144;

    internal async Task<(string Assistant, List<ToolCall> Requests, TurnUsage Usage)> ReadAsync(
        IAsyncEnumerable<AgentResponseUpdate> stream, int round, IFreeHandTurnHost host, CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        var calls = new List<FunctionCallContent>();
        var messageId = $"{turn.TurnId:N}-{round}";
        var usage = new TurnUsage(0, 0, 0);
        ChatFinishReason? finish = null;
        try
        {
            await foreach (var update in stream.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (update.FinishReason is { } reason)
                {
                    if (finish is not null && finish != reason) throw new InvalidDataException("Conflicting finish reasons.");
                    finish = reason;
                }

                foreach (var content in update.Contents)
                {
                    switch (content)
                    {
                        case TextContent { Text.Length: > 0 } delta when update.Role is null || update.Role == ChatRole.Assistant:
                            CountCharacters(delta.Text.Length);
                            text.Append(delta.Text);
                            await host.WriteTextAsync(messageId, delta.Text, cancellationToken).ConfigureAwait(false);
                            break;
                        case UsageContent { Details: var details }:
                            // OpenAI reports a snapshot for the request, not a delta per chunk.
                            usage = new(details.InputTokenCount ?? 0, details.OutputTokenCount ?? 0, details.CachedInputTokenCount ?? 0);
                            break;
                        case FunctionCallContent call:
                            calls.Add(call);
                            break;
                        case ErrorContent:
                        case FunctionResultContent:
                            throw new InvalidDataException("Unexpected model response.");
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The model service timed out.");
        }
        catch (ClientResultException error)
        {
            // Provider error bodies may echo credentials or the request.
            throw new InvalidOperationException($"Model request failed (HTTP {error.Status}).");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or FormatException)
        {
            throw new InvalidDataException("The model stream was interrupted or invalid.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var output = text.ToString();
        var expected = calls.Count == 0 ? ChatFinishReason.Stop : ChatFinishReason.ToolCalls;
        // A successful response.completed can map to Stop even when its output includes functions.
        var completed = finish == expected || (turn.Protocol == FreeHandProtocol.Responses && finish == ChatFinishReason.Stop);
        if (!completed || (calls.Count == 0 && string.IsNullOrWhiteSpace(output)))
        {
            throw new InvalidDataException("Incomplete or empty model response.");
        }

        // Validate the entire batch before the first host callback can request approval.
        var requests = calls.ConvertAll(ParseRequest);
        return (output, requests, usage);
    }

    private ToolCall ParseRequest(FunctionCallContent call)
    {
        if (call.InformationalOnly || call.Exception is not null ||
            string.IsNullOrWhiteSpace(call.CallId) || !_callIds.Add(call.CallId) || call.Arguments is null)
        {
            throw new InvalidDataException("Invalid or duplicate tool request.");
        }

        if (call.Name != "bash")
        {
            if (!tools.TryGetValue(call.Name, out var tool)) throw new InvalidDataException("Unknown tool.");
            var arguments = ToolArguments.Encode(call.Arguments);
            CountCharacters(arguments.GetRawText().Length + call.CallId.Length);
            if (!tool.Accepts(arguments)) throw new InvalidDataException("Tool arguments do not match the input schema.");
            return new(Extension: new(turn.TurnId, call.CallId, tool.Tool, arguments));
        }

        if (!turn.BashAvailable) throw new InvalidDataException("Bash is unavailable.");
        var command = "";
        var description = "";
        var timeout = 120;
        var background = false;
        foreach (var (name, value) in call.Arguments)
        {
            switch (name, value)
            {
                case ("command", JsonElement { ValueKind: JsonValueKind.String } element):
                    command = element.GetString() ?? "";
                    break;
                case ("description", JsonElement { ValueKind: JsonValueKind.String } element):
                    description = element.GetString() ?? "";
                    break;
                case ("timeout_s", JsonElement { ValueKind: JsonValueKind.Number } element) when element.TryGetInt32(out timeout):
                    break;
                case ("background", JsonElement { ValueKind: JsonValueKind.True or JsonValueKind.False } element):
                    background = element.GetBoolean();
                    break;
                default:
                    throw new InvalidDataException("Invalid Bash argument.");
            }
        }

        if (string.IsNullOrWhiteSpace(command) || command.Contains('\0') || timeout is < 1 or > 86_400)
        {
            throw new InvalidDataException("Invalid Bash command or timeout.");
        }

        CountCharacters(command.Length + description.Length + call.CallId.Length);
        return new(Bash: new(turn.TurnId, call.CallId, command, description, timeout, background));
    }

    private void CountCharacters(int count)
    {
        if ((_remaining -= count) < 0) throw new InvalidDataException("Model output exceeded the turn limit.");
    }
}
