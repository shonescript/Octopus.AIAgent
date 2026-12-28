using System.Text.Json.Nodes;
using Octopus.Agents.Mcp;
using Octopus.App.Plugins;
using Octopus.Core.Mcp;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Plugins;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Runtime;
using Octopus.Runtime.AiAgent;
using Octopus.Storage;
using Xunit;

namespace Octopus.Cli.Tests;

public sealed class AiAgentMcpSessionTests : IDisposable
{
    private readonly InMemorySettingsStore _settings = new();
    private readonly Project _project = new() { Path = Directory.CreateTempSubdirectory("octopus-ai-mcp-").FullName, TeamId = "test-team" };
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_project.Path, recursive: true);

    [Fact]
    public async Task Selection_uses_session_overrides_trust_precedence_and_enforced_blocks_on_all_origins()
    {
        _settings.Current.Agents.McpServers =
        [
            new() { Name = "docs" },
            new() { Name = "docs", Scope = "project", ProjectPath = _project.Path },
            new() { Name = "off", Enabled = false },
            new() { Name = "assigned", AssignMode = "selected", AssignedAgentIds = ["codex"] },
            new() { Name = "outside", Scope = "project", ProjectPath = Path.Combine(_project.Path, "other") },
        ];
        _settings.Current.Agents.AcpMcpServers = [new() { Name = "legacy" }, new() { Name = "docs" }];
        var team = new TeamConfigService(_settings);
        var directory = Directory.CreateDirectory(Path.Combine(_project.Path, ".octopus")).FullName;
        await File.WriteAllTextAsync(Path.Combine(directory, "team.json"), """
            {"schemaVersion":1,"mcpServers":[{"name":"repo-tools","transport":"stdio","command":"npx","args":["repo-mcp"]}]}
            """, _ct);
        var connections = 0;
        await using var session = new AiAgentMcpSession(_project, _project.Path, "tab", _settings, team)
        {
            ConnectAsync = (config, cwd, _) =>
            {
                Assert.Equal(_project.Path, cwd);
                Assert.True(config.Enabled);
                connections++;
                return Task.FromResult<IMcpToolSession>(new TestConnection());
            },
        };
        Assert.Equal(["docs", "legacy"], session.Servers.Where(s => s.Selected).Select(s => s.Name).Order());
        Assert.Equal("project", Assert.Single(session.Servers, s => s.Name == "docs").Source);
        Assert.DoesNotContain(session.Servers, s => s.Name == "repo-tools");
        var loaded = team.Load(_project);
        team.ApproveTrust(_project, Assert.IsType<string>(loaded.ExecutableHash));
        Assert.Equal("team", Assert.Single(session.Servers, s => s.Name == "repo-tools").Source);
        session.SetSelection([]);
        Assert.Empty(await session.DiscoverAsync(_ct));
        Assert.Equal(0, connections);
        session.SetSelection(["assigned", "off", "outside", "legacy", "repo-tools"]);
        team.SetTeamCloudConfig(new TeamCloudConfigSnapshot("test-team", 1, null, new() { BlockedMcpNames = ["Legacy", "OFF"] }));
        var selected = await session.DiscoverAsync(_ct);
        Assert.Equal(["assigned", "repo-tools"], selected.Select(t => t.ServerName).Order());
        Assert.Equal(2, connections);
        team.RevokeTrust(_project);
        Assert.True(Assert.Single(selected, t => t.ServerName == "repo-tools").Revoked.IsCancellationRequested);
        Assert.False(Assert.Single(_settings.Current.Agents.McpServers, s => s.Name == "off").Enabled);
        session.SetSelection(null);
        Assert.Equal("docs", Assert.Single(session.Servers, s => s.Selected).Name);
    }

    [Fact]
    public async Task Team_credentials_are_resolved_only_for_live_use_and_change_invalidates_an_approval()
    {
        var value = "sample-value";
        var reads = 0;
        var team = new TeamConfigService(_settings, envReader: name =>
        {
            Assert.Equal("TEAM_DOCS_TOKEN", name);
            reads++;
            return value;
        });
        var directory = Directory.CreateDirectory(Path.Combine(_project.Path, ".octopus")).FullName;
        await File.WriteAllTextAsync(Path.Combine(directory, "team.json"), """
            {
                "schemaVersion":1,
                "mcpServers":[
                    {"name":"docs","transport":"stdio","command":"npx","env":{"DOCS_TOKEN":"${TEAM_DOCS_TOKEN}"}}
                ]
            }
            """, _ct);
        team.ApproveTrust(_project, Assert.IsType<string>(team.Load(_project).ExecutableHash));
        var client = new TestConnection();
        await using var session = new AiAgentMcpSession(_project, _project.Path, "tab", _settings, team, serverNames: [])
        {
            ConnectAsync = (config, _, _) =>
            {
                Assert.Equal(value, config.Env["DOCS_TOKEN"]);
                return Task.FromResult<IMcpToolSession>(client);
            },
        };
        Assert.Single(AiAgentMcpSession.Candidates(_project, _project.Path, _settings, team));
        Assert.Empty(await session.DiscoverAsync(_ct));
        session.SetSelection(null);
        Assert.Equal(0, reads);
        var tool = Assert.Single(await session.DiscoverAsync(_ct));
        Assert.Equal(1, reads);
        value = "sample-rotation";
        Assert.Equal("Revoked", (await session.CallAsync(tool, "{}", _ct)).Status);
        Assert.True(tool.Revoked.IsCancellationRequested);
        Assert.Equal(0, client.Calls);
    }

    [Fact]
    public async Task Discovery_keeps_origins_distinct_and_rejects_forged_revoked_and_replaced_declarations()
    {
        _settings.Current.Agents.McpServers = [new() { Name = "left" }, new() { Name = "right" }, new() { Name = "bad" }];
        var clients = new Dictionary<string, TestConnection>(StringComparer.Ordinal);
        await using var session = new AiAgentMcpSession(_project, _project.Path, "tab", _settings)
        {
            ConnectAsync = (config, _, _) =>
            {
                if (config.Name == "bad") throw new McpRpcException();
                return Task.FromResult<IMcpToolSession>(clients[config.Name] = new TestConnection());
            },
        };
        var tools = await session.DiscoverAsync(_ct);
        var left = Assert.Single(tools, t => t.ServerName == "left");
        var right = Assert.Single(tools, t => t.ServerName == "right");
        var old = clients["left"];
        var retained = clients["right"];
        Assert.NotEqual(left.Name, right.Name);
        Assert.Matches("^[A-Za-z0-9_-]{1,64}$", left.Name);
        Assert.Equal("bash", left.ToolName);
        Assert.Equal("Unavailable", Assert.Single(session.Servers, s => s.State == "failed").Error);
        Assert.False((await session.CallAsync(left with { ToolName = "other" }, "{}", _ct)).Succeeded);
        _settings.Update(s => s.Agents.McpServers[0].Command = "changed");
        Assert.True(left.Revoked.IsCancellationRequested);
        Assert.False(right.Revoked.IsCancellationRequested);
        Assert.True(old.Disposed);
        var fresh = await session.DiscoverAsync(_ct);
        Assert.Same(retained, clients["right"]);
        Assert.Equal(left.Name, Assert.Single(fresh, t => t.ServerName == "left").Name);
        Assert.Equal("Revoked", (await session.CallAsync(left, "{}", _ct)).Status);
        Assert.Equal(0, old.Calls);
        var rediscovered = Assert.Single(fresh, t => t.ServerName == "right");
        retained.NotifyChange();
        Assert.True(rediscovered.Revoked.IsCancellationRequested);
        Assert.Equal("Revoked", (await session.CallAsync(rediscovered, "{}", _ct)).Status);
        Assert.Equal(0, retained.Calls);
    }

    [Fact]
    public async Task Results_are_bounded_and_do_not_expose_headers_fields_protocol_errors_or_raw_packets()
    {
        var client = new TestConnection();
        _settings.Current.Agents.McpServers = [new() { Name = "docs", Headers = { ["Authorization"] = "Bearer test-value" } }];
        await using var session = new AiAgentMcpSession(_project, _project.Path, "tab", _settings)
        {
            ConnectAsync = (_, _, _) => Task.FromResult<IMcpToolSession>(client),
        };
        var tool = Assert.Single(await session.DiscoverAsync(_ct));
        Assert.DoesNotContain("test-value", tool.Description, StringComparison.Ordinal);
        var clean = AiAgentMcpSession.RedactArguments("""{"auth":"private","nested":[{"apiKey":"private"}],"query":"public"}""");
        Assert.DoesNotContain("private", clean, StringComparison.Ordinal);
        Assert.Contains("public", clean, StringComparison.Ordinal);
        var result = await session.CallAsync(tool, """{"q":"sample"}""", _ct);
        Assert.True(result.Succeeded);
        Assert.DoesNotContain("test-value", result.Text, StringComparison.Ordinal);
        Assert.Equal("sample", client.LastArgument);
        client.Result = new JsonObject
        {
            ["structuredContent"] = new JsonObject { ["secret"] = "private", ["data"] = "test-value" },
        };
        result = await session.CallAsync(tool, "{}", _ct);
        Assert.DoesNotContain("private", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("test-value", result.Text, StringComparison.Ordinal);
        client.Result = new JsonObject
        {
            ["content"] = new JsonArray(
                new JsonObject { ["type"] = "text", ["text"] = """{"token":"private","query":"public"}""" },
                new JsonObject { ["type"] = "text", ["text"] = """{"jsonrpc":"2.0","result":"private"}""" }),
        };
        result = await session.CallAsync(tool, "{}", _ct);
        Assert.DoesNotContain("private", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("jsonrpc", result.Text, StringComparison.Ordinal);
        Assert.Contains("public", result.Text, StringComparison.Ordinal);
        client.Result = new JsonObject { ["isError"] = true, ["error"] = "private" };
        result = await session.CallAsync(tool, "{}", _ct);
        Assert.Equal("ToolError", result.Status);
        Assert.DoesNotContain("private", result.Text, StringComparison.Ordinal);
        client.Result = new JsonObject { ["structuredContent"] = new JsonObject { ["data"] = new string('a', 50_000) } };
        result = await session.CallAsync(tool, "{}", _ct);
        Assert.Equal("Truncated", result.Status);
        Assert.Equal(40_000, result.Text.Length);
        client.Reject = true;
        Assert.Equal("ProtocolError", (await session.CallAsync(tool, "{}", _ct)).Status);
        Assert.Equal(6, client.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Revocation_or_timeout_terminates_inflight_calls_without_repeating_them(bool timeout)
    {
        var client = new TestConnection { Block = true };
        _settings.Current.Agents.McpServers = [new() { Name = "docs" }];
        await using var session = new AiAgentMcpSession(_project, _project.Path, "tab", _settings)
        {
            ConnectAsync = (_, _, _) => Task.FromResult<IMcpToolSession>(client),
            CallTimeout = timeout ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromSeconds(20),
        };
        var tool = Assert.Single(await session.DiscoverAsync(_ct));
        using var approval = CancellationTokenSource.CreateLinkedTokenSource(_ct, tool.Revoked);
        var pending = session.CallAsync(tool, "{}", approval.Token);
        await client.Started.Task.WaitAsync(TimeSpan.FromSeconds(3), _ct);
        if (!timeout) session.SetSelection([]);
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(3), _ct);
        Assert.Equal(timeout ? "Timeout" : "Unknown", result.Status);
        Assert.True(tool.Revoked.IsCancellationRequested);
        Assert.Equal("Revoked", (await session.CallAsync(tool, "{}", _ct)).Status);
        Assert.Equal(1, client.Calls);
    }

    [Fact]
    public async Task Session_close_cancels_inflight_operation_and_awaits_transport_disposal()
    {
        var client = new TestConnection { Block = true };
        _settings.Current.Agents.McpServers = [new() { Name = "docs" }];
        await using var session = new AiAgentMcpSession(_project, _project.Path, "tab", _settings)
        {
            ConnectAsync = (_, _, _) => Task.FromResult<IMcpToolSession>(client),
        };
        var tool = Assert.Single(await session.DiscoverAsync(_ct));
        var pending = session.CallAsync(tool, "{}", _ct);
        await client.Started.Task.WaitAsync(TimeSpan.FromSeconds(3), _ct);
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3), _ct);
        Assert.True(client.Disposed);
        Assert.True(tool.Revoked.IsCancellationRequested);
        Assert.Equal("Unknown", (await pending).Status);
        Assert.Equal(1, client.Calls);
    }

    [Fact]
    public async Task Plugin_discovery_activates_only_selected_contributions_and_rechecks_grants_on_dispatch()
    {
        var root = Directory.CreateDirectory(Path.Combine(_project.Path, "builtins")).FullName;
        var package = Directory.CreateDirectory(Path.Combine(root, "test.mcp")).FullName;
        await File.WriteAllTextAsync(Path.Combine(package, "plugin.json"), """
            {
              "schema":1, "id":"test.mcp", "name":"MCP", "version":"1.0.0", "description":"MCP test",
              "publisher":"test", "engines":{"api":0}, "builtin":true, "main":"main.js",
              "permissions":{"mcp":{"tools":true,"servers":true}},
              "contributes":{
                "mcpTools":[
                  {"id":"test.mcp.allowed","name":"lookup","agents":["aiagent"],"when":"hasProject"},
                  {"id":"test.mcp.hidden","name":"hidden","agents":["codex"]}
                ],
                "mcpServers":[
                  {"id":"test.mcp.dynamic","name":"dynamic","transport":"http","dynamic":true},
                  {"id":"test.mcp.other","name":"other","transport":"http","url":"https://other.invalid/mcp","agents":["codex"]}
                ]
              }
            }
            """, _ct);
        await File.WriteAllTextAsync(Path.Combine(package, "main.js"), "export function activate() {}", _ct);
        var app = new FixedAppPaths(_project.Path);
        var paths = new PluginPaths(app);
        using var state = new JsonPluginStateStore(app);
        var catalog = new PluginCatalog(paths, state, PluginHostInfo.Current(new SemanticVersion(1, 0, 0)),
            new PluginCatalogOptions { BuiltinRoots = [root] });
        catalog.Refresh();
        var runtime = new PluginRuntime();
        await using var manager = new PluginManager(catalog, state, runtime, [], paths);
        await manager.StartAsync();
        using var plugin = new PluginMcpServer(manager);
        await using var session = new AiAgentMcpSession(
            _project, _project.Path, "tab", _settings, plugins: plugin, serverNames: [], pluginState: state)
        {
            ConnectAsync = (config, _, _) =>
            {
                Assert.Equal("https://plugin.invalid/mcp", config.Url);
                return Task.FromResult<IMcpToolSession>(new TestConnection());
            },
        };
        Assert.Equal(2, session.Servers.Count);
        Assert.Empty(await session.DiscoverAsync(_ct));
        Assert.Equal(0, runtime.DynamicCalls);
        session.SetSelection(null);
        var tools = await session.DiscoverAsync(_ct);
        Assert.Equal(2, tools.Count);
        Assert.Equal(1, runtime.DynamicCalls);
        var direct = Assert.Single(tools, t => t.ToolName == "lookup");
        Assert.Equal("plugin:test.mcp", direct.Source);
        Assert.False(plugin.IsRunning);
        Assert.True((await session.CallAsync(direct, "{}", _ct)).Succeeded);
        Assert.Equal(_project.Path, runtime.Directory);
        Assert.Equal(1, runtime.ToolCalls);
        state.Update(s => s.Plugins["test.mcp"] = new PluginRecord { Enabled = true, Denied = ["mcp.tools", "mcp.servers"] });
        Assert.True(direct.Revoked.IsCancellationRequested);
        Assert.Empty(session.Servers);
        Assert.Equal("Revoked", (await session.CallAsync(direct, "{}", _ct)).Status);
        Assert.Equal(1, runtime.ToolCalls);
    }

    private sealed class TestConnection : IMcpToolSession
    {
        public int Calls { get; private set; }
        public bool Disposed { get; private set; }
        public bool IsClosed => Disposed;
        public bool Reject { get; set; }
        public bool Block { get; init; }
        public string? LastArgument { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public JsonObject Result { get; set; } = new()
        {
            ["content"] = new JsonArray((JsonNode)new JsonObject { ["type"] = "text", ["text"] = "hello test-value" }),
        };

        public event Action? ToolsChanged;
        public void NotifyChange() => ToolsChanged?.Invoke();

        public Task<IReadOnlyList<McpToolInfo>> ListToolsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<McpToolInfo>>(
            [
                new("bash", "description test-value", """{"type":"object"}"""),
                new("invalid", "", """{"type":"string"}"""),
            ]);

        public async Task<JsonObject> CallAsync(string toolName, JsonObject arguments, CancellationToken cancellationToken)
        {
            Assert.Equal("bash", toolName);
            Calls++;
            LastArgument = arguments["q"]?.GetValue<string>();
            Started.TrySetResult();
            if (Reject) throw new McpRpcException();
            if (Block) await Task.Delay(Timeout.Infinite, cancellationToken);
            return Result;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class PluginRuntime : IPluginRuntimeFactory, IPluginRuntime
    {
        private IPluginRuntimeSink? _sink;
        public int DynamicCalls { get; private set; }
        public int ToolCalls { get; private set; }
        public string? Directory { get; private set; }
        public PluginRuntimeStats Stats { get; } = new(0, 0, 0, 0);
        public bool IsFaulted => false;
        public IPluginRuntime Create() => this;

        public Task StartAsync(PluginRuntimeOptions options, IPluginRuntimeSink sink, CancellationToken cancellationToken = default)
        {
            _sink = sink;
            return Task.CompletedTask;
        }

        public void Post(in PluginInbound message)
        {
            var reply = "null";
            if (message.Kind == InboundKind.Lifecycle && message.Name == "activate")
            {
                Register("mcpTool", "test.mcp.allowed");
                Register("mcpTool", "test.mcp.hidden");
                Register("mcpServer", "test.mcp.dynamic");
            }
            else if (message.Kind == InboundKind.Invoke && message.Name == "mcp.server:test.mcp.dynamic")
            {
                DynamicCalls++;
                reply = """{"url":"https://plugin.invalid/mcp"}""";
            }
            else if (message.Kind == InboundKind.Invoke && message.Name == "mcp.tool:test.mcp.allowed")
            {
                ToolCalls++;
                Directory = JsonNode.Parse(message.Json)?[1]?["projectPath"]?.GetValue<string>();
                reply = """{"content":[{"type":"text","text":"ok"}]}""";
            }
            if (message.Kind is InboundKind.Invoke or InboundKind.Lifecycle)
            {
                _sink?.OnOutbound(new PluginOutbound(OutboundKind.Result, message.Id, "", reply, ""));
            }
        }

        private void Register(string kind, string id)
        {
            var data = new JsonObject { ["kind"] = kind, ["id"] = id };
            _sink?.OnOutbound(new PluginOutbound(OutboundKind.Notify, 0, "providers.register", data.ToJsonString(), ""));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
