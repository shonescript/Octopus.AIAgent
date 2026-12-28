namespace Octopus.InProcessAgents;

internal static class OfficeFiles
{
    // Serialize publication of edits across sessions. A second edit must copy the first edit's committed version.
    private static readonly SemaphoreSlim Writes = new(1, 1);

    internal static string Resolve(string directory, string file)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        if (!Path.IsPathFullyQualified(directory) || file.StartsWith(@"\\", StringComparison.Ordinal)
            || file.StartsWith("//", StringComparison.Ordinal) || file.AsSpan(Path.GetPathRoot(file)?.Length ?? 0).Contains(':'))
        {
            throw new UnauthorizedAccessException();
        }
        var root = Path.GetFullPath(directory);
        var path = Path.GetFullPath(file, root);
        var relative = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(relative) || relative is "." or ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException();
        }
        var parent = Path.GetDirectoryName(path);
        while (parent is not null)
        {
            if ((File.GetAttributes(parent) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            {
                throw new UnauthorizedAccessException();
            }
            if (Path.GetRelativePath(root, parent) == ".") break;
            parent = Path.GetDirectoryName(parent);
        }
        var target = new FileInfo(path);
        if (target.LinkTarget is not null || Directory.Exists(path)
            || (target.Exists && (target.Attributes & (FileAttributes.Device | FileAttributes.ReparsePoint)) != 0))
        {
            throw new UnauthorizedAccessException();
        }
        return path;
    }

    internal static OfficeResult Export(string directory, string output, Func<string, OfficeResult> save, CancellationToken token) =>
        Publish(directory, Resolve(directory, output), false, save, token);

    internal static OfficeResult Publish(string directory, string path, bool overwrite, Func<string, OfficeResult> save, CancellationToken token)
    {
        Writes.Wait(token);
        try
        {
            var target = new FileInfo(Resolve(directory, path));
            var exists = target.Exists;
            if (exists && !overwrite) throw new ArgumentException("The output file already exists. Choose a new file name.");
            var modified = target.LastWriteTimeUtc;
            var length = exists ? target.Length : 0;
            var temp = Path.Combine(target.DirectoryName ?? throw new UnauthorizedAccessException(), $".office-{Guid.NewGuid():N}{target.Extension}");
            try
            {
                var result = save(temp);
                token.ThrowIfCancellationRequested();
                if (exists)
                {
                    var current = new FileInfo(Resolve(directory, path));
                    if (!current.Exists || current.LastWriteTimeUtc != modified || current.Length != length)
                    {
                        throw new InvalidOperationException("The document changed during the operation. No edits were applied.");
                    }
                    File.Replace(temp, path, null);
                }
                else
                {
                    File.Move(temp, path);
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
