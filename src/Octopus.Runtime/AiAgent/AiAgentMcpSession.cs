using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Agents.Mcp;
using Octopus.App.Plugins;
using Octopus.Core.Mcp;
using Octopus.Plugins.Runtime;

namespace Octopus.Runtime.AiAgent;

/// <summary>Owns just the MCP resources of one local conversation. The caller approves a discovered tool before calling it.</summary>
public sealed partial class AiAgentMcpSession : IAsyncDisposable
{
    private readonly SemaphoreSlim _operation = new(1, 1);
    private readonly SemaphoreSlim _discoveryLimit = new(4, 4);

    internal Func<McpServerRecord, string, CancellationToken, Task<IMcpToolSession>> ConnectAsync { get; init; } = McpToolSession.ConnectAsync;
    internal TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(30);

    private sealed class Binding(Plan plan)
    {
        internal Plan Plan { get; } = plan;
        internal AiAgentMcpServer State { get; set; } = plan.Server;
        internal McpServerRecord? Config { get; set; } = plan.Config;
        internal CancellationTokenSource Lifetime { get; } = new();
        internal IMcpToolSession? Session { get; set; }
        internal List<AiAgentMcpTool> Tools { get; set; } = [];
        internal List<ScopedMcpTool> PluginTools { get; set; } = [];
        internal long? PluginVersion { get; set; }
        internal int Activation { get; set; }
    }

    public async Task<IReadOnlyList<AiAgentMcpTool>> DiscoverAsync(CancellationToken cancellationToken)
    {
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            List<Binding> selected = [];
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                Refresh();
                foreach (var plan in _plans.Where(p => p.Server.Selected))
                {
                    if (!_bindings.TryGetValue(plan.Server.Name, out var binding) || binding.State.State == "failed")
                    {
                        if (binding is not null) Retire(binding);
                        binding = new(plan);
                        _bindings.Add(plan.Server.Name, binding);
                    }
                    binding.State = plan.Server with { State = "connecting" };
                    selected.Add(binding);
                }
            }
            Changed?.Invoke();
            await Task.WhenAll(selected.Select(b => DiscoverServerAsync(b, cancellationToken))).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                return selected.Where(b => !b.Lifetime.IsCancellationRequested && b.State.State == "loaded")
                    .SelectMany(b => b.Tools)
                    .GroupBy(t => t.Name, StringComparer.Ordinal).Where(g => g.Count() == 1).Select(g => g.Single()).ToList();
            }
        }
        finally
        {
            _operation.Release();
        }
    }

    private async Task DiscoverServerAsync(Binding binding, CancellationToken cancellationToken)
    {
        await _discoveryLimit.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, binding.Lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        try
        {
            ct.ThrowIfCancellationRequested();
            var plugin = binding.Plan.Plugin;
            IReadOnlyList<McpToolInfo> infos;
            if (plugin is { Server: null })
            {
                if (_plugins is null || !await _plugins.ActivateScopedAsync(plugin, AgentId, _directory, ct).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("Plugin unavailable.");
                }
                binding.PluginTools = _plugins.ScopedTools(plugin, AgentId, _directory).ToList();
                infos = binding.PluginTools.Select(t => t.Info).ToList();
            }
            else
            {
                var config = await ResolveConfigAsync(binding, ct).ConfigureAwait(false);
                if (binding.Session is not null && !SameConfig(config, binding.Config))
                {
                    await binding.Session.DisposeAsync().ConfigureAwait(false);
                    binding.Session = null;
                }
                binding.Config = config;
                if (binding.Session is null)
                {
                    binding.Session = await ConnectAsync(config, _directory, ct).ConfigureAwait(false);
                    binding.Session.ToolsChanged += () =>
                    {
                        if (binding.Session?.IsClosed == true) Fail(binding, "Disconnected");
                        else Invalidate(binding);
                    };
                }
                infos = await binding.Session.ListToolsAsync(ct).ConfigureAwait(false);
            }

            if (plugin is not null)
            {
                binding.Activation = plugin.Host.ActivationVersion;
                if (plugin.Server is { Dynamic: true } external)
                {
                    binding.PluginVersion = plugin.Host.GetProviderRegistrationVersion("mcpServer", external.Id);
                }
            }

            var tools = infos.GroupBy(i => i.Name, StringComparer.Ordinal).Where(g => g.Count() == 1)
                .Select(g => Describe(binding, g.Single())).OfType<AiAgentMcpTool>().ToList();
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                binding.Tools = tools;
                binding.State = binding.Plan.Server with
                {
                    State = "loaded",
                    ToolCount = tools.Count,
                    Transport = binding.Config?.Transport ?? "plugin",
                };
            }
            Changed?.Invoke();
        }
        catch (Exception ex) when (IsServiceError(ex))
        {
            if (binding.Lifetime.IsCancellationRequested) return;
            Fail(binding, ex is OperationCanceledException or TimeoutException ? "Timeout" : "Unavailable");
        }
        finally
        {
            _discoveryLimit.Release();
        }
    }

    private async Task<McpServerRecord> ResolveConfigAsync(Binding binding, CancellationToken cancellationToken)
    {
        if (binding.Plan.Config is { } template && (template.IsTeamSourced || template.IsTeamCloudSourced) && _team is not null)
        {
            // Team placeholder expansion can access the OS keychain. Keep that work off the launcher and history paths.
            var resolved = await Task.Run(() => _team.ResolveEffectiveMcpServers(_project, _directory), cancellationToken).ConfigureAwait(false);
            var record = resolved.FirstOrDefault(r => r.Origin == template.Origin && r.Id == template.Id && Normalize(r.Name) == template.Name);
            if (record is null || record.Env.Count != template.Env.Count || record.Headers.Count != template.Headers.Count)
            {
                throw new InvalidDataException("Missing MCP configuration.");
            }
            var ready = record.Clone();
            ready.Enabled = true;
            ready.Name = template.Name;
            return ready;
        }
        if (binding.Plan.Config is { } config) return config;
        if (binding.Plan.Plugin is { } plugin && _plugins is not null)
        {
            var result = await _plugins.ResolveScopedServerAsync(plugin, AgentId, _directory, _itemId, cancellationToken).ConfigureAwait(false);
            if (result is { Enabled: true } && Normalize(result.Name) == binding.Plan.Server.Name)
            {
                return ConvertConfig(result, binding.Plan.Server.Name);
            }
        }
        throw new InvalidDataException("Invalid MCP server.");
    }

    private bool PluginStillCurrent(Binding binding)
    {
        if (binding.Plan.Plugin is not { } p) return true;
        if (_plugins is null || !_plugins.ScopedHosts(AgentId, _directory).Contains(p)) return false;
        if (p.Server is { Dynamic: false }) return true;
        if (binding.Activation != p.Host.ActivationVersion) return false;
        return p.Server is { } server
            ? binding.PluginVersion is not null && binding.PluginVersion == p.Host.GetProviderRegistrationVersion("mcpServer", server.Id)
            : _plugins.ScopedTools(p, AgentId, _directory).SequenceEqual(binding.PluginTools);
    }

    public async Task<AiAgentMcpResult> CallAsync(AiAgentMcpTool tool, string argumentsJson, CancellationToken cancellationToken)
    {
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Binding binding;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                Refresh();
                if (!_bindings.TryGetValue(tool.ServerName, out var current) || !Current(current, tool)) return Revoked;
                binding = current;
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, tool.Revoked);
            deadline.CancelAfter(CallTimeout);
            var ct = deadline.Token;
            var dispatched = false;
            try
            {
                if (argumentsJson.Length > 1_048_576 || JsonNode.Parse(argumentsJson) is not JsonObject arguments)
                {
                    return InvalidArguments;
                }
                if ((binding.Plan.Plugin?.Server is { Dynamic: true } || binding.Config is { IsTeamSourced: true } or { IsTeamCloudSourced: true })
                    && !SameConfig(binding.Config, await ResolveConfigAsync(binding, ct).ConfigureAwait(false)))
                {
                    Invalidate(binding);
                    return Revoked;
                }

                Task<JsonObject> pending;
                lock (_gate)
                {
                    // A permission approved for one declaration must not authorize a new registration or endpoint.
                    if (!Current(binding, tool)) return Revoked;
                    ct.ThrowIfCancellationRequested();
                    if (binding.Session is { } session)
                    {
                        pending = session.CallAsync(tool.ToolName, arguments, ct);
                    }
                    else if (_plugins is not null && binding.Plan.Plugin is { Server: null } plugin)
                    {
                        var registration = binding.PluginTools.Single(t => t.Info.Name == tool.ToolName);
                        pending = _plugins.InvokeScopedAsync(plugin, registration, AgentId, _directory, _project, _itemId, arguments, ct);
                    }
                    else
                    {
                        return Revoked;
                    }
                    dispatched = true;
                }
                var result = await pending.ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return SanitizeResult(result, binding.Config);
            }
            catch (McpRpcException)
            {
                return new(false, "ProtocolError", "MCP rejected the request.");
            }
            catch (JsonException) when (!dispatched)
            {
                return InvalidArguments;
            }
            catch (Exception ex) when (IsServiceError(ex))
            {
                // The approval UI may have linked its cancellation token to Revoked. Retiring this binding must not
                // turn a timeout or a transport failure into an apparent user cancellation.
                var cancelled = cancellationToken.IsCancellationRequested && !tool.Revoked.IsCancellationRequested;
                var timeout = ex is TimeoutException || (ex is OperationCanceledException && !tool.Revoked.IsCancellationRequested);
                Fail(binding, timeout ? "Timeout" : "Unavailable");
                if (cancelled) throw new OperationCanceledException(cancellationToken);
                if (!dispatched) return Revoked;
                return new(false, timeout ? "Timeout" : "Unknown", "MCP outcome unknown. Do not repeat the operation automatically.");
            }
        }
        finally
        {
            _operation.Release();
        }
    }

    private static readonly AiAgentMcpResult Revoked = new(false, "Revoked", "MCP tool no longer available.");
    private static readonly AiAgentMcpResult InvalidArguments = new(false, "InvalidArguments", "Invalid MCP arguments.");

    private bool Current(Binding binding, AiAgentMcpTool tool) =>
        !tool.Revoked.IsCancellationRequested && binding.State.State == "loaded"
        && binding.Tools.Any(candidate => ReferenceEquals(candidate, tool)) && PluginStillCurrent(binding);

    private static bool IsServiceError(Exception ex) =>
        ex is IOException or HttpRequestException or InvalidOperationException or InvalidDataException or JsonException or McpRpcException
            or OperationCanceledException or TimeoutException or PluginInvokeException or FormatException or ArgumentException
            or NotSupportedException or UnauthorizedAccessException or System.ComponentModel.Win32Exception;

    private void Invalidate(Binding binding)
    {
        lock (_gate)
        {
            if (binding.Lifetime.IsCancellationRequested) return;
            Retire(binding);
        }
        Changed?.Invoke();
    }

    private void Fail(Binding binding, string error)
    {
        lock (_gate)
        {
            if (binding.Lifetime.IsCancellationRequested) return;
            Retire(binding);
            var plan = binding.Plan;
            _bindings.Add(plan.Server.Name, new Binding(plan) { State = plan.Server with { State = "failed", Error = error } });
        }
        Changed?.Invoke();
    }

    private void Retire(Binding binding)
    {
        _bindings.Remove(binding.Plan.Server.Name);
        // Cancel waiting approvals immediately. Release pipes only after an in-flight operation has unwound.
        var cancelled = binding.Lifetime.CancelAsync();
        _closing.RemoveAll(t => t.IsCompletedSuccessfully);
        _closing.Add(CloseAsync(binding, cancelled));
    }

    private async Task CloseAsync(Binding binding, Task cancelled)
    {
        await cancelled.ConfigureAwait(false);
        await _operation.WaitAsync().ConfigureAwait(false);
        _operation.Release();
        if (binding.Session is not null) await binding.Session.DisposeAsync().ConfigureAwait(false);
        binding.Lifetime.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Task closing;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _settings.Changed -= OnConfigurationChanged;
            _team?.Changed -= OnConfigurationChanged;
            _pluginState?.Changed -= OnConfigurationChanged;
            _plugins?.ScopedHostsChanged -= OnHostChanged;
            foreach (var binding in _bindings.Values.ToArray()) Retire(binding);
            _plans.Clear();
            closing = Task.WhenAll(_closing);
        }
        await closing.ConfigureAwait(false);
        await _operation.WaitAsync().ConfigureAwait(false);
        _operation.Release();
        _operation.Dispose();
        _discoveryLimit.Dispose();
    }
}
