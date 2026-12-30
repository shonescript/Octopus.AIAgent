using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Octopus.FreeHand.Tests;

// Exercise the real SDK's event and argument assembly on an ephemeral loopback port.
internal sealed class LocalSseFixture : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(Xunit.TestContext.Current.CancellationToken);
    private readonly Task _server;

    internal List<JsonElement> Requests { get; } = [];
    internal string Endpoint { get; }
    internal string RequestPath { get; init; } = "/v1/chat/completions";
    internal Action<string>? OnHeader { get; init; }
    internal bool DisconnectBeforeResponse { get; init; }
    internal bool WithholdEndOfStream { get; init; }
    internal Func<CancellationToken, Task>? AfterFirstReplyAsync { get; init; }
    internal Func<int, JsonElement, string?>? ReplyForRequest { get; init; }

    internal LocalSseFixture(params string[] replies)
    {
        _listener.Start();
        Endpoint = $"http://{_listener.LocalEndpoint}/v1";
        _server = ServeAsync(replies, _stop.Token);
    }

    private async Task ServeAsync(string[] replies, CancellationToken cancellationToken)
    {
        while (true)
        {
            using var client = await _listener.AcceptTcpClientAsync(cancellationToken);
            using var stream = client.GetStream();
            // Latin1 keeps one code unit per byte for HTTP Content-Length framing.
            using var reader = new StreamReader(stream, Encoding.Latin1, false, leaveOpen: true);
            Xunit.Assert.Equal($"POST {RequestPath} HTTP/1.1", await reader.ReadLineAsync(cancellationToken));
            var length = 0;
            while (await reader.ReadLineAsync(cancellationToken) is { Length: > 0 } line)
            {
                OnHeader?.Invoke(line);
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(line.AsSpan(15));
            }

            Xunit.Assert.InRange(length, 1, 1_000_000);
            var body = new char[length];
            Xunit.Assert.Equal(length, await reader.ReadBlockAsync(body, cancellationToken));
            Requests.Add(JsonElement.Parse(Encoding.Latin1.GetBytes(body)));
            if (DisconnectBeforeResponse) continue;
            var reply = ReplyForRequest?.Invoke(Requests.Count - 1, Requests[^1]);
            if (reply is null && Requests.Count > replies.Length)
            {
                await stream.WriteAsync(
                    "HTTP/1.1 401 Unauthorized\r\nContent-Length: 12\r\nConnection: close\r\n\r\nprivate-data"u8.ToArray(), cancellationToken);
                continue;
            }

            await stream.WriteAsync(
                "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n"u8.ToArray(), cancellationToken);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(reply ?? replies[Requests.Count - 1]), cancellationToken);
            if (Requests.Count == 1 && AfterFirstReplyAsync is { } wait) await wait(cancellationToken);
            if (WithholdEndOfStream) await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    internal const string Done = "data: [DONE]\n\n";
    private const string Header = """{"id":"test","object":"chat.completion.chunk","created":1770000000,"model":"test-model","choices":""";

    internal static string Delta(string delta, string finish = "null") =>
        "data: " + Header + $$"""[{"index":0,"delta":{{delta}},"finish_reason":{{finish}}}]}""" + "\n\n";

    internal static string Text(string text) => Delta($$"""{"role":"assistant","content":"{{text}}"}""");

    internal static string Usage => "data: " + Header +
        """[],"usage":{"prompt_tokens":12,"completion_tokens":7,"total_tokens":19,"prompt_tokens_details":{"cached_tokens":4}}}""" + "\n\n";

    internal static string Finish(string reason) => Delta("{}", $"\"{reason}\"") + Usage + Done;

    internal static string Call(int index = 0, string id = "first", string name = "bash", string arguments = """{"command":"pwd"}""")
    {
        var split = arguments.Length / 2;
        var first = JsonEncodedText.Encode(arguments[..split]);
        var second = JsonEncodedText.Encode(arguments[split..]);
        var tool = $$$"""{"index":{{{index}}},"id":"{{{id}}}","type":"function","function":{"name":"{{{name}}}","arguments":"{{{first}}}"}}""";
        return Delta($$"""{"tool_calls":[{{tool}}]}""") +
            Delta($$$"""{"tool_calls":[{"index":{{{index}}},"function":{"arguments":"{{{second}}}"}}]}""");
    }

    internal static string ResponseText(params string[] deltas)
    {
        var events = new StringBuilder(ResponseStart);
        const string message = "\"type\":\"message\",\"id\":\"msg_1\",\"role\":\"assistant\"";
        events.Append(ResponseEvent("response.output_item.added",
            $"\"output_index\":0,\"item\":{{{message},\"status\":\"in_progress\",\"content\":[]}}"));
        foreach (var delta in deltas)
        {
            events.Append(ResponseEvent("response.output_text.delta",
                $"\"item_id\":\"msg_1\",\"output_index\":0,\"content_index\":0,\"delta\":\"{JsonEncodedText.Encode(delta)}\""));
        }

        var text = JsonEncodedText.Encode(string.Concat(deltas));
        var content = $$"""{"type":"output_text","text":"{{text}}","annotations":[]}""";
        var item = $$"""{ {{message}},"status":"completed","content":[{{content}}]}""";
        return events.Append(ResponseItemDone(0, item)).Append(ResponseCompleted(item)).ToString();
    }

    internal static string ResponseCall(string id, string command)
    {
        var arguments = $$"""{"command":"{{JsonEncodedText.Encode(command)}}"}""";
        return ResponseStart + ResponseFunction(0, id, arguments, out var item) + ResponseCompleted(item);
    }

    internal static string ResponseFunction(int index, string id, string arguments, out string item, string name = "bash")
    {
        var function = $"\"id\":\"fc_{index}\",\"type\":\"function_call\",\"call_id\":\"{id}\",\"name\":\"{name}\"";
        var initial = $$"""{ {{function}},"arguments":"","status":"in_progress"}""";
        var encoded = JsonEncodedText.Encode(arguments);
        item = $$"""{ {{function}},"arguments":"{{encoded}}","status":"completed"}""";
        var prefix = $"\"output_index\":{index},\"item_id\":\"fc_{index}\",";
        return ResponseEvent("response.output_item.added", $"\"output_index\":{index},\"item\":{initial}") +
            ResponseEvent("response.function_call_arguments.delta", prefix + $"\"delta\":\"{encoded}\"") +
            ResponseEvent("response.function_call_arguments.done", prefix + $"\"arguments\":\"{encoded}\"") +
            ResponseItemDone(index, item);
    }

    internal static string ResponseEvent(string type, string fields) =>
        $"event: {type}\ndata: {{\"type\":\"{type}\",{fields}}}\n\n";

    private const string ResponseHeader = "\"response\":{" + """
        "id":"resp_local","model":"test-model","object":"response","created_at":1770000000,
        """;

    internal static string ResponseStart => ResponseEvent("response.created", ResponseHeader + "\"status\":\"in_progress\",\"output\":[]}");

    private static string ResponseItemDone(int index, string item) =>
        ResponseEvent("response.output_item.done", $"\"output_index\":{index},\"item\":{item}");

    internal static string ResponseCompleted(params string[] output)
    {
        const string usage = """
            {"input_tokens":12,"output_tokens":7,"total_tokens":19,"input_tokens_details":{"cached_tokens":4}}
            """;
        return ResponseEvent("response.completed",
            ResponseHeader + $"\"status\":\"completed\",\"output\":[{string.Join(',', output)}],\"usage\":{usage}}}");
    }

    internal static string AnthropicStart => ResponseEvent("message_start", """
        "message":{"id":"msg_local","type":"message","role":"assistant","model":"test-model","content":[],"stop_reason":null,"stop_sequence":null,
        "usage":{"input_tokens":5,"cache_read_input_tokens":4,"cache_creation_input_tokens":3,"output_tokens":1}}
        """.ReplaceLineEndings(""));

    internal const string AnthropicStop = "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n";

    internal static string AnthropicFinish(string reason) => ResponseEvent("message_delta",
        $$"""
        "delta":{"stop_reason":"{{reason}}","stop_sequence":null},"usage":{"output_tokens":7}
        """) + AnthropicStop;

    internal static string AnthropicText(string text) => AnthropicStart + AnthropicTextBlock(0, text) + AnthropicFinish("end_turn");

    internal static string AnthropicTextBlock(int index, params string[] deltas)
    {
        var events = new StringBuilder(ResponseEvent("content_block_start",
            $"\"index\":{index},\"content_block\":" + """{"type":"text","text":""}"""));
        foreach (var text in deltas)
        {
            events.Append(ResponseEvent("content_block_delta", $"\"index\":{index},\"delta\":" +
                $$"""{"type":"text_delta","text":"{{JsonEncodedText.Encode(text)}}"}"""));
        }
        return events.Append(ResponseEvent("content_block_stop", $"\"index\":{index}")).ToString();
    }

    internal static string AnthropicCall(string id, string name, string arguments) =>
        AnthropicStart + AnthropicToolBlock(0, id, name, arguments) + AnthropicFinish("tool_use");

    internal static string AnthropicToolBlock(int index, string id, string name, string arguments)
    {
        var start = ResponseEvent("content_block_start", $"\"index\":{index},\"content_block\":" +
            $$$"""{"type":"tool_use","id":"{{{JsonEncodedText.Encode(id)}}}","name":"{{{JsonEncodedText.Encode(name)}}}","input":{}}""");
        var split = arguments.Length / 2;
        if (split > 0 && char.IsLowSurrogate(arguments[split])) split--;
        return start + DeltaPart(arguments[..split]) + DeltaPart(arguments[split..]) + ResponseEvent("content_block_stop", $"\"index\":{index}");

        string DeltaPart(string part) => ResponseEvent("content_block_delta", $"\"index\":{index},\"delta\":" +
            $$"""{"type":"input_json_delta","partial_json":"{{JsonEncodedText.Encode(part)}}"}""");
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try
        {
            await _server;
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            // The listener was idle when the test finished.
        }
        finally
        {
            _listener.Stop();
            _stop.Dispose();
        }
    }
}
