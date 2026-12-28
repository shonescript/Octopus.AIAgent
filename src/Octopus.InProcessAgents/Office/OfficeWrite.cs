using OfficeCli;
using OfficeCli.Core;
using OfficeCli.Handlers;

namespace Octopus.InProcessAgents;

internal static class OfficeWrite
{
    internal static string Run(string directory, IDocumentHandler handler, BatchItem item, IReadOnlyDictionary<string, string> options)
    {
        var verb = item.Command;
        var path = verb switch
        {
            "add" or "add-part" or "import" => item.Parent ?? item.Path,
            "raw-set" => item.Part,
            _ => item.Path,
        };
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (verb is "set" or "remove") MutationSelectorGuard.EnsureScoped(path, verb);
        if (handler is WordHandler && !options.ContainsKey("--force") && !path.StartsWith("/formfield[", StringComparison.OrdinalIgnoreCase)
            && !path.Contains("/sdt[", StringComparison.OrdinalIgnoreCase))
        {
            var info = handler.Get("/", 0).Format;
            if (info.GetValueOrDefault("protectionEnforced") is true && info.GetValueOrDefault("protection") is not "none")
            {
                throw new InvalidOperationException("This Word document is protected. Query editable fields first.");
            }
        }

        var props = item.Props is null ? new(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(item.Props, StringComparer.OrdinalIgnoreCase);
        ResolveSources(directory, item.Type, props);
        switch (verb)
        {
            case "import":
                if (handler is not ExcelHandler workbook) throw new ArgumentException("Import requires an Excel workbook.");
                return Import(directory, workbook, path, item.Text, props, options);
            case "add":
                if (item.From is { Length: > 0 } from)
                {
                    if (item.Type is not null || props.Count > 0) throw new ArgumentException("--from cannot be combined with --type or --prop.");
                    return $"Copied to {handler.CopyFrom(from, path, Position(item))}";
                }
                ArgumentException.ThrowIfNullOrWhiteSpace(item.Type);
                var added = handler.Add(path, item.Type, Position(item), props);
                var message = $"Added {added}";
                if (handler is WordHandler word)
                {
                    if (word.LastAddUnsupportedProps.Count > 0)
                    {
                        message += "\nUnsupported properties: " + string.Join(", ", word.LastAddUnsupportedProps);
                    }
                    foreach (var warning in word.LastAddWarnings) message += "\n" + warning;
                }
                return message;
            case "set":
                if (props.Count == 0) throw new ArgumentException("Expected --prop key=value or --find and --replace.");
                var unsupported = handler.Set(path, props);
                if (unsupported.Count >= props.Count)
                {
                    throw new ArgumentException($"Unsupported properties: {string.Join(", ", unsupported)}");
                }
                var updated = $"Updated {path}";
                if (unsupported.Count > 0) updated += "\nUnsupported properties: " + string.Join(", ", unsupported);
                if (props.ContainsKey("find"))
                {
                    var matched = handler switch
                    {
                        WordHandler w => w.LastFindMatchCount,
                        ExcelHandler x => x.LastFindMatchCount,
                        PowerPointHandler p => p.LastFindMatchCount,
                        _ => 0,
                    };
                    updated += $" ({matched} matched)";
                }
                return updated;
            case "remove":
                if (props.Keys.Any(static key => !key.StartsWith("trackChange.", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new ArgumentException("Only trackChange properties can be supplied to remove.");
                }
                var warningText = options.TryGetValue("--shift", out var shift)
                    ? handler is ExcelHandler excel ? excel.RemoveCellWithShift(path, shift)
                        : throw new ArgumentException("--shift requires an Excel document.")
                    : handler.Remove(path, props.Count == 0 ? null : props);
                return $"Removed {path}" + (warningText is null ? "" : "\n" + warningText);
            case "move":
                return $"Moved to {handler.Move(path, item.To, Position(item), props.Count == 0 ? null : props)}";
            case "swap":
                var other = item.Path2 ?? item.To;
                ArgumentException.ThrowIfNullOrWhiteSpace(other);
                var (first, second) = handler switch
                {
                    WordHandler w => w.Swap(path, other),
                    ExcelHandler x => x.Swap(path, other),
                    PowerPointHandler p => p.Swap(path, other),
                    _ => throw new NotSupportedException("Swap is unavailable for this document."),
                };
                return $"Swapped {first} <-> {second}";
            case "raw-set":
                ArgumentException.ThrowIfNullOrWhiteSpace(item.Xpath);
                ArgumentException.ThrowIfNullOrWhiteSpace(item.Action);
                handler.RawSet(path, item.Xpath, item.Action, item.Xml);
                return $"raw-set {item.Action} applied";
            case "add-part":
                ArgumentException.ThrowIfNullOrWhiteSpace(item.Type);
                var (id, part) = handler.AddPart(path, item.Type, props);
                return $"Created {item.Type} part: relId={id} path={part}";
            default:
                throw new ArgumentException($"Unsupported office operation: {verb}");
        }
    }

    private static string Import(string directory, ExcelHandler workbook, string path, string? text,
        Dictionary<string, string> props, IReadOnlyDictionary<string, string> options)
    {
        var file = options.GetValueOrDefault("--file");
        if (file is not null) text = File.ReadAllText(OfficeFiles.Resolve(directory, file));
        if (text is null || text.Contains('\0') || text.StartsWith("PK\u0003\u0004", StringComparison.Ordinal))
        {
            throw new ArgumentException("Expected CSV or TSV text.");
        }
        var extension = Path.GetExtension(file)?.ToLowerInvariant();
        var format = Option("format")?.ToLowerInvariant() ?? (extension is ".tsv" or ".tab" ? "tsv" : "csv");
        var delimiter = Option("delimiter") switch
        {
            "\\t" or "tab" or "TAB" => '\t',
            [var c] when c is not ('"' or '\n' or '\r') => c,
            null when text.StartsWith("sep=", StringComparison.OrdinalIgnoreCase) && text.Length >= 5
                && (text.Length == 5 || text[5] is '\n' or '\r') => text[4],
            null when format == "csv" => ',',
            null when format == "tsv" => '\t',
            _ => throw new ArgumentException("Expected --format csv|tsv or a single-character --delimiter."),
        };
        var mark = Option("decimal") switch
        {
            null => '.',
            [var c] when c is '.' or ',' && c != delimiter => c,
            _ => throw new ArgumentException("Use a decimal mark of '.' or ',' distinct from the delimiter."),
        };
        var header = options.ContainsKey("--header") || props.GetValueOrDefault("header", "").ToLowerInvariant() is "true" or "yes" or "1";
        return workbook.Import(path, text, delimiter, header, Option("start-cell") ?? props.GetValueOrDefault("startcell") ?? "A1", mark);

        string? Option(string name) => options.GetValueOrDefault("--" + name) ?? props.GetValueOrDefault(name);
    }

    private static InsertPosition? Position(BatchItem item) => (item.Index, item.Before, item.After) switch
    {
        (null, null, null) => null,
        (int index, null, null) when index >= 0 => InsertPosition.AtIndex(index),
        (null, { Length: > 0 } before, null) => InsertPosition.BeforeElement(before),
        (null, null, { Length: > 0 } after) => InsertPosition.AfterElement(after),
        _ => throw new ArgumentException("Specify one of --index N, --before PATH or --after PATH."),
    };

    // officecore can resolve URLs and process-relative file names. Keep assets on the same approved workspace as the document.
    private static void ResolveSources(string directory, string? type, Dictionary<string, string> props)
    {
        if (type?.ToLowerInvariant() is "diagram" or "flowchart" or "mermaid")
        {
            if (props.GetValueOrDefault("render", "auto").ToLowerInvariant() is not ("auto" or "native" or "shapes"))
            {
                throw new NotSupportedException("Use render=native for in-process diagrams.");
            }
            props["render"] = "native";
        }
        foreach (var (key, value) in props)
        {
            var field = key[(key.LastIndexOf('.') + 1)..].ToLowerInvariant();
            if (field is "src" or "path" or "icon" or "poster" or "preview" or "image" or "cover" or "fallback")
            {
                if (value.Length != 0 && value != "none") props[key] = Source(value);
            }
            else if (value.TrimStart().StartsWith("image:", StringComparison.OrdinalIgnoreCase)
                && field is not ("text" or "value"))
            {
                props[key] = "image:" + Source(value.Trim()[6..].Trim());
            }
        }

        string Source(string source) => source.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            ? source : OfficeFiles.Resolve(directory, source);
    }
}
