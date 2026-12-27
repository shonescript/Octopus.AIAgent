using Octopus.Acp.Process;
using Octopus.App.AgentGui.Live;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.FreeHand;
using Octopus.Platform;

namespace Octopus.App.AgentGui.FreeHand;

internal sealed record FreeHandBinding(string ProjectId, string? WorkspaceId, string ItemId)
{
    internal string? BackendRef { get; init; }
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

internal sealed class FreeHandSessionFactory(IProjectService projects, FreeHandBackendResolver resolver, IAppPaths paths)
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
        if (binding.ProjectId.Length is < 1 or > 128
            || binding.ProjectId.Any(static c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-'))
        {
            throw InvalidBinding();
        }

        FreeHandBackend ResolveModel(string? modelId)
        {
            resolver.ValidateBinding(projects, binding, agentId, directory);
            var backend = resolver.Resolve(binding.BackendRef, modelId);
            return backend.Protocol == ProviderProtocol.OpenAIResponses ? backend : throw InvalidBinding();
        }

        var backend = ResolveModel(request.InitialModelId);
        var projectDirectory = Path.Combine(paths.DataDirectory, "freehand", "v1", binding.ProjectId);
        // The transport subscribes to the session before starting it.
        return Task.FromResult<IAcpSession>(
            new FreeHandSession(backend, directory, projectDirectory, ResolveModel, resolver.ReadSecretAsync, new FreeHandLoop()));
    }

    private static InvalidOperationException InvalidBinding() => new(AppLangResources.Get(AppLangResourceKind.FreeHandInvalidBinding));
}
