using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace Octopus.FreeHand.Context;

// Only completed tool pairs belong in model context. A cancelled batch never leaves an orphaned call.
internal sealed record ToolPair(BashRequest Request, string Result);

internal sealed record TranscriptItem(string Role, string Content, List<ToolPair>? Tools = null);

internal sealed record TranscriptDocument(int SchemaVersion, string SessionId, List<TranscriptItem> Items);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TranscriptDocument))]
internal sealed partial class TranscriptJson : JsonSerializerContext;

internal sealed class FreeHandTranscript
{
    private const int MaxBytes = 16 * 1024 * 1024;
    private readonly string? _file;
    private readonly TranscriptDocument _document;

    private FreeHandTranscript(string? file, TranscriptDocument document)
    {
        _file = file;
        _document = document;
    }

    internal static async Task<FreeHandTranscript> OpenAsync(FreeHandTurn turn, CancellationToken cancellationToken)
    {
        if (turn.ContextDirectory is null) return new(null, new(1, turn.SessionId, []));
        var directory = Directory.CreateDirectory(Path.Combine(turn.ContextDirectory, "model"));
        var file = Path.Combine(directory.FullName, "transcript.json");
        if (!File.Exists(file)) return new(file, new(1, turn.SessionId, []));

        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        if (stream.Length > MaxBytes) throw new InvalidDataException("FreeHand context exceeds the size limit.");
        var document = await JsonSerializer.DeserializeAsync(stream, TranscriptJson.Default.TranscriptDocument, cancellationToken)
            .ConfigureAwait(false);
        if (document is not { SchemaVersion: 1, Items: not null } || document.SessionId != turn.SessionId)
        {
            throw new InvalidDataException("FreeHand context does not match this session.");
        }

        return new(file, document);
    }

    internal List<ChatMessage> Messages()
    {
        var messages = new List<ChatMessage>();
        foreach (var item in _document.Items)
        {
            if (item is not { Role: "user" or "assistant", Content: not null }
                || (item.Role == "user" && item.Tools is not null)
                || (string.IsNullOrWhiteSpace(item.Content) && item.Tools is not { Count: > 0 }))
            {
                throw new InvalidDataException("Invalid FreeHand context item.");
            }

            var message = new ChatMessage(item.Role == "user" ? ChatRole.User : ChatRole.Assistant, item.Content);
            messages.Add(message);
            if (item.Tools is null) continue;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pair in item.Tools)
            {
                if (pair is not { Request: { } request, Result: not null } || string.IsNullOrWhiteSpace(request.CallId)
                    || !ids.Add(request.CallId) || string.IsNullOrWhiteSpace(request.Command) || request.TimeoutSeconds is < 1 or > 86400)
                {
                    throw new InvalidDataException("Invalid FreeHand tool pair.");
                }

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

    internal Task AppendAsync(TranscriptItem item, CancellationToken cancellationToken)
    {
        _document.Items.Add(item);
        return SaveAsync(cancellationToken);
    }

    internal async Task SaveAsync(CancellationToken cancellationToken)
    {
        if (_file is null) return;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(_document, TranscriptJson.Default.TranscriptDocument);
        if (bytes.Length > MaxBytes) throw new InvalidDataException("FreeHand context exceeds the size limit.");
        var temporary = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, _file, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
