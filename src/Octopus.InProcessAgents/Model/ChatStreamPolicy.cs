using System.ClientModel.Primitives;
using System.IO.Pipelines;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Octopus.FreeHand.Model;

// The SDK maps both EOF and a terminal event to end of enumeration. A dropped connection after the
// finish_reason chunk must not release a tool batch, even if all its arguments have arrived.
internal sealed class ChatStreamPolicy(FreeHandProtocol protocol, IReadOnlyDictionary<string, string>? headers) : PipelinePolicy
{
    public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex) =>
        throw new NotSupportedException();

    public override async ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        if (headers is not null)
        {
            foreach (var (name, value) in headers)
            {
                if (CanForward(name, value)) message.Request.Headers.Set(name, value);
            }
        }

        await ProcessNextAsync(message, pipeline, currentIndex).ConfigureAwait(false);
        if (message.Response is { Status: 200, ContentStream: { } stream } response)
        {
            var pipe = new Pipe();
            response.ContentStream = pipe.Reader.AsStream();
            _ = ForwardAsync(stream, pipe.Writer, message.CancellationToken);
        }
    }

    // Match the gateway's reserved headers without introducing a dependency on Octopus.Agents.
    internal static bool CanForward(string name, string value) =>
        !string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(value)
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
        && value.All(c => char.IsAscii(c) && !char.IsControl(c))
        && !name.StartsWith("Sec-WebSocket-", StringComparison.OrdinalIgnoreCase)
        && !name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)
        && name.ToLowerInvariant() is not ("host" or "connection" or "keep-alive" or "proxy-connection" or "transfer-encoding" or "te"
            or "trailer" or "upgrade" or "proxy-authorization" or "proxy-authenticate" or "cookie" or "set-cookie" or "content-length"
            or "content-type" or "authorization" or "x-api-key" or "api-key" or "x-goog-api-key" or "location" or "origin"
            or "referer" or "forwarded" or "accept-encoding" or "traceparent" or "tracestate" or "baggage");

    private async Task ForwardAsync(Stream stream, PipeWriter writer, CancellationToken cancellationToken)
    {
        Exception? error = null;
        try
        {
            using (stream)
            {
                var events = ReadEventsAsync(stream, cancellationToken);
                await SseFormatter.WriteAsync(events, writer.AsStream(leaveOpen: true), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            // Deliver the same failure to the SDK's reader. No tool is dispatched on a faulted stream.
            error = exception;
        }
        finally
        {
            await writer.CompleteAsync(error).ConfigureAwait(false);
        }
    }

    private async IAsyncEnumerable<SseItem<string>> ReadEventsAsync(
        Stream stream, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var item in SseParser.Create(stream).EnumerateAsync(cancellationToken).ConfigureAwait(false))
        {
            // A terminal-looking payload must never override an explicit SSE failure.
            if (item.EventType is "error" or "response.failed" or "response.incomplete" or "response.cancelled")
            {
                throw new InvalidDataException("Model service returned an error event.");
            }
            if (protocol == FreeHandProtocol.ChatCompletions && item.Data == "[DONE]")
            {
                yield return item;
                yield break;
            }

            using var payload = JsonDocument.Parse(item.Data);
            if (payload.RootElement.ValueKind != JsonValueKind.Object ||
                (payload.RootElement.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null))
            {
                throw new InvalidDataException("Model service returned an error event.");
            }

            var completed = protocol == FreeHandProtocol.Responses && IsResponseComplete(payload.RootElement);
            yield return item;
            if (completed) yield break;
        }

        throw new InvalidDataException("The model stream ended before a terminal event.");
    }

    private static bool IsResponseComplete(JsonElement payload)
    {
        if (!payload.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
            type.GetString() is "error" or "response.failed" or "response.incomplete" or "response.cancelled")
        {
            throw new InvalidDataException("The Responses request did not complete.");
        }

        if (!type.ValueEquals("response.completed")) return false;
        if (!payload.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object ||
            !response.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String || !status.ValueEquals("completed") ||
            (response.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null) ||
            (response.TryGetProperty("incomplete_details", out var details) && details.ValueKind != JsonValueKind.Null))
        {
            throw new InvalidDataException("Invalid terminal Responses event.");
        }

        return true;
    }
}
