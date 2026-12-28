namespace Octopus.FreeHand;

public enum FreeHandProtocol
{
    ChatCompletions,
    Responses,
}

public sealed record FreeHandTurn(
    string SessionId, Guid TurnId, string Model, string WirePrompt, IReadOnlyList<string> SelectedPaths, bool BashAvailable = true)
{
    public FreeHandProtocol Protocol { get; init; }
    public IReadOnlyDictionary<string, string>? Headers { get; init; }
    public string? WorkingDirectory { get; init; }
    public string? ContextDirectory { get; init; }
    public bool RequireExistingContext { get; init; }
    public Action? OnAccepted { get; init; }
    public Action? OnInvalidContextEdit { get; init; }
    public Func<string, string>? SanitizeToolText { get; init; }
    public bool SimulateBash { get; init; }
}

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
}

public interface IFreeHandLoop
{
    Task<TurnUsage> RunAsync(
        string endpoint, string? apiKey, FreeHandTurn turn, IFreeHandTurnHost host, CancellationToken cancellationToken);
}
