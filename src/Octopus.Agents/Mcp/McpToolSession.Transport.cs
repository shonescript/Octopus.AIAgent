using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Octopus.Core.Mcp;

namespace Octopus.Agents.Mcp;

public sealed partial class McpToolSession
{
    private const string EventStream = "text/event-stream";
    private const string SessionHeader = "Mcp-Session-Id";

    private async Task WriteAsync(JsonObject request, bool notification, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var text = request.ToJsonString();
        if (_input is not null)
        {
            // A full synchronous OS pipe cannot honor cancellation until the child exits. Let the owner reach
            // DisposeAsync to terminate the process group, then drain any outstanding write there.
            try
            {
                _write = _input.WriteAsync(Encoding.UTF8.GetBytes(text + "\n"), cancellationToken).AsTask();
                await _write.WaitAsync(cancellationToken).ConfigureAwait(false);
                _write = _input.FlushAsync(cancellationToken);
                await _write.WaitAsync(cancellationToken).ConfigureAwait(false);
                _write = null;
            }
            catch (OperationCanceledException)
            {
                _closed.TrySetResult();
                throw;
            }
            return;
        }

        var legacy = _server.Transport == McpTransportKinds.Sse;
        var uri = legacy ? await _postEndpoint.Task.WaitAsync(cancellationToken).ConfigureAwait(false) : _url;
        using var message = CreateMessage(HttpMethod.Post, uri);
        message.Content = new StringContent(text, Encoding.UTF8, "application/json");
        using var response = await SendAsync(message, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (legacy) return;

        if (response.Headers.TryGetValues(SessionHeader, out var values))
        {
            var sessionId = values.Single();
            if (string.IsNullOrEmpty(sessionId) || sessionId.Length > 1024 || sessionId.Any(c => c is < '!' or > '~')
                || (_sessionId is not null && sessionId != _sessionId))
            {
                throw new InvalidDataException("Invalid MCP session ID.");
            }
            _sessionId = sessionId;
        }
        if (notification) return;
        if (IsSse(response))
        {
            await foreach (var (_, data) in EventsAsync(response, cancellationToken).ConfigureAwait(false))
            {
                if (Receive(data)) return;
            }
            throw new EndOfStreamException();
        }
        if (response.Content.Headers.ContentLength > MaxMessage) throw new InvalidDataException("MCP response too large.");
        await response.Content.LoadIntoBufferAsync(MaxMessage, cancellationToken).ConfigureAwait(false);
        if (!Receive(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)))
        {
            throw new InvalidDataException("Mismatched MCP reply.");
        }
    }

    private async Task ReadEventsAsync(CancellationToken cancellationToken)
    {
        using var message = CreateMessage(HttpMethod.Get, _url);
        using var response = await SendAsync(message, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (!IsSse(response)) throw new InvalidDataException("Expected MCP event stream.");
        await foreach (var (kind, data) in EventsAsync(response, cancellationToken).ConfigureAwait(false))
        {
            if (kind == "endpoint" && _server.Transport == McpTransportKinds.Sse)
            {
                // Legacy SSE supplies a POST URL via an untrusted event. Never forward headers to a different origin.
                if (_url is null || !Uri.TryCreate(_url, data, out var uri) || uri.Scheme != _url.Scheme || uri.IdnHost != _url.IdnHost
                    || uri.Port != _url.Port || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || !_postEndpoint.TrySetResult(uri))
                {
                    throw new InvalidDataException("Invalid MCP event endpoint.");
                }
            }
            else if (kind is "" or "message")
            {
                Receive(data);
            }
        }
    }

    private static bool IsSse(HttpResponseMessage response) =>
        string.Equals(response.Content.Headers.ContentType?.MediaType, EventStream, StringComparison.OrdinalIgnoreCase);

    private HttpRequestMessage CreateMessage(HttpMethod method, Uri? uri)
    {
        var message = new HttpRequestMessage(method, uri);
        if (method == HttpMethod.Post) message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(EventStream));
        if (_sessionId is not null) message.Headers.Add(SessionHeader, _sessionId);
        if (_protocolVersion is not null && _server.Transport == McpTransportKinds.Http)
        {
            message.Headers.Add("MCP-Protocol-Version", _protocolVersion);
        }
        foreach (var (name, value) in _server.Headers)
        {
            if (name.Equals(SessionHeader, StringComparison.OrdinalIgnoreCase)
                || name.Equals("MCP-Protocol-Version", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Host", StringComparison.OrdinalIgnoreCase) || value.AsSpan().IndexOfAny('\r', '\n') >= 0
                || !message.Headers.TryAddWithoutValidation(name, value))
            {
                message.Dispose();
                throw new InvalidDataException("Invalid MCP request header.");
            }
        }
        return message;
    }

    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken cancellationToken) =>
        (_http ?? throw new InvalidOperationException()).SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

    private async Task DeleteSessionAsync()
    {
        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var request = CreateMessage(HttpMethod.Delete, _url);
            using var response = await SendAsync(request, stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or InvalidDataException)
        {
            // DELETE is optional and may race a server-initiated close. Never redo a request to terminate a session.
        }
    }

    private static async IAsyncEnumerable<(string Kind, string Data)> EventsAsync(
        HttpResponseMessage response, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var input = new StreamReader(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), Encoding.UTF8);
        var kind = "";
        var data = new StringBuilder();
        await foreach (var line in LinesAsync(input, cancellationToken).ConfigureAwait(false))
        {
            if (line.Length == 0)
            {
                if (data.Length > 0) yield return (kind, data.ToString());
                kind = "";
                data.Clear();
            }
            else if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                kind = line[6..].Trim();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length + line.Length > MaxMessage) throw new InvalidDataException("MCP event too large.");
                if (data.Length > 0) data.Append('\n');
                data.Append(line.AsSpan(line.Length > 5 && line[5] == ' ' ? 6 : 5));
            }
        }
        if (data.Length > 0) yield return (kind, data.ToString());
    }

    // Limit input as it arrives. ReadLineAsync can allocate indefinitely if a server never terminates its message.
    private static async IAsyncEnumerable<string> LinesAsync(StreamReader input, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        var line = new StringBuilder();
        int count;
        while ((count = await input.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            for (var start = 0; start < count;)
            {
                var end = Array.IndexOf(buffer, '\n', start, count - start);
                var length = (end < 0 ? count : end) - start;
                if (line.Length + length > MaxMessage) throw new InvalidDataException("MCP line too large.");
                line.Append(buffer, start, length);
                if (end < 0) break;
                yield return line.ToString().TrimEnd('\r');
                line.Clear();
                start = end + 1;
            }
        }
        if (line.Length > 0) yield return line.ToString();
    }
}
