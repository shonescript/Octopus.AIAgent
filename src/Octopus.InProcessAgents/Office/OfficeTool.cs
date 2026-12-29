using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using Octopus.FreeHand;
using OfficeCli;
using OfficeCli.Core;
using OfficeCli.Handlers;

namespace Octopus.InProcessAgents;

public sealed record OfficeResult(string Status, string Output);

public static class OfficeTool
{
    public const string Name = "office";
    internal const int OutputLimit = 40_000;

    public static AgentTool Declaration { get; } = new(Name,
        "Create, inspect and edit Word, Excel and PowerPoint documents in the working directory. "
        + "Use OfficeCLI syntax with the command name office. Examples: office create report.docx, "
        + "office add report.docx /body --type paragraph --prop text=\"Quarterly report\", "
        + "office set budget.xlsx /Sheet1/B2 --prop value=42, office view deck.pptx outline. "
        + "Run office help or office help pptx shape for details. One command per call. No shell, resident server or browser.",
        JsonElement.Parse("""
            {
              "type": "object",
              "properties": {
                "command": {
                  "description": "An office command line or an array of individual arguments. The leading office is optional.",
                  "anyOf": [
                    { "type": "string", "minLength": 1 },
                    { "type": "array", "items": { "type": "string" }, "minItems": 1 }
                  ]
                }
              },
              "required": ["command"],
              "additionalProperties": false
            }
            """), "Octopus");

    public static bool Accepts(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty("command", out var command)
            || arguments.EnumerateObject().Count() != 1)
        {
            return false;
        }
        return command.ValueKind switch
        {
            JsonValueKind.String => command.GetString() is { } value && !string.IsNullOrWhiteSpace(value) && !value.Contains('\0'),
            JsonValueKind.Array => command.GetArrayLength() > 0
                && command.EnumerateArray().All(static a => a.ValueKind == JsonValueKind.String && a.GetString()?.Contains('\0') == false)
                && !string.IsNullOrWhiteSpace(command[0].GetString()),
            _ => false,
        };
    }

    // The approval bridge calls us while holding its policy lock. All package access belongs on the worker.
    public static Task<OfficeResult> ExecuteAsync(string workingDirectory, JsonElement arguments, CancellationToken cancellationToken) =>
        Task.Run(() => Execute(workingDirectory, arguments, cancellationToken), cancellationToken);

    internal static OfficeResult Execute(string directory, JsonElement arguments, CancellationToken token)
    {
        var json = false;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!Accepts(arguments)) throw new ArgumentException("Expected an office command.");
            var args = OfficeCommand.Arguments(arguments.GetProperty("command"));
            json = args.Contains("--json");
            var help = args is [] or ["help" or "--help" or "-h", ..];
            var result = help ? new OfficeResult("Completed", OfficeHelp.Run(args)) : Run(directory, OfficeCommand.Parse(args), token);
            token.ThrowIfCancellationRequested();
            var limit = help ? 65_536 : OutputLimit;
            if (result.Output.Length <= limit) return result;
            var status = result.Status == "Failed" ? "Failed" : "Truncated";
            if (json || args is ["dump", ..])
            {
                // Keep the envelope parseable and avoid presenting an incomplete dump as a replayable batch.
                var truncated = new JsonObject
                {
                    ["success"] = result.Status == "Completed",
                    ["truncated"] = true,
                    ["message"] = "Result exceeds the tool limit. Narrow the request or use --out for a full dump.",
                    ["preview"] = result.Output[..(limit / 8)],
                };
                return new(status, truncated.ToJsonString());
            }
            var count = char.IsHighSurrogate(result.Output[limit - 1]) ? limit - 1 : limit;
            return new(status, result.Output[..count]);
        }
        catch (Exception error) when (IsExpected(error))
        {
            token.ThrowIfCancellationRequested();
            var message = ErrorMessage(error);
            return new("Failed", json ? new JsonObject { ["success"] = false, ["error"] = message }.ToJsonString() : message);
        }
    }

    internal static bool IsExpected(Exception error) => error is ArgumentException or IOException or InvalidDataException
        or UnauthorizedAccessException
        or NotSupportedException or InvalidOperationException or JsonException or FormatException or DocumentException
        or KeyNotFoundException or OverflowException or XmlException or System.Xml.XPath.XPathException or RegexMatchTimeoutException
        or DocumentFormat.OpenXml.Packaging.OpenXmlPackageException;

    internal static string ErrorMessage(Exception error)
    {
        var message = error switch
        {
            UnauthorizedAccessException => "Office requires an accessible file inside the working directory, without symbolic links.",
            FileNotFoundException or DirectoryNotFoundException => "File or parent directory not found.",
            IOException => "Could not access the document. Check its format, permissions and whether another application is editing it.",
            JsonException => "Invalid JSON for this office command.",
            _ => error.Message.Replace("officecli ", "office ", StringComparison.Ordinal),
        };
        return message.Length > 2000 ? message[..2000] : message;
    }

    private static OfficeResult Run(string directory, OfficeCommand command, CancellationToken token)
    {
        var item = command.Item;
        var options = command.Options;
        var path = OfficeFiles.Resolve(directory, command.File);
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is not (".docx" or ".xlsx" or ".pptx" or ".docm" or ".xlsm" or ".pptm"))
        {
            throw new ArgumentException("Expected a Word, Excel or PowerPoint OOXML file.");
        }
        if (item.Command == "merge") return OfficeMerge.Run(directory, path, command, token);
        if (item.Command == "create")
        {
            var minimal = options.ContainsKey("--minimal");
            if (minimal && extension != ".docx") throw new ArgumentException("--minimal requires .docx.");
            var locale = LocaleFontRegistry.ResolveEffectiveLocale(options.GetValueOrDefault("--locale"));
            return OfficeFiles.Publish(directory, path, options.ContainsKey("--force"), temp =>
            {
                BlankDocCreator.Create(temp, locale, minimal);
                return Success($"Created {command.File}", command.Json);
            }, token);
        }

        var items = item.Command == "batch" ? OfficeBatch.Read(directory, command) : [item];
        var editing = items.Any(OfficeBatch.IsWrite);
        if (!editing)
        {
            using var handler = DocumentHandlerFactory.Open(path);
            if (item.Command == "batch") return OfficeBatch.Run(directory, handler, items, command, token);
            if (item.Command == "validate") return OfficeRead.Validate(handler.Validate(), command.Json);
            if (options.TryGetValue("--save", out var destination))
            {
                return OfficeFiles.Export(directory, destination, temp =>
                {
                    if (!handler.TryExtractBinary(item.Path ?? "/", temp, out _, out var size))
                    {
                        throw new ArgumentException("The selected element has no binary payload.");
                    }
                    return Success($"Saved {size} bytes to {destination}", command.Json);
                }, token);
            }
            if (options.TryGetValue("--out", out var output))
            {
                var suffix = item.Command == "dump" ? ".json" : item.Mode switch
                {
                    "html" => ".html",
                    "svg" => ".svg",
                    _ => throw new ArgumentException("--out requires view html, view svg or dump."),
                };
                if (!Path.GetExtension(output).Equals(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ArgumentException($"Expected {suffix} output.");
                }
                var content = OfficeRead.Run(handler, item, options, false);
                return OfficeFiles.Export(directory, output, temp =>
                {
                    File.WriteAllText(temp, content);
                    return Success($"Saved {output}", command.Json);
                }, token);
            }
            return new("Completed", OfficeRead.Run(handler, item, options, command.Json));
        }

        return OfficeFiles.Publish(directory, path, true, temp =>
        {
            File.Copy(path, temp);
            token.ThrowIfCancellationRequested();
            // An editable open may repair the package, even before a mutation succeeds. Only open a private copy.
            using var handler = DocumentHandlerFactory.Open(temp, editable: true);
            if (item.Command == "batch") return OfficeBatch.Run(directory, handler, items, command, token);
            return Success(OfficeWrite.Run(directory, handler, item, options), command.Json);
        }, token);
    }

    private static OfficeResult Success(string text, bool json) =>
        new("Completed", json ? new JsonObject { ["success"] = true, ["data"] = text, ["message"] = text }.ToJsonString() : text);
}
