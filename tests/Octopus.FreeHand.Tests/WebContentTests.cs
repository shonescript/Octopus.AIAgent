using System.Buffers.Text;
using System.Text;
using Octopus.InProcessAgents;

namespace Octopus.FreeHand.Tests;

public sealed class WebContentTests
{
    private static readonly Uri PageUrl = new("https://www.example.org/");

    [Fact]
    public async Task SearchEncodesQueryAndReturnsDistinctPublicLinksWithTitlesAndSnippets()
    {
        var token = TestContext.Current.CancellationToken;
        const string query = "C# & 中文 + .NET";
        var encoded = Base64Url.EncodeToString(Encoding.UTF8.GetBytes("https://example.org/second"));
        var html = $$"""
            <ol id="b_results">
              <li class="b_ad"><h2><a href="https://ad.example.org/">Sponsored</a></h2></li>
              <li class="b_algo"><h2><a href="http://127.0.0.1/">Private</a></h2></li>
              <li class="b_algo"><h2><a href="javascript:alert(1)">Script</a></h2></li>
              <li class="b_algo"><h2><a href="/ck/a?u=a1%21">Broken</a></h2></li>
              <li class="b_algo"><h2><a href="https://example.org/?a=1&amp;b=2"><strong>C#</strong> &amp; 中文</a></h2>
                <div class="b_caption"><p>First&nbsp; <em>snippet</em>.</p></div></li>
              <li class="b_algo"><h2><a href="https://example.org/?a=1&amp;b=2">Duplicate</a></h2></li>
              <li class="b_algo"><h2><a href="https://www.bing.com/ck/a?!&amp;u=a1{{encoded}}&amp;ntb=1">Second</a></h2></li>
              <li class="b_algo"><h2><a href="https://example.org/third">Too many</a></h2></li>
            </ol>
            """;

        var output = await WebContent.SearchAsync(query, 2, (url, ct) =>
        {
            Assert.Equal(token, ct);
            Assert.Equal("https://www.bing.com/search?q=" + Uri.EscapeDataString(query), url.AbsoluteUri);
            return Task.FromResult(new WebPage(url, "text/html", html));
        }, token);

        Assert.Equal("1. C# & 中文\nhttps://example.org/?a=1&b=2\nFirst snippet.\n\n2. Second\nhttps://example.org/second", output);
    }

    [Fact]
    public async Task SearchBoundsOutputWithoutCuttingAddressesOrSurrogatePairs()
    {
        var title = new string('x', 510) + "😀";
        var path = new string('a', 7900);
        var html = string.Concat(Enumerable.Range(0, 10).Select(i =>
            $"<li class='b_algo'><h2><a href='https://example.org/{i}/{path}'>{title}XYZ</a></h2></li>"));
        var result = await WebContent.SearchAsync("query", 10, (url, _) =>
            Task.FromResult(new WebPage(url, "text/html", html)), TestContext.Current.CancellationToken);
        Assert.InRange(result.Length, 8000, BuiltInTool.OutputLimit);
        Assert.EndsWith(path, result, StringComparison.Ordinal);
        Assert.Contains(new string('x', 510) + "…", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchDistinguishesNoResultsFromAnUnrecognizedOrChallengePage()
    {
        var token = TestContext.Current.CancellationToken;
        var result = await WebContent.SearchAsync("query", 1, (url, _) =>
            Task.FromResult(new WebPage(url, "text/html", "<li class='b_no'>No matches</li>")), token);
        Assert.Equal("No search results found.", result);

        await Assert.ThrowsAsync<InvalidOperationException>(() => WebContent.SearchAsync("query", 1, (url, _) =>
            Task.FromResult(new WebPage(url, "text/html", "<h1>Verify you are human</h1>")), token));
    }

    [Fact]
    public void HtmlExtractsVisibleMainContentWithoutExecutingOrFetchingEmbeddedResources()
    {
        var html = """
            <html><head><title>News &amp; notes</title></head>
            <body><header>Menu</header><main>
              <script src="/ignore.js">danger()</script><style>p{color:red}</style><template>Hidden</template>
              <h1>Article</h1><p>Read <a href="https://example.org/">this</a>.<br>More&nbsp; text</p>
              <span hidden>Hidden</span><div aria-hidden="true">Also hidden</div>
              <pre><code>first
              <span>second</span></code></pre>
              <table><tr><th>A</th><th>B</th></tr><tr><td>1</td><td>2</td></tr></table>
            </main><footer>End</footer></body></html>
            """;
        var text = WebContent.ExtractText(new(PageUrl, "text/html", html));
        Assert.Equal("News & notes\n\nArticle\nRead this.\nMore text\nfirst\n  second\nA B\n1 2", text);
    }

    [Fact]
    public void HtmlFallsBackToBodyAndAvoidsRepeatingTheTitle()
    {
        const string html = "<title>Hello</title><body><nav>Skip</nav><h1>Hello</h1><p>World</p></body>";
        Assert.Equal("Hello\nWorld", WebContent.ExtractText(new(PageUrl, "application/xhtml+xml", html)));
    }

    [Theory]
    [InlineData("text/plain")]
    [InlineData("application/json")]
    [InlineData("application/xml")]
    public void NonHtmlContentPreservesMarkupAndWhitespace(string type)
    {
        const string content = "  <example>\n  &amp;  </example>\n";
        Assert.Equal(content, WebContent.ExtractText(new(PageUrl, type, content)));
    }
}
