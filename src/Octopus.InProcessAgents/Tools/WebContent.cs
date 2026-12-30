using System.Buffers.Text;
using System.Text;
using System.Web;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Octopus.InProcessAgents;

internal static class WebContent
{
    internal static Task<string> SearchAsync(string query, int maxResults, CancellationToken cancellationToken) =>
        SearchAsync(query, maxResults, WebTransport.GetAsync, cancellationToken);

    internal static async Task<string> SearchAsync(string query, int maxResults, Func<Uri, CancellationToken, Task<WebPage>> fetch,
        CancellationToken cancellationToken)
    {
        var url = new Uri("https://www.bing.com/search?q=" + Uri.EscapeDataString(query));
        var page = await fetch(url, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        using var document = Parse(page.Text);
        var results = new StringBuilder();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in document.QuerySelectorAll("li.b_algo"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var link = item.QuerySelector("h2 a[href]");
            if (link is null || ResultUrl(page.Url, link.GetAttribute("href")) is not { Length: <= 8192 } destination) continue;
            var title = Excerpt(link, 512);
            if (title.Length == 0 || !seen.Add(destination)) continue;

            var snippet = Excerpt(item.QuerySelector(".b_caption p") ?? item.QuerySelector("p"), 1024);
            // Omit the last entry instead of cutting through the address a follow-up fetch will use.
            if (results.Length + title.Length + destination.Length + snippet.Length + 8 > BuiltInTool.OutputLimit) break;
            if (results.Length != 0) results.Append("\n\n");
            results.Append(seen.Count).Append(". ").Append(title).Append('\n').Append(destination);
            if (snippet.Length != 0) results.Append('\n').Append(snippet);
            if (seen.Count >= maxResults) break;
        }

        if (results.Length > 0) return results.ToString();
        if (document.QuerySelector(".b_no, .b_noResults") is not null) return "No search results found.";
        throw new InvalidOperationException("Bing did not return readable search results. It may require browser verification.");
    }

    private static string Excerpt(IElement? element, int limit)
    {
        var text = VisibleText(element);
        if (text.Length <= limit) return text;
        var end = char.IsLowSurrogate(text[limit - 1]) ? limit - 2 : limit - 1;
        return text[..end] + "…";
    }

    private static string? ResultUrl(Uri origin, string? href)
    {
        if (string.IsNullOrWhiteSpace(href) || !Uri.TryCreate(origin, href, out var url)) return null;
        // Some regions wrap links in a Bing tracking URL with an "a1"-prefixed, base64url-encoded destination.
        if (url.AbsolutePath == "/ck/a" && (url.IdnHost == "bing.com" || url.IdnHost.EndsWith(".bing.com", StringComparison.OrdinalIgnoreCase)))
        {
            var encoded = HttpUtility.ParseQueryString(url.Query)["u"];
            if (encoded is null || !encoded.StartsWith("a1", StringComparison.Ordinal)) return null;
            try
            {
                var target = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(encoded.AsSpan(2)));
                if (!Uri.TryCreate(target, UriKind.Absolute, out url)) return null;
            }
            catch (FormatException)
            {
                return null;
            }
        }
        else if (!href.StartsWith("//", StringComparison.Ordinal) && !Uri.IsWellFormedUriString(href, UriKind.Absolute))
        {
            return null;
        }
        return WebTransport.IsValidUrl(url) ? url.AbsoluteUri : null;
    }

    internal static string ExtractText(WebPage page)
    {
        if (page.ContentType is not ("text/html" or "application/xhtml+xml")) return page.Text;
        using var document = Parse(page.Text);
        var text = VisibleText(document.QuerySelector("main, [role=main]"));
        if (text.Length == 0) text = VisibleText(document.Body);
        var title = VisibleText(document.QuerySelector("head title"));
        return title.Length == 0 || text.StartsWith(title, StringComparison.Ordinal) ? text
            : text.Length == 0 ? title : title + "\n\n" + text;
    }

    // The standalone parser has no resource loader or script engine. Bound the tree depth for the recursive text walk.
    private static IDocument Parse(string html) =>
        new HtmlParser(new HtmlParserOptions { MaximumDepth = 128, SkipComments = true, SkipScriptText = true }).ParseDocument(html);

    private static string VisibleText(IElement? root)
    {
        if (root is null) return "";
        var output = new StringBuilder();
        var separator = '\0';
        Append(root, preformatted: false);
        return output.ToString().Trim();

        void Append(IElement element, bool preformatted)
        {
            var tag = element.LocalName;
            if (tag is "script" or "style" or "noscript" or "template" or "iframe" or "svg" or "nav" or "footer"
                || element.HasAttribute("hidden") || element.GetAttribute("aria-hidden") == "true")
            {
                return;
            }

            var block = tag is "br" or "hr" or "article" or "header" or "section" or "div" or "p" or "li" or "pre" or "blockquote"
                or "tr" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "dt" or "dd";
            if (block) separator = '\n';
            preformatted |= tag == "pre";
            foreach (var child in element.ChildNodes)
            {
                if (child is IElement nested)
                {
                    Append(nested, preformatted);
                }
                else if (child is IText text)
                {
                    foreach (var c in text.Data)
                    {
                        if (!preformatted && char.IsWhiteSpace(c))
                        {
                            if (separator == '\0') separator = ' ';
                            continue;
                        }
                        if (separator != '\0' && output.Length > 0) output.Append(separator);
                        separator = '\0';
                        output.Append(c);
                    }
                }
            }
            if (block) separator = '\n';
            if (tag is "td" or "th") separator = ' ';
        }
    }
}
