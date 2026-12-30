using System.Security.Cryptography;
using System.Text;
using Octopus.Agents.Engine;
using Octopus.Agents.Providers;
using Octopus.App.Bots;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.FreeHand;

namespace Octopus.App.AgentGui.InProcess;

internal readonly record struct InProcessPolicy(TeamEnforcedPolicy? Team)
{
    internal bool FullAllowed => string.IsNullOrWhiteSpace(Team?.MaxPermissionMode)
        || string.Equals(Team.MaxPermissionMode.Trim(), PermissionModes.Full, StringComparison.OrdinalIgnoreCase);

    internal AppLangResourceKind? Restriction => Team?.EnforceTeamProvider == true ? AppLangResourceKind.FreeHandTeamPolicy
        : string.Equals(Team?.MaxPermissionMode?.Trim(), PermissionModes.Plan, StringComparison.OrdinalIgnoreCase)
            ? AppLangResourceKind.AiAgentTeamPlanOnly : null;

    internal string Permission(string? requested) =>
        requested == PermissionModes.Full && FullAllowed ? PermissionModes.Full : PermissionModes.Default;

    internal string? ForcedModel => string.IsNullOrWhiteSpace(Team?.ForcedModel) ? null : Team.ForcedModel.Trim();

    internal bool AllowsModel(string modelId)
    {
        var id = modelId.Trim();
        bool Matches(string? value) => string.Equals(value?.Trim(), id, StringComparison.OrdinalIgnoreCase);
        return (ForcedModel is not { } forced || Matches(forced))
            && Team?.BlockedModels?.Exists(Matches) != true
            && (Team?.AllowedModels is not { Count: > 0 } allowed || allowed.Exists(Matches));
    }

    internal IReadOnlyList<EngineModel> Models(ModelProviderRecord provider)
    {
        if (InProcessBackendResolver.ResolveProtocol(provider) is not { } protocol) return [];
        var models = EngineRules.ProviderModels(provider, protocol);
        if (Team is null) return models;

        var filtered = new List<EngineModel>();
        foreach (var model in models)
        {
            if (AllowsModel(model.Id)) filtered.Add(model);
        }
        // Providers may accept custom ids absent from the saved list, but a disabled id must stay disabled.
        if (ForcedModel is { } forced && AllowsModel(forced) && InProcessBackendResolver.CanSelectModel(provider, forced)
            && !filtered.Exists(m => string.Equals(m.Id, forced, StringComparison.OrdinalIgnoreCase)))
        {
            filtered.Add(new(forced, forced, null, provider.Name));
        }
        return filtered;
    }
}

internal sealed record InProcessBackend(
    string BackendRef, string ProviderId, string DisplayName, string Endpoint, ProviderProtocol Protocol,
    string ModelId, IReadOnlyList<EngineModel> Models, IReadOnlyDictionary<string, string> Headers)
{
    internal bool UseBearerToken { get; init; }

    internal FreeHandProtocol RequestProtocol => Protocol switch
    {
        ProviderProtocol.OpenAIChat => FreeHandProtocol.ChatCompletions,
        ProviderProtocol.OpenAIResponses => FreeHandProtocol.Responses,
        ProviderProtocol.Anthropic => FreeHandProtocol.AnthropicMessages,
        _ => throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.FreeHandProviderUnavailable)),
    };

    // Keep the existing Responses fingerprint while isolating protocols even on the same provider and URL.
    internal string EndpointId => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        Protocol == ProviderProtocol.OpenAIResponses ? Endpoint : ProviderProtocolNames.ToConfigName(Protocol) + ":" + Endpoint)));
}

internal sealed class InProcessBackendResolver(
    DesktopAgentCatalog catalog,
    IModelProviderService providers,
    ITeamConfigService? teamConfig = null)
{
    // OAuth subscriptions, Team and CoWork records need the gateway. In-process agents connect directly.
    internal static ProviderProtocol? ResolveProtocol(ModelProviderRecord provider) =>
        provider.Enabled && provider.AuthKind == ProviderAuthKind.ApiKey && !string.IsNullOrWhiteSpace(provider.Id)
        && !CoWorkProviderIds.IsCoWorkProvider(provider.Id) && !TeamProviderIds.IsTeamProvider(provider.Id)
        && provider.TryResolveEndpointFor(InProcessAgent.PreferredProtocols, out var endpoint)
            ? endpoint?.Protocol : null;

    internal static bool Supports(ModelProviderRecord provider) => ResolveProtocol(provider) is not null;

    internal IReadOnlyList<ModelProviderRecord> ListProviders() => providers.ListProviders().Where(Supports).ToList();

    internal event EventHandler? Changed
    {
        add
        {
            providers.Changed += value;
            teamConfig?.Changed += value;
        }
        remove
        {
            providers.Changed -= value;
            teamConfig?.Changed -= value;
        }
    }

    internal InProcessPolicy PolicyFor(string? agentId, Project? project) =>
        InProcessAgent.IsAiAgent(agentId) ? new(teamConfig?.ResolveEnforcedPolicy(project)) : default;

    internal static string? PreferredBackend(Project? project, AgentProfile? profile, string agentId = InProcessAgent.FreeHandId) =>
        project?.AgentBackends.GetValueOrDefault(agentId) ?? profile?.DefaultBackend;

    internal static string? PreferredModel(string? backendRef, AgentProfile? profile) =>
        profile?.DefaultBackend is { Length: > 0 } configured && configured != backendRef ? null : profile?.Model?.Trim();

    internal static bool CanSelectModel(ModelProviderRecord provider, string? modelId) =>
        ResolveProtocol(provider) is { } protocol && CanSelectModel(provider, modelId, protocol);

    private static bool CanSelectModel(ModelProviderRecord provider, string? modelId, ProviderProtocol protocol)
    {
        if (string.IsNullOrWhiteSpace(modelId) || modelId.Any(char.IsControl)) return false;
        var id = modelId.Trim();
        return !provider.Models.Any(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)
            && (!m.Enabled || !m.SupportsProtocol(protocol)));
    }

    internal InProcessBackend Resolve(string? backendRef, string? modelId) =>
        Resolve(backendRef, modelId, InProcessAgent.FreeHandId, default);

    internal InProcessBackend Resolve(string? backendRef, string? modelId, string agentId, InProcessPolicy policy)
    {
        if (!catalog.IsEnabled(agentId)) throw Error(AppLangResourceKind.FreeHandDisabled);
        if (policy.Restriction is { } restriction) throw Error(restriction);
        if (!AgentBackendRefs.TryParseProvider(backendRef, out var id)
            || providers.Find(id) is not { } provider || ResolveProtocol(provider) is not { } protocol)
        {
            throw Error(AppLangResourceKind.FreeHandProviderUnavailable);
        }

        var model = modelId?.Trim();
        if (string.IsNullOrEmpty(model) || !CanSelectModel(provider, model, protocol))
        {
            throw Error(AppLangResourceKind.FreeHandSelectModel);
        }
        if (!policy.AllowsModel(model)) throw Error(AppLangResourceKind.AiAgentTeamModelRestricted);

        var models = policy.Models(provider);
        if (!models.Any(m => m.Id == model))
        {
            models = [.. models, new EngineModel(model, model, null, provider.Name)];
        }

        // Check the full model list first so a model restricted to another protocol cannot reappear as a custom id.
        provider = provider.WithProtocolView(protocol);
        var anthropic = protocol == ProviderProtocol.Anthropic;
        var defaultUrl = anthropic ? "https://api.anthropic.com/v1" : "https://api.openai.com/v1";
        var endpoint = string.IsNullOrWhiteSpace(provider.BaseUrl) ? defaultUrl : provider.BaseUrl.Trim().TrimEnd('/');
        if (endpoint.Any(char.IsControl) || endpoint.Contains('\\') || !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || !(uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            throw Error(AppLangResourceKind.FreeHandInvalidEndpoint);
        }

        var operation = protocol switch
        {
            ProviderProtocol.OpenAIChat => "/chat/completions",
            ProviderProtocol.OpenAIResponses => "/responses",
            ProviderProtocol.Anthropic => "/messages",
            _ => throw Error(AppLangResourceKind.FreeHandProviderUnavailable),
        };
        if (uri.AbsolutePath.EndsWith(operation, StringComparison.OrdinalIgnoreCase)
            && endpoint.EndsWith(operation, StringComparison.OrdinalIgnoreCase))
        {
            // Gateways may explicitly expose /messages without a version segment. Preserve that exact route.
            if (!anthropic || uri.AbsolutePath.EndsWith("/v1/messages", StringComparison.OrdinalIgnoreCase))
            {
                endpoint = endpoint[..^operation.Length];
            }
        }
        else if (uri.AbsolutePath.EndsWith("/responses", StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.EndsWith("/messages", StringComparison.OrdinalIgnoreCase))
        {
            throw Error(AppLangResourceKind.FreeHandInvalidEndpoint);
        }
        else if (uri.AbsolutePath == "/" || (anthropic && !uri.AbsolutePath.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)))
        {
            endpoint += "/v1";
        }

        var name = string.IsNullOrWhiteSpace(provider.Name) ? provider.Id : provider.Name;
        return new(AgentBackendRefs.Provider(provider.Id), provider.Id, name, endpoint, protocol, model, models, provider.Headers)
        {
            UseBearerToken = anthropic && provider.AuthEnvPreference == "ANTHROPIC_AUTH_TOKEN",
        };
    }

    internal async Task<string?> ReadSecretAsync(InProcessBackend backend, CancellationToken cancellationToken)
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
        Project project, string? workspaceId, string? workingDirectory, AgentLaunchOptions? launch = null, string? agentId = InProcessAgent.FreeHandId)
    {
        if (!catalog.IsEnabled(agentId)) return AppLangResourceKind.FreeHandDisabled;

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

        var enforced = teamConfig?.ResolveEnforcedPolicy(project);
        if (enforced?.EnforceTeamProvider == true) return AppLangResourceKind.FreeHandTeamPolicy;
        if (InProcessAgent.IsAiAgent(agentId) && new InProcessPolicy(enforced).Restriction is { } restriction) return restriction;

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
        var reason = UnavailableReason(project, item.WorkspaceId, item.WorkingDirectory, item.Launch, item.AgentId);
        if (reason is not null) return reason;

        return item.Kind == ProjectItemKind.Agent && item.Surface == AgentSurface.Gui && InProcessAgent.IsBuiltIn(item.AgentId)
            && item.ParentItemId is null && item.CollabOriginDeviceId is null && item.CollabIsolation is null
            && item.RemoteHostId is null && item.AgentSegments is not { Count: > 1 }
            ? null
            : AppLangResourceKind.FreeHandLocalOnly;
    }

    internal InProcessPolicy ValidateBinding(IProjectService projects, InProcessBinding? binding, string agentId, string workingDirectory)
    {
        // A tab can outlive a workspace relocation or a switch to an isolated execution target.
        if (binding is null || !InProcessAgent.IsBuiltIn(agentId) || binding.AgentId != InProcessAgent.CanonicalId(agentId)
            || projects.FindProjectOf(binding.ItemId) is not { } project || project.Id != binding.ProjectId
            || projects.FindItem(binding.ItemId) is not { } item || item.WorkspaceId != binding.WorkspaceId
            || !string.Equals(item.AgentId, binding.AgentId, StringComparison.OrdinalIgnoreCase))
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

        var policy = PolicyFor(agentId, project);
        binding.Approval.FullAllowed = policy.FullAllowed;
        return policy;
    }

    private static bool IsLocalDirectory(string path) =>
        Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal)
        && !path.StartsWith("//", StringComparison.Ordinal) && Directory.Exists(path);

    private static bool MatchesRoot(string root, string path) =>
        IsLocalDirectory(path) && Path.GetRelativePath(root, path) == ".";
}
