using System.Globalization;
using System.Text;
using System.Text.Json;
using OfficeCli;
using OfficeCli.Core;

namespace Octopus.InProcessAgents;

internal sealed record OfficeCommand(string File, BatchItem Item, Dictionary<string, string> Options)
{
    internal bool Json => Options.ContainsKey("--json");

    // Like the OfficeCLI MCP interface, accept literal argv as well as quotes within a single argument (text="hello world").
    // This is never a shell command. In particular, preserve bracket paths, formula syntax and Windows backslashes.
    internal static string[] Arguments(JsonElement command)
    {
        var arguments = command.ValueKind == JsonValueKind.Array
            ? command.EnumerateArray().Select(static element => element.GetString() ?? "").ToArray()
            : Split(command.GetString() ?? "");
        return arguments is [OfficeTool.Name, ..] ? arguments[1..] : arguments;
    }

    private static string[] Split(string command)
    {
        var tokens = new List<string>();
        var word = new StringBuilder();
        var quote = '\0';
        var active = false;
        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (quote == '\0' && char.IsWhiteSpace(c))
            {
                if (active) tokens.Add(word.ToString());
                word.Clear();
                active = false;
                continue;
            }
            active = true;
            if (quote == '\0' && c is '\'' or '"') quote = c;
            else if (c == quote) quote = '\0';
            else if (quote == '"' && c == '\\' && i + 1 < command.Length && command[i + 1] is '"' or '\\') word.Append(command[++i]);
            else word.Append(c);
        }
        if (quote != '\0') throw new ArgumentException("Unclosed quote in office command.");
        if (active) tokens.Add(word.ToString());
        return [.. tokens];
    }

    internal static OfficeCommand Parse(string[] args)
    {
        var verb = args[0];
        var allowed = verb switch
        {
            "create" => "--type --locale --force --minimal",
            "import" => "--file --format --delimiter --decimal --header --start-cell",
            "merge" => "--data --force",
            "view" => "--start --end --max-lines --cols --range --type --limit --page --out",
            "get" => "--depth --save",
            "query" => "--find --compact --fields",
            "validate" or "swap" => "",
            "add" => "--type --from --index --before --after --prop --force",
            "set" => "--prop --find --replace --force",
            "remove" => "--shift --prop",
            "move" => "--to --index --after --before --prop",
            "raw" => "--start --end --cols",
            "raw-set" => "--xpath --action --xml",
            "add-part" => "--type",
            "dump" => "--format --out",
            "batch" => "--commands --input --force --best-effort --stop-on-error",
            _ => throw new ArgumentException("Unsupported office command. Run 'office help' for available commands."),
        };
        var names = allowed.Split(' ');
        var positional = new List<string>();
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var literal = false;
        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (literal || !arg.StartsWith('-'))
            {
                positional.Add(arg);
                continue;
            }
            if (arg == "--")
            {
                literal = true;
                continue;
            }
            var equals = arg.IndexOf('=');
            var key = equals < 0 ? arg : arg[..equals];
            if (key == "-o") key = "--out";
            if (key != "--json" && !names.Contains(key)) throw new ArgumentException($"Unknown option for {verb}: {key}");
            if (key is "--json" or "--compact" or "--minimal" or "--force" or "--stop-on-error" or "--best-effort" or "--header")
            {
                if (equals >= 0) throw new ArgumentException($"Unexpected value for {key}.");
                options[key] = "";
                continue;
            }
            if (equals < 0 && (i + 1 == args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal)))
            {
                throw new ArgumentException($"Missing value for {key}.");
            }
            var value = equals >= 0 ? arg[(equals + 1)..] : args[++i];
            if (key == "--prop")
            {
                AddProperty(value);
                while (i + 1 < args.Length && !args[i + 1].StartsWith('-') && args[i + 1].Contains('=')) AddProperty(args[++i]);
            }
            else if (!options.TryAdd(key, value))
            {
                throw new ArgumentException($"Duplicate option: {key}");
            }
        }

        var count = verb switch
        {
            "create" or "validate" or "batch" => 1,
            "get" or "dump" when positional.Count == 1 => 1,
            "swap" => 3,
            "import" when !options.ContainsKey("--file") => 3,
            _ => 2,
        };
        if (positional.Count != count || positional.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException($"Expected {count} positional argument(s) for {verb}, starting with the document file.");
        }
        var file = positional[0];
        var path = count > 1 ? positional[1] : "/";
        if (verb == "import" && count == 3) options.Add("--file", positional[2]);
        var type = options.GetValueOrDefault("--type");
        if (verb == "create" && type is not null)
        {
            var extension = "." + type.TrimStart('.');
            if (!Path.HasExtension(file))
            {
                file += extension;
            }
            else if (!Path.GetExtension(file).Equals(extension, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("The file extension must match --type.");
            }
        }
        if (verb == "set")
        {
            foreach (var key in new[] { "find", "replace" })
            {
                if (options.TryGetValue("--" + key, out var value) && !props.TryAdd(key, value))
                {
                    throw new ArgumentException($"Cannot combine --{key} and --prop {key}=.");
                }
            }
        }
        var regex = props.GetValueOrDefault("regex", "").ToLowerInvariant() is "true" or "1" or "yes" or "on"
            || props.GetValueOrDefault("find", "").AsSpan() is ['r', '"' or '\'', ..];
        foreach (var (key, value) in props)
        {
            if (key.Equals("text", StringComparison.OrdinalIgnoreCase) || key.Equals("value", StringComparison.OrdinalIgnoreCase)
                || (key.Length > 1 && key[0] is 'C' or 'c' && !key.AsSpan(1).ContainsAnyExceptInRange('0', '9'))
                || (!regex && key is "find" or "replace"))
            {
                props[key] = TextEscape.Resolve(value);
            }
        }

        var item = new BatchItem
        {
            Command = verb,
            Path = path,
            Mode = verb == "view" ? path : null,
            Part = verb is "raw" or "raw-set" ? path : null,
            Parent = verb is "add" or "add-part" ? path : null,
            Selector = verb == "query" ? path : null,
            Path2 = count == 3 ? positional[2] : null,
            Type = type,
            Props = props,
            From = options.GetValueOrDefault("--from"),
            To = options.GetValueOrDefault("--to"),
            After = options.GetValueOrDefault("--after"),
            Before = options.GetValueOrDefault("--before"),
            Index = Number("--index"),
            Depth = Number("--depth"),
            Fields = options.GetValueOrDefault("--fields"),
            Compact = options.ContainsKey("--compact"),
            Xpath = options.GetValueOrDefault("--xpath"),
            Action = options.GetValueOrDefault("--action"),
            Xml = options.GetValueOrDefault("--xml"),
        };
        return new(file, item, options);

        int? Number(string key)
        {
            if (!options.TryGetValue(key, out var value)) return null;
            return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? number : throw new ArgumentException($"Expected a non-negative integer for {key}.");
        }

        void AddProperty(string assignment)
        {
            var split = assignment.IndexOf('=');
            if (split <= 0) throw new ArgumentException("Expected --prop key=value.");
            props[assignment[..split]] = assignment[(split + 1)..];
        }
    }
}
