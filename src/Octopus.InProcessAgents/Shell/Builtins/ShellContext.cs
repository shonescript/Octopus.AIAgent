namespace Octopus.FreeHand.Shell;

internal delegate int ShellCommand(ShellContext context);

internal sealed class ShellContext(string workingDirectory, ShellOutputBuffer output, CancellationToken token,
    TimeProvider timeProvider, Action<ReadOnlySpan<char>>? stdout = null)
{
    internal string WorkingDirectory => workingDirectory;
    internal CancellationToken Token => token;
    internal DateTimeOffset Now => timeProvider.GetLocalNow();
    internal static bool IsGitBash => !Path.IsPathFullyQualified("/");

    // Only an adjacent wc -c accepts raw lengths, before UTF-8 decoding can replace partial or invalid sequences.
    internal Action<long>? CountBytes { get; private init; }

    internal ShellContext InDirectory(string absolutePath) => new(absolutePath, output, token, timeProvider, stdout) { CountBytes = CountBytes };

    internal ShellContext PipeTo(Action<ReadOnlySpan<char>> write, Action<long>? countBytes) =>
        new(workingDirectory, output, token, timeProvider, write) { CountBytes = countBytes };

    internal string CurrentDirectory()
    {
        var directory = Path.TrimEndingDirectorySeparator(workingDirectory);
        if (IsGitBash && Environment.GetEnvironmentVariable("TEMP") is { Length: > 0 } mount)
        {
            // MSYS matches the spelling of its /tmp mount, including any Windows short names.
            var temp = Path.TrimEndingDirectorySeparator(mount);
            if (directory.Equals(temp, StringComparison.OrdinalIgnoreCase)) return "/tmp";
            if (directory.StartsWith(temp + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return "/tmp" + directory[temp.Length..].Replace('\\', '/');
            }
        }
        return FreeHandShell.BashPath(directory);
    }

    internal void Write(ReadOnlySpan<char> value)
    {
        token.ThrowIfCancellationRequested();
        if (stdout is not null)
        {
            stdout(value);
            return;
        }
        lock (output) output.Append(value);
    }

    internal void Write(string value) => Write(value.AsSpan());

    internal void WriteLine(string value)
    {
        Write(value);
        Write("\n");
    }

    // The outer shell redirects stderr before it constructs the pipeline, so diagnostics bypass filters.
    internal void ErrorLine(string value)
    {
        token.ThrowIfCancellationRequested();
        lock (output)
        {
            output.Append(value);
            output.Append("\n");
        }
    }

    // Git Bash maps /c/... to the drive root. Other MSYS mounts need the actual shell.
    internal static bool SupportsPath(string value)
    {
        if (value.StartsWith("//", StringComparison.Ordinal) || value.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        // GetFullPath would collapse a missing directory or a symlink before Bash could traverse it.
        if (value.Contains("..", StringComparison.Ordinal))
        {
            var normalized = IsGitBash ? value.Replace('\\', '/') : value;
            if (normalized.Contains("/../", StringComparison.Ordinal) || normalized.EndsWith("/..", StringComparison.Ordinal)) return false;
        }
        if (IsGitBash && value.StartsWith('/'))
        {
            return value.Length >= 2 && char.IsAsciiLetter(value[1]) && (value.Length == 2 || value[2] == '/');
        }
        if (value is "/dev" or "/proc" or "/sys" || value.StartsWith("/dev/", StringComparison.Ordinal)
            || value.StartsWith("/proc/", StringComparison.Ordinal) || value.StartsWith("/sys/", StringComparison.Ordinal))
        {
            return false;
        }
        return !Path.IsPathRooted(value) || Path.IsPathFullyQualified(value);
    }

    internal string ResolvePath(string path) => ResolvePath(workingDirectory, path);

    internal static string ResolvePath(string workingDirectory, string path)
    {
        if (!SupportsPath(path)) throw new UnauthorizedAccessException();
        if (IsGitBash && path.StartsWith('/'))
        {
            path = $"{path[1]}:/{(path.Length > 3 ? path[3..] : "")}";
        }
        var full = Path.GetFullPath(path, workingDirectory);
        if (!SupportsPath(full)) throw new UnauthorizedAccessException();
        return full;
    }
}
