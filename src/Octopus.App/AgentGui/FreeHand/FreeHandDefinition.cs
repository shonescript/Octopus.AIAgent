using Octopus.Core.Agents;

namespace Octopus.App.AgentGui.FreeHand;

internal static class FreeHandDefinition
{
    internal const string Id = "freehand";
    internal const string PreviewBackend = "freehand:preview";

    internal static bool IsFreeHand(string? agentId) =>
        string.Equals(agentId?.Trim(), Id, StringComparison.OrdinalIgnoreCase);

    internal static AgentDefinition Create() => new()
    {
        Id = Id,
        Name = "FreeHand",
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
        ProviderSupport = new() { Protocols = ["openaiChat"] },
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
