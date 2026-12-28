using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Core.Mcp;
using Octopus.Platform;

namespace Octopus.Agents.Mcp;

/// <summary>A single private MCP connection. Its owner serializes requests and authorizes every call.</summary>
public interface IMcpToolSession : IAsyncDisposable
{
    bool IsClosed { get; }
    event Action? ToolsChanged;
    Task<IReadOnlyList<McpToolInfo>> ListToolsAsync(CancellationToken cancellationToken);
    Task<JsonObject> CallAsync(string toolName, JsonObject arguments, CancellationToken cancellationToken);
}

// A JSON-RPC error is a definitive reply, unlike losing the connection after a write.
public sealed class McpRpcException() : Exception("MCP request rejected.");

public sealed partial class McpToolSession : IMcpToolSession
{
    private const int MaxMessage = 2 * 1024 * 1024;
    private const int MaxPages = 64;
    private const int MaxTools = 512;
    private readonly McpServerRecord _server;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource<Uri> _postEndpoint = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HttpClient? _http;
    private readonly Uri? _url;
    private OwnedProcess? _owned;
    private Process? _batch;
    private Stream? _input;
    private Task? _write;
    private Task? _reader;
    private Task? _stderr;
    private string? _sessionId;
    private string? _protocolVersion;
    private int _id;
    private volatile Pending? _pending;
    private bool _disposed;

    private sealed record Pending(int Id, TaskCompletionSource<JsonObject> Reply);

    private McpToolSession(McpServerRecord server, HttpMessageHandler? handler)
    {
        _server = server.Clone();
        if (!_server.Enabled || _server.Headers.Values.Concat(_server.Env.Values).Any(McpSecretReference.IsReference))
        {
            throw new InvalidOperationException("MCP configuration unavailable.");
        }
        if (_server.Transport == McpTransportKinds.Stdio) return;
        if (_server.Transport is not (McpTransportKinds.Http or McpTransportKinds.Sse)
            || !Uri.TryCreate(server.Url, UriKind.Absolute, out _url)
            || (_url.Scheme != Uri.UriSchemeHttp && _url.Scheme != Uri.UriSchemeHttps)
            || _url.UserInfo.Length != 0 || _url.Fragment.Length != 0)
        {
            throw new InvalidDataException("Invalid MCP transport or address.");
        }

        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public bool IsClosed => _closed.Task.IsCompleted;
    public event Action? ToolsChanged;

    public static Task<IMcpToolSession> ConnectAsync(McpServerRecord server, string workingDirectory, CancellationToken cancellationToken) =>
        ConnectAsync(server, workingDirectory, null, cancellationToken);

    internal static async Task<IMcpToolSession> ConnectAsync(
        McpServerRecord server, string workingDirectory, HttpMessageHandler? handler, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var connection = new McpToolSession(server, handler);
        try
        {
            await connection.StartAsync(workingDirectory, cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task StartAsync(string workingDirectory, CancellationToken cancellationToken)
    {
        if (_server.Transport == McpTransportKinds.Stdio)
        {
            if (string.IsNullOrWhiteSpace(_server.Command) || !Path.IsPathFullyQualified(workingDirectory))
            {
                throw new InvalidDataException("Missing MCP command or working directory.");
            }
            var start = McpJsonRpcClient.StdioStartInfo(_server, workingDirectory);
            // ProcessCommand supplies a prequoted Arguments string only for Windows .cmd/.bat shims.
            if (start.Arguments.Length == 0)
            {
                _owned = OwnedProcess.Start(start);
                _input = _owned.StandardInput;
                _stderr = _owned.StandardError.CopyToAsync(Stream.Null, _lifetime.Token);
            }
            else
            {
                _batch = Process.Start(start) ?? throw new InvalidOperationException("MCP failed to start.");
                _input = _batch.StandardInput.BaseStream;
                _stderr = _batch.StandardError.BaseStream.CopyToAsync(Stream.Null, _lifetime.Token);
            }
            _reader = ReadPushAsync(_lifetime.Token);
        }
        else if (_server.Transport == McpTransportKinds.Sse)
        {
            _reader = ReadPushAsync(_lifetime.Token);
            await AwaitPushAsync(_postEndpoint.Task, cancellationToken).ConfigureAwait(false);
        }

        var init = McpJsonRpcClient.BuildInitializeRequest(++_id);
        var result = await RequestAsync(init, cancellationToken).ConfigureAwait(false);
        _protocolVersion = result["protocolVersion"]?.GetValue<string>() ?? "2025-03-26";
        if (_protocolVersion is not ("2024-11-05" or "2025-03-26" or "2025-06-18" or "2025-11-25"))
        {
            throw new InvalidDataException("Unsupported MCP version.");
        }
        var ready = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" };
        await WriteAsync(ready, notification: true, cancellationToken).ConfigureAwait(false);
        if (_server.Transport == McpTransportKinds.Http && result["capabilities"]?["tools"]?["listChanged"]?.GetValue<bool>() == true)
        {
            // The optional GET stream is for notifications. A server can decline it and deliver them on POST instead.
            _reader = ReadPushAsync(_lifetime.Token);
        }
    }

    public async Task<IReadOnlyList<McpToolInfo>> ListToolsAsync(CancellationToken cancellationToken)
    {
        var tools = new List<McpToolInfo>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var total = 0;
        string? cursor = null;
        do
        {
            var parameters = new JsonObject();
            if (cursor is not null) parameters["cursor"] = cursor;
            var rpc = McpJsonRpcClient.BuildJsonRpcRequest(++_id, "tools/list", parameters);
            var result = await RequestAsync(rpc, cancellationToken).ConfigureAwait(false);
            if (result["tools"] is not JsonArray page || page.Count > MaxTools - tools.Count)
            {
                throw new InvalidDataException("Invalid MCP tool list.");
            }

            foreach (var entry in page)
            {
                if (entry is not JsonObject item || item["name"] is not JsonValue nameNode
                    || !nameNode.TryGetValue<string>(out var name) || string.IsNullOrWhiteSpace(name) || name.Length > 256
                    || item["inputSchema"] is not JsonObject schema)
                {
                    continue;
                }
                var description = item["description"]?.GetValue<string>() ?? "";
                var json = schema.ToJsonString();
                total += name.Length + description.Length + json.Length;
                if (total > MaxMessage) throw new InvalidDataException("MCP catalog too large.");
                tools.Add(new McpToolInfo(name, description, json));
            }

            cursor = result["nextCursor"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(cursor) && (cursor.Length > 4096 || !cursors.Add(cursor) || cursors.Count >= MaxPages))
            {
                throw new InvalidDataException("Invalid MCP cursor.");
            }
        } while (!string.IsNullOrEmpty(cursor));
        return tools;
    }

    public Task<JsonObject> CallAsync(string toolName, JsonObject arguments, CancellationToken cancellationToken)
    {
        var parameters = new JsonObject { ["name"] = toolName, ["arguments"] = arguments.DeepClone() };
        return RequestAsync(McpJsonRpcClient.BuildJsonRpcRequest(++_id, "tools/call", parameters), cancellationToken);
    }

    private async Task<JsonObject> RequestAsync(JsonObject request, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (IsClosed) throw new EndOfStreamException();
        var pending = new Pending(_id, new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously));
        _pending = pending;
        try
        {
            await WriteAsync(request, notification: false, cancellationToken).ConfigureAwait(false);
            var reply = await AwaitPushAsync(pending.Reply.Task, cancellationToken).ConfigureAwait(false);
            if (reply["error"] is JsonObject) throw new McpRpcException();
            return reply["result"] as JsonObject ?? throw new InvalidDataException("Missing MCP result.");
        }
        finally
        {
            _pending = null;
        }
    }

    private async Task<T> AwaitPushAsync<T>(Task<T> pending, CancellationToken cancellationToken)
    {
        await Task.WhenAny(pending, _closed.Task).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!pending.IsCompleted) throw new EndOfStreamException();
        return await pending.ConfigureAwait(false);
    }

    private bool Receive(string message)
    {
        if (JsonNode.Parse(message) is not JsonObject rpc || rpc["jsonrpc"]?.GetValue<string>() != "2.0")
        {
            throw new InvalidDataException("Invalid MCP message.");
        }
        if (rpc["method"] is JsonValue method)
        {
            if (method.GetValue<string>() == "notifications/tools/list_changed") ToolsChanged?.Invoke();
            return false;
        }
        return _pending is { } pending && rpc["id"] is JsonValue id && id.TryGetValue<int>(out var value)
            && value == pending.Id && pending.Reply.TrySetResult(rpc);
    }

    private async Task ReadPushAsync(CancellationToken cancellationToken)
    {
        try
        {
            if ((_owned?.StandardOutput ?? _batch?.StandardOutput.BaseStream) is { } output)
            {
                using var reader = new StreamReader(output, Encoding.UTF8, leaveOpen: true);
                await foreach (var line in LinesAsync(reader, cancellationToken).ConfigureAwait(false))
                {
                    if (!string.IsNullOrWhiteSpace(line)) Receive(line);
                }
            }
            else
            {
                await ReadEventsAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or InvalidOperationException
            or InvalidDataException or JsonException or ArgumentException or FormatException)
        {
            // Signal failure without attaching server-supplied input or credentials to a public exception.
        }
        finally
        {
            if (_server.Transport != McpTransportKinds.Http)
            {
                _closed.TrySetResult();
                if (!cancellationToken.IsCancellationRequested) ToolsChanged?.Invoke();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _closed.TrySetResult();
        await _lifetime.CancelAsync().ConfigureAwait(false);
        if (_owned is { } owned) await owned.TerminateGroupAsync(TimeSpan.Zero, CancellationToken.None).ConfigureAwait(false);
        if (_batch is { } batch) McpJsonRpcClient.TryKill(batch);
        if (_sessionId is not null && _server.Transport == McpTransportKinds.Http)
        {
            await DeleteSessionAsync().ConfigureAwait(false);
        }
        _http?.Dispose();
        try
        {
            var pending = Task.WhenAll(_reader ?? Task.CompletedTask, _stderr ?? Task.CompletedTask, _write ?? Task.CompletedTask);
            await pending.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or TimeoutException)
        {
            // Killing the child closes both pipe handles.
        }
        finally
        {
            _owned?.Dispose();
            if (_batch is not null) ProcessDisposal.Dispose(_batch);
            _lifetime.Dispose();
        }
    }
}
