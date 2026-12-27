using System.ClientModel;
using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using OpenAI;

namespace Octopus.FreeHand.Model;

internal static class ChatClientFactory
{
    internal static IChatClient Create(string endpoint, string? apiKey, string model)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            !(uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            throw new ArgumentException("Expected an HTTPS or loopback HTTP API base URL.", nameof(endpoint));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            if (!uri.IsLoopback) throw new ArgumentException("A remote endpoint requires an API key.", nameof(apiKey));
            apiKey = "local";
        }

        var options = new OpenAIClientOptions
        {
            Endpoint = uri,
            NetworkTimeout = TimeSpan.FromMinutes(2),
            RetryPolicy = new ClientRetryPolicy(0),
        };
        options.AddPolicy(new ChatStreamPolicy(), PipelinePosition.PerCall);
        var client = new OpenAIClient(new ApiKeyCredential(apiKey), options);
        return client.GetChatClient(model).AsIChatClient();
    }
}
