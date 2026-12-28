using Octopus.Acp.Process;
using Octopus.App.AgentGui.Live;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.FreeHand;
using Octopus.FreeHand.Sessions;
using Octopus.FreeHand.Shell;
using Octopus.Platform;

namespace Octopus.App.AgentGui.FreeHand;

internal sealed record FreeHandBinding(string ProjectId, string? WorkspaceId, string ItemId)
{
    internal string? BackendRef { get; init; }
    internal FreeHandApprovalBridge Approval { get; } = new();
    internal Action<bool>? BashAvailabilityChanged { get; set; }
    internal Action<FreeHandEvent, string?>? JobChanged { get; set; }
    internal Action? ContextDamaged { get; set; }
    internal string? EndpointId { get; set; }
}

internal sealed class DesktopAgentTransportFactory(
    AwAcpAgentTransportFactory external,
    FreeHandSessionFactory freeHand) : IAwAgentTransportFactory
{
    public IAwAgentTransport Create(string agentId) =>
        FreeHandDefinition.IsFreeHand(agentId)
            ? new AwAcpAgentTransport(freeHand.CreateAsync)
            : external.Create(agentId);
}

internal sealed class FreeHandSessionFactory(
    IProjectService projects, FreeHandBackendResolver resolver, IAppPaths paths, IBashLocator? locator = null, IFreeHandShell? shell = null)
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
        var binding = request.FreeHand ?? throw InvalidBinding();
        var agentId = request.AgentId;
        var directory = request.WorkingDirectory;
        FreeHandBackend ResolveModel(string? modelId)
        {
            resolver.ValidateBinding(projects, binding, agentId, directory);
            return resolver.Resolve(binding.BackendRef, modelId);
        }

        var backend = ResolveModel(request.InitialModelId);
        if (binding.EndpointId is { } expected && expected != backend.EndpointId) throw InvalidBinding();
        string projectDirectory;
        try
        {
            projectDirectory = FreeHandSessionStore.ProjectDirectory(paths.DataDirectory, binding.ProjectId);
        }
        catch (InvalidDataException)
        {
            throw InvalidBinding();
        }
        // The transport subscribes to the session before starting it.
        return Task.FromResult<IAcpSession>(
            new FreeHandSession(backend, directory, projectDirectory, ResolveModel, resolver.ReadSecretAsync, new FreeHandLoop(),
                binding, locator, shell));
    }

    private static InvalidOperationException InvalidBinding() => new(AppLangResources.Get(AppLangResourceKind.FreeHandInvalidBinding));
}
