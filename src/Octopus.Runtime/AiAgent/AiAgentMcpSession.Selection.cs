using Octopus.Agents.Mcp;
using Octopus.App.Plugins;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Mcp;
using Octopus.Core.Projects;
using Octopus.Plugins.Runtime;
using Octopus.Storage;

namespace Octopus.Runtime.AiAgent;

public sealed record AiAgentMcpServer(
    string Name, string Transport, string Source, string State, bool Selected, int ToolCount = 0, string? Error = null);

public sealed record AiAgentMcpTool(
    string Name, string ServerName, string ToolName, string Source, string Target, string Description,
    string InputSchemaJson, string Version, CancellationToken Revoked);

public sealed record AiAgentMcpResult(bool Succeeded, string Status, string Text);

public sealed partial class AiAgentMcpSession
{
    private const string AgentId = "aiagent";
    private readonly Project _project;
    private readonly string _directory;
    private readonly string _itemId;
    private readonly ISettingsStore _settings;
    private readonly ITeamConfigService? _team;
    private readonly PluginMcpServer? _plugins;
    private readonly IPluginStateStore? _pluginState;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Binding> _bindings = new(StringComparer.Ordinal);
    private readonly List<Task> _closing = [];
    private IReadOnlyList<string>? _names;
    private List<Plan> _plans = [];
    private bool _disposed;

    private sealed record Plan(AiAgentMcpServer Server, McpServerRecord? Config, ScopedMcpHost? Plugin);

    public AiAgentMcpSession(Project project, string workingDirectory, string itemId, ISettingsStore settings,
        ITeamConfigService? team = null, PluginMcpServer? plugins = null, IReadOnlyList<string>? serverNames = null,
        IPluginStateStore? pluginState = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        if (!Path.IsPathFullyQualified(workingDirectory)) throw new ArgumentException("Expected an absolute directory.", nameof(workingDirectory));

        _project = project;
        _directory = workingDirectory;
        _itemId = itemId;
        _settings = settings;
        _team = team;
        _plugins = plugins;
        _pluginState = pluginState;
        _names = serverNames?.ToArray();
        _plans = Resolve(project, workingDirectory, settings, team, plugins, _names);
        _settings.Changed += OnConfigurationChanged;
        _team?.Changed += OnConfigurationChanged;
        _pluginState?.Changed += OnConfigurationChanged;
        _plugins?.ScopedHostsChanged += OnHostChanged;
    }

    public event Action? Changed;

    // Used by the launcher and by history views. This path never starts a server or activates a plugin.
    public static IReadOnlyList<AiAgentMcpServer> Candidates(Project project, string workingDirectory, ISettingsStore settings,
        ITeamConfigService? team = null, PluginMcpServer? plugins = null, IReadOnlyList<string>? serverNames = null) =>
        Resolve(project, workingDirectory, settings, team, plugins, serverNames).Select(p => p.Server).ToList();

    public IReadOnlyList<AiAgentMcpServer> Servers
    {
        get
        {
            lock (_gate)
            {
                return _plans.Select(p => _bindings.TryGetValue(p.Server.Name, out var binding) ? binding.State : p.Server).ToList();
            }
        }
    }

    public void SetSelection(IReadOnlyList<string>? serverNames)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _names = serverNames?.ToArray();
            Refresh();
        }
        Changed?.Invoke();
    }

    private void OnConfigurationChanged(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            if (_disposed || !Refresh()) return;
        }
        Changed?.Invoke();
    }

    private void OnHostChanged(object? sender, PluginHost host)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var changed = Refresh();
            foreach (var binding in _bindings.Values.Where(b => b.Plan.Plugin?.Host == host && b.State.State == "loaded").ToArray())
            {
                if (!PluginStillCurrent(binding))
                {
                    Retire(binding);
                    changed = true;
                }
            }
            if (!changed) return;
        }
        Changed?.Invoke();
    }

    private bool Refresh()
    {
        var plans = Resolve(_project, _directory, _settings, _team, _plugins, _names);
        var changed = !_plans.Select(p => p.Server).SequenceEqual(plans.Select(p => p.Server));
        _plans = plans;
        foreach (var binding in _bindings.Values.ToArray())
        {
            if (!_plans.Any(p => p.Server == binding.Plan.Server && p.Plugin == binding.Plan.Plugin && SameConfig(p.Config, binding.Plan.Config)))
            {
                Retire(binding);
                changed = true;
            }
        }
        return changed;
    }

    private static bool SameConfig(McpServerRecord? first, McpServerRecord? second) =>
        ReferenceEquals(first, second) || (first is not null && second is not null
            && first.Id == second.Id && first.Transport == second.Transport && first.Command == second.Command && first.Url == second.Url
            && first.Args.SequenceEqual(second.Args) && SameMap(first.Env, second.Env) && SameMap(first.Headers, second.Headers));

    private static bool SameMap(Dictionary<string, string> first, Dictionary<string, string> second) =>
        first.Count == second.Count && first.All(pair => second.TryGetValue(pair.Key, out var value) && value == pair.Value);

    private static List<Plan> Resolve(Project project, string directory, ISettingsStore settings,
        ITeamConfigService? team, PluginMcpServer? plugins, IReadOnlyList<string>? names)
    {
        var plans = new List<Plan>();
        if (!ProjectLocation.IsOnThisComputer(project)) return plans;
        var agents = settings.Current.Agents;
        var records = team?.ResolveEffectiveMcpServers(project, directory, resolvePlaceholders: false) ?? agents.McpServers;
        var blocked = (team?.ResolveEnforcedPolicy(project)?.BlockedMcpNames ?? [])
            .Where(n => !string.IsNullOrWhiteSpace(n)).Select(Normalize).ToHashSet(StringComparer.Ordinal);
        var selected = names?.Where(n => !string.IsNullOrWhiteSpace(n)).Select(Normalize).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var injector = new McpConfigInjector();
        var effective = injector.ResolveForAgent(records, AgentId, directory, names).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        var defaults = injector.ListSessionCandidates(records.Where(r => r.AppliesTo(AgentId, directory)), AgentId, directory)
            .ToDictionary(c => c.NormalizedName, StringComparer.Ordinal);
        foreach (var candidate in injector.ListSessionCandidates(records, AgentId, directory))
        {
            var name = candidate.NormalizedName;
            if (blocked.Contains(name) || !seen.Add(name)) continue;
            var record = (names is null && defaults.TryGetValue(name, out var active) ? active : candidate).Record.Clone();
            var source = record.IsTeamSourced ? "team" : record.IsTeamCloudSourced ? "team-cloud" :
                record.Scope == McpScopes.Project ? "project" : "user";
            record.Enabled = effective.Contains(name);
            record.Name = name;
            plans.Add(new(Summary(name, record.Transport, source, record.Enabled), record, null));
        }

        var legacy = McpConfigInjector.FilterLegacyAcpServers(agents.AcpMcpServers, names);
        var activeLegacy = legacy.Where(c => c.Enabled && !string.IsNullOrWhiteSpace(c.Name)).ToList();
        foreach (var config in activeLegacy.Concat(agents.AcpMcpServers))
        {
            if (string.IsNullOrWhiteSpace(config.Name)) continue;
            var name = Normalize(config.Name);
            if (blocked.Contains(name) || !seen.Add(name)) continue;
            var record = ConvertConfig(config, name);
            record.Enabled = activeLegacy.Contains(config);
            plans.Add(new(Summary(name, record.Transport, "legacy", record.Enabled), record, null));
        }

        if (plugins is null) return plans;
        foreach (var plugin in plugins.ScopedHosts(AgentId, directory))
        {
            var server = plugin.Server;
            var name = Normalize(server?.Name ?? $"{PluginMcpServer.ServerName}-{plugin.Host.Id}");
            if (blocked.Contains(name) || (server is null && blocked.Contains(PluginMcpServer.ServerName)) || !seen.Add(name)) continue;
            var enabled = selected is null || selected.Contains(name);
            plans.Add(new(Summary(name, server?.Transport ?? "plugin", $"plugin:{plugin.Host.Id}", enabled), null, plugin));
        }
        return plans;
    }

    private static string Normalize(string name) => BotCatalog.NormalizeMcpServerName(name);

    private static AiAgentMcpServer Summary(string name, string transport, string source, bool enabled) =>
        new(name, transport, source, enabled ? "selected" : "configured", enabled);

    private static McpServerRecord ConvertConfig(AcpMcpServerConfig config, string name) => new()
    {
        Id = name,
        Name = name,
        Enabled = config.Enabled,
        Transport = config.Transport == "auto" ? (string.IsNullOrWhiteSpace(config.Command) ? "http" : "stdio") : config.Transport,
        Command = config.Command,
        Args = [.. config.Args],
        Env = new(config.Env, StringComparer.Ordinal),
        Url = config.Url,
        Headers = new(config.Headers, StringComparer.Ordinal),
    };
}
