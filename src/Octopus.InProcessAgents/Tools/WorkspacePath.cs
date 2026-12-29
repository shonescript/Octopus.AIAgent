namespace Octopus.InProcessAgents;

internal static class WorkspacePath
{
    // Across sessions, each edit must read the last published version before it starts making changes.
    private static readonly SemaphoreSlim Writes = new(1, 1);

    internal static string Resolve(string directory, string path, bool allowDirectory = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(directory) || path is ['/' or '\\', '/' or '\\', ..]
            || (Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path)) || (!allowDirectory && Path.EndsInDirectorySeparator(path))
            || path.AsSpan(Path.GetPathRoot(path)?.Length ?? 0).Contains(':'))
        {
            throw new UnauthorizedAccessException();
        }
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var relative = Path.GetRelativePath(root, Path.TrimEndingDirectorySeparator(Path.GetFullPath(path, root)));
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException();
        }

        // Walk from the root so a link is rejected before probing any of its children.
        var full = root;
        foreach (var part in relative.Split(Path.DirectorySeparatorChar))
        {
            if ((File.GetAttributes(full) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            {
                throw new UnauthorizedAccessException();
            }
            if (part == ".") return allowDirectory ? root : throw new UnauthorizedAccessException();
            full = Path.Join(full, part);
        }
        FileSystemInfo target = Directory.Exists(full) ? new DirectoryInfo(full) : new FileInfo(full);
        if (target.LinkTarget is not null || (!allowDirectory && target is DirectoryInfo)
            || (target.Exists && (target.Attributes & (FileAttributes.Device | FileAttributes.ReparsePoint)) != 0))
        {
            throw new UnauthorizedAccessException();
        }
        return full;
    }

    internal static T Publish<T>(string directory, string path, bool overwrite, Func<string, T> save, CancellationToken token)
    {
        Writes.Wait(token);
        try
        {
            var target = new FileInfo(Resolve(directory, path));
            var exists = target.Exists;
            if (exists && !overwrite) throw new ArgumentException("The output file already exists. Choose a new file name.");
            var modified = target.LastWriteTimeUtc;
            var length = exists ? target.Length : 0;
            var parent = target.DirectoryName ?? throw new UnauthorizedAccessException();
            var temp = Path.Combine(parent, $".octopus-{Guid.NewGuid():N}{target.Extension}");
            try
            {
                var result = save(temp);
                token.ThrowIfCancellationRequested();
                var current = new FileInfo(Resolve(directory, path));
                if (exists)
                {
                    if (!current.Exists || current.LastWriteTimeUtc != modified || current.Length != length)
                    {
                        throw new InvalidOperationException("The file changed during the operation. No edits were applied.");
                    }
                    File.Replace(temp, target.FullName, null);
                }
                else
                {
                    File.Move(temp, target.FullName);
                }
                return result;
            }
            finally
            {
                File.Delete(temp);
            }
        }
        finally
        {
            Writes.Release();
        }
    }
}
