using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OfficeCli;
using OfficeCli.Core;
using OfficeCli.Handlers;

namespace Octopus.InProcessAgents;

internal static class OfficeBatch
{
    internal static bool IsWrite(BatchItem item) =>
        item.Command is "set" or "add" or "move" or "swap" or "remove" or "raw-set" or "add-part" or "import";

    internal static List<BatchItem> Read(string directory, OfficeCommand command)
    {
        var inline = command.Options.GetValueOrDefault("--commands");
        var input = command.Options.GetValueOrDefault("--input");
        if ((inline is null) == (input is null)) throw new ArgumentException("Specify exactly one of --commands or --input.");
        if (input == "-") throw new ArgumentException("Batch input requires a file in the working directory.");

        using var document = inline is not null ? JsonDocument.Parse(inline) : ReadFile(directory, input ?? "");
        var array = document.RootElement;
        // The --json form of dump wraps its replayable array in a data envelope.
        if (array.ValueKind == JsonValueKind.Object && array.TryGetProperty("data", out var data)) array = data;
        if (array.ValueKind != JsonValueKind.Array) throw new ArgumentException("Batch input must be an array of commands.");

        var items = new List<BatchItem>(array.GetArrayLength());
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var version = 0;
        foreach (var entry in array.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) throw new ArgumentException("Each batch item must be an object.");
            // The upstream converter ignores unrecognized fields and takes the last of command/op.
            fields.Clear();
            foreach (var field in entry.EnumerateObject())
            {
                if (!BatchItem.KnownFields.Contains(field.Name)) throw new ArgumentException($"Unknown batch field: {field.Name}.");
                var key = field.Name.Equals("op", StringComparison.OrdinalIgnoreCase) ? "command" : field.Name;
                if (!fields.Add(key)) throw new ArgumentException($"Duplicate batch field: {field.Name}.");
                if (field.Value.ValueKind == JsonValueKind.String && field.Value.GetString()?.Contains('\0') == true)
                {
                    throw new ArgumentException("Batch fields cannot contain NUL characters.");
                }
            }
            var item = entry.Deserialize(BatchJsonContext.Default.BatchItem) ?? throw new JsonException();
            item.Command = item.Command.ToLowerInvariant();
            if (item.Command == "meta")
            {
                version = Math.Max(version, item.DumpVersion ?? 0);
                continue;
            }
            if (!IsWrite(item) && item.Command is not ("get" or "query" or "view" or "raw" or "validate"))
            {
                throw new ArgumentException($"Unsupported batch command: '{item.Command}'.");
            }
            if (item.Props?.Any(static pair => pair.Key.Contains('\0') || pair.Value.Contains('\0')) == true)
            {
                throw new ArgumentException("Batch properties cannot contain NUL characters.");
            }
            items.Add(item);
        }

        // Only explicitly versioned, pre-v2 Word dumps used LF for soft line breaks.
        if (version == 1 && command.File.EndsWith(".docx", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var item in items)
            {
                if (item.Props is { } props && props.TryGetValue("text", out var text)) props["text"] = text.Replace('\n', '\v');
                item.Text = item.Text?.Replace('\n', '\v');
            }
        }
        return items;
    }

    private static JsonDocument ReadFile(string directory, string input)
    {
        using var stream = File.OpenRead(OfficeFiles.Resolve(directory, input));
        return JsonDocument.Parse(stream);
    }

    internal static OfficeResult Run(
        string directory, IDocumentHandler handler, List<BatchItem> items, OfficeCommand command, CancellationToken token)
    {
        var stop = command.Options.ContainsKey("--stop-on-error");
        var bestEffort = command.Options.ContainsKey("--best-effort");
        var force = command.Options.ContainsKey("--force");
        var output = new StringBuilder();
        var results = new JsonArray();
        var executed = 0;
        var failed = 0;
        var remaining = OfficeTool.OutputLimit;
        string? firstError = null;
        // Word flushes the deferred edits on disposal, before the caller publishes its private copy.
        if (handler is WordHandler word && items.Any(IsWrite)) word.DeferSave = true;
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            var index = executed++;
            var structured = command.Json && !IsWrite(item) && item.Compact != true;
            var success = true;
            string message;
            try
            {
                message = Execute(directory, handler, item, force, structured);
            }
            catch (Exception error) when (OfficeTool.IsExpected(error))
            {
                message = OfficeTool.ErrorMessage(error);
                firstError ??= $"[{index + 1}] {message}";
                success = false;
                failed++;
            }

            // Keep running the remaining items even when the tool will truncate the response.
            if (remaining >= 0)
            {
                if (command.Json)
                {
                    var result = new JsonObject { ["index"] = index, ["success"] = success };
                    if (!success) result["error"] = message;
                    else if (structured) result["output"] = JsonNode.Parse(message)?["data"]?.DeepClone();
                    else result["output"] = message;
                    results.Add(result);
                    remaining -= result.ToJsonString().Length;
                }
                else
                {
                    output.Append($"[{index + 1}] ");
                    if (!success) output.Append("ERROR: ");
                    output.AppendLine(message.Length == 0 ? "OK" : message);
                    remaining = OfficeTool.OutputLimit - output.Length;
                }
            }
            if (!success && stop) break;
        }
        token.ThrowIfCancellationRequested();
        var succeeded = executed - failed;
        var skipped = items.Count - executed;
        var summary = $"Batch complete: {succeeded} succeeded, {failed} failed, {executed} total";
        if (skipped > 0) summary += $", {skipped} skipped";
        if (failed > 0 && !bestEffort)
        {
            throw new ArgumentException($"{summary} (atomic: no changes were applied)\n{firstError}");
        }
        var status = failed == 0 ? "Completed" : "Failed";
        if (!command.Json) return new(status, output.AppendLine().Append(summary).ToString());
        var counts = new JsonObject
        {
            ["total"] = items.Count,
            ["executed"] = executed,
            ["succeeded"] = succeeded,
            ["failed"] = failed,
            ["skipped"] = skipped,
        };
        var data = new JsonObject { ["results"] = results, ["summary"] = counts };
        return new(status, new JsonObject { ["success"] = failed == 0, ["data"] = data }.ToJsonString());
    }

    private static string Execute(string directory, IDocumentHandler handler, BatchItem item, bool force, bool json)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        if (IsWrite(item))
        {
            if (force) options.Add("--force", "");
            if (item.Command == "remove" && item.Props is { } props && props.Remove("shift", out var shift)) options.Add("--shift", shift);
            if (item.Command == "raw-set") item.Part ??= "/document";
            return OfficeWrite.Run(directory, handler, item, options);
        }
        if (item.Command == "query")
        {
            item.Selector ??= item.Path;
            ArgumentException.ThrowIfNullOrWhiteSpace(item.Selector);
            if (item.Text is not null) options.Add("--find", item.Text);
        }
        if (item.Command == "raw") ArgumentException.ThrowIfNullOrWhiteSpace(item.Part);
        return OfficeRead.Run(handler, item, options, json);
    }
}
