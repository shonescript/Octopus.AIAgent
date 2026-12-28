using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Octopus.FreeHand.Context;

// The session owns the write lease. Neither opening a session nor reading the model file replays history.
public static class FreeHandContext
{
    private const int MaxBytes = 16 * 1024 * 1024;
    private static readonly TranscriptJson Json = new(new JsonSerializerOptions(TranscriptJson.Default.Options)
    {
        // This local document is edited with Bash. Keep non-ASCII text readable.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    internal static string TranscriptPath(string directory) => Path.Combine(directory, "model", "transcript.json");

    private static string BackupPath(string directory) => Path.Combine(directory, "model", "last-good.json");

    public static async Task EnsureAsync(string directory, string sessionId, bool create, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!create)
        {
            _ = await ReadAsync(TranscriptPath(directory), sessionId, sessionId.StartsWith("ai-", StringComparison.Ordinal), cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var model = Directory.CreateDirectory(Path.Combine(directory, "model"));
        if (model.Attributes.HasFlag(FileAttributes.ReparsePoint)
            || File.Exists(TranscriptPath(directory)) || File.Exists(BackupPath(directory)))
        {
            throw new InvalidDataException("FreeHand context already exists or is linked.");
        }

        await SaveAsync(directory, new(1, sessionId, []), overwrite: false, allowTools: false, cancellationToken).ConfigureAwait(false);
    }

    public static async Task RestoreBackupAsync(string directory, string sessionId, CancellationToken cancellationToken)
    {
        var backup = await ReadAsync(BackupPath(directory), sessionId, sessionId.StartsWith("ai-", StringComparison.Ordinal), cancellationToken)
            .ConfigureAwait(false);
        await ReplaceAsync(TranscriptPath(directory), Encode(backup), overwrite: true, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<TranscriptDocument> ReadAsync(string path, string sessionId, bool allowTools, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || file.Directory?.Attributes.HasFlag(FileAttributes.ReparsePoint) != false)
            {
                throw new InvalidDataException("FreeHand context is missing or linked.");
            }

            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            CheckSize(stream.Length);
            var document = await JsonSerializer.DeserializeAsync(stream, Json.TranscriptDocument, cancellationToken).ConfigureAwait(false);
            if (document is not { SchemaVersion: 1, Items: not null } || document.SessionId != sessionId)
            {
                throw new InvalidDataException("FreeHand context does not match this session.");
            }

            document.Validate(allowTools);
            return document;
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Malformed FreeHand context.");
        }
    }

    internal static async Task SaveAsync(
        string directory, TranscriptDocument document, bool overwrite, bool allowTools, CancellationToken cancellationToken)
    {
        document.Validate(allowTools);
        var bytes = Encode(document);
        await ReplaceAsync(TranscriptPath(directory), bytes, overwrite, cancellationToken).ConfigureAwait(false);
        // Finish the checkpoint even if the user stopped immediately after the main file was replaced.
        await ReplaceAsync(BackupPath(directory), bytes, overwrite, CancellationToken.None).ConfigureAwait(false);
    }

    private static byte[] Encode(TranscriptDocument document)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(document, Json.TranscriptDocument);
        CheckSize(bytes.Length);
        return bytes;
    }

    private static void CheckSize(long length)
    {
        if (length > MaxBytes) throw new InvalidDataException("FreeHand context exceeds the size limit.");
    }

    private static async Task ReplaceAsync(string path, byte[] bytes, bool overwrite, CancellationToken cancellationToken)
    {
        if (new FileInfo(path).Directory?.Attributes.HasFlag(FileAttributes.ReparsePoint) != false)
        {
            throw new InvalidDataException("Invalid FreeHand context directory.");
        }

        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            const FileOptions options = FileOptions.Asynchronous | FileOptions.WriteThrough;
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, options))
            {
                await file.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await file.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(TranscriptDocument))]
internal sealed partial class TranscriptJson : JsonSerializerContext;
