using Microsoft.Extensions.AI;

namespace Octopus.FreeHand.Context;

// A tool is always a Bash request and its result. Standalone results and other tool types are not part of the schema.
internal sealed record ToolPair(BashRequest Request, string Result);

internal sealed record TranscriptItem(string Role, string Content, List<ToolPair>? Tools = null);

internal sealed record TranscriptDocument(int SchemaVersion, string SessionId, List<TranscriptItem> Items)
{
    internal void Validate()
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
            foreach (var pair in item.Tools)
            {
                if (pair is not { Request: { } request, Result: not null } || string.IsNullOrWhiteSpace(pair.Result)
                    || request.TurnId == Guid.Empty || request.TurnId != item.Tools[0].Request.TurnId
                    || string.IsNullOrWhiteSpace(request.CallId) || !ids.Add((request.TurnId, request.CallId))
                    || string.IsNullOrWhiteSpace(request.Command) || request.Command.Contains('\0') || request.TimeoutSeconds is < 1 or > 86400)
                {
                    throw new InvalidDataException("Invalid FreeHand tool pair.");
                }
            }
        }
    }
}

internal sealed class FreeHandTranscript
{
    private readonly FreeHandTurn _turn;
    private TranscriptDocument _document;

    private FreeHandTranscript(FreeHandTurn turn, TranscriptDocument document)
    {
        _turn = turn;
        _document = document;
    }

    internal static async Task<FreeHandTranscript> OpenAsync(FreeHandTurn turn, CancellationToken cancellationToken)
    {
        if (turn.ContextDirectory is not { } directory)
        {
            if (turn.RequireExistingContext) throw new InvalidDataException("Missing FreeHand context directory.");
            return new(turn, new(1, turn.SessionId, []));
        }

        if (!turn.RequireExistingContext && !Directory.Exists(Path.Combine(directory, "model")))
        {
            await FreeHandContext.EnsureAsync(directory, turn.SessionId, create: true, cancellationToken).ConfigureAwait(false);
        }

        var path = FreeHandContext.TranscriptPath(directory);
        return new(turn, await FreeHandContext.ReadAsync(path, turn.SessionId, cancellationToken).ConfigureAwait(false));
    }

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
                var request = pair.Request;
                message.Contents.Add(new FunctionCallContent(request.CallId, "bash", new Dictionary<string, object?>
                {
                    ["command"] = request.Command,
                    ["description"] = request.Description,
                    ["timeout_s"] = request.TimeoutSeconds,
                    ["background"] = request.Background,
                }));
                messages.Add(new(ChatRole.Tool, [new FunctionResultContent(request.CallId, pair.Result)]));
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
            var edited = await FreeHandContext.ReadAsync(FreeHandContext.TranscriptPath(directory), _turn.SessionId, cancellationToken)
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
            && prefix.SequenceEqual(tools.Take(prefix.Count)))
        {
            document.Items.RemoveAt(document.Items.Count - 1);
        }

        if (item is not null) document.Items.Add(item);
        if (_turn.ContextDirectory is { } directory)
        {
            await FreeHandContext.SaveAsync(directory, document, overwrite: true, cancellationToken).ConfigureAwait(false);
        }

        _document = document;
    }
}
