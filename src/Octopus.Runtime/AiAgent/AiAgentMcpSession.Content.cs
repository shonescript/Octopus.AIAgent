using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Agents.Mcp;
using Octopus.Core.Bots.Channels;
using Octopus.Core.Mcp;

namespace Octopus.Runtime.AiAgent;

public sealed partial class AiAgentMcpSession
{
    private const int MaxResult = 40_000;
    private const string Marker = ChannelSecretRedactor.RedactedMarker;

    private static AiAgentMcpTool? Describe(Binding binding, McpToolInfo info)
    {
        var server = binding.Plan.Server;
        if (info.Name.Length is 0 or > 256 || info.Name.Any(char.IsControl) || info.InputSchemaJson.Length > 65_536) return null;
        var secrets = Secrets(binding.Config);
        if (Clean(info.Name, secrets) != info.Name || Clean(info.InputSchemaJson, secrets) != info.InputSchemaJson) return null;
        try
        {
            if (JsonNode.Parse(info.InputSchemaJson) is not JsonObject schema || schema["type"]?.GetValue<string>() != "object"
                || schema["properties"] is not (null or JsonObject) || schema["required"] is not (null or JsonArray)
                || (schema["required"] is JsonArray required && required.Any(field => field is not JsonValue v || !v.TryGetValue<string>(out _))))
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }

        var target = binding.Config is not { } config ? server.Source
            : config.Transport == "stdio" ? Path.GetFileName(config.Command) ?? "stdio"
            : Uri.TryCreate(config.Url, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Authority) : server.Name;
        var identity = Encoding.UTF8.GetBytes($"{server.Source}\0{server.Name}\0{info.Name}");
        var suffix = Convert.ToHexStringLower(SHA256.HashData(identity).AsSpan(0, 12));
        var prefix = string.Concat($"{server.Name}_{info.Name}".Take(34).Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
        return new($"mcp_{prefix}_{suffix}", server.Name, info.Name, server.Source, Clean(target, secrets),
            Limit(Clean(info.Description, secrets), 2048), info.InputSchemaJson, Guid.NewGuid().ToString("N"), binding.Lifetime.Token);
    }

    public static string RedactArguments(string argumentsJson)
    {
        try
        {
            if (argumentsJson.Length > 1_048_576 || JsonNode.Parse(argumentsJson) is not JsonObject arguments) return Marker;
            return Limit(RedactJson(arguments, []).ToJsonString(), 8192);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return Marker;
        }
    }

    private static AiAgentMcpResult SanitizeResult(JsonObject result, McpServerRecord? config)
    {
        if (result["isError"]?.GetValue<bool>() == true) return new(false, "ToolError", "MCP tool reported an error.");
        var secrets = Secrets(config);
        string text;
        if (result["structuredContent"] is JsonObject structured)
        {
            text = RedactJson(structured, secrets).ToJsonString();
        }
        else if (result["content"] is JsonArray content)
        {
            text = string.Join('\n', content.OfType<JsonObject>().Where(item => item["type"]?.GetValue<string>() == "text")
                .Select(item => RedactText(item["text"]?.GetValue<string>() ?? "", secrets)));
        }
        else
        {
            return new(false, "ProtocolError", "Invalid MCP tool result.");
        }
        return new(true, text.Length > MaxResult ? "Truncated" : "Completed", Limit(text, MaxResult));
    }

    private static string RedactText(string value, string[] secrets)
    {
        // Some servers return a JSON document inside a text block rather than using structuredContent.
        if (value.AsSpan().TrimStart() is ['{' or '[', ..])
        {
            try
            {
                if (JsonNode.Parse(value) is { } data) return RedactJson(data, secrets).ToJsonString();
            }
            catch (JsonException)
            {
                // Text and code excerpts can legitimately begin with a bracket.
            }
        }
        return Clean(value, secrets);
    }

    private static JsonNode RedactJson(JsonNode node, string[] secrets)
    {
        switch (node)
        {
            case JsonObject map:
                if (map.ContainsKey("jsonrpc") && (map.ContainsKey("result") || map.ContainsKey("method") || map.ContainsKey("error")))
                {
                    return JsonValue.Create(Marker);
                }
                var copy = new JsonObject();
                foreach (var (key, value) in map)
                {
                    var safeKey = Clean(key, secrets);
                    copy[safeKey] = McpConfigImporter.IsSensitiveKey(key) ? JsonValue.Create(Marker)
                        : value is null ? null : RedactJson(value, secrets);
                }
                return copy;
            case JsonArray array:
                var items = new JsonArray();
                foreach (var item in array) items.Add(item is null ? null : RedactJson(item, secrets));
                return items;
            case JsonValue scalar when scalar.TryGetValue<string>(out var text):
                return JsonValue.Create(Clean(text, secrets));
            default:
                return node.DeepClone();
        }
    }

    private static string[] Secrets(McpServerRecord? config)
    {
        if (config is null) return [];
        var secrets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, value) in config.Headers.Concat(config.Env))
        {
            if (string.IsNullOrWhiteSpace(value) || !McpConfigImporter.IsSensitiveKey(key) && value.Length < 8) continue;
            secrets.Add(value);
            if (value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) || value.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            {
                secrets.Add(value[(value.IndexOf(' ') + 1)..].Trim());
            }
        }
        if (Uri.TryCreate(config.Url, UriKind.Absolute, out var url) && url.Query.Length > 1)
        {
            foreach (var pair in url.Query[1..].Split('&'))
            {
                var index = pair.IndexOf('=');
                if (index >= 0) secrets.Add(Uri.UnescapeDataString(pair[(index + 1)..]));
            }
        }
        return secrets.Where(s => s.Length > 0).OrderByDescending(s => s.Length).ToArray();
    }

    private static string Clean(string value, string[] secrets)
    {
        foreach (var secret in secrets) value = value.Replace(secret, Marker, StringComparison.Ordinal);
        return ChannelSecretRedactor.Redact(value);
    }

    private static string Limit(string text, int max)
    {
        if (text.Length <= max) return text;
        const string suffix = "\n[truncated]";
        var count = max - suffix.Length;
        if (char.IsHighSurrogate(text[count - 1])) count--;
        return string.Concat(text.AsSpan(0, count), suffix);
    }
}
