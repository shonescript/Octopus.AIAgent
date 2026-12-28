using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Agents.Mcp;
using Octopus.Core.Mcp;

namespace Octopus.Agents.Tests;

public sealed class McpToolSessionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus mcp ").FullName;
    private readonly CancellationTokenSource _timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

    public McpToolSessionTests() => _timeout.CancelAfter(TimeSpan.FromSeconds(20));

    public void Dispose()
    {
        _timeout.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private const string Initialized = """{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-03-26","capabilities":{"tools":{}}}}""";
    private const string First = """
        {"jsonrpc":"2.0","id":2,"result":{"tools":[{"name":"first","inputSchema":{"type":"object"}}],"nextCursor":"page2"}}
        """;
    private const string Next = """{"jsonrpc":"2.0","id":3,"result":{"tools":[{"name":"second","inputSchema":{"type":"object"}}]}}""";
    private const string Answer = """{"jsonrpc":"2.0","id":4,"result":{"content":[{"type":"text","text":"ok"}]}}""";
    private const string Invalidated = """{"jsonrpc":"2.0","method":"notifications/tools/list_changed"}""";

    [Fact]
    public async Task Stdio_resolves_the_native_shim_when_both_posix_and_windows_scripts_exist()
    {
        var executable = Path.Combine(_root, "sample-cli");
        await File.WriteAllTextAsync(executable, "", _timeout.Token);
        await File.WriteAllTextAsync(executable + ".cmd", "", _timeout.Token);
        var config = new McpServerRecord { Command = "sample-cli", Env = { ["PATH"] = _root } };
        var start = McpJsonRpcClient.StdioStartInfo(config, _root);
        if (OperatingSystem.IsWindows())
        {
            Assert.EndsWith("cmd.exe", start.FileName, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("sample-cli.cmd", start.Arguments, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(executable, start.FileName);
        }
    }

    [Fact]
    public async Task Stdio_uses_bound_worktree_and_keeps_a_single_process_for_discovery_and_call()
    {
        var windows = OperatingSystem.IsWindows();
        var script = windows
            ? $$"""
                [Console]::ReadLine() > $null
                [Console]::WriteLine('{{Initialized}}')
                [Console]::ReadLine() > $null
                [Console]::ReadLine() > $null
                [Console]::WriteLine('{{First}}')
                [Console]::ReadLine() > $null
                [Console]::WriteLine('{{Next}}')
                [Console]::ReadLine() > $null
                [IO.File]::WriteAllText('marker', $env:MCP_TEST_VALUE)
                [Console]::WriteLine('{{Answer}}')
                [Console]::ReadLine() > $null
                """
            : $$"""
                read -r input
                echo '{{Initialized}}'
                read -r input
                read -r input
                echo '{{First}}'
                read -r input
                echo '{{Next}}'
                read -r input
                printf '%s' "$MCP_TEST_VALUE" > marker
                echo '{{Answer}}'
                read -r input
                """;
        var server = new McpServerRecord
        {
            Command = windows ? "powershell.exe" : "/bin/sh",
            Args = windows ? ["-NoProfile", "-NonInteractive", "-Command", script] : ["-c", script],
            Env = { ["MCP_TEST_VALUE"] = "worktree" },
        };
        var ct = _timeout.Token;
        await using var session = await McpToolSession.ConnectAsync(server, _root, ct);
        Assert.Equal(["first", "second"], (await session.ListToolsAsync(ct)).Select(t => t.Name));
        var result = await session.CallAsync("second", new JsonObject(), ct);
        Assert.Equal("ok", result["content"]?[0]?["text"]?.GetValue<string>());
        Assert.Equal("worktree", await File.ReadAllTextAsync(Path.Combine(_root, "marker"), ct));
    }

    [Theory]
    [InlineData("http")]
    [InlineData("sse")]
    public async Task Http_and_legacy_sse_use_one_session_page_tools_and_validate_reply_ids(string transport)
    {
        var ct = _timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var stub = ServeAsync(listener, transport == "sse", ct);
        var server = new McpServerRecord
        {
            Transport = transport,
            Url = $"http://{listener.LocalEndpoint}/rpc",
            Headers = { ["X-Sample"] = "session-value" },
        };
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var session = await McpToolSession.ConnectAsync(server, _root, ct))
        {
            session.ToolsChanged += () => changed.TrySetResult();
            var list = await session.ListToolsAsync(ct);
            Assert.Equal(["first", "second"], list.Select(t => t.Name));
            var result = await session.CallAsync("second", new JsonObject { ["q"] = "test" }, ct);
            Assert.Equal("ok", result["content"]?[0]?["text"]?.GetValue<string>());
            await changed.Task.WaitAsync(ct);
        }
        await stub.WaitAsync(ct);
    }

    [Fact]
    public async Task Cancelled_call_can_close_a_stdio_server_that_stopped_reading()
    {
        var windows = OperatingSystem.IsWindows();
        var script = windows
            ? $"[Console]::ReadLine() > $null\n[Console]::WriteLine('{Initialized}')\nStart-Sleep -Seconds 30"
            : $"read -r input\necho '{Initialized}'\nsleep 30";
        var server = new McpServerRecord
        {
            Command = windows ? "powershell.exe" : "/bin/sh",
            Args = windows ? ["-NoProfile", "-NonInteractive", "-Command", script] : ["-c", script],
        };
        await using var session = await McpToolSession.ConnectAsync(server, _root, _timeout.Token);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_timeout.Token);
        stop.CancelAfter(TimeSpan.FromMilliseconds(200));
        var args = new JsonObject { ["payload"] = new string('x', 750_000) };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.CallAsync("unread", args, stop.Token).WaitAsync(TimeSpan.FromSeconds(4), _timeout.Token));
    }

    private static async Task ServeAsync(TcpListener listener, bool legacy, CancellationToken ct)
    {
        using var stream = legacy ? await listener.AcceptTcpClientAsync(ct) : null;
        var channel = stream?.GetStream();
        if (channel is not null)
        {
            await ReadAsync(channel, "GET /rpc", false, ct);
            await SendAsync(channel, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n", ct);
            await SendAsync(channel, "event: endpoint\ndata: /messages?sid=bound\n\n", ct);
        }
        string[] methods = ["initialize", "notifications/initialized", "tools/list", "tools/list", "tools/call"];
        string[] replies = [Initialized, "", First, Next, Answer];
        for (var i = 0; i < replies.Length; i++)
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            using var network = client.GetStream();
            var expected = legacy ? "POST /messages?sid=bound" : "POST /rpc";
            var body = await ReadAsync(network, expected, !legacy && i > 0, ct);
            var request = JsonElement.Parse(body);
            Assert.Equal(methods[i], request.GetProperty("method").GetString());
            if (i == 3) Assert.Equal("page2", request.GetProperty("params").GetProperty("cursor").GetString());
            if (i == 4)
            {
                var args = request.GetProperty("params");
                Assert.Equal("second", args.GetProperty("name").GetString());
                Assert.Equal("test", args.GetProperty("arguments").GetProperty("q").GetString());
            }
            if (legacy || i == 1)
            {
                await SendAsync(network, "HTTP/1.1 202 Accepted\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", ct);
                if (i == 1) continue;
            }
            else if (i == 0)
            {
                await SendAsync(network, "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nMcp-Session-Id: bound\r\n"
                    + $"Content-Length: {Initialized.Length}\r\nConnection: close\r\n\r\n{Initialized}", ct);
                continue;
            }
            else
            {
                await SendAsync(network, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n", ct);
            }
            if (i == 4) await SendAsync(channel ?? network, $": comment\n\ndata: {Invalidated}\n\ndata: {First}\n\n", ct);
            await SendAsync(channel ?? network, $"event: message\r\ndata: {replies[i]}\r\n\r\n", ct);
        }
        if (channel is not null)
        {
            var end = new byte[1];
            Assert.Equal(0, await channel.ReadAsync(end, ct));
            return;
        }
        using var close = await listener.AcceptTcpClientAsync(ct);
        using var delete = close.GetStream();
        await ReadAsync(delete, "DELETE /rpc", true, ct);
        await SendAsync(delete, "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n", ct);
    }

    private static async Task<string> ReadAsync(NetworkStream network, string expected, bool session, CancellationToken ct)
    {
        using var input = new StreamReader(network, Encoding.Latin1, false, leaveOpen: true);
        Assert.Equal($"{expected} HTTP/1.1", await input.ReadLineAsync(ct));
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (await input.ReadLineAsync(ct) is { Length: > 0 } line)
        {
            var split = line.IndexOf(':');
            headers[line[..split]] = line[(split + 1)..].Trim();
        }
        Assert.Equal("session-value", headers["X-Sample"]);
        if (session)
        {
            Assert.Equal("bound", headers["Mcp-Session-Id"]);
            Assert.Equal("2025-03-26", headers["MCP-Protocol-Version"]);
        }
        if (!headers.TryGetValue("Content-Length", out var length)) return "";
        var bytes = new char[int.Parse(length)];
        Assert.Equal(bytes.Length, await input.ReadBlockAsync(bytes, ct));
        return new string(bytes);
    }

    private static ValueTask SendAsync(NetworkStream stream, string text, CancellationToken ct) =>
        stream.WriteAsync(Encoding.UTF8.GetBytes(text), ct);

    [Fact]
    public async Task Sse_rejects_endpoint_event_that_would_forward_headers_to_another_origin()
    {
        var service = new McpServerRecord { Transport = "sse", Url = "https://mcp.invalid/sse" };
        var handler = new ForeignEndpoint();
        await Assert.ThrowsAsync<EndOfStreamException>(() => McpToolSession.ConnectAsync(service, _root, handler, _timeout.Token));
        Assert.Equal(1, handler.Requests);
    }

    private sealed class ForeignEndpoint : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("event: endpoint\ndata: https://other.invalid/post\n\n", Encoding.UTF8, "text/event-stream"),
            });
        }
    }
}
