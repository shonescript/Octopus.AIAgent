using LibGit2Sharp;

namespace Octopus.FreeHand.Shell;

internal static partial class GitCommands
{
    private static void WritePorcelainV2(Repository repository, ShellContext context, List<StatusRow> rows, bool branch, bool nul, bool quote)
    {
        var end = nul ? "\0" : "\n";
        var head = repository.Head;
        if (branch)
        {
            context.Write($"# branch.oid {head.Tip?.Sha ?? "(initial)"}{end}");
            context.Write($"# branch.head {(repository.Info.IsHeadDetached ? "(detached)" : head.FriendlyName)}{end}");
            if (!repository.Info.IsHeadDetached && head.TrackedBranch is { } upstream)
            {
                context.Write($"# branch.upstream {upstream.FriendlyName}{end}");
                var tracking = head.TrackingDetails;
                if (tracking.AheadBy is { } ahead && tracking.BehindBy is { } behind)
                {
                    context.Write($"# branch.ab +{ahead} -{behind}{end}");
                }
            }
        }

        var relative = !nul && repository.Config.GetValueOrDefault("status.relativepaths", true);
        string Format(string path)
        {
            if (relative) path = SlashPath(Path.GetRelativePath(context.WorkingDirectory, Path.Combine(repository.Info.WorkingDirectory, path)));
            return nul ? path : QuotePath(path, quote);
        }
        var zero = ObjectId.Zero.Sha;
        var checkMode = repository.Config.GetValueOrDefault("core.filemode", true);
        Dictionary<string, Mode>? worktreeModes = null;
        foreach (var row in rows)
        {
            context.Token.ThrowIfCancellationRequested();
            var path = Format(row.Path);
            if (row.Code == "??")
            {
                context.Write($"? {path}{end}");
                continue;
            }
            if (row.Conflict)
            {
                var conflict = repository.Index.Conflicts[row.Path];
                var ancestor = conflict.Ancestor;
                var ours = conflict.Ours;
                var theirs = conflict.Theirs;
                var worktree = File.Exists(Path.Combine(repository.Info.WorkingDirectory, row.Path))
                    ? (ours ?? theirs ?? ancestor).Mode : Mode.Nonexistent;
                context.Write($"u {row.Code} N... {GitMode(ancestor?.Mode)} {GitMode(ours?.Mode)} {GitMode(theirs?.Mode)} {GitMode(worktree)} ");
                context.Write($"{ancestor?.Id.Sha ?? zero} {ours?.Id.Sha ?? zero} {theirs?.Id.Sha ?? zero} {path}{end}");
                continue;
            }

            // A worktree-only change uses the index object for both recorded versions. Avoid opening the tree for it.
            var entry = repository.Index[row.Path];
            var indexMode = entry?.Mode ?? Mode.Nonexistent;
            var indexId = entry?.Id.Sha ?? zero;
            var headMode = indexMode;
            var headId = indexId;
            if (row.Code[0] != ' ')
            {
                var old = head.Tip?[row.PreviousPath ?? row.Path];
                headMode = old?.Mode ?? Mode.Nonexistent;
                headId = old?.Target.Id.Sha ?? zero;
            }
            var worktreeMode = row.Code[1] == 'D' ? Mode.Nonexistent : indexMode;
            if (row.Code[1] == 'T' || (row.Code[1] == 'M' && checkMode))
            {
                if (worktreeModes is null)
                {
                    using var changes = repository.Diff.Compare<TreeChanges>();
                    worktreeModes = changes.ToDictionary(c => c.Path, c => c.Mode, StringComparer.Ordinal);
                }
                worktreeMode = worktreeModes.GetValueOrDefault(row.Path, worktreeMode);
            }
            var kind = row.PreviousPath is null ? 1 : 2;
            var code = row.Code.Replace(' ', '.');
            var sub = indexMode == Mode.GitLink || headMode == Mode.GitLink ? SubmoduleCode(repository, row.Path) : "N...";
            context.Write($"{kind} {code} {sub} {GitMode(headMode)} {GitMode(indexMode)} {GitMode(worktreeMode)} {headId} {indexId} ");
            if (row.PreviousPath is { } previous)
            {
                context.Write($"R{row.Similarity} {path}{(nul ? "\0" : "\t")}{Format(previous)}{end}");
            }
            else
            {
                context.Write(path + end);
            }
        }
    }

    private static string SubmoduleCode(Repository repository, string path)
    {
        var status = repository.Submodules.FirstOrDefault(submodule => submodule.Path == path)?.RetrieveStatus() ?? SubmoduleStatus.Unmodified;
        var commit = status.HasFlag(SubmoduleStatus.WorkDirModified) ? 'C' : '.';
        var modified = (status & (SubmoduleStatus.WorkDirFilesIndexDirty | SubmoduleStatus.WorkDirFilesModified)) != 0 ? 'M' : '.';
        var untracked = status.HasFlag(SubmoduleStatus.WorkDirFilesUntracked) ? 'U' : '.';
        return $"S{commit}{modified}{untracked}";
    }

    private static string GitMode(Mode? mode) => mode switch
    {
        Mode.NonExecutableFile or Mode.NonExecutableGroupWritableFile => "100644",
        Mode.ExecutableFile => "100755",
        Mode.SymbolicLink => "120000",
        Mode.GitLink => "160000",
        Mode.Directory => "040000",
        _ => "000000",
    };
}
