using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Octopus.FreeHand.Tests;

// Exercise the real SDK's event and argument assembly on an ephemeral loopback port.
internal sealed class LocalSseFixture : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
    private readonly Task _server;

    internal List<JsonElement> Requests { get; } = [];
    internal string Endpoint { get; }
    internal bool DisconnectBeforeResponse { get; init; }
    internal bool WithholdEndOfStream { get; init; }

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
            Assert.Equal("POST /v1/chat/completions HTTP/1.1", await reader.ReadLineAsync(cancellationToken));
            var length = 0;
            while (await reader.ReadLineAsync(cancellationToken) is { Length: > 0 } line)
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(line.AsSpan(15));
            }

            Assert.InRange(length, 1, 1_000_000);
            var body = new char[length];
            Assert.Equal(length, await reader.ReadBlockAsync(body, cancellationToken));
            Requests.Add(JsonElement.Parse(Encoding.Latin1.GetBytes(body)));
            if (DisconnectBeforeResponse) continue;
            if (Requests.Count > replies.Length)
            {
                await stream.WriteAsync(
                    "HTTP/1.1 401 Unauthorized\r\nContent-Length: 12\r\nConnection: close\r\n\r\nprivate-data"u8.ToArray(), cancellationToken);
                continue;
            }

            await stream.WriteAsync(
                "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n"u8.ToArray(), cancellationToken);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(replies[Requests.Count - 1]), cancellationToken);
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
