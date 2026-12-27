namespace Octopus.FreeHand;

public sealed record FreeHandTurn(
    string SessionId, Guid TurnId, string Model, string WirePrompt, IReadOnlyList<string> SelectedPaths, bool BashAvailable = true);

public sealed record BashRequest(
    Guid TurnId, string CallId, string Command, string Description, int TimeoutSeconds, bool Background);

public enum BashStatus
{
    Completed,
    Failed,
    Denied,
    TimedOut,
    BackgroundStarted,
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
