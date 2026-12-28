using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Octopus.Agents.Memory;

/// <summary>Reads local prompt resources without following links or loading arbitrary size files.</summary>
public static class AgentResourceFile
{
    public const int MaximumBytes = 256 * 1024;
    private const int HeaderLimit = 8192;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static bool IsSafeDirectory(string root, string directory)
    {
        try
        {
            return CheckDirectory(root, directory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool CheckDirectory(string root, string directory)
    {
        var path = Path.GetFullPath(root);
        var relative = Path.GetRelativePath(path, directory);
        if (Path.IsPathRooted(relative) || !IsPlainDirectory(path)) return false;
        if (relative == ".") return true;
        foreach (var part in relative.Split(Path.DirectorySeparatorChar))
        {
            if (part is ".." or "." or "") return false;
            path = Path.Combine(path, part);
            if (!IsPlainDirectory(path)) return false;
        }
        return true;
    }

    private static bool IsPlainDirectory(string path) =>
        (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;

    public static string? Inspect(string root, string path, out long length) => Inspect(root, path, prefixOnly: false, out _, out length);

    private static string? Inspect(string root, string path, bool prefixOnly, out AgentMemoryIssue? issue, out long length)
    {
        issue = null;
        length = 0;
        try
        {
            var file = new FileInfo(path);
            if (file.DirectoryName is not { } parent || !CheckDirectory(root, parent)
                || (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Directory)) != 0)
            {
                issue = AgentMemoryIssue.UnsafePath;
                return null;
            }
            length = file.Length;
            if (!prefixOnly && length > MaximumBytes)
            {
                issue = AgentMemoryIssue.TooLarge;
                return null;
            }
            return FormattableString.Invariant($"{length}/{file.CreationTimeUtc.Ticks}/{file.LastWriteTimeUtc.Ticks}");
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            // All conventional sources are optional. Only existing but unusable files require a warning.
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            issue = AgentMemoryIssue.Unreadable;
            return null;
        }
    }

    public static string? Read(string root, string path, bool headerOnly = false, string? expectedStamp = null,
        Func<SafeFileHandle, bool>? verifyHandle = null) =>
        ReadCore(root, path, headerOnly, expectedStamp, prefixOnly: false, verifyHandle, out _);

    internal static string? ReadMemory(string root, string path, bool projectInstructions, out AgentMemoryIssue? issue) =>
        ReadCore(root, path, headerOnly: false, expectedStamp: null, projectInstructions, verifyHandle: null, out issue);

    private static string? ReadCore(
        string root, string path, bool headerOnly, string? expectedStamp, bool prefixOnly, Func<SafeFileHandle, bool>? verifyHandle,
        out AgentMemoryIssue? issue)
    {
        var stamp = Inspect(root, path, prefixOnly, out issue, out var expectedLength);
        if (stamp is null || (expectedStamp is not null && expectedStamp != stamp)) return null;
        // Zero-size resources contribute no text. Opening a named pipe reporting zero size could block indefinitely.
        if (expectedLength == 0) return "";
        issue = AgentMemoryIssue.Unreadable;
        try
        {
            using var file = File.OpenRead(path);
            if (!file.CanSeek || verifyHandle?.Invoke(file.SafeFileHandle) == false) return null;
            var length = file.Length;
            if (length != expectedLength) return null;
            var truncated = false;
            var text = prefixOnly ? ReadInstructions(file, out truncated) : headerOnly ? ReadHeader(file) : ReadContent(file, (int)length);
            if (text.Contains('\0') || verifyHandle?.Invoke(file.SafeFileHandle) == false || Inspect(root, path, prefixOnly, out _, out _) != stamp)
            {
                return null;
            }
            issue = truncated ? AgentMemoryIssue.Truncated : null;
            return text;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string ReadInstructions(FileStream file, out bool truncated)
    {
        using var reader = new StreamReader(file, StrictUtf8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        if (reader.Peek() == '\uFEFF') _ = reader.Read();
        var buffer = new char[AgentMemory.InstructionLimit + 1];
        var count = reader.ReadBlock(buffer);
        truncated = count > AgentMemory.InstructionLimit;
        if (truncated)
        {
            count = AgentMemory.InstructionLimit;
            if (char.IsHighSurrogate(buffer[count - 1])) count--;
        }
        return new string(buffer, 0, count);
    }

    private static string ReadContent(FileStream file, int length)
    {
        var bytes = new byte[length];
        file.ReadExactly(bytes);
        return StrictUtf8.GetString(bytes).TrimStart('\uFEFF');
    }

    // Discovery needs only front matter. Stop at the closing delimiter even for very large skill bodies.
    private static string ReadHeader(FileStream file)
    {
        Span<byte> bytes = stackalloc byte[HeaderLimit];
        var start = 0;
        for (var i = 0; i < bytes.Length; i++)
        {
            var current = file.ReadByte();
            if (current >= 0 && current != '\n')
            {
                bytes[i] = (byte)current;
                if (start == 0 && i > 6) return "";
                continue;
            }
            var line = bytes[start..i].TrimEnd((byte)'\r');
            if (start == 0)
            {
                if (!line.SequenceEqual("---"u8) && !line.SequenceEqual("\uFEFF---"u8)) return "";
            }
            else if (line.SequenceEqual("---"u8))
            {
                return StrictUtf8.GetString(bytes[..i]).TrimStart('\uFEFF');
            }
            if (current < 0) break;
            bytes[i] = (byte)'\n';
            start = i + 1;
        }
        return "";
    }
}
