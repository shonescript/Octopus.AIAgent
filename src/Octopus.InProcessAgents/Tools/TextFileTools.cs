using System.Text;
using System.Text.Json;

namespace Octopus.InProcessAgents;

internal static class TextFileTools
{
    private const int MaxFileBytes = 8 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly UTF8Encoding Utf8Bom = new(true, true);

    internal static readonly BuiltInTool Read = new(
        new("read_file",
            "Read a UTF-8 workspace file up to 8 MiB. Lines are prefixed with a line number and a tab. "
            + "Use offset (first line, 1-based) and limit (line count) to read a section.",
            JsonElement.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "path": { "type": "string", "minLength": 1 },
                    "offset": { "type": "integer", "minimum": 1, "default": 1 },
                    "limit": { "type": "integer", "minimum": 1, "maximum": 2000, "default": 2000 }
                  },
                  "required": ["path"],
                  "additionalProperties": false
                }
                """), "Octopus"),
        args => Accepts(args, Operation.Read), (directory, args, token) => ReadFile(directory, args, numberLines: true, token));

    internal static readonly BuiltInTool Write = new(
        new("write_file",
            "Create a UTF-8 text file up to 8 MiB in an existing workspace directory. "
            + "Set overwrite=true to replace an existing UTF-8 file in full.",
            JsonElement.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "path": { "type": "string", "minLength": 1 },
                    "content": { "type": "string" },
                    "overwrite": { "type": "boolean", "default": false }
                  },
                  "required": ["path", "content"],
                  "additionalProperties": false
                }
                """), "Octopus"),
        args => Accepts(args, Operation.Write), WriteFile);

    internal static readonly BuiltInTool Edit = new(
        new("edit_file",
            "Replace exact text in an existing UTF-8 workspace file up to 8 MiB. Omit line number prefixes. "
            + "old_text must match once unless replace_all=true. Use an empty new_text to delete matched text.",
            JsonElement.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "path": { "type": "string", "minLength": 1 },
                    "old_text": { "type": "string", "minLength": 1 },
                    "new_text": { "type": "string" },
                    "replace_all": { "type": "boolean", "default": false }
                  },
                  "required": ["path", "old_text", "new_text"],
                  "additionalProperties": false
                }
                """), "Octopus"),
        args => Accepts(args, Operation.Edit), EditFile);

    private enum Operation
    {
        Read,
        Write,
        Edit,
    }

    private static bool Accepts(JsonElement args, Operation tool)
    {
        if (args.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in args.EnumerateObject())
        {
            var value = property.Value;
            if (!seen.Add(property.Name)) return false;
            var valid = property.Name switch
            {
                "path" => IsText(value) && !string.IsNullOrWhiteSpace(value.GetString()),
                "offset" when tool == Operation.Read => InRange(value, int.MaxValue),
                "limit" when tool == Operation.Read => InRange(value, 2000),
                "overwrite" when tool == Operation.Write => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "content" when tool == Operation.Write => IsText(value),
                "old_text" when tool == Operation.Edit => IsText(value) && !value.ValueEquals(""),
                "new_text" when tool == Operation.Edit => IsText(value),
                "replace_all" when tool == Operation.Edit => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                _ => false,
            };
            if (!valid) return false;
        }
        return seen.Contains("path") && tool switch
        {
            Operation.Read => true,
            Operation.Write => seen.Contains("content"),
            _ => seen.Contains("old_text") && seen.Contains("new_text"),
        };

        static bool IsText(JsonElement value) => value.ValueKind == JsonValueKind.String && value.GetString()?.Contains('\0') == false;

        static bool InRange(JsonElement value, int max) =>
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n > 0 && n <= max;
    }

    internal static ToolResult ReadFile(string directory, JsonElement args, bool numberLines, CancellationToken token)
    {
        var file = WorkspacePath.Resolve(directory, Text(args, "path"));
        var offset = args.TryGetProperty("offset", out var start) ? start.GetInt32() : 1;
        var limit = args.TryGetProperty("limit", out var count) ? count.GetInt32() : 2000;
        var output = new StringBuilder();
        var remaining = Load(file, token).Text.AsSpan();
        // Keep the original line endings so multi-line selections can be passed back to edit_file verbatim.
        for (var number = 1; !remaining.IsEmpty; number++)
        {
            token.ThrowIfCancellationRequested();
            var end = remaining.IndexOfAny('\r', '\n');
            var length = end < 0 ? remaining.Length : end + (remaining[end..].StartsWith("\r\n", StringComparison.Ordinal) ? 2 : 1);
            if (number >= offset)
            {
                var prefix = numberLines ? $"{number}\t" : "";
                if (limit-- == 0 || output.Length + prefix.Length >= BuiltInTool.OutputLimit) return new("Truncated", output.ToString());
                output.Append(prefix);
                var available = BuiltInTool.OutputLimit - output.Length;
                if (length > available)
                {
                    if (char.IsHighSurrogate(remaining[available - 1])) available--;
                    return new("Truncated", output.Append(remaining[..available]).ToString());
                }
                output.Append(remaining[..length]);
            }
            remaining = remaining[length..];
        }
        return new("Completed", numberLines && output.Length == 0 ? "No lines at this offset." : output.ToString());
    }

    private static ToolResult WriteFile(string directory, JsonElement args, CancellationToken token)
    {
        var file = WorkspacePath.Resolve(directory, Text(args, "path"));
        var overwrite = args.TryGetProperty("overwrite", out var flag) && flag.GetBoolean();
        return WorkspacePath.Publish(directory, file, overwrite, temp =>
        {
            var encoding = File.Exists(file) ? Load(file, token).Encoding : null;
            Save(temp, file, Text(args, "content"), encoding);
            return new ToolResult("Completed", $"Wrote {Path.GetRelativePath(directory, file)}");
        }, token);
    }

    private static ToolResult EditFile(string directory, JsonElement args, CancellationToken token)
    {
        var file = WorkspacePath.Resolve(directory, Text(args, "path"));
        var before = Text(args, "old_text");
        var after = Text(args, "new_text");
        var all = args.TryGetProperty("replace_all", out var flag) && flag.GetBoolean();
        return WorkspacePath.Publish(directory, file, true, temp =>
        {
            var (text, encoding) = Load(file, token);
            var first = text.IndexOf(before, StringComparison.Ordinal);
            if (first < 0) throw new ArgumentException("old_text was not found. Read the file and check the exact text.");
            if (!all && text.IndexOf(before, first + 1, StringComparison.Ordinal) >= 0)
            {
                throw new ArgumentException("old_text matches more than once. Add context or set replace_all=true.");
            }
            var matches = all ? text.AsSpan().Count(before.AsSpan()) : 1;
            // A short repeated match could otherwise expand to gigabytes before the encoded size is checked.
            if (text.Length + (long)matches * (after.Length - before.Length) > MaxFileBytes)
            {
                throw new ArgumentException("The edited file would exceed 8 MiB.");
            }
            Save(temp, file, text.Replace(before, after, StringComparison.Ordinal), encoding);
            return new ToolResult("Completed", $"Updated {Path.GetRelativePath(directory, file)} ({matches} replacements)");
        }, token);
    }

    private static string Text(JsonElement args, string name) => args.GetProperty(name).GetString() ?? throw new ArgumentException("Expected text.");

    private static (string Text, UTF8Encoding Encoding) Load(string file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var size = stream.Length;
        if (size > MaxFileBytes) throw new ArgumentException("The file exceeds 8 MiB.");
        var bytes = new byte[size];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() >= 0) throw new IOException("The file changed while it was being read.");
        if (bytes.AsSpan().Contains((byte)0)) throw new ArgumentException("Expected a UTF-8 text file.");
        var encoding = bytes.AsSpan().StartsWith(Utf8Bom.Preamble) ? Utf8Bom : Utf8;
        return (encoding.GetString(bytes.AsSpan(encoding.Preamble.Length)), encoding);
    }

    private static void Save(string temp, string file, string content, UTF8Encoding? original)
    {
        var encoding = original ?? Utf8;
        if (encoding.GetByteCount(content) + encoding.Preamble.Length > MaxFileBytes) throw new ArgumentException("The file would exceed 8 MiB.");
        // Retain the original file mode (including private files and executable scripts) through the atomic rename.
        if (original is not null) File.Copy(file, temp);
        File.WriteAllText(temp, content, encoding);
    }
}
