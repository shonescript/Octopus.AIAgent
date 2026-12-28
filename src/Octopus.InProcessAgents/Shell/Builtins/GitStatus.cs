using LibGit2Sharp;

namespace Octopus.FreeHand.Shell;

internal static partial class GitCommands
{
    private sealed record StatusRow(string Code, string Path, string? PreviousPath, bool Conflict, int Similarity = 0);

    private enum StatusFormat { Long, Short, Porcelain, PorcelainV2 }

    private static GitCommand? PlanStatus(ReadOnlySpan<string> args, string directory)
    {
        if (!ParsePaths(ref args, directory, out var paths)) return null;
        var format = StatusFormat.Long;
        var branch = false;
        var nul = false;
        var options = new StatusOptions { IncludeIgnored = false, RecurseUntrackedDirs = false, IncludeUntracked = true };
        foreach (var arg in args)
        {
            switch (arg)
            {
                case "-s" or "--short": format = StatusFormat.Short; break;
                case "--porcelain" or "--porcelain=v1" or "--porcelain=1":
                    format = StatusFormat.Porcelain;
                    break;
                case "--porcelain=v2" or "--porcelain=2": format = StatusFormat.PorcelainV2; break;
                case "-b" or "--branch": branch = true; break;
                case "-sb" or "-bs":
                    format = StatusFormat.Short;
                    branch = true;
                    break;
                case "-z": nul = true; break;
                case "-uno" or "--untracked-files=no": options.IncludeUntracked = false; break;
                case "-u" or "-uall" or "--untracked-files" or "--untracked-files=all":
                    options.IncludeUntracked = true;
                    options.RecurseUntrackedDirs = true;
                    break;
                case "-unormal" or "--untracked-files=normal":
                    options.IncludeUntracked = true;
                    options.RecurseUntrackedDirs = false;
                    break;
                default: return null;
            }
        }
        // The last explicit format wins. NUL output independently requests root-relative paths.
        var compact = nul || format != StatusFormat.Long;
        return (repository, context) =>
        {
            if (!InsideWorkTree(repository, context)) return Fatal(context, "this operation must be run in a work tree");
            if (paths.Length > 0)
            {
                var filters = ResolveFilters(repository.Info.WorkingDirectory, context, paths);
                if (filters is null) return 128;
                options.PathSpec = filters.Count == 0 ? null : [.. filters];
            }
            var status = repository.RetrieveStatus(options);
            var rows = new List<StatusRow>();
            foreach (var entry in status)
            {
                context.Token.ThrowIfCancellationRequested();
                var conflict = entry.State.HasFlag(FileStatus.Conflicted);
                // A staged removal followed by a new file at the same path has two independent rows in Git.
                if (!conflict && entry.State.HasFlag(FileStatus.NewInWorkdir)) rows.Add(new("??", entry.FilePath, null, false));
                var code = conflict ? ConflictCode(repository.Index.Conflicts[entry.FilePath]) : StatusCode(entry.State);
                if (code == "  ") continue;
                var rename = entry.HeadToIndexRenameDetails;
                rows.Add(new(code, entry.FilePath, rename?.OldFilePath, conflict, rename?.Similarity ?? 0));
            }
            // libgit2 can interleave untracked and tracked paths, and can sort case-insensitively.
            rows.Sort(static (x, y) =>
            {
                var group = (x.Code == "??").CompareTo(y.Code == "??");
                return group == 0 ? string.CompareOrdinal(x.Path, y.Path) : group;
            });
            var quote = repository.Config.GetValueOrDefault("core.quotepath", true);
            if (format == StatusFormat.PorcelainV2)
            {
                WritePorcelainV2(repository, context, rows, branch, nul, quote);
                return 0;
            }
            var relative = !nul && format != StatusFormat.Porcelain && repository.Config.GetValueOrDefault("status.relativepaths", true);
            var root = repository.Info.WorkingDirectory;
            string FormatPath(string path)
            {
                if (relative) path = SlashPath(Path.GetRelativePath(context.WorkingDirectory, Path.Combine(root, path)));
                return nul ? path : QuotePath(path, quote, compact);
            }

            if (compact)
            {
                var end = nul ? "\0" : "\n";
                if (branch) WriteBranch(repository, context, true, end);
                foreach (var row in rows)
                {
                    context.Token.ThrowIfCancellationRequested();
                    var path = FormatPath(row.Path);
                    if (row.PreviousPath is { } old) path = nul ? path + end + old : FormatPath(old) + " -> " + path;
                    context.Write($"{row.Code} {path}{end}");
                }
            }
            else
            {
                WriteBranch(repository, context, false, "\n");
                WriteLongStatus(context, rows, FormatPath, repository.Info.IsHeadUnborn, options.IncludeUntracked);
            }
            return 0;
        };
    }

    private static string StatusCode(FileStatus state)
    {
        var index = state.HasFlag(FileStatus.NewInIndex) ? 'A'
            : state.HasFlag(FileStatus.DeletedFromIndex) ? 'D'
            : state.HasFlag(FileStatus.RenamedInIndex) ? 'R'
            : state.HasFlag(FileStatus.TypeChangeInIndex) ? 'T'
            : state.HasFlag(FileStatus.ModifiedInIndex) ? 'M'
            : ' ';
        var worktree = state.HasFlag(FileStatus.DeletedFromWorkdir) ? 'D'
            : state.HasFlag(FileStatus.TypeChangeInWorkdir) ? 'T'
            : state.HasFlag(FileStatus.ModifiedInWorkdir) ? 'M'
            : ' ';
        return $"{index}{worktree}";
    }

    private static string ConflictCode(Conflict conflict) => (conflict.Ancestor, conflict.Ours, conflict.Theirs) switch
    {
        (null, null, _) => "UA",
        (null, _, null) => "AU",
        (null, _, _) => "AA",
        (_, null, null) => "DD",
        (_, null, _) => "DU",
        (_, _, null) => "UD",
        _ => "UU",
    };

    private static void WriteBranch(Repository repository, ShellContext context, bool compact, string end)
    {
        var head = repository.Head;
        if (repository.Info.IsHeadDetached)
        {
            var detached = compact ? "## HEAD (no branch)"
                : "HEAD detached at " + Abbreviate(repository, head.Tip.Id, AbbreviationLength(repository));
            context.Write(detached + end);
            return;
        }
        if (repository.Info.IsHeadUnborn)
        {
            context.Write(compact ? $"## No commits yet on {head.FriendlyName}{end}" : $"On branch {head.FriendlyName}\n\nNo commits yet\n\n");
            return;
        }
        context.Write((compact ? "## " : "On branch ") + head.FriendlyName);
        if (head.TrackedBranch is not { } upstream)
        {
            context.Write(end);
            return;
        }
        var details = head.TrackingDetails;
        var ahead = details.AheadBy.GetValueOrDefault();
        var behind = details.BehindBy.GetValueOrDefault();
        if (compact)
        {
            context.Write("..." + upstream.FriendlyName);
            if (ahead > 0 || behind > 0)
            {
                var parts = new List<string>();
                if (ahead > 0) parts.Add($"ahead {ahead}");
                if (behind > 0) parts.Add($"behind {behind}");
                context.Write($" [{string.Join(", ", parts)}]");
            }
            context.Write(end);
            return;
        }
        var name = upstream.FriendlyName;
        context.WriteLine("");
        if (ahead > 0 && behind > 0)
        {
            context.WriteLine($"Your branch and '{name}' have diverged,");
            context.WriteLine($"and have {ahead} and {behind} different commits each, respectively.");
            context.WriteLine("  (use \"git pull\" to merge the remote branch into yours)");
        }
        else if (ahead > 0)
        {
            context.WriteLine($"Your branch is ahead of '{name}' by {ahead} commit{(ahead == 1 ? "" : "s")}.");
            context.WriteLine("  (use \"git push\" to publish your local commits)");
        }
        else if (behind > 0)
        {
            context.WriteLine($"Your branch is behind '{name}' by {behind} commit{(behind == 1 ? "" : "s")}, and can be fast-forwarded.");
            context.WriteLine("  (use \"git pull\" to update your local branch)");
        }
        else
        {
            context.WriteLine($"Your branch is up to date with '{name}'.");
        }
        context.WriteLine("");
    }

    private static void WriteLongStatus(ShellContext context, List<StatusRow> rows, Func<string, string> formatPath, bool unborn, bool untracked)
    {
        var staged = rows.FindAll(r => !r.Conflict && r.Code[0] is not (' ' or '?'));
        var conflicts = rows.FindAll(r => r.Conflict);
        var modified = rows.FindAll(r => !r.Conflict && r.Code[1] is not (' ' or '?'));
        var fresh = rows.FindAll(r => r.Code == "??");
        if (staged.Count != 0)
        {
            context.WriteLine("Changes to be committed:");
            context.WriteLine(unborn ? "  (use \"git rm --cached <file>...\" to unstage)" : "  (use \"git restore --staged <file>...\" to unstage)");
            WriteChanges(staged, 0);
        }
        if (conflicts.Count != 0)
        {
            context.WriteLine("Unmerged paths:");
            context.WriteLine("  (use \"git restore --staged <file>...\" to unstage)");
            context.WriteLine("  (use \"git add <file>...\" to mark resolution)");
            foreach (var row in conflicts)
            {
                var label = row.Code switch
                {
                    "AA" => "both added:",
                    "DD" => "both deleted:",
                    "AU" => "added by us:",
                    "UA" => "added by them:",
                    "DU" => "deleted by us:",
                    "UD" => "deleted by them:",
                    _ => "both modified:",
                };
                context.WriteLine($"\t{label,-17}{formatPath(row.Path)}");
            }
            context.WriteLine("");
        }
        if (modified.Count != 0)
        {
            context.WriteLine("Changes not staged for commit:");
            var command = modified.Exists(row => row.Code[1] == 'D') ? "add/rm" : "add";
            context.WriteLine($"  (use \"git {command} <file>...\" to update what will be committed)");
            context.WriteLine("  (use \"git restore <file>...\" to discard changes in working directory)");
            WriteChanges(modified, 1);
        }
        if (fresh.Count != 0)
        {
            context.WriteLine("Untracked files:");
            context.WriteLine("  (use \"git add <file>...\" to include in what will be committed)");
            foreach (var row in fresh) context.WriteLine("\t" + formatPath(row.Path));
            context.WriteLine("");
        }
        if (staged.Count != 0) return;
        if (modified.Count != 0 || conflicts.Count != 0) context.WriteLine("no changes added to commit (use \"git add\" and/or \"git commit -a\")");
        else if (fresh.Count != 0) context.WriteLine("nothing added to commit but untracked files present (use \"git add\" to track)");
        else if (!untracked) context.WriteLine("nothing to commit (use -u to show untracked files)");
        else if (unborn) context.WriteLine("nothing to commit (create/copy files and use \"git add\" to track)");
        else context.WriteLine("nothing to commit, working tree clean");

        void WriteChanges(List<StatusRow> changes, int column)
        {
            foreach (var row in changes)
            {
                context.Token.ThrowIfCancellationRequested();
                var label = row.Code[column] switch
                {
                    'A' => "new file:",
                    'D' => "deleted:",
                    'R' => "renamed:",
                    'T' => "typechange:",
                    _ => "modified:",
                };
                var path = formatPath(row.Path);
                if (column == 0 && row.PreviousPath is { } previous) path = formatPath(previous) + " -> " + path;
                context.WriteLine($"\t{label,-12}{path}");
            }
            context.WriteLine("");
        }
    }
}
