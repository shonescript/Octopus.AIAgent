using Octopus.Agents;
using Octopus.Core.Agents;

namespace Octopus.App.AgentGui.InProcess;

/// <summary>Only the desktop workbench sees in-process agents. Scanners and CLI integrations keep the shared catalog.</summary>
internal sealed class DesktopAgentCatalog : IAgentCatalog, IDisposable
{
    private readonly AgentDefinition? _freeHand;
    private readonly AgentDefinition? _aiAgent;
    private volatile IReadOnlyList<AgentDefinition> _definitions = [];

    public DesktopAgentCatalog(IAgentCatalog catalog)
        : this(catalog, Environment.GetEnvironmentVariable("OCTOPUS_FREEHAND") != "0",
            Environment.GetEnvironmentVariable("OCTOPUS_AIAGENT") != "0")
    {
    }

    internal DesktopAgentCatalog(IAgentCatalog catalog, bool enabled, bool aiAgentEnabled = true)
    {
        Inner = catalog;
        _freeHand = enabled ? InProcessAgent.Create(InProcessAgent.FreeHandId) : null;
        _aiAgent = aiAgentEnabled ? InProcessAgent.Create(InProcessAgent.AiAgentId) : null;
        Inner.Changed += OnCatalogChanged;
        Refresh();
    }

    internal IAgentCatalog Inner { get; }

    internal bool Enabled => _freeHand is not null;

    internal bool IsEnabled(string? agentId) => InProcessAgent.IsAiAgent(agentId)
        ? _aiAgent is not null : InProcessAgent.IsFreeHand(agentId) && Enabled;

    internal bool HasAiAgentConflict { get; private set; }

    internal bool HasFreeHandConflict { get; private set; }

    public IReadOnlyList<AgentDefinition> Definitions => _definitions;

    public event EventHandler? Changed;

    public AgentDefinition? Find(string agentId) =>
        InProcessAgent.IsAiAgent(agentId) ? _aiAgent : InProcessAgent.IsFreeHand(agentId) ? _freeHand : Inner.Find(agentId);

    public AgentDefinition? FindBuiltIn(string agentId) =>
        InProcessAgent.IsAiAgent(agentId) ? _aiAgent : InProcessAgent.IsFreeHand(agentId) ? _freeHand : Inner.FindBuiltIn(agentId);

    public void Reload() => Inner.Reload();

    public void Dispose() => Inner.Changed -= OnCatalogChanged;

    private void OnCatalogChanged(object? sender, EventArgs args)
    {
        Refresh();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Refresh()
    {
        // A user or plugin definition cannot turn a disabled desktop entry into a CLI launch.
        var source = Inner.Definitions;
        var items = new List<AgentDefinition>(source.Count + 2);
        items.AddRange(source.Where(static def => !InProcessAgent.IsBuiltIn(def.Id)));
        HasFreeHandConflict = source.Any(static def => InProcessAgent.IsFreeHand(def.Id));
        HasAiAgentConflict = source.Any(static def => InProcessAgent.IsAiAgent(def.Id));
        if (_freeHand is not null)
        {
            items.Add(_freeHand);
        }

        if (_aiAgent is not null) items.Add(_aiAgent);
        _definitions = items.AsReadOnly();
    }
}
