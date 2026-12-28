using System.Globalization;
using LibGit2Sharp;

namespace Octopus.FreeHand.Shell;

internal static partial class GitCommands
{
    private enum DiffOutput { Patch, Stat, Names }

    private static GitCommand? PlanDiff(ReadOnlySpan<string> args, string workingDirectory)
    {
        var staged = false;
        var head = false;
        var output = DiffOutput.Patch;
        var separator = args.IndexOf("--");
        var paths = separator < 0 ? [] : args[(separator + 1)..].ToArray();
        if (separator >= 0) args = args[..separator];
        foreach (var path in paths)
        {
            if (path.Length == 0 || path.StartsWith(':') || path.AsSpan().ContainsAny("*?[\\") || Path.IsPathRooted(path))
            {
                return null;
            }
        }
        foreach (var arg in args)
        {
            switch (arg)
            {
                case "--staged" or "--cached": staged = true; break;
                case "HEAD" when !head: head = true; break;
                case "--stat" when output == DiffOutput.Patch: output = DiffOutput.Stat; break;
                case "--name-only" when output == DiffOutput.Patch: output = DiffOutput.Names; break;
                case "--no-color": break;
                default: return null;
            }
        }
        if (output != DiffOutput.Names && !SupportsPatch(workingDirectory)) return null;
        return (repository, context) => Diff(repository, context, staged, head, output, paths);
    }

    private static bool SupportsPatch(string directory)
    {
        // libgit2 parses core.abbrev as an integer during patch creation, rejecting Git's "auto" and "no".
        // Check just the effective setting before dispatch, leaving index access and diffing to the worker.
        if (!IsAvailable) return false;
        try
        {
            var path = Repository.Discover(directory);
            if (string.IsNullOrEmpty(path)) return false;
            using var repository = new Repository(path);
            var value = repository.Config.Get<string>("core.abbrev")?.Value;
            return value is null || (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var length)
                && length >= 4 && length <= ObjectId.Zero.Sha.Length);
        }
        catch (Exception error) when (error is LibGit2SharpException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static int Diff(Repository repository, ShellContext context, bool staged, bool head, DiffOutput output, string[] paths)
    {
        if (repository.Info.IsBare) return Fatal(context, "this operation must be run in a work tree");
        if (head && repository.Info.IsHeadUnborn) return Fatal(context, "bad revision 'HEAD'");
        var root = repository.Info.WorkingDirectory;
        var filters = new List<string>(paths.Length);
        foreach (var path in paths)
        {
            var absolute = context.ResolvePath(path);
            if (!IsUnder(root, absolute))
            {
                return Fatal(context, $"{path}: '{path}' is outside repository at '{Path.TrimEndingDirectorySeparator(root)}'");
            }
            var relative = SlashPath(Path.GetRelativePath(root, absolute));
            if (relative == ".")
            {
                filters.Clear();
                break;
            }
            filters.Add(relative);
        }
        var pathspec = filters.Count == 0 ? null : filters;
        ExplicitPathsOptions? exact = null;
        if (head && !staged)
        {
            // libgit2sharp's combined target includes untracked files. Select only tracked changes
            // before generating patches so a new unrelated file is never read as part of git diff HEAD.
            var tracked = repository.RetrieveStatus(new StatusOptions
            {
                IncludeIgnored = false,
                IncludeUntracked = false,
                DetectRenamesInIndex = false,
                PathSpec = pathspec?.ToArray(),
            });
            pathspec = [];
            foreach (var entry in tracked)
            {
                context.Token.ThrowIfCancellationRequested();
                pathspec.Add(entry.FilePath);
            }
            if (pathspec.Count == 0) return 0;
            exact = new ExplicitPathsOptions { ShouldFailOnUnmatchedPath = false };
        }
        var targets = staged ? DiffTargets.Index : DiffTargets.Index | DiffTargets.WorkingDirectory;
        var options = new LibGit2Sharp.CompareOptions
        {
            IndentHeuristic = true,
            Similarity = staged || head ? SimilarityOptions.Renames : SimilarityOptions.None,
        };
        var quote = repository.Config.GetValueOrDefault("core.quotepath", true);
        context.Token.ThrowIfCancellationRequested();
        if (output == DiffOutput.Names)
        {
            // A name-only query should not materialize any hunks or blob text.
            using var changes = staged || head
                ? repository.Diff.Compare<TreeChanges>(repository.Head.Tip?.Tree, targets, pathspec, exact, options)
                : repository.Diff.Compare<TreeChanges>(pathspec, false, null, options);
            foreach (var change in changes)
            {
                context.Token.ThrowIfCancellationRequested();
                context.WriteLine(QuotePath(change.Path, quote));
            }
            return 0;
        }

        using var patch = staged || head
            ? repository.Diff.Compare<Patch>(repository.Head.Tip?.Tree, targets, pathspec, exact, options)
            : repository.Diff.Compare<Patch>(pathspec, false, null, options);
        if (output == DiffOutput.Stat)
        {
            WriteStat(context, repository, patch, quote, staged);
            return 0;
        }
        var width = AbbreviationLength(repository);
        foreach (var change in patch)
        {
            context.Token.ThrowIfCancellationRequested();
            WritePatch(context, repository, change, width);
        }
        return 0;
    }

    private static void WritePatch(ShellContext context, Repository repository, PatchEntryChanges change, int width)
    {
        // Git marks the end of an unquoted path containing spaces with a tab in the ---/+++ headers.
        // Inspect only the header so lines of user text resembling a patch remain untouched.
        var patch = change.Patch.AsSpan();
        while (!patch.StartsWith("@@", StringComparison.Ordinal) && patch.IndexOf('\n') is >= 0 and var end)
        {
            var line = patch[..end];
            if (line.StartsWith("index ", StringComparison.Ordinal))
            {
                var separator = line[6..].IndexOf(' ');
                var oldId = Abbreviate(repository, change.OldOid, width);
                var newId = Abbreviate(repository, change.Oid, width);
                context.Write($"index {oldId}..{newId}");
                if (separator >= 0) context.Write(line[(separator + 6)..]);
            }
            else
            {
                context.Write(line);
                if ((line.StartsWith("--- a/", StringComparison.Ordinal) || line.StartsWith("+++ b/", StringComparison.Ordinal))
                    && line[4..].Contains(' ') && !line.EndsWith("\t", StringComparison.Ordinal))
                {
                    context.Write("\t");
                }
            }
            context.Write("\n");
            patch = patch[(end + 1)..];
        }
        context.Write(patch);
    }

    private static void WriteStat(ShellContext context, Repository repository, Patch patch, bool quote, bool staged)
    {
        var rows = patch.Select(change =>
        {
            var name = change.Status == ChangeKind.Renamed ? $"{change.OldPath} => {change.Path}" : change.Path;
            return (Name: QuotePath(name, quote), Change: change);
        }).ToArray();
        if (rows.Length == 0) return;
        var nameWidth = rows.Max(r => r.Name.Length);
        var maxChanges = rows.Max(r => r.Change.LinesAdded + r.Change.LinesDeleted);
        var countWidth = maxChanges.ToString(CultureInfo.InvariantCulture).Length;
        if (rows.Any(r => r.Change.IsBinaryComparison)) countWidth = Math.Max(3, countWidth);
        // Git reserves up to three eighths of its 80 columns for counts and bars before shortening paths.
        const int width = 80;
        var available = width - countWidth - 6;
        nameWidth = Math.Min(nameWidth, Math.Max(width - width * 3 / 8, available - maxChanges));
        var graphWidth = available - nameWidth;
        foreach (var (name, change) in rows)
        {
            context.Token.ThrowIfCancellationRequested();
            var label = name;
            if (name.Length > nameWidth)
            {
                var from = name.Length - nameWidth + 3;
                var separator = name.IndexOf('/', from);
                label = "..." + name[(separator < 0 ? from : separator)..];
            }
            context.Write($" {label.PadRight(nameWidth)} | ");
            if (change.IsBinaryComparison)
            {
                var oldSize = change.Status == ChangeKind.Added ? 0 : repository.ObjectDatabase.RetrieveObjectMetadata(change.OldOid).Size;
                var newSize = change.Status == ChangeKind.Deleted ? 0
                    : staged ? repository.ObjectDatabase.RetrieveObjectMetadata(change.Oid).Size
                    : new FileInfo(Path.Combine(repository.Info.WorkingDirectory, change.Path)).Length;
                context.WriteLine($"Bin {oldSize} -> {newSize} bytes");
                continue;
            }
            var count = change.LinesAdded + change.LinesDeleted;
            var total = Scale(count);
            var added = change.LinesAdded <= change.LinesDeleted ? Scale(change.LinesAdded) : total - Scale(change.LinesDeleted);
            var removed = total - added;
            var bar = count == 0 ? "" : $" {new string('+', added)}{new string('-', removed)}";
            context.WriteLine(count.ToString(CultureInfo.InvariantCulture).PadLeft(countWidth) + bar);
        }
        context.Write($" {rows.Length} file{(rows.Length == 1 ? "" : "s")} changed");
        var empty = patch.LinesAdded + patch.LinesDeleted == 0;
        if (empty || patch.LinesAdded > 0) context.Write($", {patch.LinesAdded} insertion{(patch.LinesAdded == 1 ? "" : "s")}(+)");
        if (empty || patch.LinesDeleted > 0) context.Write($", {patch.LinesDeleted} deletion{(patch.LinesDeleted == 1 ? "" : "s")}(-)");
        context.WriteLine("");

        int Scale(int count) => maxChanges <= graphWidth || count == 0 ? count : 1 + (int)((long)count * (graphWidth - 1) / maxChanges);
    }
}
