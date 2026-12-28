using System.Globalization;
using System.IO.Enumeration;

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

    private static ShellCommand? PlanFind(string[] args)
    {
        var index = 1;
        var roots = new List<string>();
        while (index < args.Length && !args[index].StartsWith('-'))
        {
            if (args[index] is "" or "!" or "(" or ")" || !ShellContext.SupportsPath(args[index])) return null;
            roots.Add(args[index++]);
        }
        if (roots.Count == 0) roots.Add(".");

        var minDepth = 0;
        var maxDepth = int.MaxValue;
        string? type = null;
        string? pattern = null;
        var ignoreCase = false;
        while (index < args.Length)
        {
            var option = args[index++];
            if (option == "-print" && index == args.Length) break;
            if (index == args.Length) return null;
            var value = args[index++];
            switch (option)
            {
                case "-type" when type is null && value is "d" or "f" or "l":
                    type = value;
                    break;
                case "-name" or "-iname" when pattern is null && value.AsSpan().IndexOfAny("[]/\\") < 0:
                    pattern = value;
                    ignoreCase = option == "-iname";
                    break;
                case "-mindepth" when TryNumber(value, out minDepth):
                case "-maxdepth" when TryNumber(value, out maxDepth):
                    break;
                default:
                    return null;
            }
        }

        return context =>
        {
            var failed = false;
            foreach (var root in roots)
            {
                Walk(context, root, root, maxDepth, '/', Visit, ReportError);
            }
            return failed ? 1 : 0;

            bool Visit(Entry entry)
            {
                var kind = entry.IsLink ? "l" : entry.IsDirectory ? "d" : "f";
                if (entry.Depth >= minDepth && (type is null || type == kind)
                    && (pattern is null || FileSystemName.MatchesSimpleExpression(pattern, entry.Name, ignoreCase)))
                {
                    context.WriteLine(entry.Display);
                }
                return !entry.IsLink;
            }

            void ReportError(string display, Exception error)
            {
                failed = true;
                var reason = error switch
                {
                    FileNotFoundException or DirectoryNotFoundException => "No such file or directory",
                    UnauthorizedAccessException => "Permission denied",
                    _ => error.Message,
                };
                context.WriteLine($"find: ‘{display}’: {reason}");
            }
        };
    }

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
