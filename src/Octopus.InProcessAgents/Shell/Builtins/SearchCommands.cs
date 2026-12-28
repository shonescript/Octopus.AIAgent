using System.Globalization;

namespace Octopus.FreeHand.Shell;

internal static partial class SearchCommands
{
    internal static ShellCommand? TryPlan(string[] args) => args[0] switch
    {
        "find" => PlanFind(args),
        "rg" => PlanRipgrep(args),
        _ => null,
    };

    private static bool TryNumber(string value, out int number) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number);

    private readonly record struct Entry(string Path, string Display, FileAttributes Attributes, int Depth)
    {
        internal bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;
        internal bool IsLink => (Attributes & FileAttributes.ReparsePoint) != 0;
        internal string Name => System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(Display));
    }

    // Visit the starting point too. A heap stack avoids recursion limits on deep trees.
    private static void Walk(ShellContext context, string root, string display, int maxDepth, char separator,
        Func<Entry, bool> visit, Action<string, Exception> reportError)
    {
        var path = context.ResolvePath(root);
        var pending = new List<Entry>();
        try
        {
            pending.Add(new(path, display, File.GetAttributes(path), 0));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            reportError(display, error);
            return;
        }

        while (pending.Count > 0)
        {
            context.Token.ThrowIfCancellationRequested();
            var entry = pending[^1];
            pending.RemoveAt(pending.Count - 1);
            try
            {
                if (!visit(entry) || !entry.IsDirectory || entry.Depth >= maxDepth) continue;
                var prefix = entry.Display;
                if (prefix.Length != 0 && !Path.EndsInDirectorySeparator(prefix)) prefix += separator;
                var start = pending.Count;
                foreach (var child in new DirectoryInfo(entry.Path).EnumerateFileSystemInfos())
                {
                    context.Token.ThrowIfCancellationRequested();
                    pending.Add(new(child.FullName, prefix + child.Name, child.Attributes, entry.Depth + 1));
                }
                pending.Reverse(start, pending.Count - start);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                reportError(entry.Display, error);
            }
        }
    }
}
