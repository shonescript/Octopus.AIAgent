using System.Text.Json.Nodes;
using Octopus.Core.Agents;
using Octopus.Core.Mcp;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Plugins.Runtime;

namespace Octopus.App.Plugins;

// A scoped session must never dispatch through the process-wide gateway's name-only lookup.
internal sealed record ScopedMcpHost(PluginHost Host, McpServerContribution? Server);
internal sealed record ScopedMcpTool(string Id, long Registration, McpToolInfo Info);

public sealed partial class PluginMcpServer
{
    internal event EventHandler<PluginHost> ScopedHostsChanged
    {
        add
        {
            _manager.HostChanged += value;
            _manager.RegistrationsChanged += value;
        }
        remove
        {
            _manager.HostChanged -= value;
            _manager.RegistrationsChanged -= value;
        }
    }

    internal IEnumerable<ScopedMcpHost> ScopedHosts(string agentId, string directory)
    {
        if (_disposed) yield break;
        foreach (var host in ActiveHosts().OrderBy(h => h.Id, StringComparer.Ordinal))
        {
            if (host.State == PluginHostState.Crashed) continue;
            if (host.Grants.Has("mcp.servers"))
            {
                foreach (var server in host.Manifest.Contributes.McpServers)
                {
                    if (Applies(server.Agents, server.When, agentId, directory)) yield return new(host, server);
                }
            }
            if (host.Grants.Has("mcp.tools") && host.Manifest.Contributes.McpTools.Any(t => Applies(t.Agents, t.When, agentId, directory)))
            {
                yield return new(host, null);
            }
        }
    }

    private static bool Applies(IReadOnlyList<string> agents, string? when, string agentId, string directory) =>
        (string.IsNullOrWhiteSpace(when) || when.Equals("any", StringComparison.OrdinalIgnoreCase)
            || when.Equals("hasProject", StringComparison.OrdinalIgnoreCase)) && MatchesTarget(agents, when, agentId, directory);

    internal async Task<AcpMcpServerConfig?> ResolveScopedServerAsync(
        ScopedMcpHost binding, string agentId, string directory, string itemId, CancellationToken cancellationToken)
    {
        if (binding.Server is not { } server || !ScopedHosts(agentId, directory).Contains(binding)) return null;
        if (!server.Dynamic) return ToAcpConfig(server);
        if (!await ActivateScopedAsync(binding, agentId, directory, cancellationToken).ConfigureAwait(false)) return null;
        var config = await ResolveDynamicServerAsync(binding.Host, server, agentId, directory, itemId, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return ScopedHosts(agentId, directory).Contains(binding) ? config : null;
    }

    internal async Task<bool> ActivateScopedAsync(ScopedMcpHost binding, string agentId, string directory, CancellationToken cancellationToken)
    {
        if (!ScopedHosts(agentId, directory).Contains(binding)) return false;
        var active = await _manager.EnsureActiveAsync(binding.Host.Id, waitForActivation: true, cancellationToken).ConfigureAwait(false);
        return ReferenceEquals(active, binding.Host) && ScopedHosts(agentId, directory).Contains(binding);
    }

    internal IEnumerable<ScopedMcpTool> ScopedTools(ScopedMcpHost binding, string agentId, string directory)
    {
        var host = binding.Host;
        if (binding.Server is not null || host.State != PluginHostState.Running || !ScopedHosts(agentId, directory).Contains(binding)) yield break;
        foreach (var tool in host.Manifest.Contributes.McpTools)
        {
            if (!Applies(tool.Agents, tool.When, agentId, directory) || host.GetProviderRegistrationVersion("mcpTool", tool.Id) is not { } version)
            {
                continue;
            }
            _toolMeta.TryGetValue((host.Id, tool.Id), out var meta);
            var name = NormalizeToolName(host.Id, tool, meta?.Name);
            var description = !string.IsNullOrWhiteSpace(meta?.Description)
                ? meta.Description
                : tool.Localized.Pick(_settings?.Current.Appearance.Language, "description") ?? tool.Description;
            var schema = meta?.InputSchema?.ToJsonString() ?? tool.InputSchemaJson ?? DefaultInputSchema().ToJsonString();
            yield return new(tool.Id, version, new(name, description, schema));
        }
    }

    internal async Task<JsonObject> InvokeScopedAsync(
        ScopedMcpHost binding, ScopedMcpTool tool, string agentId, string directory, Project project,
        string itemId, JsonObject arguments, CancellationToken cancellationToken)
    {
        if (!ScopedTools(binding, agentId, directory).Contains(tool)) throw new InvalidOperationException("MCP registration changed.");
        var caller = new JsonObject
        {
            ["itemId"] = itemId,
            ["projectId"] = project.Id,
            ["projectName"] = project.Name,
            ["projectPath"] = directory,
            ["agentId"] = agentId,
        };
        cancellationToken.ThrowIfCancellationRequested();
        var result = await binding.Host.InvokeAsync(
            $"mcp.tool:{tool.Id}", new JsonArray(arguments, caller), ToolCallTimeout, cancellationToken).ConfigureAwait(false);
        if (result.Length > 2 * 1024 * 1024) throw new InvalidDataException("MCP result too large.");
        return NormalizeMcpResult(result);
    }
}
