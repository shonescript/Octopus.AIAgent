using System.Text;
using System.Text.Json.Nodes;

namespace Octopus.InProcessAgents;

internal static class OfficeHelp
{
    private const string Usage = """
        office help [docx|xlsx|pptx] [add|set|get|query|remove] [element] [--json]
        office create <file> [--type docx|xlsx|pptx] [--locale TAG] [--minimal] [--force]
        office import <file> <sheet> <csv-or-tsv-file> [--header] [--start-cell A1] [--format csv|tsv] [--delimiter CHAR] [--decimal CHAR]
        office merge <template> <output> --data JSON-OR-FILE [--force]
        office view <file> <text|annotated|stats|outline|issues|html|svg> [--range RANGE] [--out FILE]
        office get <file> [path] [--depth N]
        office query <file> <selector> [--find TEXT] [--compact --fields x,y]
        office validate <file>
        office add <file> <parent> (--type TYPE | --from PATH) [--prop key=value ...] [--index N|--after PATH|--before PATH]
        office set <file> <path> [--prop key=value ...] [--find TEXT --replace TEXT]
        office remove <file> <path>
        office move <file> <path> [--to PARENT] [--index N|--after PATH|--before PATH] [--prop key=value ...]
        office swap <file> <path> <path2>
        office raw <file> <part>
        office raw-set <file> <part> --xpath XPATH --action ACTION [--xml XML]
        office add-part <file> <parent> --type TYPE
        office batch <file> (--commands JSON | --input FILE) [--best-effort] [--stop-on-error]
        office dump <file> [path] [--out FILE]

        Append --json for structured output. Use --out with view html, view svg or dump.
        Run office help <format> to list elements or office help <format> <element> for paths and properties.

        Examples
          office create report.docx
          office add report.docx /body --type paragraph --prop text="First draft" --prop bold=true
          office view report.docx text
          office set budget.xlsx /Sheet1/A1 --prop value=Sales
          office batch budget.xlsx --commands '[{"op":"set","path":"/Sheet1/B2","props":{"value":"42"}}]'
          office help pptx add shape --json
        """;

    private const string Prefix = "OfficeHelp.";
    private const string Suffix = ".json";
    private static readonly Dictionary<string, string> Resources = typeof(OfficeHelp).Assembly.GetManifestResourceNames()
        .Where(name => name.StartsWith(Prefix, StringComparison.Ordinal) && name.EndsWith(Suffix, StringComparison.Ordinal))
        .ToDictionary(name => name[Prefix.Length..^Suffix.Length].Replace('\\', '/'), StringComparer.OrdinalIgnoreCase);

    internal static string Run(string[] args)
    {
        if (args.Length == 0) return Usage;
        if (args is not ["help" or "--help" or "-h", ..]) throw new ArgumentException("Expected office help or office --help.");
        var json = args[^1] == "--json";
        if (json) args = args[..^1];
        if (args.Length == 1) return CommandHelp(Usage, json);
        if (args.Length > 4) throw new ArgumentException("Expected office help [format] [verb] [element] [--json].");
        if (args.Length == 2)
        {
            var command = $"office {args[1]} ";
            var line = Usage.Split('\n').FirstOrDefault(candidate => candidate.StartsWith(command, StringComparison.Ordinal));
            if (line is not null) return CommandHelp(line.TrimEnd(), json);
        }

        var format = args[1].ToLowerInvariant() switch
        {
            "docx" or "word" => "docx",
            "xlsx" or "excel" => "xlsx",
            "pptx" or "ppt" or "powerpoint" => "pptx",
            _ => throw new ArgumentException("Expected a document format (docx, xlsx or pptx)."),
        };
        var topic = args.Length > 2 ? args[2].ToLowerInvariant() : null;
        var verb = topic is "add" or "set" or "get" or "query" or "remove" ? topic : null;
        if (args.Length == 4 && verb is null) throw new ArgumentException("Expected add, set, get, query or remove before the element.");
        var element = verb is null ? topic : args.ElementAtOrDefault(3);
        var prefix = format + "/";
        var keys = Resources.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal);
        if (element is null)
        {
            var names = keys.Where(key => verb is null || Read(key)["operations"]?[verb]?.GetValue<bool>() == true)
                .Select(key => key[prefix.Length..]);
            if (!json)
            {
                var topicName = verb is null ? format : $"{format} {verb}";
                return $"{topicName}\n{string.Join(", ", names)}\nRun office help {topicName} <element> for details.";
            }
            var elements = new JsonArray();
            foreach (var name in names) elements.Add((JsonNode?)name);
            return new JsonObject { ["format"] = format, ["verb"] = verb, ["elements"] = elements }.ToJsonString();
        }

        if (element == "/") element = format switch { "docx" => "document", "xlsx" => "workbook", _ => "presentation" };
        var key = prefix + element;
        if (!Resources.ContainsKey(key))
        {
            key = keys.FirstOrDefault(candidate => Values(Read(candidate)["elementAliases"]).Contains(element, StringComparer.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"Unknown element '{element}'. Run office help {format} to list elements.");
        }

        var schema = Read(key);
        if (verb is not null && schema["operations"]?[verb]?.GetValue<bool>() != true)
        {
            throw new ArgumentException($"{verb} is unavailable for {format} {element}.");
        }
        if (schema.Remove("extends", out var bases))
        {
            // The format takes priority over shared definitions. Later bases override earlier ones as whole properties.
            var properties = schema["properties"] ??= new JsonObject();
            foreach (var reference in Values(bases).Reverse())
            {
                if (Read(reference)["properties"] is not JsonObject inherited) continue;
                foreach (var (name, property) in inherited) properties[name] ??= property?.DeepClone();
            }
        }
        var result = json ? schema.ToJsonString() : Describe(schema, verb);
        return result.Replace("officecli", "office", StringComparison.OrdinalIgnoreCase);
    }

    private static string CommandHelp(string text, bool json) => json ? new JsonObject { ["usage"] = text }.ToJsonString() : text;

    private static JsonObject Read(string key)
    {
        if (!Resources.TryGetValue(key, out var name)) throw new ArgumentException($"Missing office schema '{key}'.");
        using var stream = typeof(OfficeHelp).Assembly.GetManifestResourceStream(name)
            ?? throw new ArgumentException($"Missing office resource '{key}'.");
        return JsonNode.Parse(stream)?.AsObject() ?? throw new ArgumentException($"Invalid office schema '{key}'.");
    }

    private static IEnumerable<string> Values(JsonNode? node) => node switch
    {
        JsonArray array => array.Select(item => item?.ToString() ?? ""),
        null => [],
        _ => [node.ToString()],
    };

    private static string Describe(JsonObject schema, string? verb)
    {
        var text = new StringBuilder().Append(schema["format"]).Append(' ');
        if (verb is not null) text.Append(verb).Append(' ');
        text.AppendLine(schema["element"]?.ToString());
        if (schema["operations"] is JsonObject operations)
        {
            var supported = operations.Where(pair => pair.Value?.GetValue<bool>() == true).Select(pair => pair.Key);
            text.AppendLine(string.Join(", ", supported));
        }
        if (schema["description"] is { } description) text.AppendLine(description.ToString());
        foreach (var path in Values(schema["paths"]?["positional"]).Concat(Values(schema["paths"]?["stable"]))) text.AppendLine(path);
        if (schema["addressing"]?["pathForm"] is { } form) text.AppendLine(form.ToString());
        if (schema["addParent"] is { } parent) text.Append("Add under ").AppendLine(string.Join(", ", Values(parent)));
        if (schema["properties"] is JsonObject properties)
        {
            foreach (var (name, property) in properties)
            {
                if (property is null || (verb is not null && property[verb]?.GetValue<bool>() != true)) continue;
                text.Append(name).Append(" (").Append(property["type"]).Append(')');
                if (property["values"] is { } values) text.Append(' ').AppendJoin('|', Values(values));
                if (property["description"] is { } detail) text.Append("  ").Append(detail);
                text.AppendLine();
                if (Values(property["examples"]).FirstOrDefault() is { } example) text.Append("  ").AppendLine(example);
            }
        }
        if (schema["parts"] is JsonArray parts)
        {
            foreach (var part in parts) text.Append(part?["name"]).Append("  ").AppendLine(part?["desc"]?.ToString());
        }
        foreach (var example in Values(schema["examples"])) text.AppendLine(example);
        if (schema["note"] is { } note) text.AppendLine(note.ToString());
        return text.ToString().TrimEnd();
    }
}
