using System.Text.Json;
using Octopus.FreeHand.Context;

namespace Octopus.FreeHand.Sessions;

public sealed record FreeHandScope(string ProjectId, string? WorkspaceId, string WorkingDirectory, string BackendRef);

public sealed record FreeHandMetadata(
    int SchemaVersion, string SessionId, FreeHandScope Scope, string EndpointId, string Model, string? Title,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, string Status, Guid? ActiveTurn = null);

public sealed class FreeHandOccupiedException(IOException inner) : IOException("FreeHand session already in use.", inner);

public sealed class FreeHandSessionStore(string projectDirectory, FreeHandScope scope, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public static string ProjectDirectory(string dataDirectory, string projectId)
    {
        if (projectId.Length is < 1 or > 128 || projectId.Any(static c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-'))
        {
            throw new InvalidDataException("Invalid FreeHand project identifier.");
        }
        return Path.Combine(dataDirectory, "freehand", "v1", projectId);
    }

    private static bool ValidId(string id) =>
        id.Length == 35 && id.StartsWith("fh-", StringComparison.Ordinal) && Guid.TryParseExact(id.AsSpan(3), "N", out _);

    private static void CheckPath(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
        {
            throw new InvalidDataException("Unexpected FreeHand session link.");
        }
    }

    private FreeHandMetadata ReadMetadata(string id)
    {
        if (!ValidId(id)) throw new InvalidDataException("Invalid FreeHand session identifier.");
        CheckPath(projectDirectory);
        var path = Path.Combine(projectDirectory, id);
        CheckPath(path);
        var file = Path.Combine(path, "meta.json");
        CheckPath(file);
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (input.Length > 65536) throw new InvalidDataException("Invalid FreeHand metadata size.");
        var meta = JsonSerializer.Deserialize(input, SessionJson.Default.FreeHandMetadata);
        if (meta is not { SchemaVersion: 1, Scope: not null } || meta.SessionId != id
            || meta.Scope.ProjectId != scope.ProjectId || meta.Scope.WorkspaceId != scope.WorkspaceId
            || meta.Scope.BackendRef != scope.BackendRef || string.IsNullOrWhiteSpace(meta.Scope.WorkingDirectory)
            || !Path.IsPathFullyQualified(meta.Scope.WorkingDirectory)
            || Path.GetRelativePath(scope.WorkingDirectory, meta.Scope.WorkingDirectory) != ".")
        {
            throw new InvalidDataException("FreeHand session belongs to another workspace or provider.");
        }
        // Execution always uses the host's canonical path, never an alternate spelling read from disk.
        return meta with { Scope = scope };
    }

    public IReadOnlyList<FreeHandMetadata> List(CancellationToken cancellationToken)
    {
        var entries = new List<FreeHandMetadata>();
        if (!Directory.Exists(projectDirectory)) return entries;
        CheckPath(projectDirectory);
        foreach (var path in Directory.EnumerateDirectories(projectDirectory, "fh-*"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                entries.Add(ReadMetadata(Path.GetFileName(path)));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                // Other worktrees, unavailable sessions and incomplete creations do not hide readable sessions.
            }
        }
        return entries.OrderByDescending(static item => item.UpdatedAt).ThenBy(static item => item.SessionId, StringComparer.Ordinal).ToArray();
    }

    public async Task<FreeHandSessionLease> OpenAsync(
        string? sessionId, string model, string? endpointId, bool validateOnly, CancellationToken cancellationToken)
    {
        // File locking, journal validation and durable writes must stay off the desktop dispatcher.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        cancellationToken.ThrowIfCancellationRequested();
        var create = sessionId is null;
        var id = sessionId ?? $"fh-{Guid.NewGuid():N}";
        if (!ValidId(id)) throw new InvalidDataException("Invalid FreeHand session identifier.");
        var directory = Path.Combine(projectDirectory, id);
        if (create) Directory.CreateDirectory(projectDirectory);
        CheckPath(projectDirectory);
        if (create) Directory.CreateDirectory(directory);
        CheckPath(directory);
        var lockPath = Path.Combine(directory, "session.lock");
        if (File.Exists(lockPath)) CheckPath(lockPath);
        FileStream handle;
        try
        {
            handle = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error)
        {
            throw new FreeHandOccupiedException(error);
        }

        try
        {
            var now = _clock.GetUtcNow();
            var meta = create
                ? new FreeHandMetadata(1, id, scope, endpointId ?? throw new InvalidDataException(), model, null, now, now, "Idle")
                : ReadMetadata(id);
            if (endpointId is not null && meta.EndpointId != endpointId)
            {
                throw new InvalidDataException("FreeHand endpoint changed.");
            }

            FreeHandJournal Journal(string folder, string name)
            {
                var path = Path.Combine(directory, folder);
                if (create) Directory.CreateDirectory(path);
                CheckPath(path);
                var file = Path.Combine(path, name);
                if (create)
                {
                    using var empty = new FileStream(file, FileMode.CreateNew);
                }
                CheckPath(file);
                return new(file, _clock);
            }

            var history = Journal("history", "events.jsonl");
            var approvals = Journal("approvals", "decisions.jsonl");
            var events = history.Read(cancellationToken);
            var decisions = approvals.Read(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var lease = new FreeHandSessionLease(directory, handle, meta, history, approvals, events, _clock);
            if (validateOnly)
            {
                lease.ValidationOnly = true;
                return lease;
            }
            if (Directory.Exists(Path.Combine(directory, "model"))) CheckPath(Path.Combine(directory, "model"));
            try
            {
                await FreeHandContext.EnsureAsync(directory, id, create, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidDataException) when (!create)
            {
                lease.ContextDamaged = true;
            }

            if (create) lease.Update(meta);
            else lease.Recover(decisions);
            return lease;
        }
        catch
        {
            await handle.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

public sealed class FreeHandSessionLease : IAsyncDisposable
{
    private readonly FileStream _handle;
    private readonly FreeHandJournal _history;
    private readonly FreeHandJournal _approvals;
    private readonly TimeProvider _clock;
    private readonly List<FreeHandEvent> _replay;

    internal FreeHandSessionLease(string directory, FileStream handle, FreeHandMetadata meta, FreeHandJournal history,
        FreeHandJournal approvals, List<FreeHandEvent> replay, TimeProvider clock)
    {
        DirectoryPath = directory;
        _handle = handle;
        Metadata = meta;
        _history = history;
        _approvals = approvals;
        _clock = clock;
        _replay = replay;
        IncompleteTail = history.IncompleteTail || approvals.IncompleteTail;
    }

    public string DirectoryPath { get; }
    public FreeHandMetadata Metadata { get; private set; }
    public IReadOnlyList<FreeHandEvent> Replay => _replay;
    public void ReleaseReplayBuffer() => _replay.Clear();
    public bool ContextDamaged { get; internal set; }
    public bool IncompleteTail { get; }
    internal bool ValidationOnly { get; set; }

    private void EnsureWritable()
    {
        ObjectDisposedException.ThrowIf(_handle.SafeFileHandle.IsClosed, this);
        if (ValidationOnly || ContextDamaged) throw new InvalidOperationException("Read-only FreeHand session.");
    }

    public async Task RestoreBackupAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_handle.SafeFileHandle.IsClosed, this);
        if (!ContextDamaged) throw new InvalidOperationException();
        await FreeHandContext.RestoreBackupAsync(DirectoryPath, Metadata.SessionId, cancellationToken).ConfigureAwait(false);
        ContextDamaged = false;
    }

    public async Task CheckContextAsync(CancellationToken cancellationToken)
    {
        EnsureWritable();
        try
        {
            await FreeHandContext.EnsureAsync(DirectoryPath, Metadata.SessionId, create: false, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            ContextDamaged = true;
        }
    }

    internal void Update(FreeHandMetadata meta)
    {
        var file = Path.Combine(DirectoryPath, "meta.json");
        var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(stream, meta, SessionJson.Default.FreeHandMetadata);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, file, overwrite: true);
            Metadata = meta;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal void Recover(List<FreeHandEvent> decisions)
    {
        // A stale grant is evidence only. There is no continuation from a journal entry into the executor.
        foreach (var pending in decisions.GroupBy(static e => e.RequestId).Select(static group => group.Last()))
        {
            if (pending.Kind is "request" or "started" || pending is { Kind: "decision", Status: "Allowed" })
            {
                _approvals.Append(pending with { EventId = Guid.NewGuid(), Kind = "finished", Status = "Interrupted" });
            }
        }
        foreach (var item in _replay.Where(static e => e.Kind == "tool")
            .GroupBy(static e => (e.TurnId, e.CallId)).Select(static group => group.Last()).ToArray())
        {
            if (item.Status is "Pending" or "Running")
            {
                _replay.Add(_history.Append(item with { EventId = Guid.NewGuid(), Status = "Interrupted" }));
            }
        }

        var last = _replay.LastOrDefault(static item => item.Kind is "begin" or "end");
        if (last is { Kind: "begin" })
        {
            _replay.Add(_history.Append(new(last.TurnId, "end") { Status = "Interrupted" }));
        }
        if (Metadata.ActiveTurn is not null) FinishTurn();
    }

    public void BeginTurn(Guid turnId, string model, string text, string[] paths)
    {
        History(new(turnId, "begin") { Text = text, Paths = paths });
        var title = text.Split('\n', 2)[0].Trim();
        Update(Metadata with
        {
            Model = model,
            Title = Metadata.Title ?? (title.Length <= 100 ? title : title[..100]),
            UpdatedAt = _clock.GetUtcNow(),
            Status = "Running",
            ActiveTurn = turnId,
        });
    }

    public void EndTurn(Guid turnId, string status, TurnUsage? usage)
    {
        History(new(turnId, "end") { Status = status, Usage = usage });
        FinishTurn();
    }

    private void FinishTurn() => Update(Metadata with { Status = "Idle", UpdatedAt = _clock.GetUtcNow(), ActiveTurn = null });

    public void History(FreeHandEvent item)
    {
        EnsureWritable();
        _history.Append(item);
    }

    public void Approval(FreeHandEvent item)
    {
        EnsureWritable();
        _approvals.Append(item);
    }

    public ValueTask DisposeAsync() => _handle.DisposeAsync();
}
