using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using LibGit2Sharp;

namespace Octopus.FreeHand.Shell;

internal static partial class SearchCommands
{
    private static readonly SearchValues<char> RegexSyntax = SearchValues.Create(@"^$\.*+?{}[]()|");

    private sealed class RipgrepOptions
    {
        internal bool Files { get; set; }
        internal bool List { get; set; }
        internal bool Count { get; set; }
        internal bool Numbers { get; set; }
        internal bool Fixed { get; set; }
        internal bool IgnoreCase { get; set; }
        internal bool NoIgnore { get; set; }
        internal bool Hidden { get; set; }
        internal bool? WithFilename { get; set; }
        internal int MaxCount { get; set; } = int.MaxValue;
        internal List<string> Roots { get; } = [];
        internal List<string> Globs { get; } = [];
    }

    private static ShellCommand? PlanRipgrep(string[] args)
    {
        var options = new RipgrepOptions();
        var positional = false;
        string? expression = null;
        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (positional || !arg.StartsWith('-'))
            {
                if (arg is "" or "-") return null;
                options.Roots.Add(arg);
                continue;
            }
            switch (arg)
            {
                case "--": positional = true; break;
                case "--files": options.Files = true; break;
                case "--hidden": options.Hidden = true; break;
                case "--no-ignore": options.NoIgnore = true; break;
                case "--files-with-matches": options.List = true; break;
                case "--count": options.Count = true; break;
                case "--line-number": options.Numbers = true; break;
                case "--fixed-strings": options.Fixed = true; break;
                case "--ignore-case": options.IgnoreCase = true; break;
                case "--with-filename": options.WithFilename = true; break;
                case "--no-filename": options.WithFilename = false; break;
                case "--no-heading" or "--color=never": break;
                case "-e" or "--regexp" when i + 1 < args.Length && expression is null:
                    expression = args[++i];
                    break;
                case "-m" or "--max-count" when i + 1 < args.Length && TryNumber(args[i + 1], out var limit):
                    options.MaxCount = limit;
                    i++;
                    break;
                case "-g" or "--glob" when i + 1 < args.Length:
                    options.Globs.Add(args[++i]);
                    break;
                default:
                    if (arg.StartsWith("--glob=", StringComparison.Ordinal) || arg.StartsWith("-g", StringComparison.Ordinal))
                    {
                        options.Globs.Add(arg.StartsWith("-g", StringComparison.Ordinal) ? arg[2..] : arg[7..]);
                        break;
                    }
                    if (arg.Length < 2) return null;
                    foreach (var flag in arg.AsSpan(1))
                    {
                        switch (flag)
                        {
                            case 'n': options.Numbers = true; break;
                            case 'F': options.Fixed = true; break;
                            case 'i': options.IgnoreCase = true; break;
                            case 'l': options.List = true; break;
                            case 'c': options.Count = true; break;
                            case 'H': options.WithFilename = true; break;
                            case 'I': options.WithFilename = false; break;
                            default: return null;
                        }
                    }
                    break;
            }
        }
        if (options.Globs.Exists(static glob => glob is "" or "!" || glob.AsSpan().IndexOfAny("[]{}\\") >= 0)) return null;
        if (options.Files)
        {
            if (expression is not null || options.List || options.Count) return null;
        }
        else
        {
            if (expression is null && options.Roots.Count > 0)
            {
                expression = options.Roots[0];
                options.Roots.RemoveAt(0);
            }
            // Without a path ripgrep may read stdin, which is a closed pipe in FreeHand.
            if (expression is null || options.Roots.Count == 0 || (options.List && options.Count)) return null;
            options.Fixed |= !expression.AsSpan().ContainsAny(RegexSyntax);
            if (!options.Fixed && (expression.Length > 512 || expression.Contains("(?", StringComparison.Ordinal)
                || expression.AsSpan().IndexOfAny('{', '}') >= 0 || expression.Contains("[:", StringComparison.Ordinal)))
            {
                return null;
            }
        }

        if (options.Roots.Exists(static path => !ShellContext.SupportsPath(path))) return null;
        if (!options.NoIgnore && !GitCommands.IsAvailable) return null;
        return context => Ripgrep(context, options, expression);
    }

    private static int Ripgrep(ShellContext context, RipgrepOptions options, string? pattern)
    {
        var matched = false;
        var failed = false;
        try
        {
            var regex = options.Fixed || pattern is null ? null : new Regex(pattern,
                RegexOptions.NonBacktracking | RegexOptions.CultureInvariant | (options.IgnoreCase ? RegexOptions.IgnoreCase : 0),
                TimeSpan.FromSeconds(1));
            var buffer = pattern is null ? [] : new char[8192];
            var defaultRoot = options.Roots.Count == 0;
            foreach (var root in defaultRoot ? ["."] : options.Roots)
            {
                using var filter = new SearchFilter(context.WorkingDirectory, options);
                Walk(context, root, defaultRoot ? "" : root, int.MaxValue, Path.DirectorySeparatorChar, Visit, ReportError);

                bool Visit(Entry entry)
                {
                    if (entry.Depth > 0 && (entry.IsLink || !filter.Include(entry))) return false;
                    if (entry.IsDirectory)
                    {
                        filter.Enter(entry);
                        return true;
                    }
                    if (pattern is null)
                    {
                        context.WriteLine(entry.Display);
                        matched = true;
                    }
                    else if (options.MaxCount > 0)
                    {
                        var prefix = options.WithFilename ?? (entry.Depth != 0 || options.Roots.Count > 1);
                        matched |= SearchFile(context, entry, prefix, options, pattern, regex, buffer);
                    }
                    return false;
                }
            }
            return failed ? 2 : matched ? 0 : 1;
        }
        catch (Exception error) when (error is LibGit2SharpException or RegexMatchTimeoutException or RegexParseException or NotSupportedException)
        {
            context.WriteLine("rg: " + error.Message);
            return 2;
        }

        void ReportError(string display, Exception error)
        {
            failed = true;
            context.WriteLine($"rg: {display}: {error.Message}");
        }
    }

    private static bool SearchFile(ShellContext context, Entry entry, bool prefix, RipgrepOptions options,
        string pattern, Regex? regex, char[] buffer)
    {
        using var stream = File.Open(entry.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var comparison = options.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var lineNumber = 0;
        var count = 0;
        var carry = 0;
        var offset = 0L;
        var binary = -1L;
        while (count < options.MaxCount)
        {
            context.Token.ThrowIfCancellationRequested();
            // Split only on LF. The preceding CR is part of the match and output.
            // Bound a single unterminated line so reading a large generated file can't exhaust the desktop heap.
            if (carry == buffer.Length)
            {
                if (carry >= 8 * 1024 * 1024) throw new IOException("Search line exceeds 8 Mi characters.");
                Array.Resize(ref buffer, carry * 2);
            }
            var length = reader.Read(buffer.AsSpan(carry));
            var chunk = buffer.AsSpan(0, length + carry);
            if (binary < 0 && chunk[carry..].IndexOf('\0') is >= 0 and var nul)
            {
                if (entry.Depth != 0) break;
                binary = offset + Encoding.UTF8.GetByteCount(chunk[..(carry + nul)]);
            }
            while (count < options.MaxCount && !chunk.IsEmpty)
            {
                var end = chunk.IndexOf('\n');
                if (end < 0 && length > 0) break;
                var line = end < 0 ? chunk : chunk[..end];
                chunk = end < 0 ? [] : chunk[(end + 1)..];
                lineNumber++;
                if (!(regex?.IsMatch(line) ?? line.Contains(pattern, comparison))) continue;
                count++;
                if (options.List)
                {
                    context.WriteLine(entry.Display);
                    return true;
                }
                if (options.Count) continue;
                if (prefix) context.Write(entry.Display + ":");
                if (binary >= 0)
                {
                    context.WriteLine($"{(prefix ? " " : "")}binary file matches (found \"\\0\" byte around offset {binary})");
                    return true;
                }
                if (options.Numbers) context.Write($"{lineNumber}:");
                context.Write(line);
                context.Write("\n");
            }
            if (length == 0) break;
            if (entry.Depth == 0 && binary < 0) offset += Encoding.UTF8.GetByteCount(buffer.AsSpan(0, length + carry - chunk.Length));
            carry = chunk.Length;
            chunk.CopyTo(buffer);
        }
        if (options.Count && count > 0) context.WriteLine(prefix ? $"{entry.Display}:{count}" : count.ToString());
        return count > 0;
    }
}
