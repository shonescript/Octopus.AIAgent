using System.Globalization;
using LibGit2Sharp;

namespace Octopus.FreeHand.Shell;

internal static partial class GitCommands
{
    private enum DiffOutput { Patch, Stat, Names, NameStatus, NumStat }

    private static GitCommand? PlanDiff(ReadOnlySpan<string> args, string workingDirectory)
    {
        var staged = false;
        var head = false;
        var nul = false;
        var output = DiffOutput.Patch;
        if (!ParsePaths(ref args, workingDirectory, out var paths)) return null;
        foreach (var arg in args)
        {
            switch (arg)
            {
                case "--staged" or "--cached": staged = true; break;
                case "HEAD" when !head: head = true; break;
                case "--stat" when output == DiffOutput.Patch: output = DiffOutput.Stat; break;
                case "--name-only" when output == DiffOutput.Patch: output = DiffOutput.Names; break;
                case "--name-status" when output == DiffOutput.Patch: output = DiffOutput.NameStatus; break;
                case "--numstat" when output == DiffOutput.Patch: output = DiffOutput.NumStat; break;
                case "-z": nul = true; break;
                case "--no-color": break;
                default: return null;
            }
        }
        if (nul && output is DiffOutput.Patch or DiffOutput.Stat) return null;
        if (output is not (DiffOutput.Names or DiffOutput.NameStatus) && !SupportsPatch(workingDirectory)) return null;
        return (repository, context) => Diff(repository, context, staged, head, output, paths, nul);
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

    private static int Diff(Repository repository, ShellContext context, bool staged, bool head, DiffOutput output, string[] paths, bool nul)
    {
        var inside = InsideWorkTree(repository, context);
        if (!inside && !staged) return Fatal(context, "this operation must be run in a work tree");
        if (head && repository.Info.IsHeadUnborn) return Fatal(context, "bad revision 'HEAD'");
        var filters = ResolveFilters(inside ? repository.Info.WorkingDirectory : context.WorkingDirectory, context, paths);
        if (filters is null) return 128;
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
        if (output is DiffOutput.Names or DiffOutput.NameStatus)
        {
            // A name-only query should not materialize any hunks or blob text.
            using var changes = staged || head
                ? repository.Diff.Compare<TreeChanges>(repository.Head.Tip?.Tree, targets, pathspec, exact, options)
                : repository.Diff.Compare<TreeChanges>(pathspec, false, null, options);
            RepositoryStatus? status = null;
            var separator = nul ? "\0" : "\t";
            foreach (var change in changes.OrderBy(c => c.Path, StringComparer.Ordinal))
            {
                context.Token.ThrowIfCancellationRequested();
                if (output == DiffOutput.NameStatus)
                {
                    if (change.Status == ChangeKind.Renamed)
                    {
                        var score = 100;
                        if (change.OldOid != change.Oid)
                        {
                            status ??= repository.RetrieveStatus(new StatusOptions { Show = StatusShowOption.IndexOnly, IncludeIgnored = false });
                            score = status[change.Path]?.HeadToIndexRenameDetails?.Similarity ?? 100;
                        }
                        var oldPath = nul ? change.OldPath : QuotePath(change.OldPath, quote);
                        context.Write($"R{score:000}{separator}{oldPath}{separator}");
                    }
                    else
                    {
                        var code = change.Status switch
                        {
                            ChangeKind.Added => 'A',
                            ChangeKind.Deleted => 'D',
                            ChangeKind.TypeChanged => 'T',
                            ChangeKind.Conflicted => 'U',
                            _ => 'M',
                        };
                        context.Write($"{code}{separator}");
                    }
                }
                context.Write(nul ? change.Path + "\0" : QuotePath(change.Path, quote) + "\n");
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
        if (output == DiffOutput.NumStat)
        {
            foreach (var change in patch.OrderBy(c => c.Path, StringComparer.Ordinal))
            {
                context.Token.ThrowIfCancellationRequested();
                context.Write(change.IsBinaryComparison ? "-\t-\t" : $"{change.LinesAdded}\t{change.LinesDeleted}\t");
                if (change.Status == ChangeKind.Renamed)
                {
                    context.Write(nul ? $"\0{change.OldPath}\0{change.Path}\0" : RenameLabel(change.OldPath, change.Path, quote) + "\n");
                }
                else
                {
                    context.Write(nul ? change.Path + "\0" : QuotePath(change.Path, quote) + "\n");
                }
            }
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

    private static string RenameLabel(string oldPath, string newPath, bool quote)
    {
        var oldName = QuotePath(oldPath, quote);
        var newName = QuotePath(newPath, quote);
        if (oldName != oldPath || newName != newPath) return $"{oldName} => {newName}";
        var common = Math.Min(oldPath.Length, newPath.Length);
        var prefix = 0;
        for (var i = 0; i < common && oldPath[i] == newPath[i]; i++)
        {
            if (oldPath[i] == '/') prefix = i + 1;
        }
        var suffix = 0;
        for (var i = 1; i <= common - prefix && oldPath[^i] == newPath[^i]; i++)
        {
            if (oldPath[^i] == '/') suffix = i;
        }
        if (prefix == 0 && suffix == 0) return $"{oldPath} => {newPath}";
        return $"{oldPath[..prefix]}{{{oldPath[prefix..^suffix]} => {newPath[prefix..^suffix]}}}{newPath[^suffix..]}";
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
            var name = change.Status == ChangeKind.Renamed ? RenameLabel(change.OldPath, change.Path, quote) : QuotePath(change.Path, quote);
            return (Name: name, Change: change);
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
