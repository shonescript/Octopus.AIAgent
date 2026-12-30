using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Octopus.FreeHand.Model;

internal static class AnthropicStream
{
    internal static async IAsyncEnumerable<ChatResponseUpdate> ReadAsync(
        Stream stream, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var message = new Message();
        using var bounded = new BoundedStream(stream);
        var parser = SseParser.Create<ChatResponseUpdate?>(bounded, message.Parse);
        await foreach (var item in parser.EnumerateAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.Data is not { } update) continue;
            yield return update;
            if (update.FinishReason is not null) yield break;
        }
        throw new InvalidDataException("The Anthropic stream ended before message_stop.");
    }

    private sealed class Message
    {
        private static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false };
        private readonly List<AIContent> _calls = [];
        private readonly StringBuilder _input = new();
        private bool _started;
        private string? _messageId;
        private JsonElement _block;
        private int _index;
        private ChatFinishReason? _finish;
        private long _inputTokens;
        private long _outputTokens;
        private long _cached;
        private long _created;

        internal ChatResponseUpdate? Parse(string eventType, ReadOnlySpan<byte> data)
        {
            try
            {
                var payload = JsonElement.Parse(data, Options);
                var type = payload.GetProperty("type").GetString();
                if (eventType != "message" && type != eventType || HasError(payload)) throw Invalid();
                if (type == "ping") return null;
                if (!_started)
                {
                    if (type != "message_start") throw Invalid();
                    var message = payload.GetProperty("message");
                    if (HasError(message) || message.TryGetProperty("role", out var role) && !role.ValueEquals("assistant")) throw Invalid();
                    if (message.TryGetProperty("id", out var id)) _messageId = id.GetString();
                    ReadUsage(message);
                    _started = true;
                    return null;
                }

                if (_finish is not null)
                {
                    if (type != "message_stop") throw Invalid();
                    // A complete argument object or stop_reason alone does not authorize execution on a dropped stream.
                    var input = _inputTokens + _cached + _created;
                    _calls.Add(new UsageContent(new UsageDetails
                    {
                        InputTokenCount = input,
                        CachedInputTokenCount = _cached,
                        OutputTokenCount = _outputTokens,
                        TotalTokenCount = input + _outputTokens,
                    }));
                    return new(ChatRole.Assistant, _calls) { MessageId = _messageId, FinishReason = _finish };
                }

                if (type == "message_delta" && _block.ValueKind == JsonValueKind.Undefined)
                {
                    ReadUsage(payload);
                    _finish = payload.GetProperty("delta").GetProperty("stop_reason").GetString() switch
                    {
                        "tool_use" when _calls.Count > 0 => ChatFinishReason.ToolCalls,
                        "end_turn" or "stop_sequence" when _calls.Count == 0 => ChatFinishReason.Stop,
                        _ => throw Invalid(),
                    };
                    return null;
                }

                if (payload.GetProperty("index").GetInt32() != _index) throw Invalid();
                return ReadBlock(type, payload);
            }
            catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException
                or FormatException or ArgumentException)
            {
                // Invalid JSON and provider errors can echo request details, including credentials.
                throw Invalid();
            }
        }

        private ChatResponseUpdate? ReadBlock(string? type, JsonElement payload)
        {
            if (type == "content_block_start" && _block.ValueKind == JsonValueKind.Undefined)
            {
                _block = payload.GetProperty("content_block");
                return _block.GetProperty("type").GetString() switch
                {
                    "text" => Text(_block),
                    "tool_use" or "thinking" or "redacted_thinking" => null,
                    _ => throw Invalid(),
                };
            }

            var blockType = _block.GetProperty("type").GetString();
            if (type == "content_block_stop")
            {
                if (blockType == "tool_use") FinishTool();
                _block = default;
                _index++;
                return null;
            }
            if (type != "content_block_delta") throw Invalid();
            var delta = payload.GetProperty("delta");
            switch (blockType, delta.GetProperty("type").GetString())
            {
                case ("text", "text_delta"):
                    return Text(delta);
                case ("tool_use", "input_json_delta"):
                    _input.Append(delta.GetProperty("partial_json").GetString() ?? throw Invalid());
                    if (_input.Length > 262_144) throw Invalid();
                    return null;
                case ("thinking", "thinking_delta" or "signature_delta"):
                    return null;
                default:
                    throw Invalid();
            }
        }

        private ChatResponseUpdate? Text(JsonElement block)
        {
            var text = block.GetProperty("text").GetString() ?? throw Invalid();
            return text.Length == 0 ? null : new(ChatRole.Assistant, text) { MessageId = _messageId };
        }

        private void FinishTool()
        {
            var id = _block.GetProperty("id").GetString();
            var name = _block.GetProperty("name").GetString();
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) throw Invalid();
            var arguments = _block.GetProperty("input");
            if (_input.Length > 0)
            {
                // Native streams start with an empty object. Some gateways send the entire object in the start event instead.
                if (arguments.GetPropertyCount() != 0) throw Invalid();
                arguments = JsonElement.Parse(_input.ToString(), Options);
                _input.Clear();
            }
            _calls.Add(new FunctionCallContent(id, name, arguments.EnumerateObject().ToDictionary(
                static p => p.Name, static p => (object?)p.Value, StringComparer.Ordinal)));
        }

        private void ReadUsage(JsonElement payload)
        {
            if (!payload.TryGetProperty("usage", out var usage)) return;
            // Usage in message_delta is cumulative and can omit fields already reported in message_start.
            _inputTokens = Count("input_tokens", _inputTokens);
            _outputTokens = Count("output_tokens", _outputTokens);
            _cached = Count("cache_read_input_tokens", _cached);
            _created = Count("cache_creation_input_tokens", _created);

            long Count(string name, long previous)
            {
                if (!usage.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return previous;
                var count = value.GetInt32();
                return count >= 0 ? count : throw Invalid();
            }
        }

        private static bool HasError(JsonElement payload) =>
            payload.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null;

        private static InvalidDataException Invalid() => new("Invalid or incomplete Anthropic message.");
    }

    // Limit bytes before SSE parsing so a single unterminated event cannot grow the parser's buffer indefinitely.
    private sealed class BoundedStream(Stream source) : Stream
    {
        private int _remaining = 16 * 1024 * 1024;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining == 0) throw new InvalidDataException("The Anthropic stream exceeded its size limit.");
            var read = await source.ReadAsync(buffer[..Math.Min(buffer.Length, _remaining)], cancellationToken).ConfigureAwait(false);
            _remaining -= read;
            return read;
        }
    }
}
