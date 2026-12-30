using Octopus.Core.Agents;

namespace Octopus.App.AgentGui.InProcess;

internal static class InProcessAgent
{
    internal const string FreeHandId = "freehand";
    internal const string AiAgentId = "aiagent";

    internal static IReadOnlyList<string> PreferredProtocols { get; } =
        [ProviderProtocolNames.OpenAIResponses, ProviderProtocolNames.OpenAIChat, ProviderProtocolNames.Anthropic];

    internal static bool IsBuiltIn(string? id) => IsFreeHand(id) || IsAiAgent(id);

    internal static bool IsAiAgent(string? id) =>
        string.Equals(id?.Trim(), AiAgentId, StringComparison.OrdinalIgnoreCase);

    internal static string CanonicalId(string? id) =>
        IsAiAgent(id) ? AiAgentId : IsFreeHand(id) ? FreeHandId : throw new ArgumentOutOfRangeException(nameof(id));

    internal static bool IsFreeHand(string? agentId) =>
        string.Equals(agentId?.Trim(), FreeHandId, StringComparison.OrdinalIgnoreCase);

    internal static AgentDefinition Create(string id) => new()
    {
        Id = CanonicalId(id),
        Name = IsAiAgent(id) ? "AIAgent" : "FreeHand",
        Detect = new() { VersionArgs = [] },
        Capabilities = new()
        {
            ExtraArgs = false,
            Model = new() { AllowCustom = true },
            Prompt = new(),
            Permission = new()
            {
                Default = PermissionModes.Default,
                Modes =
                {
                    [PermissionModes.Default] = new(),
                    [PermissionModes.Full] = new() { Danger = true },
                },
            },
        },
        ProviderSupport = new() { Protocols = [.. PreferredProtocols] },
        Acp = new()
        {
            Transport = "in-process",
            PermissionStrategy = AcpPermissionStrategy.ClientApproval,
            PermissionModes = new(StringComparer.Ordinal)
            {
                [PermissionModes.Default] = PermissionModes.Default,
                [PermissionModes.Full] = PermissionModes.Full,
            },
        },
    };
}
