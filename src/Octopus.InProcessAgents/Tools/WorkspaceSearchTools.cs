using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Octopus.FileSystem;

namespace Octopus.InProcessAgents;

internal static class WorkspaceSearchTools
{
    private const int MaxFileBytes = 1024 * 1024;
    private const string TruncatedNotice = "\nResults truncated. Narrow the search path or pattern.";
    private static readonly FileAccessService Files = new(new() { MaxReadBytes = MaxFileBytes });
    private static readonly EnumerationOptions Entries = new() { AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Device };

    internal static readonly BuiltInTool List = new(
        new("list_directory", "List immediate children of a workspace directory, marking directories with a trailing slash.",
            JsonElement.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "path": { "type": "string", "minLength": 1, "default": "." },
                    "include_hidden": { "type": "boolean", "default": false },
                    "limit": { "type": "integer", "minimum": 1, "maximum": 500, "default": 100 }
                  },
                  "additionalProperties": false
                }
                """), "Octopus"),
        args => Accepts(args, Search.List),
        (directory, args, token) => Run(directory, args, Search.List, token));

    internal static readonly BuiltInTool Glob = new(
        new("glob", "Find workspace files below path. Use * and ? within a name or ** for any depth, e.g. src/**/*.cs. "
            + "A bare name pattern such as *.md matches at any depth. Results are relative to the workspace.",
            JsonElement.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "pattern": { "type": "string", "minLength": 1, "maxLength": 2048 },
                    "path": { "type": "string", "minLength": 1, "default": "." },
                    "include_hidden": { "type": "boolean", "default": false },
                    "limit": { "type": "integer", "minimum": 1, "maximum": 500, "default": 100 }
                  },
                  "required": ["pattern"],
                  "additionalProperties": false
                }
                """), "Octopus"),
        args => Accepts(args, Search.Glob),
        (directory, args, token) => Run(directory, args, Search.Glob, token));

    internal static readonly BuiltInTool Grep = new(
        new("grep", "Search lines in a workspace file or directory using a non-backtracking .NET regex or literal text. "
            + "Optionally filter file names with glob, e.g. **/*.cs. Returns workspace paths, line numbers and matching text. "
            + "Skips binary files and files over 1 MiB.",
            JsonElement.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "pattern": { "type": "string", "minLength": 1, "maxLength": 2048 },
                    "path": { "type": "string", "minLength": 1, "default": "." },
                    "glob": { "type": "string", "minLength": 1, "maxLength": 2048 },
                    "literal": { "type": "boolean", "default": false },
                    "ignore_case": { "type": "boolean", "default": false },
                    "include_hidden": { "type": "boolean", "default": false },
                    "limit": { "type": "integer", "minimum": 1, "maximum": 500, "default": 100 }
                  },
                  "required": ["pattern"],
                  "additionalProperties": false
                }
                """), "Octopus"),
        args => Accepts(args, Search.Grep),
        (directory, args, token) => Run(directory, args, Search.Grep, token));

    private enum Search
    {
        List,
        Glob,
        Grep,
    }

    private static bool Accepts(JsonElement args, Search search)
    {
        if (args.ValueKind != JsonValueKind.Object) return false;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in args.EnumerateObject())
        {
            var value = property.Value;
            var valid = property.Name switch
            {
                "path" => value.ValueKind == JsonValueKind.String && value.GetString() is { } path
                    && !string.IsNullOrWhiteSpace(path) && !path.Contains('\0'),
                "pattern" when search != Search.List => IsPattern(value),
                "glob" when search == Search.Grep => IsPattern(value),
                "ignore_case" or "literal" when search == Search.Grep => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "include_hidden" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "limit" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var limit) && limit is >= 1 and <= 500,
                _ => false,
            };
            if (!valid || !keys.Add(property.Name)) return false;
        }
        return search == Search.List || keys.Contains("pattern");

        static bool IsPattern(JsonElement value) =>
            value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 2048 } text && !text.Contains('\0');
    }

    private static ToolResult Run(string directory, JsonElement args, Search search, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var root = WorkspacePath.Resolve(directory, Text("path") ?? ".", allowDirectory: true);
        var limit = args.TryGetProperty("limit", out var count) ? count.GetInt32() : 100;
        var pattern = Text("pattern") ?? "";
        var filter = search == Search.Glob ? pattern : Text("glob");
        var glob = filter is null ? null : new PathGlob(filter, PathGlob.PlatformIgnoresCase);
        var includeHidden = Flag("include_hidden");
        var ignoreCase = Flag("ignore_case");
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var regex = search == Search.Grep && !Flag("literal")
            ? new Regex(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : 0),
                TimeSpan.FromMilliseconds(250))
            : null;
        var output = new StringBuilder();
        var matches = 0;
        // A search with no hits needs a bound even when the result limit never kicks in.
        var remaining = 256L * 1024 * 1024;
        var entries = 100_000;
        var single = search == Search.Grep && File.Exists(root);
        if (!single && !Directory.Exists(root)) throw new DirectoryNotFoundException("Expected a workspace directory.");
        foreach (var entry in Walk())
        {
            var relative = Path.GetRelativePath(directory, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
            if (search != Search.Grep)
            {
                if (!Append(entry is DirectoryInfo ? relative + "/" : relative)) return Truncated();
                continue;
            }

            if (entry is not FileInfo file) continue;
            var length = file.Length;
            if (length is 0 or > MaxFileBytes) continue;
            if ((remaining -= length) < 0) return Truncated();
            string text;
            try
            {
                text = Files.ReadText(WorkspacePath.Resolve(directory, entry.FullName)).Text;
            }
            catch (FileAccessException error)
            {
                if (single) throw new IOException("Could not read the requested file.", error);
                continue;
            }
            if (text.Contains('\0')) continue;
            var number = 0;
            var content = text.AsSpan();
            while (!content.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                number++;
                var end = content.IndexOfAny('\r', '\n');
                var line = end < 0 ? content : content[..end];
                content = end < 0 ? [] : content[(end + (content[end..].StartsWith("\r\n", StringComparison.Ordinal) ? 2 : 1))..];
                if (!(regex?.IsMatch(line) ?? line.Contains(pattern, comparison))) continue;
                if (!Append(line, $"{relative}:{number}:")) return Truncated();
            }
        }
        if (entries < 0) return Truncated();
        return new("Completed", matches > 0 ? output.ToString() : search == Search.List ? "Empty directory." : "No matches.");

        bool Flag(string key) => args.TryGetProperty(key, out var flag) && flag.GetBoolean();
        string? Text(string key) => args.TryGetProperty(key, out var value) ? value.GetString() : null;
        ToolResult Truncated() => new("Truncated", output.Append(TruncatedNotice).ToString());

        bool Append(ReadOnlySpan<char> line, string prefix = "")
        {
            if (matches == limit) return false;
            var space = BuiltInTool.OutputLimit - TruncatedNotice.Length - output.Length - prefix.Length - (matches > 0 ? 1 : 0);
            if (space <= 0) return false;
            if (matches++ > 0) output.Append('\n');
            output.Append(prefix);
            if (line.Length <= space)
            {
                output.Append(line);
                return true;
            }
            if (char.IsHighSurrogate(line[space - 1])) space--;
            output.Append(line[..space]);
            return false;
        }

        IEnumerable<FileSystemInfo> Walk()
        {
            if (single)
            {
                if (glob?.IsMatch(Path.GetFileName(root)) != false) yield return new FileInfo(root);
                yield break;
            }
            var pending = new Queue<string>();
            pending.Enqueue(root);
            while (pending.TryDequeue(out var path))
            {
                token.ThrowIfCancellationRequested();
                var folder = new DirectoryInfo(WorkspacePath.Resolve(directory, path, allowDirectory: true));
                foreach (var child in folder.EnumerateFileSystemInfos("*", Entries))
                {
                    token.ThrowIfCancellationRequested();
                    if (--entries < 0) yield break;
                    if (!includeHidden && (child.Name.StartsWith('.') || (child.Attributes & FileAttributes.Hidden) != 0)) continue;
                    if (search == Search.List)
                    {
                        yield return child;
                        continue;
                    }
                    var relative = Path.GetRelativePath(root, child.FullName);
                    if (child is DirectoryInfo)
                    {
                        if (glob?.CouldMatchInside(relative) != false) pending.Enqueue(child.FullName);
                    }
                    else if (glob?.IsMatch(relative) != false)
                    {
                        yield return child;
                    }
                }
            }
        }
    }
}
