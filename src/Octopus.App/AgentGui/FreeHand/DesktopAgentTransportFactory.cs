using Octopus.Acp.Process;
using Octopus.App.AgentGui.Live;
using Octopus.App.Services;

namespace Octopus.App.AgentGui.FreeHand;

internal sealed record FreeHandBinding(string ProjectId, string? WorkspaceId, string ItemId);

internal sealed class DesktopAgentTransportFactory(
    AwAcpAgentTransportFactory external,
    FreeHandSessionFactory freeHand) : IAwAgentTransportFactory
{
    public IAwAgentTransport Create(string agentId) =>
        FreeHandDefinition.IsFreeHand(agentId)
            ? new AwAcpAgentTransport(freeHand.CreateAsync)
            : external.Create(agentId);
}

internal sealed class FreeHandSessionFactory(IProjectService projects, FreeHandBackendResolver resolver)
{
    internal static AcpSessionCallbacks Callbacks { get; } = new()
    {
        EnableFormElicitation = false,
        EnableUrlElicitation = false,
        EnablePromptSuggestions = false,
        EnableTerminalAuth = false,
    };

    internal Task<IAcpSession> CreateAsync(
        AwAgentTransportStartRequest request,
        AcpSessionCallbacks callbacks,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var binding = request.FreeHand;
        var agentId = request.AgentId;
        var directory = request.WorkingDirectory;
        void ValidateBinding() => resolver.ValidateBinding(projects, binding, agentId, directory);
        ValidateBinding();
        // The transport subscribes to the session before starting it.
        return Task.FromResult<IAcpSession>(new FreeHandSession(ValidateBinding, TimeProvider.System));
    }
}
