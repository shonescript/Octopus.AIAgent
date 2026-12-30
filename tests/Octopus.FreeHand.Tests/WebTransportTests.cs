using System.Net;
using System.Text;
using Octopus.InProcessAgents;

namespace Octopus.FreeHand.Tests;

public sealed class WebTransportTests
{
    private static readonly Uri Page = new("https://example.org/base/page?q=private");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("https://example.org/path")]
    [InlineData("http://8.8.8.8:8080/")]
    [InlineData("https://[2606:4700:4700::1111]/")]
    public void PublicWebUrlsAreAccepted(string url) => Assert.True(WebTransport.IsValidUrl(new Uri(url)));

    [Theory]
    [InlineData("file:///document")]
    [InlineData("ftp://example.org")]
    [InlineData("https://user:pass@example.org")]
    [InlineData("http://localhost./")]
    [InlineData("http://intranet/")]
    [InlineData("http://app.localhost/")]
    [InlineData("http://metadata.google.internal/")]
    [InlineData("http://0.0.0.0/")]
    [InlineData("http://127.1/")]
    [InlineData("http://2130706433/")]
    [InlineData("http://0xc0a80001/")]
    [InlineData("https://10.1.2.3/")]
    [InlineData("https://172.31.255.254/")]
    [InlineData("http://100.100.100.200/")]
    [InlineData("http://168.63.129.16/")]
    [InlineData("http://169.254.169.254/")]
    [InlineData("https://[::1]/")]
    [InlineData("https://[::ffff:127.0.0.1]/")]
    [InlineData("https://[fe80::2]/")]
    [InlineData("https://[fd00:ec2::254]/")]
    [InlineData("https://[64:ff9b::7f00:1]/")]
    [InlineData("https://[2002:7f00:1::]/")]
    public void RejectsNonPublicOrCredentialedTargets(string url) => Assert.False(WebTransport.IsValidUrl(new Uri(url)));

    [Fact]
    public async Task ResolvesRelativeRedirectsAndRespectsTheFinalContentTypeAndCharset()
    {
        var destination = new Uri("https://example.org/articles/item");
        using var client = new HttpClient(new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            if (request.RequestUri == Page) return Redirect("../articles/item");
            Assert.Equal(destination, request.RequestUri);
            return new(HttpStatusCode.OK) { Content = new StringContent("café", Encoding.Latin1, "text/html") };
        }));
        var page = await WebTransport.GetAsync(client, Page, Token);
        Assert.Equal(new WebPage(destination, "text/html", "café"), page);
    }

    [Theory]
    [InlineData("https://169.254.169.254/secret")]
    [InlineData("//[::1]/secret")]
    [InlineData("https://user@example.org/secret")]
    [InlineData("http://example.org/secret")]
    [InlineData("file:///secret")]
    public async Task UnsafeRedirectNeverSendsTheNextRequest(string location)
    {
        var requests = 0;
        using var client = new HttpClient(new StubHandler(_ =>
        {
            requests++;
            return Redirect(location);
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => WebTransport.GetAsync(client, Page, Token));
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task StopsRedirectLoops()
    {
        using var client = new HttpClient(new StubHandler(_ => Redirect("/loop")));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => WebTransport.GetAsync(client, Page, Token));
        Assert.Contains("redirects", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsOversizedBodiesWithoutAContentLength()
    {
        using var client = new HttpClient(new StubHandler(_ => new(HttpStatusCode.OK)
        {
            Content = new StreamContent(new NonSeekableBody(new byte[WebTransport.MaxBytes + 1])),
        }));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => WebTransport.GetAsync(client, Page, Token));
        Assert.Contains("size limit", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsBinaryContent()
    {
        using var client = new HttpClient(new StubHandler(_ => new(HttpStatusCode.OK)
        {
            Content = new StringContent("binary", Encoding.UTF8, "image/png"),
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => WebTransport.GetAsync(client, Page, Token));
    }

    [Fact]
    public async Task ErrorsDoNotReflectQueryParametersOrServerControlledMessages()
    {
        using var client = new HttpClient(new StubHandler(_ => new(HttpStatusCode.Forbidden) { ReasonPhrase = "private" }));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => WebTransport.GetAsync(client, Page, Token));
        Assert.Contains("403", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DistinguishesCallerCancellationFromTimeout()
    {
        using var client = new HttpClient(new StubHandler(_ => throw new TaskCanceledException()));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => WebTransport.GetAsync(client, Page, Token));
        Assert.Contains("timed out", error.Message, StringComparison.Ordinal);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WebTransport.GetAsync(client, Page, cancelled.Token));
    }

    private static HttpResponseMessage Redirect(string location) =>
        new(HttpStatusCode.Redirect) { Headers = { Location = new Uri(location, UriKind.RelativeOrAbsolute) } };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(response(request));
    }

    private sealed class NonSeekableBody(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}
