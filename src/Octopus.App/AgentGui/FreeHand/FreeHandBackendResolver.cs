using System.Security.Cryptography;
using System.Text;
using Octopus.Agents.Engine;
using Octopus.Agents.Providers;
using Octopus.App.Bots;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;

namespace Octopus.App.AgentGui.FreeHand;

internal sealed record FreeHandBackend(
    string BackendRef, string ProviderId, string DisplayName, string Endpoint, ProviderProtocol Protocol,
    string ModelId, IReadOnlyList<EngineModel> Models, IReadOnlyDictionary<string, string> Headers)
{
    // A provider can keep its ID after an endpoint change. Never resume into a different endpoint.
    internal string EndpointId => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Endpoint)));
}

internal sealed class FreeHandBackendResolver(
    DesktopAgentCatalog catalog,
    IModelProviderService providers,
    ITeamConfigService? teamConfig = null)
{
    // Team and CoWork records require an ephemeral proxy. FreeHand only connects to the user's direct API endpoints.
    internal static bool Supports(ModelProviderRecord provider) =>
        provider is { Enabled: true, Protocol: ProviderProtocol.OpenAIResponses }
        && !string.IsNullOrWhiteSpace(provider.Id)
        && !CoWorkProviderIds.IsCoWorkProvider(provider.Id) && !TeamProviderIds.IsTeamProvider(provider.Id);

    internal IReadOnlyList<ModelProviderRecord> ListProviders() => providers.ListProviders().Where(Supports).ToList();

    internal event EventHandler? Changed
    {
        add => providers.Changed += value;
        remove => providers.Changed -= value;
    }

    internal static string? PreferredBackend(Project? project, AgentProfile? profile) =>
        project?.AgentBackends.GetValueOrDefault(FreeHandDefinition.Id) ?? profile?.DefaultBackend;

    internal static string? PreferredModel(string? backendRef, AgentProfile? profile) =>
        profile?.DefaultBackend is { Length: > 0 } configured && configured != backendRef ? null : profile?.Model?.Trim();

    internal static bool CanSelectModel(ModelProviderRecord provider, string? modelId) =>
        !string.IsNullOrWhiteSpace(modelId) && !modelId.Any(char.IsControl)
        && !provider.Models.Any(m => !m.Enabled && string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase));

    internal FreeHandBackend Resolve(string? backendRef, string? modelId)
    {
        if (!catalog.Enabled) throw Error(AppLangResourceKind.FreeHandDisabled);
        if (!AgentBackendRefs.TryParseProvider(backendRef, out var id)
            || providers.Find(id) is not { } provider || !Supports(provider))
        {
            throw Error(AppLangResourceKind.FreeHandProviderUnavailable);
        }

        var models = EngineRules.ProviderModels(provider);
        var model = modelId?.Trim();
        if (string.IsNullOrEmpty(model) || !CanSelectModel(provider, model))
        {
            throw Error(AppLangResourceKind.FreeHandSelectModel);
        }

        if (!models.Any(m => m.Id == model))
        {
            models = [.. models, new EngineModel(model, model, null, provider.Name)];
        }

        var endpoint = string.IsNullOrWhiteSpace(provider.BaseUrl) ? "https://api.openai.com/v1" : provider.BaseUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || !(uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            throw Error(AppLangResourceKind.FreeHandInvalidEndpoint);
        }

        if (endpoint.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
        {
            endpoint = endpoint[..^"/responses".Length];
        }
        else if (uri.AbsolutePath == "/")
        {
            endpoint += "/v1";
        }

        var name = string.IsNullOrWhiteSpace(provider.Name) ? provider.Id : provider.Name;
        return new(AgentBackendRefs.Provider(provider.Id), provider.Id, name, endpoint, provider.Protocol, model, models, provider.Headers);
    }

    internal async Task<string?> ReadSecretAsync(FreeHandBackend backend, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? key;
        try
        {
            key = await providers.ReadSecretAsync(backend.ProviderId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException
            or System.Security.Cryptography.CryptographicException or System.ComponentModel.Win32Exception)
        {
            throw Error(AppLangResourceKind.FreeHandMissingKey);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(key) && !new Uri(backend.Endpoint).IsLoopback)
        {
            throw Error(AppLangResourceKind.FreeHandMissingKey);
        }

        return key;
    }

    private static InvalidOperationException Error(AppLangResourceKind kind) => new(AppLangResources.Get(kind));

    internal AppLangResourceKind? UnavailableReason(
        Project project, string? workspaceId, string? workingDirectory, AgentLaunchOptions? launch = null)
    {
        if (!catalog.Enabled) return AppLangResourceKind.FreeHandDisabled;

        var workspace = ExecutionTargets.FindWorkspace(project, workspaceId);
        if (!ExecutionTargets.For(project, workspace).IsLocal
            || workspace?.Device is not null || workspace?.OriginDeviceId is not null
            || project.Sandbox?.Enabled == true || workspace?.Sandbox is not null
            || project.Id.StartsWith(BotService.BackingProjectPrefix, StringComparison.Ordinal)
            || launch?.Surface is AgentSurface.Terminal
            || launch?.CollabTaskId is not null || launch?.CollabThreadId is not null || launch?.CollabDeliveryId is not null
            || launch?.DraftSourceItemId is not null || launch?.ForkedTimelineSeedId is not null)
        {
            return AppLangResourceKind.FreeHandLocalOnly;
        }

        if (teamConfig?.ResolveEnforcedPolicy(project)?.EnforceTeamProvider == true) return AppLangResourceKind.FreeHandTeamPolicy;

        var root = workspace?.Path ?? project.Path;
        if ((!string.IsNullOrEmpty(workspaceId) && workspace is null)
            || !IsLocalDirectory(project.Path) || !IsLocalDirectory(root)
            || (!string.IsNullOrWhiteSpace(workingDirectory) && !MatchesRoot(root, workingDirectory)))
        {
            return AppLangResourceKind.FreeHandInvalidBinding;
        }

        return launch is { Resume: true } && string.IsNullOrWhiteSpace(launch.SessionId)
            ? AppLangResourceKind.FreeHandInvalidBinding
            : null;
    }

    internal AppLangResourceKind? ItemUnavailableReason(Project project, ProjectItem item)
    {
        var reason = UnavailableReason(project, item.WorkspaceId, item.WorkingDirectory, item.Launch);
        if (reason is not null) return reason;

        return item.Kind == ProjectItemKind.Agent && item.Surface == AgentSurface.Gui && FreeHandDefinition.IsFreeHand(item.AgentId)
            && item.ParentItemId is null && item.CollabOriginDeviceId is null && item.CollabIsolation is null
            && item.RemoteHostId is null && item.AgentSegments is not { Count: > 1 }
            ? null
            : AppLangResourceKind.FreeHandLocalOnly;
    }

    internal void ValidateBinding(IProjectService projects, FreeHandBinding? binding, string agentId, string workingDirectory)
    {
        // A tab can outlive a workspace relocation or a switch to an isolated execution target.
        if (binding is null || !FreeHandDefinition.IsFreeHand(agentId)
            || projects.FindProjectOf(binding.ItemId) is not { } project || project.Id != binding.ProjectId
            || projects.FindItem(binding.ItemId) is not { } item || item.WorkspaceId != binding.WorkspaceId)
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.FreeHandInvalidBinding));
        }

        if (ItemUnavailableReason(project, item) is { } reason)
        {
            throw new InvalidOperationException(AppLangResources.Get(reason));
        }

        var root = ExecutionTargets.FindWorkspace(project, item.WorkspaceId)?.Path ?? project.Path;
        if (!MatchesRoot(root, workingDirectory))
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.FreeHandInvalidBinding));
        }
    }

    private static bool IsLocalDirectory(string path) =>
        Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal)
        && !path.StartsWith("//", StringComparison.Ordinal) && Directory.Exists(path);

    private static bool MatchesRoot(string root, string path) =>
        IsLocalDirectory(path) && Path.GetRelativePath(root, path) == ".";
}
