using System.Buffers;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Octopus.FreeHand.Model;

// Keep the existing MAF agent, validation and approval pipeline. Only the Messages wire format is provider-specific.
internal sealed class AnthropicMessagesClient(HttpClient http, Uri endpoint, string? apiKey, string model,
    IReadOnlyDictionary<string, string>? headers, bool useBearerToken) : IChatClient
{
    private readonly Uri _url = MessagesUrl(endpoint);

    private static Uri MessagesUrl(Uri endpoint)
    {
        var root = endpoint.AbsoluteUri.TrimEnd('/');
        if (root.EndsWith("/messages", StringComparison.OrdinalIgnoreCase)) return new Uri(root);
        return new Uri(root + (root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? "/messages" : "/v1/messages"));
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceKey is not null) return null;
        if (serviceType == typeof(ChatClientMetadata)) return new ChatClientMetadata("anthropic", endpoint, model);
        return serviceType.IsInstanceOfType(this) ? this : null;
    }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(HttpMethod.Post, _url)
        {
            Content = new ReadOnlyMemoryContent(WriteBody(messages, options)),
        };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Accept.Add(new("text/event-stream"));
        if (headers is not null)
        {
            foreach (var (name, value) in headers)
            {
                if (ChatStreamPolicy.CanForward(name, value)) request.Headers.TryAddWithoutValidation(name, value);
            }
        }
        if (!request.Headers.Contains("anthropic-version")) request.Headers.Add("anthropic-version", "2023-06-01");
        if (apiKey is not null)
        {
            if (useBearerToken) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            else request.Headers.Add("x-api-key", apiKey);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // Provider error bodies and reason phrases may echo credentials or prompt contents.
            throw new InvalidOperationException($"Model request failed (HTTP {(int)response.StatusCode}).");
        }
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        await foreach (var update in AnthropicStream.ReadAsync(stream, timeout.Token).ConfigureAwait(false))
        {
            yield return update;
        }
    }

    private ReadOnlyMemory<byte> WriteBody(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("model", model);
        writer.WriteBoolean("stream", true);
        writer.WriteNumber("max_tokens", options?.MaxOutputTokens ?? 4096);
        if (!string.IsNullOrWhiteSpace(options?.Instructions)) writer.WriteString("system", options.Instructions);
        if (options?.Tools is { Count: > 0 } declarations)
        {
            writer.WriteStartArray("tools");
            foreach (var tool in declarations)
            {
                if (tool is not AIFunctionDeclaration function) throw new InvalidDataException("Unsupported tool declaration.");
                writer.WriteStartObject();
                writer.WriteString("name", function.Name);
                writer.WriteString("description", function.Description);
                writer.WritePropertyName("input_schema");
                function.JsonSchema.WriteTo(writer);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        writer.WriteStartArray("messages");
        string? previous = null;
        foreach (var message in messages)
        {
            // All tool results for one assistant message belong at the start of the next user content array.
            var role = message.Role == ChatRole.Assistant ? "assistant"
                : message.Role == ChatRole.User || message.Role == ChatRole.Tool ? "user"
                : throw new InvalidDataException("Unsupported message role.");
            if (role != previous)
            {
                if (previous is not null) EndMessage();
                writer.WriteStartObject();
                writer.WriteString("role", role);
                writer.WriteStartArray("content");
                previous = role;
            }
            foreach (var content in message.Contents) WriteBlock(writer, content);
        }
        if (previous is not null) EndMessage();
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenMemory;

        void EndMessage()
        {
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
    }

    private static void WriteBlock(Utf8JsonWriter writer, AIContent content)
    {
        if (content is TextContent text && string.IsNullOrWhiteSpace(text.Text)) return;
        writer.WriteStartObject();
        switch (content)
        {
            case TextContent block:
                writer.WriteString("type", "text");
                writer.WriteString("text", block.Text);
                break;
            case FunctionCallContent { Arguments: { } arguments } call:
                writer.WriteString("type", "tool_use");
                writer.WriteString("id", call.CallId);
                writer.WriteString("name", call.Name);
                writer.WritePropertyName("input");
                ToolArguments.WriteObject(writer, arguments);
                break;
            case FunctionResultContent { Result: string result } tool:
                writer.WriteString("type", "tool_result");
                writer.WriteString("tool_use_id", tool.CallId);
                writer.WriteString("content", result);
                break;
            default:
                throw new InvalidDataException("Unsupported message content.");
        }
        writer.WriteEndObject();
    }

    public void Dispose() { } // The factory owns the shared HTTP transport.
}
