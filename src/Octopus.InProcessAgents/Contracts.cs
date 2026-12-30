using System.Collections.Immutable;
using System.Text.Json;
using Octopus.InProcessAgents;

// Preserve the public contract consumed by existing FreeHand hosts during the shared-library extraction.
namespace Octopus.FreeHand;

public enum FreeHandProtocol
{
    ChatCompletions,
    Responses,
    AnthropicMessages,
}

public sealed record FreeHandTurn(
    string SessionId, Guid TurnId, string Model, string WirePrompt, IReadOnlyList<string> SelectedPaths, bool BashAvailable = true)
{
    public FreeHandProtocol Protocol { get; init; }
    public bool UseBearerToken { get; init; }
    public IReadOnlyDictionary<string, string>? Headers { get; init; }
    public string? WorkingDirectory { get; init; }
    public string? ContextDirectory { get; init; }
    public bool RequireExistingContext { get; init; }
    public Action? OnAccepted { get; init; }
    public Action? OnInvalidContextEdit { get; init; }
    public Action<string>? OnContextOmitted { get; init; }
    public Func<string, string>? SanitizeToolText { get; init; }
    public bool SimulateBash { get; init; }
    public ImmutableHashSet<string> LocalTools { get; init; } = [];

    // Preserve the Office switch for hosts that predate the built-in tool picker.
    public bool OfficeAvailable
    {
        get => LocalTools.Contains(OfficeTool.Name);
        init => LocalTools = value ? LocalTools.Add(OfficeTool.Name) : LocalTools.Remove(OfficeTool.Name);
    }

    public string? AdditionalInstructions { get; init; }
    public IReadOnlyList<AgentTool> Tools { get; init; } = [];
    public Func<IReadOnlyList<AgentMessage>, string?>? TaskMemory { get; init; }
}

public sealed record AgentTool(string Name, string Description, JsonElement Schema, string Source)
{
    internal static bool ValidName(string? name) => name is { Length: > 0 and <= 64 } && name != "bash"
        && name.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
}

public sealed record AgentToolRequest(Guid TurnId, string CallId, AgentTool Tool, JsonElement Arguments);

public sealed record AgentMessage(string Role, string Content);

public sealed record BashRequest(
    Guid TurnId, string CallId, string Command, string Description, int TimeoutSeconds, bool Background);

public enum BashStatus
{
    Completed,
    Failed,
    Denied,
    TimedOut,
    BackgroundStarted,
    Stopped,
}

public sealed record BashResult(BashStatus Status, int? ExitCode, string Output, bool Truncated, string? JobId = null);

public sealed record TurnUsage(long Input, long Output, long CachedInput);

public interface IFreeHandTurnHost
{
    ValueTask WriteTextAsync(string messageId, string delta, CancellationToken cancellationToken);
    Task<BashResult> InvokeBashAsync(BashRequest request, CancellationToken cancellationToken);
    Task<string> InvokeToolAsync(AgentToolRequest request, CancellationToken cancellationToken) =>
        Task.FromResult("Denied: no tool handler is available.");
}

public interface IFreeHandLoop
{
    Task<TurnUsage> RunAsync(
        string endpoint, string? apiKey, FreeHandTurn turn, IFreeHandTurnHost host, CancellationToken cancellationToken);
}
