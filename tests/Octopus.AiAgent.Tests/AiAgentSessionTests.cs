using System.Text.Json;
using Octopus.FreeHand;
using Octopus.FreeHand.Context;
using Octopus.FreeHand.Sessions;
using Octopus.FreeHand.Tests;
using static Octopus.FreeHand.Tests.LocalSseFixture;

namespace Octopus.AiAgent.Tests;

public sealed class AiAgentSessionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("octopus-aiagent-session-");
    private FreeHandScope Scope => new("project", "worktree", _root.FullName, "provider", "aiagent");
    private string Project => FreeHandSessionStore.ProjectDirectory(_root.FullName, Scope.ProjectId, Scope.AgentId);
    private FreeHandSessionStore Store => new(Project, Scope);

    [Fact]
    public async Task SessionsUseSeparateDirectoriesAndNeverReassignAnotherAgentsHistory()
    {
        var token = TestContext.Current.CancellationToken;
        var legacyScope = Scope with { AgentId = "freehand" };
        var legacyProject = FreeHandSessionStore.ProjectDirectory(_root.FullName, legacyScope.ProjectId);
        var conventional = new FreeHandSessionStore(legacyProject, legacyScope);
        Assert.Equal(Path.Combine(_root.FullName, "aiagent", "v1", "project"), Project);
        Assert.Equal(Path.Combine(_root.FullName, "freehand", "v1", "project"), legacyProject);
        string id;
        string path;
        await using (var ai = await Store.OpenAsync(null, "model", "endpoint", false, token))
        await using (var fh = await conventional.OpenAsync(null, "model", "endpoint", false, token))
        {
            id = ai.Metadata.SessionId;
            path = Path.Combine(ai.DirectoryPath, "meta.json");
            Assert.Matches("^ai-[a-f0-9]{32}$", id);
            Assert.Matches("^fh-[a-f0-9]{32}$", fh.Metadata.SessionId);
            var old = await File.ReadAllTextAsync(Path.Combine(fh.DirectoryPath, "meta.json"), token);
            Assert.DoesNotContain("agentId", old);
            Assert.DoesNotContain("mcpServers", old);
            Assert.DoesNotContain("customAgentId", old);
            Assert.Equal(id, Assert.Single(Store.List(token)).SessionId);
            Assert.Equal(fh.Metadata.SessionId, Assert.Single(conventional.List(token)).SessionId);
            Assert.Throws<InvalidOperationException>(() => fh.UpdateSelection("other", ["service"]));
            await Assert.ThrowsAsync<FreeHandOccupiedException>(() => Store.OpenAsync(id, "model", "endpoint", false, token));
            await Assert.ThrowsAsync<InvalidDataException>(() => Store.OpenAsync(fh.Metadata.SessionId, "model", "endpoint", false, token));
            await Assert.ThrowsAsync<InvalidDataException>(() => conventional.OpenAsync(id, "model", "endpoint", false, token));
        }

        Assert.Throws<InvalidDataException>(() => FreeHandSessionStore.ProjectDirectory(_root.FullName, "p", "../external"));
        Assert.Empty(new FreeHandSessionStore(Project, legacyScope).List(token));
        Assert.Empty(new FreeHandSessionStore(Project, Scope with { WorkspaceId = "other" }).List(token));
        var other = new FreeHandSessionStore(Project, Scope with { DefinitionId = "other" });
        Assert.Empty(other.List(token));
        await Assert.ThrowsAsync<InvalidDataException>(() => other.OpenAsync(id, "model", "endpoint", false, token));
        await using (var custom = await other.OpenAsync(null, "model", "endpoint", false, token))
        {
            Assert.Equal("other", Assert.Single(other.List(token)).Scope.DefinitionId);
            Assert.Equal(id, Assert.Single(Store.List(token)).SessionId);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => Store.OpenAsync(id, "model", "changed-endpoint", false, token));
        var original = await File.ReadAllTextAsync(path, token);
        Assert.Equal("aiagent", JsonElement.Parse(original).GetProperty("scope").GetProperty("agentId").GetString());
        await File.WriteAllTextAsync(path, original.Replace("aiagent", "freehand", StringComparison.Ordinal), token);
        await Assert.ThrowsAsync<InvalidDataException>(() => Store.OpenAsync(id, "model", "endpoint", false, token));
        Assert.Empty(Store.List(token));
    }

    [Theory]
    [InlineData("inherit")]
    [InlineData("none")]
    [InlineData("explicit")]
    public async Task ChoicesAndAuditMetadataSurviveRestartsWithoutRestoringOldGrants(string mode)
    {
        var token = TestContext.Current.CancellationToken;
        string[]? choices = mode switch { "inherit" => null, "none" => [], _ => ["docs", "research"] };
        string id;
        string approvals;
        await using (var lease = await Store.OpenAsync(null, "model", "endpoint", false, token))
        {
            id = lease.Metadata.SessionId;
            lease.UpdateSelection("writer", choices);
            var turn = Guid.NewGuid();
            lease.BeginTurn(turn, "model", "title", []);
            var request = new FreeHandEvent(turn, "tool")
            {
                ToolName = "mcp_docs_lookup",
                ToolSource = "docs",
                CallId = "read",
                RequestId = "grant",
                ArgumentsHash = "hash",
                Status = "Running",
            };
            lease.History(request);
            lease.Approval(request with { Kind = "decision", Status = "Allowed" });
            approvals = Path.Combine(lease.DirectoryPath, "approvals", "decisions.jsonl");
        }
        await using var reopened = await Store.OpenAsync(id, "model", "endpoint", false, token);
        Assert.Equal("writer", reopened.Metadata.CustomAgentId);
        Assert.Equal(choices, reopened.Metadata.McpServers);
        var lastTool = reopened.Replay.Last(static item => item.Kind == "tool");
        Assert.Equal("Interrupted", lastTool.Status);
        Assert.Equal("mcp_docs_lookup", lastTool.ToolName);
        Assert.Equal("docs", lastTool.ToolSource);
        Assert.Equal("hash", lastTool.ArgumentsHash);
        var lastApproval = JsonElement.Parse((await File.ReadAllLinesAsync(approvals, token))[^1]);
        Assert.Equal("Interrupted", lastApproval.GetProperty("status").GetString());
        Assert.Equal("docs", lastApproval.GetProperty("toolSource").GetString());
    }

    [Fact]
    public async Task MultiToolContextAndBackupHaveTheSameValidationOnRestart()
    {
        var token = TestContext.Current.CancellationToken;
        var command = Call(name: "load_skill", arguments: """{"id":"editor"}""") + Finish("tool_calls");
        await using var server = new LocalSseFixture(command, Text("answer") + Finish("stop"));
        string id;
        string transcript;
        await using (var lease = await Store.OpenAsync(null, "model", "endpoint", false, token))
        {
            id = lease.Metadata.SessionId;
            var turn = new FreeHandTurn(id, Guid.NewGuid(), "model", "first", [])
            {
                ContextDirectory = lease.DirectoryPath,
                RequireExistingContext = true,
                Tools = [new("load_skill", "Read skill.", JsonElement.Parse("""{"type":"object"}"""), "skills")],
            };
            var host = new Host();
            await new AiAgentLoop().RunAsync(server.Endpoint, null, turn, host, token);
            Assert.Equal(1, host.Calls);
            transcript = Path.Combine(lease.DirectoryPath, "model", "transcript.json");
        }

        var saved = await File.ReadAllTextAsync(transcript, token);
        Assert.Contains("read-result", saved);
        await using (var healthy = await Store.OpenAsync(id, "model", "endpoint", false, token))
        {
            Assert.False(healthy.ContextDamaged);
        }

        await File.WriteAllTextAsync(transcript, saved.Replace("load_skill", "bash", StringComparison.Ordinal), token);
        await using var damaged = await Store.OpenAsync(id, "model", "endpoint", false, token);
        Assert.True(damaged.ContextDamaged);
        await damaged.RestoreBackupAsync(token);
        Assert.Equal(saved, await File.ReadAllTextAsync(transcript, token));
        Assert.False(damaged.ContextDamaged);
        Assert.Equal(2, server.Requests.Count);

        const string oldId = "fh-55d0d24ea3c347f4a1218419c9d73594";
        await File.WriteAllTextAsync(transcript, saved.Replace(id, oldId, StringComparison.Ordinal), token);
        await Assert.ThrowsAsync<InvalidDataException>(() => FreeHandContext.EnsureAsync(damaged.DirectoryPath, oldId, false, token));
    }

    private sealed class Host : IFreeHandTurnHost
    {
        internal int Calls { get; private set; }
        public ValueTask WriteTextAsync(string messageId, string delta, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public Task<BashResult> InvokeBashAsync(BashRequest request, CancellationToken cancellationToken) => throw new InvalidOperationException();

        public Task<string> InvokeToolAsync(AgentToolRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult("read-result");
        }
    }

    public void Dispose() => _root.Delete(recursive: true);
}
