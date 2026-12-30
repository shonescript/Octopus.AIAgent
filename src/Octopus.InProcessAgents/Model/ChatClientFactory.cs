using System.ClientModel;
using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using OpenAI;

namespace Octopus.FreeHand.Model;

internal static class ChatClientFactory
{
    // Keep provider headers and the transcript on the explicitly selected endpoint.
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly HttpClientPipelineTransport Transport = new(Http);

    internal static IChatClient Create(
        string endpoint, string? apiKey, string model, FreeHandProtocol protocol, IReadOnlyDictionary<string, string>? headers = null,
        bool useBearerToken = false)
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
            apiKey = null;
        }

        if (protocol == FreeHandProtocol.AnthropicMessages)
        {
            return new AnthropicMessagesClient(Http, uri, apiKey, model, headers, useBearerToken);
        }
        var options = new OpenAIClientOptions
        {
            Endpoint = uri,
            Transport = Transport,
            NetworkTimeout = TimeSpan.FromMinutes(2),
            RetryPolicy = new ClientRetryPolicy(0),
        };
        options.AddPolicy(new ChatStreamPolicy(protocol, headers), PipelinePosition.PerCall);
        var client = new OpenAIClient(new ApiKeyCredential(apiKey ?? "local"), options);
        return protocol switch
        {
            FreeHandProtocol.ChatCompletions => client.GetChatClient(model).AsIChatClient(),
            FreeHandProtocol.Responses => CreateResponsesClient(client, model),
            _ => throw new ArgumentOutOfRangeException(nameof(protocol)),
        };
    }

    // Context is reconstructed from the local transcript for each request, including tool follow-ups.
#pragma warning disable OPENAI001 // The pinned SDK still marks the Responses API experimental.
    private static IChatClient CreateResponsesClient(OpenAIClient client, string model) =>
        client.GetResponsesClient().AsIChatClient(model).AsBuilder().ConfigureOptions(options =>
        {
            options.ConversationId = null;
            options.RawRepresentationFactory = static _ => new OpenAI.Responses.CreateResponseOptions { StoredOutputEnabled = false };
        }).Build();
#pragma warning restore OPENAI001
}
