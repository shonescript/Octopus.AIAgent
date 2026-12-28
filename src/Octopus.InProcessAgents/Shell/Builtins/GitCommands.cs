using System.Globalization;
using System.Text;
using LibGit2Sharp;

namespace Octopus.FreeHand.Shell;

internal static partial class GitCommands
{
    private delegate int GitCommand(Repository repository, ShellContext context);

    // The native library is optional. Probe it once, before committing to an in-process command.
    private static readonly Lazy<bool> Available = new(ProbeLibrary);
    internal static bool IsAvailable => Available.Value;

    internal static ShellCommand? TryPlan(string[] args, string workingDirectory)
    {
        var command = args switch
        {
            ["git", "branch", "--show-current"] => ShowBranch,
            ["git", "rev-parse", "--is-inside-work-tree" or "--show-toplevel" or "HEAD"] => (repo, ctx) => RevParse(repo, ctx, args[2]),
            ["git", "rev-parse", "--abbrev-ref" or "--short" or "--verify", "HEAD"] => (repo, ctx) => RevParse(repo, ctx, args[2]),
            ["git", "ls-files", ..] => PlanFiles(args.AsSpan(2)),
            ["git", "status", ..] => PlanStatus(args.AsSpan(2)),
            ["git", "log", ..] => PlanLog(args.AsSpan(2)),
            ["git", "diff", ..] => PlanDiff(args.AsSpan(2), workingDirectory),
            _ => null,
        };
        return command is null || !IsAvailable ? null : context => Run(command, context);
    }

    private static bool ProbeLibrary()
    {
        try
        {
            _ = GlobalSettings.Version.Features;
            return true;
        }
        catch (Exception error) when (error is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException
            or TypeInitializationException or PlatformNotSupportedException or LibGit2SharpException)
        {
            return false;
        }
    }

    private static int Run(GitCommand command, ShellContext context)
    {
        context.Token.ThrowIfCancellationRequested();
        try
        {
            var path = Repository.Discover(context.WorkingDirectory);
            if (string.IsNullOrEmpty(path)) return Fatal(context, "not a git repository (or any of the parent directories): .git");
            using var repository = new Repository(path);
            context.Token.ThrowIfCancellationRequested();
            return command(repository, context);
        }
        catch (LibGit2SharpException error)
        {
            return Fatal(context, error.Message);
        }
    }

    private static int Fatal(ShellContext context, string message)
    {
        context.WriteLine("fatal: " + message);
        return 128;
    }

    private static int ShowBranch(Repository repository, ShellContext context)
    {
        if (!repository.Info.IsHeadDetached) context.WriteLine(repository.Head.FriendlyName);
        return 0;
    }

    private static int RevParse(Repository repository, ShellContext context, string option)
    {
        if (option is "--is-inside-work-tree" or "--show-toplevel")
        {
            var inside = !repository.Info.IsBare && !IsUnder(repository.Info.Path, context.WorkingDirectory);
            if (option == "--is-inside-work-tree") context.WriteLine(inside ? "true" : "false");
            else if (inside) context.WriteLine(SlashPath(Path.TrimEndingDirectorySeparator(repository.Info.WorkingDirectory)));
            else return Fatal(context, "this operation must be run in a work tree");
            return 0;
        }

        if (repository.Head.Tip is not { } tip)
        {
            if (option is "--verify" or "--short") return Fatal(context, "Needed a single revision");
            context.WriteLine("HEAD");
            return Fatal(context, "ambiguous argument 'HEAD': unknown revision or path not in the working tree.\n"
                + "Use '--' to separate paths from revisions, like this:\n'git <command> [<revision>...] -- [<file>...]'");
        }
        context.WriteLine(option switch
        {
            "--abbrev-ref" => repository.Info.IsHeadDetached ? "HEAD" : repository.Head.FriendlyName,
            "--short" => Abbreviate(repository, tip.Id, AbbreviationLength(repository)),
            _ => tip.Sha,
        });
        return 0;
    }

    private static bool IsUnder(string root, string directory)
    {
        var relative = SlashPath(Path.GetRelativePath(root, directory));
        return relative != ".." && !relative.StartsWith("../", StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }

    private static string SlashPath(string path) => path.Replace(Path.DirectorySeparatorChar, '/');

    private static GitCommand? PlanFiles(ReadOnlySpan<string> args)
    {
        var nul = false;
        var full = false;
        foreach (var arg in args)
        {
            switch (arg)
            {
                case "-z": nul = true; break;
                case "--full-name": full = true; break;
                case "-c" or "--cached": break;
                default: return null;
            }
        }
        return (repository, context) =>
        {
            var prefix = repository.Info.IsBare ? "." : SlashPath(Path.GetRelativePath(repository.Info.WorkingDirectory, context.WorkingDirectory));
            prefix = prefix == "." ? "" : prefix + "/";
            var quote = repository.Config.GetValueOrDefault("core.quotepath", true);
            // On a case-insensitive filesystem libgit2 can enumerate the index in folded order.
            // Git prints the original names in case-sensitive order, before any output escaping.
            var paths = new List<string>();
            foreach (var entry in repository.Index)
            {
                context.Token.ThrowIfCancellationRequested();
                if (!entry.Path.StartsWith(prefix, StringComparison.Ordinal)) continue;
                paths.Add(full ? entry.Path : entry.Path[prefix.Length..]);
            }
            paths.Sort(StringComparer.Ordinal);
            foreach (var path in paths)
            {
                if (nul) context.Write(path + "\0");
                else context.WriteLine(QuotePath(path, quote));
            }
            return 0;
        };
    }

    // Git quotes non-ASCII paths by UTF-8 byte, even for characters represented by surrogate pairs.
    private static string QuotePath(string path, bool quoteNonAscii, bool quoteSpaces = false)
    {
        var quote = quoteSpaces && path.Contains(' ');
        foreach (var c in path)
        {
            if (c is '"' or '\\' or < ' ' or '\x7f' || (quoteNonAscii && c > '\x7f'))
            {
                quote = true;
                break;
            }
        }
        if (!quote) return path;
        var result = new StringBuilder("\"");
        Span<byte> bytes = stackalloc byte[4];
        foreach (var c in path.EnumerateRunes())
        {
            if (c.Value >= 128 && quoteNonAscii)
            {
                foreach (var b in bytes[..c.EncodeToUtf8(bytes)]) AppendOctal(b);
                continue;
            }
            if (c.Value is < 7 or > 13 and < 32 or 127)
            {
                AppendOctal(c.Value);
                continue;
            }
            var escaped = c.Value switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\a' => "\\a",
                '\b' => "\\b",
                '\f' => "\\f",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                '\v' => "\\v",
                _ => null,
            };
            if (escaped is not null) result.Append(escaped);
            else result.Append(c);
        }
        return result.Append('"').ToString();

        void AppendOctal(int b) => result.Append('\\').Append((char)('0' + (b >> 6)))
            .Append((char)('0' + ((b >> 3) & 7))).Append((char)('0' + (b & 7)));
    }

    private static GitCommand? PlanLog(ReadOnlySpan<string> args)
    {
        var oneLine = false;
        var maxCount = int.MaxValue;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--oneline")
            {
                oneLine = true;
                continue;
            }
            if (arg is "--no-color" or "--no-decorate" or "HEAD") continue;
            var digits = arg switch
            {
                "-n" or "--max-count" when i + 1 < args.Length => args[++i].AsSpan(),
                _ when arg.StartsWith("--max-count=", StringComparison.Ordinal) => arg.AsSpan("--max-count=".Length),
                _ when arg.StartsWith("-n", StringComparison.Ordinal) => arg.AsSpan(2),
                _ when arg.StartsWith('-') => arg.AsSpan(1),
                _ => default,
            };
            if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out maxCount)) return null;
        }
        return (repository, context) => Log(repository, context, oneLine, maxCount);
    }

    private static int Log(Repository repository, ShellContext context, bool oneLine, int maxCount)
    {
        if (repository.Info.IsHeadUnborn)
        {
            return Fatal(context, $"your current branch '{repository.Head.FriendlyName}' does not have any commits yet");
        }
        var first = true;
        int? width = null;
        string ShortId(Commit commit) => Abbreviate(repository, commit.Id, width ??= AbbreviationLength(repository));
        // Looking up HEAD directly avoids constructing a history walk for the common single-commit query.
        var commits = maxCount == 1 ? [repository.Head.Tip] : repository.Commits.Take(maxCount);
        foreach (var commit in commits)
        {
            context.Token.ThrowIfCancellationRequested();
            if (oneLine)
            {
                context.WriteLine($"{ShortId(commit)} {commit.MessageShort}");
                continue;
            }
            if (!first) context.WriteLine("");
            first = false;
            context.WriteLine($"commit {commit.Sha}");
            var parents = commit.Parents.ToArray();
            if (parents.Length > 1)
            {
                context.WriteLine("Merge: " + string.Join(' ', parents.Select(ShortId)));
            }
            var author = commit.Author;
            context.WriteLine($"Author: {author.Name} <{author.Email}>");
            var date = author.When.ToString("ddd MMM d HH:mm:ss yyyy zzz", CultureInfo.InvariantCulture);
            context.WriteLine($"Date:   {date.Remove(date.Length - 3, 1)}\n");
            foreach (var line in commit.Message.TrimEnd('\n').Split('\n'))
            {
                context.WriteLine("    " + line);
            }
        }
        return 0;
    }
}
