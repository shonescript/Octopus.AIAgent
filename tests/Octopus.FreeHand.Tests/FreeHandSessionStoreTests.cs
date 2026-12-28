using System.Text.Json;
using Octopus.FreeHand.Sessions;

namespace Octopus.FreeHand.Tests;

public sealed class FreeHandSessionStoreTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("octopus-sessions-");
    private readonly SessionClock _clock = new();
    private readonly FreeHandScope _scope;
    private readonly string _project;
    private readonly FreeHandSessionStore _store;

    public FreeHandSessionStoreTests()
    {
        _scope = new("project-id", "workspace-id", _root.CreateSubdirectory("work tree 中文").FullName, "provider:local");
        _project = FreeHandSessionStore.ProjectDirectory(_root.FullName, _scope.ProjectId);
        _store = new(_project, _scope, _clock);
    }

    [Fact]
    public async Task OnlyOneWriterCanOpenAnIdAndDisposalReleasesTheLease()
    {
        var token = TestContext.Current.CancellationToken;
        var other = new FreeHandSessionStore(_project, _scope);
        await using var first = await OpenAsync(null, token);
        var id = first.Metadata.SessionId;
        Assert.Matches("^fh-[a-f0-9]{32}$", id);
        Assert.Equal(id, Assert.Single(other.List(token)).SessionId);
        await Assert.ThrowsAsync<FreeHandOccupiedException>(() => other.OpenAsync(id, "model", "endpoint", false, token));
        await Assert.ThrowsAsync<FreeHandOccupiedException>(() => OpenAsync(id, token));

        await first.DisposeAsync();
        await first.DisposeAsync();
        await using var resumed = await other.OpenAsync(id, "model", "endpoint", false, token);
        Assert.Equal(id, resumed.Metadata.SessionId);
        Assert.Throws<ObjectDisposedException>(() => first.History(new(Guid.NewGuid(), "text")));
        Assert.Throws<ObjectDisposedException>(() => first.Approval(new(Guid.NewGuid(), "request")));
        Assert.Empty(resumed.Replay);
    }

    [Fact]
    public async Task ConcurrentSessionsIsolateIdenticalCallIdsAndListByLastActivity()
    {
        var token = TestContext.Current.CancellationToken;
        var turn = Guid.NewGuid();
        string firstId;
        string secondId;
        await using (var first = await OpenAsync(null, token))
        await using (var second = await OpenAsync(null, token))
        {
            firstId = first.Metadata.SessionId;
            secondId = second.Metadata.SessionId;
            Assert.NotEqual(firstId, secondId);
            first.BeginTurn(turn, "model-a", "first title\nnext line", ["one"]);
            second.BeginTurn(turn, "model-b", "second title", ["two"]);
            var call = new FreeHandEvent(turn, "tool") { CallId = "same-id", Status = "Completed" };
            first.History(call with { Text = "one-result" });
            second.History(call with { Text = "two-result" });
            second.EndTurn(turn, "Completed", new(3, 4, 1));
            _clock.Advance();
            first.EndTurn(turn, "Completed", new(1, 2, 0));
            var list = _store.List(token);
            Assert.Equal([firstId, secondId], list.Select(item => item.SessionId));
            Assert.Equal(["first title", "second title"], list.Select(item => item.Title));
            Assert.Equal(["model-a", "model-b"], list.Select(item => item.Model));
            Assert.All(list, item => Assert.Equal("Idle", item.Status));
        }

        await using var one = await OpenAsync(firstId, token);
        await using var two = await OpenAsync(secondId, token);
        Assert.Equal(["begin", "tool", "end"], one.Replay.Select(item => item.Kind));
        Assert.Equal([1L, 2L, 3L], one.Replay.Select(item => item.Seq));
        Assert.Equal("one-result", one.Replay[1].Text);
        Assert.Equal("two-result", two.Replay[1].Text);
        Assert.Equal("one", Assert.Single(one.Replay[0].Paths ?? []));
        Assert.Equal("two", Assert.Single(two.Replay[0].Paths ?? []));
        Assert.Equal(new TurnUsage(1, 2, 0), one.Replay[2].Usage);
        Assert.Equal(new TurnUsage(3, 4, 1), two.Replay[2].Usage);
        Assert.Equal(_clock.GetUtcNow(), one.Replay[2].Timestamp);
        Assert.Equal(3, one.Replay.Select(item => item.EventId).Distinct().Count());
    }

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("../other")]
    [InlineData("project/sub")]
    [InlineData("fh-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/..")]
    public async Task UnsafeProjectOrSessionIdentifierIsRejectedBeforeCreatingAnything(string id)
    {
        var token = TestContext.Current.CancellationToken;
        Assert.Throws<InvalidDataException>(() => FreeHandSessionStore.ProjectDirectory(_root.FullName, id));
        await Assert.ThrowsAsync<InvalidDataException>(() => OpenAsync(id, token));
        Assert.False(Directory.Exists(_project));
    }

    [Fact]
    public async Task ScopeAndEndpointAreCheckedBeforeResumingAndFailureDoesNotLeaveALock()
    {
        var token = TestContext.Current.CancellationToken;
        var id = await CreateAsync(token);
        var mismatches = new[]
        {
            _scope with { ProjectId = "other" },
            _scope with { WorkspaceId = null },
            _scope with { WorkingDirectory = _root.FullName },
            _scope with { BackendRef = "provider:other" },
        };
        foreach (var scope in mismatches)
        {
            var foreign = new FreeHandSessionStore(_project, scope);
            Assert.Empty(foreign.List(token));
            await Assert.ThrowsAsync<InvalidDataException>(() => foreign.OpenAsync(id, "model", "endpoint", false, token));
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => _store.OpenAsync(id, "model", "new-endpoint", false, token));
        var equivalent = new FreeHandSessionStore(_project, _scope with { WorkingDirectory = Path.Combine(_scope.WorkingDirectory, ".") });
        await using var valid = await equivalent.OpenAsync(id, "model", "endpoint", false, token);
        Assert.Equal(id, valid.Metadata.SessionId);
    }

    [Fact]
    public async Task CorruptOrMisplacedMetadataDoesNotHideReadableSessions()
    {
        var token = TestContext.Current.CancellationToken;
        var valid = await CreateAsync(token);
        var corrupt = await CreateAsync(token);
        var misplaced = await CreateAsync(token);
        var metadata = Path.Combine(_project, corrupt, "meta.json");
        var text = await File.ReadAllTextAsync(metadata, token);
        await File.WriteAllTextAsync(metadata, text.Replace("workingDirectory", "unknown", StringComparison.Ordinal), token);
        await File.WriteAllTextAsync(Path.Combine(_project, misplaced, "meta.json"), text, token);
        Assert.Equal(valid, Assert.Single(_store.List(token)).SessionId);
        await Assert.ThrowsAsync<InvalidDataException>(() => OpenAsync(misplaced, token));
    }

    [Theory]
    [InlineData("request", "Pending")]
    [InlineData("decision", "Allowed")]
    [InlineData("started", "Running")]
    public async Task ReopeningInterruptsUnfinishedTurnsCommandsAndApprovalsExactlyOnce(string kind, string status)
    {
        var token = TestContext.Current.CancellationToken;
        var turn = Guid.NewGuid();
        string id;
        string decisions;
        await using (var active = await OpenAsync(null, token))
        {
            id = active.Metadata.SessionId;
            decisions = Path.Combine(active.DirectoryPath, "approvals", "decisions.jsonl");
            active.BeginTurn(turn, "model", "question", []);
            active.History(new(turn, "tool") { CallId = "call", Status = "Running" });
            active.Approval(new(turn, kind)
            {
                RequestId = "request-id",
                CallId = "call",
                Status = status,
                Mode = "full",
                ModeRevision = 4,
                Source = "Full",
            });
        }

        await using (var preview = await _store.OpenAsync(id, "model", null, validateOnly: true, token))
        {
            Assert.Equal(turn, preview.Metadata.ActiveTurn);
            Assert.Equal(2, preview.Replay.Count);
            Assert.Single(await File.ReadAllLinesAsync(decisions, token));
            Assert.Throws<InvalidOperationException>(() => preview.EndTurn(turn, "Completed", null));
            Assert.Throws<InvalidOperationException>(() => preview.Approval(new(turn, "finished")));
        }

        for (var i = 0; i < 2; i++)
        {
            await using var restored = await OpenAsync(id, token);
            Assert.Equal("Idle", restored.Metadata.Status);
            Assert.Null(restored.Metadata.ActiveTurn);
            Assert.Equal(["begin", "tool", "tool", "end"], restored.Replay.Select(item => item.Kind));
            Assert.Equal([1L, 2L, 3L, 4L], restored.Replay.Select(item => item.Seq));
            Assert.All(restored.Replay.Skip(2), item => Assert.Equal("Interrupted", item.Status));
            var approvals = await File.ReadAllLinesAsync(decisions, token);
            Assert.Equal(2, approvals.Length);
            var final = JsonElement.Parse(approvals[1]);
            Assert.Equal("finished", final.GetProperty("kind").GetString());
            Assert.Equal("Interrupted", final.GetProperty("status").GetString());
            Assert.Equal("request-id", final.GetProperty("requestId").GetString());
            Assert.Equal(2, final.GetProperty("seq").GetInt32());
        }
    }

    [Fact]
    public async Task Creating_a_session_purges_expired_logs_only_for_closed_sessions()
    {
        var ct = TestContext.Current.CancellationToken;
        var closed = await CreateAsync(ct);
        await using var active = await OpenAsync(null, ct);
        string OldLog(string directory)
        {
            var jobs = Directory.CreateDirectory(Path.Combine(directory, "jobs"));
            var file = Path.Combine(jobs.FullName, Guid.NewGuid().ToString("N") + ".log");
            File.WriteAllText(file, "old");
            File.SetLastWriteTimeUtc(file, _clock.GetUtcNow().AddDays(-8).UtcDateTime);
            return file;
        }
        var expired = OldLog(Path.Combine(_project, closed));
        var live = OldLog(active.DirectoryPath);
        _ = await CreateAsync(ct);
        Assert.False(File.Exists(expired));
        Assert.True(File.Exists(live));
    }

    [Fact]
    public async Task ReopeningInterruptsOnlyMissingJobOutcomesEvenWhenTheLaunchingTurnCompleted()
    {
        var ct = TestContext.Current.CancellationToken;
        var turn = Guid.NewGuid();
        var id = await CreateAsync(ct);
        var jobs = Enumerable.Range(0, 12).Select(i => new FreeHandEvent(turn, "tool")
        {
            CallId = $"call-{i}",
            JobId = Guid.NewGuid().ToString("N"),
            RequestId = Guid.NewGuid().ToString("N"),
            Background = true,
            Status = "BackgroundStarted",
        }).ToArray();
        await using (var lease = await OpenAsync(id, ct))
        {
            lease.BeginTurn(turn, "model", "start", []);
            foreach (var job in jobs)
            {
                lease.Approval(job with { Kind = "started", Status = "Running" });
                lease.History(job);
            }
            lease.EndTurn(turn, "Completed", null);
            var next = Guid.NewGuid();
            lease.BeginTurn(next, "model", "continue", []);
            await Parallel.ForEachAsync(jobs.Skip(1), ct, (job, _) =>
            {
                lease.FinishJob(job with { Kind = "job", EventId = Guid.NewGuid(), Status = "Completed", ExitCode = 0 });
                lease.History(new(next, "text") { Text = "progress" });
                return ValueTask.CompletedTask;
            });
            lease.EndTurn(next, "Completed", null);
        }
        for (var i = 0; i < 2; i++)
        {
            await using var restored = await OpenAsync(id, ct);
            var outcomes = restored.Replay.Where(static e => e.Kind == "job").ToArray();
            Assert.Equal(jobs.Length, outcomes.Length);
            Assert.Equal(jobs[0].JobId, Assert.Single(outcomes, e => e.Status == "Interrupted").JobId);
            Assert.All(outcomes.Where(e => e.Status == "Completed"), e => Assert.Equal(0, e.ExitCode));
            Assert.Equal(Enumerable.Range(1, restored.Replay.Count).Select(static n => (long)n), restored.Replay.Select(static e => e.Seq));
            Assert.All(restored.Replay.Where(static e => e.Kind == "end"), item => Assert.Equal("Completed", item.Status));
            var file = Path.Combine(restored.DirectoryPath, "approvals", "decisions.jsonl");
            var lines = await File.ReadAllLinesAsync(file, ct);
            Assert.Equal(jobs.Length * 2, lines.Length);
            Assert.Equal(jobs[0].JobId, JsonElement.Parse(lines[^1]).GetProperty("jobId").GetString());
        }
    }

    [Fact]
    public async Task HalfWrittenFinalRecordsAreReportedThenReplacedWhenAppending()
    {
        var token = TestContext.Current.CancellationToken;
        var turn = Guid.NewGuid();
        var text = new string('a', 20000) + "中文\nnext line";
        var id = await CreateAsync(token);
        await using (var active = await OpenAsync(id, token))
        {
            active.History(new(turn, "text") { Text = text });
            active.Approval(new(turn, "finished") { Status = "Completed", RequestId = "one" });
        }
        var history = Path.Combine(_project, id, "history", "events.jsonl");
        var approvals = Path.Combine(_project, id, "approvals", "decisions.jsonl");
        await File.AppendAllTextAsync(history, """{"partial":""", token);
        await File.AppendAllTextAsync(approvals, """{"partial":""", token);
        await using (var recovered = await OpenAsync(id, token))
        {
            Assert.True(recovered.IncompleteTail);
            Assert.Equal(text, Assert.Single(recovered.Replay).Text);
            recovered.History(new(turn, "text") { Text = "next" });
            recovered.Approval(new(turn, "finished") { Status = "Completed", RequestId = "two" });
        }

        await using var clean = await OpenAsync(id, token);
        Assert.False(clean.IncompleteTail);
        Assert.Equal([1L, 2L], clean.Replay.Select(item => item.Seq));
        Assert.Equal("next", clean.Replay[1].Text);
        Assert.DoesNotContain("partial", await File.ReadAllTextAsync(history, token));
        Assert.DoesNotContain("partial", await File.ReadAllTextAsync(approvals, token));
    }

    [Theory]
    [InlineData("history", "events.jsonl")]
    [InlineData("approvals", "decisions.jsonl")]
    public async Task CorruptionInTheMiddleStopsRecoveryAndPreservesTheJournal(string folder, string file)
    {
        var token = TestContext.Current.CancellationToken;
        string id;
        await using (var active = await OpenAsync(null, token))
        {
            id = active.Metadata.SessionId;
            var item = new FreeHandEvent(Guid.NewGuid(), "finished") { Status = "Completed" };
            active.History(item);
            active.Approval(item);
        }

        var damaged = Path.Combine(_project, id, folder, file);
        var valid = await File.ReadAllTextAsync(damaged, token);
        var invalid = valid + "{}\n" + valid;
        await File.WriteAllTextAsync(damaged, invalid, token);
        await Assert.ThrowsAsync<JsonException>(() => OpenAsync(id, token));
        Assert.Equal(invalid, await File.ReadAllTextAsync(damaged, token));
        await File.WriteAllTextAsync(damaged, valid, token);
        await using var reopened = await OpenAsync(id, token);
        Assert.Single(reopened.Replay);
    }

    [Fact]
    public async Task DamagedContextLeavesHistoryVisibleUntilExplicitBackupRecovery()
    {
        var token = TestContext.Current.CancellationToken;
        var id = await CreateAsync(token);
        await using (var active = await OpenAsync(id, token))
        {
            var turn = Guid.NewGuid();
            active.BeginTurn(turn, "model", "visible-only", []);
            active.EndTurn(turn, "Completed", null);
        }

        var transcript = Path.Combine(_project, id, "model", "transcript.json");
        var saved = await File.ReadAllTextAsync(transcript, token);
        await File.WriteAllTextAsync(transcript, "damaged", token);
        await using (var damaged = await OpenAsync(id, token))
        {
            Assert.True(damaged.ContextDamaged);
            Assert.Equal("visible-only", damaged.Replay[0].Text);
            Assert.Equal("damaged", await File.ReadAllTextAsync(transcript, token));
            Assert.Throws<InvalidOperationException>(() => damaged.BeginTurn(Guid.NewGuid(), "model", "blocked", []));
            Assert.Throws<InvalidOperationException>(() => damaged.Approval(new(Guid.NewGuid(), "request")));
            await damaged.RestoreBackupAsync(token);
            Assert.False(damaged.ContextDamaged);
            Assert.Equal(saved, await File.ReadAllTextAsync(transcript, token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => damaged.RestoreBackupAsync(token));
        }

        await using var restored = await OpenAsync(id, token);
        Assert.False(restored.ContextDamaged);
        Assert.Equal("visible-only", restored.Replay[0].Text);
        Assert.DoesNotContain("visible-only", await File.ReadAllTextAsync(transcript, token));
    }

    private async Task<string> CreateAsync(CancellationToken cancellationToken)
    {
        await using var lease = await OpenAsync(null, cancellationToken);
        return lease.Metadata.SessionId;
    }

    private Task<FreeHandSessionLease> OpenAsync(string? id, CancellationToken cancellationToken) =>
        _store.OpenAsync(id, "model", "endpoint", validateOnly: false, cancellationToken);

    private sealed class SessionClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch.AddDays(1);
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance() => _now = _now.AddSeconds(1);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
