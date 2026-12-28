using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OfficeCli.Handlers;

namespace Octopus.InProcessAgents;

internal static partial class OfficeMerge
{
    [GeneratedRegex(@"\{\{[ \t]*(?<key>[\w.\-\[\] ]+?)[ \t]*\}\}", RegexOptions.NonBacktracking)]
    private static partial Regex Placeholders();

    internal static OfficeResult Run(string directory, string template, OfficeCommand command, CancellationToken token)
    {
        var target = OfficeFiles.Resolve(directory, command.Item.Path ?? "");
        if (!Path.GetExtension(template).Equals(Path.GetExtension(target), StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Template and output must have the same document type.");
        }
        if (!command.Options.TryGetValue("--data", out var data)) throw new ArgumentException("Expected --data JSON or a JSON file.");
        if (data.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) data = File.ReadAllText(OfficeFiles.Resolve(directory, data));
        using var document = JsonDocument.Parse(data, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new ArgumentException("Expected a JSON object for --data.");
        return OfficeFiles.Publish(directory, target, command.Options.ContainsKey("--force"), temp =>
        {
            File.Copy(template, temp);
            using var handler = DocumentHandlerFactory.Open(temp, editable: true);
            var pending = new Dictionary<string, string>();
            var unresolved = new HashSet<string>(StringComparer.Ordinal);
            var used = new HashSet<string>(StringComparer.Ordinal);
            // Keep substitutions independent: a replacement can itself contain a literal {{key}}.
            var text = handler.ViewAsText();
            foreach (var match in Placeholders().Matches(text).DistinctBy(static match => match.Value))
            {
                token.ThrowIfCancellationRequested();
                var key = match.Groups["key"].Value;
                if (!Lookup(root, key, out var value))
                {
                    unresolved.Add(key);
                    continue;
                }
                var marker = Guid.NewGuid().ToString("N");
                Replace(match.Value, marker);
                pending.Add(marker, value.ToString());
                used.Add(key);
            }
            foreach (var (marker, value) in pending)
            {
                token.ThrowIfCancellationRequested();
                Replace(marker, value);
            }
            var message = $"Merged {used.Count} key(s), {unresolved.Count} unresolved placeholder(s)";
            if (!command.Json) return new("Completed", message + (unresolved.Count > 0 ? "\n" + string.Join(", ", unresolved) : ""));
            var keys = new JsonArray();
            foreach (var key in unresolved) keys.Add((JsonNode?)key);
            var result = new JsonObject { ["output"] = target, ["replacedKeys"] = used.Count, ["unresolvedPlaceholders"] = keys };
            return new("Completed", new JsonObject { ["success"] = true, ["data"] = result, ["message"] = message }.ToJsonString());

            void Replace(string find, string replacement)
            {
                var props = new Dictionary<string, string> { ["find"] = find, ["replace"] = replacement };
                if (handler.Set("/", props).Count > 0) throw new InvalidOperationException("Cannot replace this placeholder.");
            }
        }, token);
    }

    private static bool Lookup(JsonElement root, string key, out JsonElement value)
    {
        if (root.TryGetProperty(key, out value)) return true;
        value = root;
        foreach (var part in key.Split('.'))
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(part, out value)) return false;
        }
        return true;
    }
}
