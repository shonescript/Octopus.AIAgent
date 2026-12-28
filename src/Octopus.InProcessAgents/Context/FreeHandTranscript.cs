using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Octopus.InProcessAgents;

namespace Octopus.FreeHand.Context;

// Keep the original Bash pair shape. Extension calls persist their identity and arguments, never live handlers or schemas.
internal sealed record RecordedTool(Guid TurnId, string CallId, string Name, string Source, JsonElement Arguments);

internal sealed record ToolPair(string Result, [property: JsonPropertyOrder(-1)] BashRequest? Request = null, RecordedTool? Tool = null)
{
    internal (Guid TurnId, string CallId) Id => Request is { } bash ? (bash.TurnId, bash.CallId)
        : Tool is { } tool ? (tool.TurnId, tool.CallId) : throw new InvalidDataException("Missing tool request.");

    internal FunctionCallContent ToCall()
    {
        if (Request is { } bash)
        {
            return new(bash.CallId, "bash", new Dictionary<string, object?>
            {
                ["command"] = bash.Command,
                ["description"] = bash.Description,
                ["timeout_s"] = bash.TimeoutSeconds,
                ["background"] = bash.Background,
            });
        }

        var tool = Tool ?? throw new InvalidDataException();
        return new(tool.CallId, tool.Name, tool.Arguments.EnumerateObject().ToDictionary(
            static p => p.Name, static p => (object?)p.Value, StringComparer.Ordinal));
    }
}

internal sealed record TranscriptItem(string Role, string Content, List<ToolPair>? Tools = null);

internal sealed record TranscriptDocument(int SchemaVersion, string SessionId, List<TranscriptItem> Items)
{
    internal void Validate(bool allowTools)
    {
        var ids = new HashSet<(Guid TurnId, string CallId)>();
        foreach (var item in Items)
        {
            if (item is not { Role: "user" or "assistant", Content: not null }
                || (item.Role == "user" && item.Tools is not null)
                || item.Tools is { Count: 0 }
                || (string.IsNullOrWhiteSpace(item.Content) && item.Tools is null))
            {
                throw new InvalidDataException("Invalid FreeHand context item.");
            }

            if (item.Tools is null) continue;
            Guid? turnId = null;
            foreach (var pair in item.Tools)
            {
                if (pair is null || string.IsNullOrWhiteSpace(pair.Result) || pair.Id.TurnId == Guid.Empty
                    || (turnId ??= pair.Id.TurnId) != pair.Id.TurnId || string.IsNullOrWhiteSpace(pair.Id.CallId) || !ids.Add(pair.Id))
                {
                    throw new InvalidDataException("Invalid FreeHand tool pair.");
                }
                if (pair.Request is { } bash)
                {
                    if (pair.Tool is not null || string.IsNullOrWhiteSpace(bash.Command) || bash.Command.Contains('\0')
                        || bash.TimeoutSeconds is < 1 or > 86400)
                    {
                        throw new InvalidDataException("Invalid Bash pair.");
                    }
                }
                // History survives changes in tool availability. FreeHand still excludes arbitrary extension calls.
                else if (pair.Tool is not { } tool || !AgentTool.ValidName(tool.Name) || string.IsNullOrWhiteSpace(tool.Source)
                    || (!allowTools && (tool.Name != OfficeTool.Name || tool.Source != OfficeTool.Declaration.Source))
                    || tool.Arguments.ValueKind != JsonValueKind.Object || !UniqueKeys(tool.Arguments))
                {
                    throw new InvalidDataException("Invalid extension tool pair.");
                }
            }
        }
    }

    private static bool UniqueKeys(JsonElement arguments)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in arguments.EnumerateObject())
        {
            if (!names.Add(p.Name)) return false;
        }
        return true;
    }
}

internal sealed class FreeHandTranscript
{
    private readonly FreeHandTurn _turn;
    private readonly bool _allowTools;
    private TranscriptDocument _document;

    private FreeHandTranscript(FreeHandTurn turn, TranscriptDocument document, bool allowTools)
    {
        _turn = turn;
        _document = document;
        _allowTools = allowTools;
    }

    internal static async Task<FreeHandTranscript> OpenAsync(FreeHandTurn turn, bool allowTools, CancellationToken cancellationToken)
    {
        if (turn.ContextDirectory is not { } directory)
        {
            if (turn.RequireExistingContext) throw new InvalidDataException("Missing FreeHand context directory.");
            return new(turn, new(1, turn.SessionId, []), allowTools);
        }

        if (!turn.RequireExistingContext && !Directory.Exists(Path.Combine(directory, "model")))
        {
            await FreeHandContext.EnsureAsync(directory, turn.SessionId, create: true, cancellationToken).ConfigureAwait(false);
        }

        var path = FreeHandContext.TranscriptPath(directory);
        return new(turn, await FreeHandContext.ReadAsync(path, turn.SessionId, allowTools, cancellationToken).ConfigureAwait(false), allowTools);
    }

    internal string? TaskMemory() => _turn.TaskMemory?.Invoke(_document.Items
        .Where(static item => !string.IsNullOrWhiteSpace(item.Content)).Select(static item => new AgentMessage(item.Role, item.Content)).ToArray());

    internal List<ChatMessage> Messages()
    {
        var messages = new List<ChatMessage>();
        foreach (var item in _document.Items)
        {
            var message = new ChatMessage(item.Role == "user" ? ChatRole.User : ChatRole.Assistant, item.Content);
            messages.Add(message);
            if (item.Tools is null) continue;
            foreach (var pair in item.Tools)
            {
                message.Contents.Add(pair.ToCall());
                messages.Add(new(ChatRole.Tool, [new FunctionResultContent(pair.Id.CallId, pair.Result)]));
            }
        }

        return messages;
    }

    internal Task BeginTurnAsync(string prompt, CancellationToken cancellationToken) =>
        CommitAsync(_document, new("user", prompt), cancellationToken);

    internal async Task CommitRoundAsync(TranscriptItem? item, CancellationToken cancellationToken)
    {
        if (_turn.ContextDirectory is not { } directory)
        {
            await CommitAsync(_document, item, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Keep the accepted snapshot in memory until the edit and this round's completed results are valid together.
        try
        {
            var edited = await FreeHandContext.ReadAsync(FreeHandContext.TranscriptPath(directory), _turn.SessionId, _allowTools, cancellationToken)
                .ConfigureAwait(false);
            await CommitAsync(edited, item, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            await CommitAsync(_document, item, cancellationToken).ConfigureAwait(false);
            _turn.OnInvalidContextEdit?.Invoke();
        }
    }

    private async Task CommitAsync(TranscriptDocument document, TranscriptItem? item, CancellationToken cancellationToken)
    {
        // A batch is checkpointed after each result. Replace its previous prefix without duplicating it,
        // even when the next command edits earlier items or drops the checkpoint entirely.
        if (item?.Tools is { } tools && document.Items.LastOrDefault()?.Tools is { } prefix
            && prefix.Select(static pair => pair.Id).SequenceEqual(tools.Take(prefix.Count).Select(static pair => pair.Id)))
        {
            document.Items.RemoveAt(document.Items.Count - 1);
        }

        if (item is not null) document.Items.Add(item);
        if (_turn.ContextDirectory is { } directory)
        {
            await FreeHandContext.SaveAsync(directory, document, overwrite: true, _allowTools, cancellationToken).ConfigureAwait(false);
        }

        _document = document;
    }
}
