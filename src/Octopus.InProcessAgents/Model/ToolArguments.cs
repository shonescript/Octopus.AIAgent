using System.Buffers;
using System.Text.Json;

namespace Octopus.FreeHand.Model;

internal static class ToolArguments
{
    internal static JsonElement Encode(IDictionary<string, object?> arguments)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteObject(writer, arguments);
        }
        return JsonElement.Parse(buffer.WrittenSpan, new JsonDocumentOptions { AllowDuplicateProperties = false });
    }

    internal static void WriteObject(Utf8JsonWriter writer, IDictionary<string, object?> arguments)
    {
        writer.WriteStartObject();
        foreach (var (name, value) in arguments)
        {
            writer.WritePropertyName(name);
            // Replayed Bash requests contain CLR primitives. Model and extension arguments use JSON values.
            if (value is JsonElement element) element.WriteTo(writer);
            else if (value is string text) writer.WriteStringValue(text);
            else if (value is int number) writer.WriteNumberValue(number);
            else if (value is bool flag) writer.WriteBooleanValue(flag);
            else if (value is null) writer.WriteNullValue();
            else throw new InvalidDataException("Unexpected argument representation.");
        }
        writer.WriteEndObject();
    }

    internal static BashRequest ParseBash(Guid turnId, string callId, IDictionary<string, object?> arguments)
    {
        var command = "";
        var description = "";
        var timeout = 120;
        var background = false;
        foreach (var (name, value) in arguments)
        {
            switch (name, value)
            {
                case ("command", JsonElement { ValueKind: JsonValueKind.String } element):
                    command = element.GetString() ?? "";
                    break;
                case ("description", JsonElement { ValueKind: JsonValueKind.String } element):
                    description = element.GetString() ?? "";
                    break;
                case ("timeout_s", JsonElement { ValueKind: JsonValueKind.Number } element) when element.TryGetInt32(out timeout):
                    break;
                case ("background", JsonElement { ValueKind: JsonValueKind.True or JsonValueKind.False } element):
                    background = element.GetBoolean();
                    break;
                default:
                    throw new InvalidDataException("Invalid Bash argument.");
            }
        }

        if (string.IsNullOrWhiteSpace(command) || command.Contains('\0') || timeout is < 1 or > 86_400)
        {
            throw new InvalidDataException("Invalid Bash command or timeout.");
        }

        return new(turnId, callId, command, description, timeout, background);
    }

    // A text sanitizer can truncate JSON lines. Apply it to individual values and mask credential fields in full.
    internal static JsonElement Sanitize(JsonElement arguments, Func<string, string>? clean)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteValue(writer, arguments, clean);
        }
        return JsonElement.Parse(buffer.WrittenSpan);
    }

    private static void WriteValue(Utf8JsonWriter writer, JsonElement value, Func<string, string>? clean)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    if (IsCredential(property.Name)) writer.WriteStringValue("[REDACTED]");
                    else WriteValue(writer, property.Value, clean);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) WriteValue(writer, item, clean);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String when clean is not null:
                writer.WriteStringValue(clean(value.GetString() ?? ""));
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    private static bool IsCredential(string name) =>
        name.EndsWith("token", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("password", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("secret", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("authorization", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("cookie", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("apikey", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("api-key", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("api_key", StringComparison.OrdinalIgnoreCase);
}
