using System.Globalization;
using System.Text.Json;
using Octopus.Acp.Protocol;
using Octopus.App.Localization;
using Octopus.FreeHand.Sessions;

namespace Octopus.App.AgentGui.FreeHand;

internal sealed record FreeHandReplayPrompt(DateTimeOffset Timestamp, IReadOnlyList<string> Paths);

// These desktop-only details are not part of the ACP wire protocol.
internal sealed class FreeHandReplay
{
    internal Dictionary<string, FreeHandReplayPrompt> Prompts { get; } = new(StringComparer.Ordinal);
    internal AcpUsage Usage { get; } = new();

    internal void Include(FreeHandEvent item)
    {
        if (item.Kind == "begin")
        {
            Prompts[item.TurnId.ToString("N")] = new(item.Timestamp, item.Paths ?? []);
        }
        if (item is { Kind: "end", Usage: { } usage })
        {
            Usage.InputTokens += usage.Input;
            Usage.OutputTokens += usage.Output;
            Usage.CachedReadTokens = (Usage.CachedReadTokens ?? 0) + usage.CachedInput;
            Usage.TotalTokens = Usage.InputTokens + Usage.OutputTokens;
        }
    }
}

internal static class FreeHandHistory
{
    internal static FreeHandScope Scope(FreeHandBinding binding, string directory) =>
        new(binding.ProjectId, binding.WorkspaceId, Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)),
            binding.BackendRef ?? throw new InvalidDataException());

    private static FreeHandSessionStore Store(string dataDirectory, FreeHandBinding binding, string directory) =>
        new(FreeHandSessionStore.ProjectDirectory(dataDirectory, binding.ProjectId), Scope(binding, directory));

    internal static async Task ValidateAsync(
        string dataDirectory, FreeHandBinding binding, string workingDirectory, string sessionId, CancellationToken cancellationToken)
    {
        try
        {
            await using var lease = await Store(dataDirectory, binding, workingDirectory)
                .OpenAsync(sessionId, "", binding.EndpointId, validateOnly: true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (IsStorageError(error))
        {
            throw StorageError(error);
        }
    }

    internal static async Task<AcpSessionListResult> ListAsync(
        string dataDirectory, FreeHandBinding binding, string workingDirectory, string? cursor, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(binding.BackendRef)) return new();
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            return Page(Store(dataDirectory, binding, workingDirectory), cursor, cancellationToken);
        }
        catch (Exception error) when (IsStorageError(error))
        {
            throw StorageError(error);
        }
    }

    internal static AcpSessionListResult Page(FreeHandSessionStore store, string? cursor, CancellationToken cancellationToken)
    {
        const int pageSize = 50;
        var offset = 0;
        if (cursor is not null && !int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out offset)) return new();
        var entries = store.List(cancellationToken);
        if (offset >= entries.Count) return new();
        return new()
        {
            Sessions = entries.Skip(offset).Take(pageSize).Select(static item => new AcpSessionInfo
            {
                SessionId = item.SessionId,
                Cwd = item.Scope.WorkingDirectory,
                Title = item.Title,
                Model = item.Model,
                CreatedAt = item.CreatedAt,
                UpdatedAt = item.UpdatedAt,
            }).ToList(),
            NextCursor = entries.Count - offset > pageSize ? (offset + pageSize).ToString(CultureInfo.InvariantCulture) : null,
        };
    }

    internal static bool IsStorageError(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException;

    internal static InvalidOperationException StorageError(Exception error) =>
        new(AppLangResources.Get(error is FreeHandOccupiedException
            ? AppLangResourceKind.FreeHandOccupied : AppLangResourceKind.FreeHandContextFailed));

    internal static string Clean(string text) => AwSessionTranscriptExporter.SanitizeText(text, maskHomeDirectory: false);

    internal static AcpToolCallEvent Tool(FreeHandEvent item, string sessionId, string directory)
    {
        var failed = item.Status is not ("Pending" or "Running" or "Completed");
        var output = item.Status == "Interrupted" ? AppLangResources.Get(AppLangResourceKind.FreeHandInterrupted) : item.Text;
        if (item.Truncated == true) output += "\n" + AppLangResources.Get(AppLangResourceKind.FreeHandTruncated);
        return new(new AcpToolCallUpdate
        {
            ToolCallId = $"{sessionId}/{item.TurnId:N}/{item.CallId}",
            Name = "bash",
            Title = item.Source switch
            {
                "Full" => "Bash · " + AppLangResources.Get(AppLangResourceKind.PermissionFull),
                "User" when item.Status == "Denied" => "Bash · " + AppLangResources.Get(AppLangResourceKind.FreeHandRejectOnce),
                "User" => "Bash · " + AppLangResources.Get(AppLangResourceKind.FreeHandAllowOnce),
                _ => "Bash",
            },
            Kind = "execute",
            Command = item.Command,
            WorkingDirectory = directory,
            Status = item.Status switch { "Pending" => "pending", "Running" => "in_progress", "Completed" => "completed", _ => "failed" },
            ExitCode = item.ExitCode,
            Stdout = failed ? null : output,
            Stderr = failed ? output : null,
        })
        { SessionId = sessionId, IsToolCallUpdate = item.Status != "Pending" };
    }

    internal static AcpRuntimeEvent? Replay(FreeHandEvent item, string sessionId, string directory)
    {
        AcpRuntimeEvent? evt = item.Kind switch
        {
            "begin" => new AcpUserMessageEvent(item.Text ?? "", item.TurnId.ToString("N")),
            "text" => new AcpTextDeltaEvent("assistant", item.Text ?? "", item.MessageId),
            "tool" => Tool(item, sessionId, directory),
            "end" when item.Status is "Interrupted" or "Cancelled" or "Failed" => new AcpTextDeltaEvent("assistant",
                "\n\n" + AppLangResources.Get(item.Status switch
                {
                    "Cancelled" => AppLangResourceKind.FreeHandCancelled,
                    "Failed" => AppLangResourceKind.FreeHandRequestFailed,
                    _ => AppLangResourceKind.FreeHandInterrupted,
                }), item.EventId.ToString("N")),
            _ => null,
        };
        return evt is null ? null : evt with { SessionId = sessionId, IsReplay = true };
    }
}
