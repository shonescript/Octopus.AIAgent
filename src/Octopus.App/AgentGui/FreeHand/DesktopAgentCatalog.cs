using Octopus.Agents;
using Octopus.Core.Agents;

namespace Octopus.App.AgentGui.FreeHand;

/// <summary>Only the desktop workbench sees in-process agents. Scanners and CLI integrations keep the shared catalog.</summary>
internal sealed class DesktopAgentCatalog : IAgentCatalog, IDisposable
{
    private readonly AgentDefinition? _freeHand;
    private volatile IReadOnlyList<AgentDefinition> _definitions = [];

    public DesktopAgentCatalog(IAgentCatalog catalog)
        : this(catalog, Environment.GetEnvironmentVariable("OCTOPUS_FREEHAND") != "0")
    {
    }

    internal DesktopAgentCatalog(IAgentCatalog catalog, bool enabled)
    {
        Inner = catalog;
        _freeHand = enabled ? FreeHandDefinition.Create() : null;
        Inner.Changed += OnCatalogChanged;
        Refresh();
    }

    internal IAgentCatalog Inner { get; }

    internal bool Enabled => _freeHand is not null;

    internal bool HasFreeHandConflict { get; private set; }

    public IReadOnlyList<AgentDefinition> Definitions => _definitions;

    public event EventHandler? Changed;

    public AgentDefinition? Find(string agentId) =>
        FreeHandDefinition.IsFreeHand(agentId) ? _freeHand : Inner.Find(agentId);

    public AgentDefinition? FindBuiltIn(string agentId) =>
        FreeHandDefinition.IsFreeHand(agentId) ? _freeHand : Inner.FindBuiltIn(agentId);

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
        var items = new List<AgentDefinition>(source.Count + 1);
        items.AddRange(source.Where(static def => !FreeHandDefinition.IsFreeHand(def.Id)));
        HasFreeHandConflict = items.Count != source.Count;
        if (_freeHand is not null)
        {
            items.Add(_freeHand);
        }

        _definitions = items.AsReadOnly();
    }
}
