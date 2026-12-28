using System.Text.Json;
using System.Text.RegularExpressions;
using Json.Schema;
using Octopus.FreeHand;

namespace Octopus.AiAgent;

internal static class ToolSchema
{
    private static readonly JsonElement EmptyArguments = JsonElement.Parse("{}");

    internal static Func<JsonElement, bool>? Prepare(AgentTool tool)
    {
        try
        {
            var input = tool.Schema;
            if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty("type", out var type)
                || type.ValueKind != JsonValueKind.String || !type.ValueEquals("object") || !IsLocal(input))
            {
                return null;
            }

            var options = new EvaluationOptions { OutputFormat = OutputFormat.Flag };
            options.SchemaRegistry.Fetch = static _ => null;
            if (!MetaSchemas.Draft202012.Evaluate(input, options).IsValid) return null;
            var schema = JsonSchema.FromText(input.GetRawText());
            // Resolve local references before publishing the declaration. The empty instance need not be valid.
            _ = schema.Evaluate(EmptyArguments, options);
            return arguments =>
            {
                try
                {
                    return schema.Evaluate(arguments, options).IsValid;
                }
                catch (Exception error) when (InvalidSchema(error))
                {
                    return false;
                }
            };
        }
        catch (Exception error) when (InvalidSchema(error))
        {
            // An invalid server declaration must not prevent use of the remaining tools.
            return null;
        }
    }

    private static bool InvalidSchema(Exception error) =>
        error is JsonException or JsonSchemaException or RefResolutionException or ArgumentException or FormatException
            or RegexMatchTimeoutException or InvalidOperationException or OverflowException;

    // References may target the current declaration's $defs, never a network location or a file on the host.
    private static bool IsLocal(JsonElement schema)
    {
        if (schema.ValueKind == JsonValueKind.Array) return schema.EnumerateArray().All(IsLocal);
        if (schema.ValueKind != JsonValueKind.Object) return true;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in schema.EnumerateObject())
        {
            if (!names.Add(property.Name)) return false;
            if (property.Name is "$ref" or "$dynamicRef" or "$recursiveRef")
            {
                if (property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() is not { } text || !text.StartsWith('#'))
                {
                    return false;
                }
            }
            if (!IsLocal(property.Value)) return false;
        }
        return true;
    }
}
