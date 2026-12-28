using System.Security.Cryptography;
using System.Text;

namespace Octopus.Agents.Memory;

public sealed record AgentMemoryFragment(string Source, string Text, string Version);

public enum AgentMemoryIssue
{
    Truncated,
    TooLarge,
    UnsafePath,
    Unreadable,
    Duplicate,
    Pointer,
    Fallback,
}

public sealed record AgentMemoryNotice(string Source, AgentMemoryIssue Issue);

public sealed record AgentMemoryPreview(IReadOnlyList<AgentMemoryFragment> Fragments, IReadOnlyList<AgentMemoryNotice> Notices);

public static class AgentMemory
{
    public const int InstructionLimit = 32_768;

    public static IReadOnlyList<AgentMemoryFragment> Read(IProjectMemoryService memory, string dataDirectory, string? projectRoot) =>
        Preview(memory, dataDirectory, projectRoot).Fragments;

    public static AgentMemoryPreview Preview(IProjectMemoryService memory, string dataDirectory, string? projectRoot)
    {
        var fragments = new List<AgentMemoryFragment>();
        var notices = new List<AgentMemoryNotice>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // Inspect also reads AGENTS.md without the prompt resource size and link checks.
        Add("memory/global.md", dataDirectory, memory.GlobalMemoryPath);
        Add("MEMORY.md", dataDirectory, Path.Combine(dataDirectory, "MEMORY.md"));
        if (!string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot))
        {
            if (memory.GetProjectMemoryPath(projectRoot) is { } projectPath)
            {
                Add(".octopus/memory.md", projectRoot, projectPath);
            }

            if (!Add("AGENTS.md", projectRoot, Path.Combine(projectRoot, "AGENTS.md"), instructions: true))
            {
                Add("CLAUDE.md", projectRoot, Path.Combine(projectRoot, "CLAUDE.md"), instructions: true);
            }
        }
        return new AgentMemoryPreview(fragments, notices);

        bool Add(string source, string root, string path, bool instructions = false)
        {
            var content = AgentResourceFile.ReadMemory(root, path, instructions, out var issue);
            if (issue is { } warning) notices.Add(new AgentMemoryNotice(source, warning));
            if (content is null) return false;
            var text = instructions ? UserInstructions(content) : content.ReplaceLineEndings("\n").Trim();
            if (text.Length == 0)
            {
                if (!string.IsNullOrWhiteSpace(content)) notices.Add(new AgentMemoryNotice(source, AgentMemoryIssue.Pointer));
                return true;
            }
            if (!seen.Add(text))
            {
                notices.Add(new AgentMemoryNotice(source, AgentMemoryIssue.Duplicate));
                return true;
            }
            if (source == "CLAUDE.md") notices.Add(new AgentMemoryNotice(source, AgentMemoryIssue.Fallback));
            fragments.Add(new AgentMemoryFragment(source, text, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))));
            return true;
        }
    }

    private static string UserInstructions(string raw)
    {
        var text = raw.ReplaceLineEndings("\n")
            .Replace(ProjectMemoryService.BuildManagedAgentsStub().ReplaceLineEndings("\n"), "", StringComparison.Ordinal)
            .Replace(ProjectMemoryService.ManagedMarker, "", StringComparison.Ordinal);
        // Keep text surrounding generated reference blocks, including edits after a managed stub.
        var result = new StringBuilder();
        var position = 0;
        while (position < text.Length)
        {
            var start = text.IndexOf(ProjectMemoryService.ReferenceMarkerStart, position, StringComparison.Ordinal);
            if (start < 0) break;
            var end = text.IndexOf(ProjectMemoryService.ReferenceMarkerEnd, start, StringComparison.Ordinal);
            if (end < 0) break;
            result.Append(text.AsSpan(position, start - position));
            position = end + ProjectMemoryService.ReferenceMarkerEnd.Length;
        }
        var body = result.Append(text.AsSpan(position)).ToString().Trim();
        return body == "@AGENTS.md" ? "" : body;
    }
}
