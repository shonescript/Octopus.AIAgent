using Octopus.FreeHand;

namespace Octopus.AiAgent;

public sealed record AiAgentDefinition
{
    public static AiAgentDefinition Default { get; } = new();

    public string Id { get; init; } = "aiagent";
    public string DisplayName { get; init; } = "AIAgent";
    public string Instructions { get; init; } = "You are AIAgent, a general-purpose assistant running in Octopus.";
    public string? PreferredModel { get; init; }

    // Null inherits available capabilities. An empty set deliberately removes them all.
    public IReadOnlySet<string>? AllowedTools { get; init; }
    public IReadOnlySet<string>? AllowedContextSources { get; init; }
    public int InstructionBudget { get; init; } = 131_072;

    public bool AllowsTool(string name) => AllowedTools?.Contains(name) ?? true;
    public bool AllowsContext(string source) => AllowedContextSources?.Contains(source) ?? true;
}

// Providers receive the immutable binding without provider headers or credentials.
public sealed record AiAgentBinding(string DefinitionId, string SessionId, Guid TurnId, string? WorkingDirectory);

public sealed record AiAgentContext(string Content, string Scope, string Version, bool Required = false);

public interface IAiAgentContextProvider
{
    string Source { get; }
    ValueTask<AiAgentContext?> GetContextAsync(AiAgentBinding binding, CancellationToken cancellationToken);
}

// Capture a specific implementation for this turn. A source must revoke it when its version or authorization changes.
public sealed record AiAgentToolRegistration(
    AgentTool Declaration, string Version, CancellationToken Revoked,
    Func<AgentToolRequest, CancellationToken, Task<string>> ExecuteAsync);

public interface IAiAgentToolSource
{
    string Source { get; }
    ValueTask<IReadOnlyList<AiAgentToolRegistration>> GetToolsAsync(AiAgentBinding binding, CancellationToken cancellationToken);
}

public interface IAiAgentTurnHost : IFreeHandTurnHost
{
    // Only the host can approve and execute the registration. The SDK receives a declaration without a delegate.
    Task<string> InvokeRegisteredToolAsync(AgentToolRequest request, AiAgentToolRegistration registration, CancellationToken cancellationToken);

    // Hosts with an exclusive tool gate can provide a separate gate for the child's individually authorized operations.
    Task<string> InvokeSubagentAsync(AgentToolRequest request,
        Func<IAiAgentTurnHost, CancellationToken, Task<string>> runAsync, CancellationToken cancellationToken) =>
        InvokeRegisteredToolAsync(request, new(request.Tool, "v1", default, (_, ct) => runAsync(this, ct)), cancellationToken);
}
