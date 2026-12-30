using System.Text.Json;

namespace Octopus.InProcessAgents;

public static class WebTools
{
    public const string SearchName = "web_search";
    public const string FetchName = "web_fetch";

    internal static readonly ToolHandler Search = new(
        new(SearchName, "Send a public search query to Bing and return titles, URLs and snippets. Never include private data.",
            JsonElement.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "query": {"type": "string", "minLength": 1, "maxLength": 512},
                    "max_results": {"type": "integer", "minimum": 1, "maximum": 10, "default": 5}
                  },
                  "required": ["query"],
                  "additionalProperties": false
                }
                """), "Octopus"),
        args => Accepts(args, search: true), SearchAsync);

    internal static readonly ToolHandler Fetch = new(
        new(FetchName, "Read a public HTTP(S) URL without credentials or cookies. Returns static page text, JSON or other text, up to 2 MiB "
            + "before extraction. Use the returned next start_index to continue a truncated page. Never include private data in the URL.",
            JsonElement.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "url": {"type": "string", "minLength": 1, "maxLength": 8192},
                    "max_chars": {"type": "integer", "minimum": 1, "maximum": 40000, "default": 20000},
                    "start_index": {"type": "integer", "minimum": 0, "default": 0}
                  },
                  "required": ["url"],
                  "additionalProperties": false
                }
                """), "Octopus"),
        args => Accepts(args, search: false), FetchAsync);

    private static bool Accepts(JsonElement args, bool search)
    {
        if (args.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in args.EnumerateObject())
        {
            if (!seen.Add(property.Name)) return false;
            var value = property.Value;
            var valid = property.Name switch
            {
                "query" when search => value.ValueKind == JsonValueKind.String && value.GetString() is { Length: <= 512 } query
                    && !string.IsNullOrWhiteSpace(query) && !query.Any(char.IsControl),
                "max_results" when search => InRange(value, 1, 10),
                "url" when !search => value.ValueKind == JsonValueKind.String && value.GetString() is { Length: <= 8192 } text
                    && !text.Any(char.IsControl) && Uri.TryCreate(text, UriKind.Absolute, out var url) && WebTransport.IsValidUrl(url),
                "max_chars" when !search => InRange(value, 1, BuiltInTool.OutputLimit),
                "start_index" when !search => InRange(value, 0, int.MaxValue),
                _ => false,
            };
            if (!valid) return false;
        }
        return seen.Contains(search ? "query" : "url");

        static bool InRange(JsonElement value, int min, int max) =>
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n >= min && n <= max;
    }

    private static async Task<ToolResult> SearchAsync(string directory, JsonElement args, CancellationToken cancellationToken)
    {
        var query = args.GetProperty("query").GetString() ?? throw new InvalidDataException();
        var count = args.TryGetProperty("max_results", out var limit) ? limit.GetInt32() : 5;
        var text = await WebContent.SearchAsync(query, count, cancellationToken).ConfigureAwait(false);
        return new("Completed", text);
    }

    private static async Task<ToolResult> FetchAsync(string directory, JsonElement args, CancellationToken cancellationToken)
    {
        var url = new Uri(args.GetProperty("url").GetString() ?? throw new InvalidDataException());
        var page = await WebTransport.GetAsync(url, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var start = args.TryGetProperty("start_index", out var offset) ? offset.GetInt32() : 0;
        var count = args.TryGetProperty("max_chars", out var limit) ? limit.GetInt32() : 20_000;
        return PageText(page, start, count);
    }

    internal static ToolResult PageText(WebPage page, int start, int count)
    {
        var text = WebContent.ExtractText(page);
        if (start >= text.Length) return new("Completed", "No more text on this page.");
        if (start > 0 && char.IsLowSurrogate(text[start])) start--;
        var source = $"Source: {page.Url.AbsoluteUri}\n";
        // Reserve space for the continuation marker and never split a surrogate pair.
        var length = Math.Min(count, Math.Min(text.Length - start, BuiltInTool.OutputLimit - source.Length - 48));
        if (length <= 0) return new("Failed", "The final URL is too long.");
        var end = start + length;
        if (end < text.Length && char.IsLowSurrogate(text[end])) end += length == 1 ? 1 : -1;
        if (end == text.Length) return new("Completed", source + text[start..]);
        return new("Truncated", $"{source}{text[start..end]}\n[Continue with start_index={end}]");
    }
}
