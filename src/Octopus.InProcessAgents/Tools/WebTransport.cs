using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Octopus.InProcessAgents;

internal sealed record WebPage(Uri Url, string ContentType, string Text);

internal static class WebTransport
{
    internal const int MaxBytes = 2 * 1024 * 1024;
    private const int MaxRedirects = 5;

    private static readonly IPNetwork GlobalIPv6 = IPNetwork.Parse("2000::/3");
    private static readonly IPNetwork[] Reserved =
    [
        IPNetwork.Parse("0.0.0.0/8"), IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("127.0.0.0/8"), IPNetwork.Parse("169.254.0.0/16"), IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.0.0.0/24"), IPNetwork.Parse("192.0.2.0/24"), IPNetwork.Parse("192.88.99.0/24"),
        IPNetwork.Parse("192.168.0.0/16"), IPNetwork.Parse("198.18.0.0/15"), IPNetwork.Parse("198.51.100.0/24"),
        IPNetwork.Parse("203.0.113.0/24"), IPNetwork.Parse("224.0.0.0/3"), IPNetwork.Parse("168.63.129.16/32"),
        IPNetwork.Parse("2001::/23"), IPNetwork.Parse("2001:db8::/32"), IPNetwork.Parse("2002::/16"), IPNetwork.Parse("3fff::/20"),
    ];

    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        // A proxy could resolve an approved hostname to a different, non-public destination.
        UseProxy = false,
        ConnectCallback = ConnectAsync,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        AutomaticDecompression = DecompressionMethods.All,
        ActivityHeadersPropagator = null,
    })
    {
        DefaultRequestHeaders = { UserAgent = { new("Octopus", "1.0") } },
    };

    internal static bool IsValidUrl(Uri url)
    {
        if (!url.IsAbsoluteUri || url.Scheme is not ("https" or "http") || url.UserInfo.Length != 0
            || url.Port <= 0 || url.IsLoopback || url.HostNameType == UriHostNameType.Basic)
        {
            return false;
        }

        string host;
        try
        {
            host = url.IdnHost.TrimEnd('.');
        }
        catch (UriFormatException)
        {
            return false;
        }

        if (IPAddress.TryParse(host, out var address)) return IsPublic(address);
        return url.HostNameType == UriHostNameType.Dns && host.Contains('.')
            && !host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            && !host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            && !host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            && !host.EndsWith(".home.arpa", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && (address.ScopeId != 0 || !GlobalIPv6.Contains(address))) return false;
        return !Reserved.Any(network => network.Contains(address));
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var endpoint = context.DnsEndPoint;
        var addresses = await Dns.GetHostAddressesAsync(endpoint.Host, cancellationToken).ConfigureAwait(false);
        // Connect to exactly the validated answers. No second DNS lookup can change the destination.
        if (addresses.Length == 0 || !addresses.All(IsPublic)) throw new HttpRequestException("Expected public IP addresses.");
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, endpoint.Port, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static Task<WebPage> GetAsync(Uri url, CancellationToken cancellationToken) => GetAsync(Client, url, cancellationToken);

    internal static async Task<WebPage> GetAsync(HttpClient client, Uri url, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        try
        {
            for (var redirects = 0; ; redirects++)
            {
                token.ThrowIfCancellationRequested();
                if (!IsValidUrl(url)) throw new InvalidOperationException("Expected a public HTTP or HTTPS URL without credentials.");
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                {
                    if (redirects >= MaxRedirects) throw new InvalidOperationException("Too many redirects.");
                    if (response.Headers.Location is not { } location || !Uri.TryCreate(url, location, out var next)
                        || url.Scheme == "https" && next.Scheme != "https")
                    {
                        throw new InvalidOperationException("Invalid or insecure redirect.");
                    }
                    url = next;
                    continue;
                }

                if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"The server returned HTTP {(int)response.StatusCode}.");
                return await ReadAsync(url, response.Content, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("The web request timed out.");
        }
        catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            throw new InvalidOperationException("The web response exceeds the size limit.");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or UriFormatException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Could not load the public web page.");
        }
    }

    private static async Task<WebPage> ReadAsync(Uri url, HttpContent content, CancellationToken cancellationToken)
    {
        var type = content.Headers.ContentType;
        var media = type?.MediaType?.ToLowerInvariant() ?? "text/plain";
        if (content.Headers.ContentEncoding.Count > 0 || !(media.StartsWith("text/", StringComparison.Ordinal)
            || media is "application/json" or "application/xml" or "application/javascript"
            || media.EndsWith("+json", StringComparison.Ordinal) || media.EndsWith("+xml", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("Only text-based web content is supported.");
        }

        // The limit must also cover chunked and automatically decompressed responses.
        await content.LoadIntoBufferAsync(MaxBytes, cancellationToken).ConfigureAwait(false);
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, GetEncoding(type?.CharSet), detectEncodingFromByteOrderMarks: true);
        var text = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        if (text.Contains('\0')) throw new InvalidOperationException("The web response appears to be binary.");
        return new(url, media, text);
    }

    private static Encoding GetEncoding(string? charset)
    {
        if (string.IsNullOrWhiteSpace(charset)) return Encoding.UTF8;
        try
        {
            var name = charset.Trim('"');
            return CodePagesEncodingProvider.Instance.GetEncoding(name) ?? Encoding.GetEncoding(name);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
            throw new InvalidOperationException("The web response uses an unsupported character encoding.");
        }
    }
}
