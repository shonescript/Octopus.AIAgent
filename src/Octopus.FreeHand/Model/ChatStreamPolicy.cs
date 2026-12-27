using System.ClientModel.Primitives;
using System.IO.Pipelines;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Octopus.FreeHand.Model;

// The SDK maps both EOF and [DONE] to end of enumeration. A dropped connection after the
// finish_reason chunk must not release a tool batch, even if all its arguments have arrived.
internal sealed class ChatStreamPolicy : PipelinePolicy
{
    public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex) =>
        throw new NotSupportedException();

    public override async ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        await ProcessNextAsync(message, pipeline, currentIndex).ConfigureAwait(false);
        if (message.Response is { Status: 200, ContentStream: { } stream } response)
        {
            var pipe = new Pipe();
            response.ContentStream = pipe.Reader.AsStream();
            _ = ForwardAsync(stream, pipe.Writer, message.CancellationToken);
        }
    }

    private static async Task ForwardAsync(Stream stream, PipeWriter writer, CancellationToken cancellationToken)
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

    private static async IAsyncEnumerable<SseItem<string>> ReadEventsAsync(
        Stream stream, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var item in SseParser.Create(stream).EnumerateAsync(cancellationToken).ConfigureAwait(false))
        {
            if (item.Data == "[DONE]")
            {
                yield return item;
                yield break;
            }

            using var payload = JsonDocument.Parse(item.Data);
            if (item.EventType == "error" || payload.RootElement.ValueKind != JsonValueKind.Object ||
                payload.RootElement.TryGetProperty("error", out _))
            {
                throw new InvalidDataException("Model service returned an error event.");
            }

            yield return item;
        }

        throw new InvalidDataException("The model stream ended before [DONE].");
    }
}
