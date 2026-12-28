using Octopus.Acp.Process;
using Octopus.AiAgent;
using Octopus.App.AgentGui.AiAgent;
using Octopus.App.AgentGui.Live;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.FreeHand;
using Octopus.FreeHand.Sessions;
using Octopus.FreeHand.Shell;
using Octopus.Platform;

namespace Octopus.App.AgentGui.InProcess;

internal sealed record InProcessBinding(string ProjectId, string? WorkspaceId, string ItemId, string AgentId = InProcessAgent.FreeHandId)
{
    internal Func<IReadOnlyList<string>?, AiAgentSessionServices>? CreateServices { get; set; }
    internal Action<string?, IReadOnlyList<string>?>? RestoreSelection { get; set; }
    internal IReadOnlyList<string>? McpServers { get; set; }
    internal string? SelectionSessionId { get; set; }
    internal string? PendingMcpSessionId { get; set; }
    internal object SelectionGate { get; } = new();
    internal string? DefinitionId { get; set; }
    internal string? BackendRef { get; init; }
    internal InProcessApprovalBridge Approval { get; } = new();
    internal Action<bool>? BashAvailabilityChanged { get; set; }
    internal Action<FreeHandEvent, string?>? JobChanged { get; set; }
    internal Action? ContextDamaged { get; set; }
    internal string? EndpointId { get; set; }
}

internal sealed class DesktopAgentTransportFactory(
    AwAcpAgentTransportFactory external,
    InProcessSessionFactory inProcess) : IAwAgentTransportFactory
{
    public IAwAgentTransport Create(string agentId) =>
        InProcessAgent.IsBuiltIn(agentId)
            ? new AwAcpAgentTransport(inProcess.CreateAsync)
            : external.Create(agentId);
}

internal sealed class InProcessSessionFactory(
    IProjectService projects, InProcessBackendResolver resolver, IAppPaths paths, IBashLocator? locator = null, IFreeHandShell? shell = null,
    AiAgentLoop? aiAgent = null)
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
        var binding = request.InProcess ?? throw InvalidBinding();
        var agentId = request.AgentId;
        var directory = request.WorkingDirectory;
        var ai = InProcessAgent.IsAiAgent(agentId) ? aiAgent ?? new AiAgentLoop() : null;
        if (ai is not null && (binding.DefinitionId ?? AiAgentDefinition.Default.Id) != ai.Definition.Id) throw InvalidBinding();
        InProcessBackend ResolveModel(string? modelId)
        {
            var policy = resolver.ValidateBinding(projects, binding, agentId, directory);
            return resolver.Resolve(binding.BackendRef, modelId, binding.AgentId, policy);
        }

        var backend = ResolveModel(request.InitialModelId);
        if (binding.EndpointId is { } expected && expected != backend.EndpointId) throw InvalidBinding();
        string projectDirectory;
        try
        {
            projectDirectory = FreeHandSessionStore.ProjectDirectory(paths.DataDirectory, binding.ProjectId, binding.AgentId);
        }
        catch (InvalidDataException)
        {
            throw InvalidBinding();
        }
        // The transport subscribes to the session before starting it.
        return Task.FromResult<IAcpSession>(
            new InProcessSession(backend, directory, projectDirectory, ResolveModel, resolver.ReadSecretAsync,
                ai is not null ? ai : new FreeHandLoop(),
                binding, locator, shell));
    }

    private static InvalidOperationException InvalidBinding() => new(AppLangResources.Get(AppLangResourceKind.FreeHandInvalidBinding));
}
