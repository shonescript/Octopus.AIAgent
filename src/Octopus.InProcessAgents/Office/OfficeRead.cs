using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using OfficeCli;
using OfficeCli.Core;
using OfficeCli.Handlers;

namespace Octopus.InProcessAgents;

internal static class OfficeRead
{
    internal static string Run(IDocumentHandler handler, BatchItem item, IReadOnlyDictionary<string, string> options, bool json)
    {
        var start = Number("--start");
        var end = Number("--end");
        if (end < start) throw new ArgumentException("--end must be at least --start.");
        var cols = options.GetValueOrDefault("--cols")?.ToUpperInvariant().Split(',', StringSplitOptions.TrimEntries).ToHashSet();
        var range = options.GetValueOrDefault("--range");
        switch (item.Command)
        {
            case "get":
                var depth = item.Depth ?? 1;
                if (depth < 0) throw new ArgumentException("--depth must be non-negative.");
                var node = handler.Get(item.Path ?? "/", Math.Clamp(depth, 1, DocumentLimits.MaxRecursionDepth));
                if (node.Type == "error") throw new ArgumentException(node.Text ?? $"Path not found: {item.Path}");
                if (depth == 0) node.Children.Clear();
                return Nodes([node], json, recursive: true);
            case "query":
                return Query(handler, item, options.GetValueOrDefault("--find"), json);
            case "raw":
                return Text(handler.Raw(item.Part ?? "/document", start, end, cols), json);
            case "validate":
                return Validate(handler.Validate(), json).Output;
            case "dump":
                if (options.TryGetValue("--format", out var format) && !format.Equals("batch", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ArgumentException("Only --format batch is supported.");
                }
                return Dump(handler, item.Path ?? "/", json);
            case "view":
                break;
            default:
                throw new NotSupportedException($"Unsupported read command: {item.Command}.");
        }

        var mode = item.Mode?.ToLowerInvariant() ?? "text";
        var maxLines = Number("--max-lines");
        var limit = Number("--limit");
        var page = options.GetValueOrDefault("--page");
        if (page is not null && mode is not ("html" or "h" or "svg" or "g")) throw new ArgumentException("--page requires html or svg.");
        if (range is not null && (handler is not ExcelHandler || mode is not ("text" or "t" or "html" or "h")))
        {
            throw new ArgumentException("--range requires an xlsx text or html view.");
        }
        switch (mode)
        {
            case "text" or "t":
                return json ? Envelope(handler.ViewAsTextJson(start, end, maxLines, cols, range))
                    : handler.ViewAsText(start, end, maxLines, cols, range);
            case "annotated" or "a":
                var content = handler.ViewAsAnnotated(start, end, maxLines, cols);
                return json ? Envelope(new JsonObject { ["view"] = mode, ["content"] = content }) : content;
            case "outline" or "o":
                return json ? Envelope(handler.ViewAsOutlineJson()) : handler.ViewAsOutline();
            case "stats" or "s":
                return json ? Envelope(handler.ViewAsStatsJson()) : handler.ViewAsStats();
            case "issues" or "i":
                return Issues(handler.ViewAsIssues(item.Type ?? options.GetValueOrDefault("--type"), limit), json);
            case "forms" or "f" when handler is WordHandler word:
                return json ? Envelope(word.ViewAsFormsJson()) : word.ViewAsForms();
            case "html" or "h" or "svg" or "g":
                return Text(Preview(handler, mode is "svg" or "g", start, end, page, range), json);
            default:
                throw new NotSupportedException($"Unsupported view mode for this document: {mode}.");
        }

        int? Number(string key) => options.TryGetValue(key, out var value) ? Positive(value, key) : null;
    }

    private static int Positive(string value, string key) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
            ? number : throw new ArgumentException($"Expected a positive integer for {key}.");

    private static string Preview(IDocumentHandler handler, bool svg, int? start, int? end, string? page, string? range)
    {
        if (svg && handler is not PowerPointHandler) throw new NotSupportedException("SVG requires a pptx document.");
        if (handler is ExcelHandler excel)
        {
            if (page is not null) throw new ArgumentException("Use --range for xlsx documents.");
            return excel.ViewAsHtml(range);
        }
        if (handler is WordHandler word)
        {
            // The Word renderer materializes every integer in the requested page range.
            var pages = 0L;
            foreach (var part in page?.Split(',') ?? [])
            {
                var (first, last) = PageRange(part);
                pages += (long)last - first + 1;
                if (last == int.MaxValue || pages > 100_000) throw new ArgumentException("--page range is too large.");
            }
            return word.ViewAsHtml(page);
        }
        if (handler is not PowerPointHandler slides) throw new NotSupportedException("Preview unavailable.");
        if (page is not null)
        {
            (start, end) = PageRange(page);
            if (svg && start != end) throw new ArgumentException("SVG requires a single slide.");
        }
        var count = slides.GetSlideCount();
        if (start > count || end > count || (svg && count == 0)) throw new ArgumentException($"Slide out of range ({count} slides).");
        return svg ? slides.ViewAsSvg(start ?? 1) : slides.ViewAsHtml(start, end);

        static (int First, int Last) PageRange(string value)
        {
            var parts = value.Split('-', 2, StringSplitOptions.TrimEntries);
            var first = Positive(parts[0], "--page");
            var last = parts.Length == 1 ? first : Positive(parts[1], "--page");
            if (last < first) throw new ArgumentException("Invalid --page range.");
            return (first, last);
        }
    }

    private static string Query(IDocumentHandler handler, BatchItem item, string? find, bool json)
    {
        if (item.Compact == true && (json || handler is ExcelHandler)) throw new ArgumentException("--compact requires docx or pptx text output.");
        if (item.Compact != true && item.Fields is not null) throw new ArgumentException("--fields requires --compact.");
        var nodes = handler.Query(item.Selector ?? throw new ArgumentException("A selector is required."));
        if (!string.IsNullOrEmpty(find))
        {
            var regex = find.Length >= 3 && find[0] == 'r' && find[1] is '"' or '\'' && find[^1] == find[1]
                ? new Regex(find[2..^1], RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, DocumentLimits.RegexMatchTimeout) : null;
            nodes.RemoveAll(n => n.Text is null || !(regex?.IsMatch(n.Text) ?? n.Text.Contains(find, StringComparison.OrdinalIgnoreCase)));
        }
        if (item.Compact == true) return Compact(handler, nodes, item.Fields);
        if (json)
        {
            foreach (var node in nodes.Where(n => n.ChildCount > 0 && n.Children.Count == 0 && n.Path.Length > 0))
            {
                // Synthetic query results can lack a corresponding get path.
                try
                {
                    node.Children.AddRange(handler.Get(node.Path, 1).Children);
                }
                catch (DocumentException)
                {
                    continue;
                }
            }
        }
        return Nodes(nodes, json, recursive: false);
    }

    private static string Nodes(List<DocumentNode> nodes, bool json, bool recursive)
    {
        if (json)
        {
            foreach (var node in nodes) HideInternalFields(node);
            var results = JsonSerializer.SerializeToNode(nodes, OfficeReadJson.Default.ListDocumentNode);
            return Envelope(new JsonObject { ["matches"] = nodes.Count, ["results"] = results });
        }
        if (nodes.Count == 0) return "No matches.";
        var output = new StringBuilder();
        foreach (var node in nodes) Append(node);
        return output.ToString().TrimEnd();

        void Append(DocumentNode node)
        {
            output.Append($"{node.Path} ({node.Type})");
            if (node.Text is not null) output.Append($" \"{Escape(node.Text)}\"");
            if (node.ChildCount > 0 && node.Children.Count == 0) output.Append($" children={node.ChildCount}");
            if (node.Style is not null) output.Append($" style={node.Style}");
            foreach (var (key, value) in node.Format)
            {
                if (key.StartsWith('_') || (key == "style" && node.Style is not null)) continue;
                output.Append($" {key}={Field(value)}");
            }
            output.AppendLine();
            if (!recursive) return;
            foreach (var child in node.Children) Append(child);
        }

        static void HideInternalFields(DocumentNode node)
        {
            foreach (var key in node.Format.Keys.Where(k => k.StartsWith('_')).ToArray()) node.Format.Remove(key);
            foreach (var child in node.Children) HideInternalFields(child);
        }
    }

    private static string Escape(string text) => text.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal)
        .Replace("\n", "\\n", StringComparison.Ordinal).Replace("\t", "\\t", StringComparison.Ordinal).Replace("\v", "\\v", StringComparison.Ordinal);

    private static string Field(object? value) => value switch
    {
        null => "",
        string text => text,
        bool flag => flag ? "true" : "false",
        System.Collections.IEnumerable => JsonSerializer.Serialize(value, OfficeReadJson.Default.Object),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };

    private static string Compact(IDocumentHandler handler, List<DocumentNode> nodes, string? fields)
    {
        var columns = fields?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];
        var suffix = "";
        int total;
        if (handler is PowerPointHandler slides)
        {
            var types = new[] { "shape", "picture", "table", "chart", "connector", "group" };
            total = types.SelectMany(handler.Query).Select(node => node.Path).Distinct(StringComparer.Ordinal).Count();
            suffix = $" / {slides.GetSlideCount()} slides";
            nodes = [.. nodes.OrderBy(n => Slide(n.Path)).ThenBy(n => Order(Field(n.Format.GetValueOrDefault("zorder"))))];
        }
        else
        {
            total = handler.Get("/body", 1).Children.Count(c => c.Type != "section");
        }

        var output = new StringBuilder();
        foreach (var node in nodes)
        {
            output.Append(node.Path).Append('\t');
            if (node.Type == "table" && node.Format.TryGetValue("rows", out var rows) && node.Format.TryGetValue("cols", out var cols))
            {
                output.Append($"[table {rows}x{cols}]");
            }
            else
            {
                var text = string.IsNullOrEmpty(node.Text) ? "(empty)" : $"\"{DisplayText.Truncate(Escape(node.Text), 60)}\"";
                output.Append($"[{(string.IsNullOrEmpty(node.Style) ? node.Type : node.Style)}]\t{text}");
            }
            foreach (var column in columns) output.Append($"\t{column}={Field(node.Format.GetValueOrDefault(column))}");
            output.Append('\n');
        }
        return output.Append($"total: {nodes.Count} of {total} elements{suffix}").ToString();

        static int Slide(string path) => path.StartsWith("/slide[", StringComparison.Ordinal) && path.IndexOf(']') is > 7 and var end
            ? Order(path.AsSpan(7, end - 7)) : int.MaxValue;

        static int Order(ReadOnlySpan<char> value) => int.TryParse(value, CultureInfo.InvariantCulture, out var index) ? index : int.MaxValue;
    }

    private static string Issues(List<DocumentIssue> issues, bool json)
    {
        if (json)
        {
            var data = JsonSerializer.SerializeToNode(issues, OfficeReadJson.Default.ListDocumentIssue);
            return Envelope(new JsonObject { ["count"] = issues.Count, ["issues"] = data });
        }
        var output = new StringBuilder($"Found {issues.Count} issue(s):");
        foreach (var group in issues.GroupBy(issue => issue.Type))
        {
            output.Append($"\n\n{group.Key} Issues ({group.Count()}):");
            foreach (var issue in group)
            {
                output.Append($"\n  [{issue.Id}] {issue.Path}: {issue.Message}");
                if (issue.Context is not null) output.Append($"\n       Context: \"{issue.Context}\"");
                if (issue.Suggestion is not null) output.Append($"\n       Suggestion: {issue.Suggestion}");
            }
        }
        return output.ToString();
    }

    internal static OfficeResult Validate(List<ValidationError> errors, bool json)
    {
        if (json)
        {
            var details = new JsonArray();
            foreach (var error in errors)
            {
                var detail = new JsonObject { ["type"] = error.ErrorType, ["description"] = error.Description };
                if (error.Path is not null) detail["path"] = error.Path;
                if (error.Part is not null) detail["part"] = error.Part;
                details.Add(detail);
            }
            var text = Envelope(new JsonObject { ["count"] = errors.Count, ["errors"] = details }, errors.Count == 0);
            return new(errors.Count == 0 ? "Completed" : "Failed", text);
        }
        if (errors.Count == 0) return new("Completed", "Validation passed: no errors found.");
        var output = new StringBuilder($"Found {errors.Count} validation error(s):");
        foreach (var error in errors)
        {
            output.Append($"\n  [{error.ErrorType}] {error.Description}");
            if (error.Path is not null) output.Append($"\n    Path: {error.Path}");
            if (error.Part is not null) output.Append($"\n    Part: {error.Part}");
        }
        return new("Failed", output.ToString());
    }

    private static string Dump(IDocumentHandler handler, string path, bool json)
    {
        var warnings = new JsonArray();
        List<BatchItem> items;
        switch (handler)
        {
            case WordHandler word:
                (items, var docWarnings) = WordBatchEmitter.EmitWordWithWarnings(word, path);
                foreach (var issue in docWarnings) Warn($"skipped {issue.Element} at {issue.Path}: {issue.Reason}");
                break;
            case ExcelHandler excel:
                (items, var sheetWarnings) = ExcelBatchEmitter.EmitExcel(excel, path);
                foreach (var issue in sheetWarnings) Warn($"skipped {issue.Element} at {issue.Path}: {issue.Reason}");
                break;
            case PowerPointHandler slides:
                (items, var slideWarnings) = PptxBatchEmitter.EmitPptx(slides, path);
                foreach (var issue in slideWarnings) Warn($"skipped {issue.Element} on {issue.SlidePath}: {issue.Reason}");
                break;
            default:
                throw new NotSupportedException("Dump unavailable.");
        }
        // Version 2 distinguishes soft breaks from paragraph boundaries during replay.
        items.Insert(0, new BatchItem { Command = "meta", DumpVersion = 2 });
        var context = BatchJsonContext.Default.ListBatchItem;
        return json ? Envelope(JsonSerializer.SerializeToNode(items, context), warnings: warnings) : JsonSerializer.Serialize(items, context);

        void Warn(string message) => warnings.Add(new JsonObject { ["message"] = message, ["code"] = "unsupported_element" });
    }

    private static string Text(string text, bool json) => json
        ? new JsonObject { ["success"] = true, ["data"] = text, ["message"] = text }.ToJsonString() : text;

    private static string Envelope(JsonNode? data, bool success = true, JsonArray? warnings = null)
    {
        var envelope = new JsonObject { ["success"] = success, ["data"] = data };
        if (warnings is { Count: > 0 }) envelope["warnings"] = warnings;
        return envelope.ToJsonString();
    }
}

// Format values include boxed OOXML numbers and nested collections such as tab stops.
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(List<DocumentNode>))]
[JsonSerializable(typeof(List<DocumentIssue>))]
[JsonSerializable(typeof(List<Dictionary<string, object?>>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(object))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(short))]
[JsonSerializable(typeof(ushort))]
[JsonSerializable(typeof(byte))]
[JsonSerializable(typeof(sbyte))]
[JsonSerializable(typeof(uint))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(ulong))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(decimal))]
internal sealed partial class OfficeReadJson : JsonSerializerContext;
