using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using LibGit2Sharp;

namespace Octopus.FreeHand.Shell;

internal static partial class SearchCommands
{
    private static readonly SearchValues<char> RegexSyntax = SearchValues.Create(@"^$\.*+?{}[]()|");

    internal static bool IsLiteral(string expression) => !expression.AsSpan().ContainsAny(RegexSyntax);

    internal static bool SupportsRegex(string expression)
    {
        if (expression.Length > 512 || expression.Contains("(?", StringComparison.Ordinal)
            || expression.AsSpan().IndexOfAny('{', '}') >= 0 || expression.Contains("[:", StringComparison.Ordinal))
        {
            return false;
        }
        var inClass = false;
        for (var i = 0; i < expression.Length; i++)
        {
            var c = expression[i];
            if (c == '\\')
            {
                // Rust's short Unicode properties (\pL) and newline handling differ from .NET.
                if (++i == expression.Length) return false;
                var escaped = expression[i];
                if (char.IsAsciiLetterOrDigit(escaped) && !"atfrvbBwWdDsSAzxu".Contains(escaped)) return false;
                continue;
            }
            if (c == '[')
            {
                if (inClass) return false;
                inClass = true;
            }
            else if (c == ']')
            {
                inClass = false;
            }
            else if (inClass && c is '&' or '~' or '-' && i + 1 < expression.Length && expression[i + 1] == c)
            {
                // Ripgrep interprets &&, ~~ and -- inside a character class as set operations.
                return false;
            }
        }
        return !inClass;
    }

    private sealed class RipgrepOptions
    {
        internal bool Files { get; set; }
        internal bool List { get; set; }
        internal bool Count { get; set; }
        internal bool Numbers { get; set; }
        internal bool Invert { get; set; }
        internal bool WholeWord { get; set; }
        internal bool OnlyMatching { get; set; }
        internal bool Fixed { get; set; }
        internal bool IgnoreCase { get; set; }
        internal bool NoIgnore { get; set; }
        internal bool Hidden { get; set; }
        internal bool? WithFilename { get; set; }
        internal int MaxCount { get; set; } = int.MaxValue;
        internal int Before { get; set; }
        internal int After { get; set; }
        internal bool HasContext => Before != 0 || After != 0;
        internal HashSet<string> Extensions { get; } = new(StringComparer.Ordinal);
        internal List<string> Roots { get; } = [];
        internal List<string> Globs { get; } = [];
    }

    private static ShellCommand? PlanRipgrep(string[] args)
    {
        var options = new RipgrepOptions();
        var positional = false;
        int? before = null;
        int? after = null;
        var both = 0;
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
            var option = arg;
            if (arg.StartsWith("--", StringComparison.Ordinal) && arg.IndexOf('=') is > 0 and var equals)
            {
                option = arg[..equals];
                if (option is not ("--type" or "--context" or "--before-context" or "--after-context" or "--glob"))
                {
                    if (arg == "--color=never") continue;
                    return null;
                }
            }
            switch (option)
            {
                case "--": positional = true; break;
                case "--files": options.Files = true; break;
                case "--hidden": options.Hidden = true; break;
                case "--no-ignore": options.NoIgnore = true; break;
                case "--files-with-matches": options.List = true; break;
                case "--count": options.Count = true; break;
                case "--line-number": options.Numbers = true; break;
                case "--invert-match": options.Invert = true; break;
                case "--word-regexp": options.WholeWord = true; break;
                case "--only-matching": options.OnlyMatching = true; break;
                case "--fixed-strings": options.Fixed = true; break;
                case "--ignore-case": options.IgnoreCase = true; break;
                case "--with-filename": options.WithFilename = true; break;
                case "--no-filename": options.WithFilename = false; break;
                case "--no-heading": break;
                case "-e" or "--regexp" when i + 1 < args.Length && expression is null:
                    expression = args[++i];
                    break;
                case "-m" or "--max-count" when i + 1 < args.Length && TryNumber(args[i + 1], out var limit):
                    options.MaxCount = limit;
                    i++;
                    break;
                case "--type" or "--context" or "--before-context" or "--after-context" or "--glob":
                    var value = arg == option ? ++i < args.Length ? args[i] : null : arg[(option.Length + 1)..];
                    if (value is null || !SetOption(option, value)) return null;
                    break;
                default:
                    if (arg.Length < 2) return null;
                    for (var j = 1; j < arg.Length; j++)
                    {
                        var flag = arg[j];
                        if (flag is 'A' or 'B' or 'C' or 'g' or 't')
                        {
                            var parameter = j + 1 < arg.Length ? arg[(j + 1)..] : ++i < args.Length ? args[i] : null;
                            if (parameter is null || !SetOption("-" + flag, parameter)) return null;
                            break;
                        }
                        switch (flag)
                        {
                            case 'n': options.Numbers = true; break;
                            case 'F': options.Fixed = true; break;
                            case 'i': options.IgnoreCase = true; break;
                            case 'w': options.WholeWord = true; break;
                            case 'o': options.OnlyMatching = true; break;
                            case 'v': options.Invert = true; break;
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
        options.Before = before ?? both;
        options.After = after ?? both;
        if (options.Globs.Exists(static glob => glob is "" or "!" || glob.AsSpan().IndexOfAny("[]{}\\") >= 0)) return null;
        if (options.Files)
        {
            if (expression is not null || options.List || options.Count || options.OnlyMatching || options.HasContext
                || options.WholeWord || options.Invert)
            {
                return null;
            }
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
            if (options.HasContext && (options.MaxCount != int.MaxValue || options.List || options.Count)) return null;
            if (options.OnlyMatching && (options.Count || options.List || options.Invert || options.HasContext)) return null;
            options.Fixed |= IsLiteral(expression);
            if (!options.Fixed && !SupportsRegex(expression)) return null;
            if (options.WholeWord || options.OnlyMatching)
            {
                if (expression.Length is 0 or > 512) return null;
                // A full word boundary and ripgrep's half-boundary agree if both ends match word characters.
                if (options.WholeWord && expression.Split('|').Any(static part => part.Length == 0
                    || !WordCharacter(part[0]) || !WordCharacter(part[^1])))
                {
                    return null;
                }
                if (options.Fixed) expression = Regex.Escape(expression);
                if (options.WholeWord) expression = @"\b(?:" + expression + @")\b";
                options.Fixed = false;
            }
        }

        if (options.Roots.Exists(static path => !ShellContext.SupportsPath(path))) return null;
        if (!options.NoIgnore && !GitCommands.IsAvailable) return null;
        return context => Ripgrep(context, options, expression);

        static bool WordCharacter(char value) => char.IsLetterOrDigit(value) || value == '_';

        bool SetOption(string option, string value)
        {
            if (option is "-g" or "--glob")
            {
                options.Globs.Add(value);
                return true;
            }
            if (option is "-t" or "--type") return AddType(options.Extensions, value);
            if (!TryNumber(value, out var lines) || lines > 128) return false;
            if (option is "-B" or "--before-context") before = lines;
            else if (option is "-A" or "--after-context") after = lines;
            else both = lines;
            return true;
        }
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
            var output = new RipgrepOutput(context, options);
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
                        output.BeginFile(prefix ? entry.Display : null);
                        matched |= SearchFile(context, entry, output, options, pattern, regex, buffer);
                    }
                    return false;
                }
            }
            return failed ? 2 : matched ? 0 : 1;
        }
        catch (Exception error) when (error is LibGit2SharpException or RegexMatchTimeoutException or RegexParseException or NotSupportedException)
        {
            context.ErrorLine("rg: " + error.Message);
            return 2;
        }

        void ReportError(string display, Exception error)
        {
            failed = true;
            context.ErrorLine($"rg: {display}: {error.Message}");
        }
    }

    private static bool SearchFile(ShellContext context, Entry entry, RipgrepOutput output, RipgrepOptions options,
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
                if ((regex?.IsMatch(line) ?? line.Contains(pattern, comparison)) == options.Invert)
                {
                    if (options.HasContext && binary < 0) output.Miss(lineNumber, line);
                    continue;
                }
                count++;
                if (options.List)
                {
                    context.WriteLine(entry.Display);
                    return true;
                }
                if (options.Count) continue;
                if (binary >= 0)
                {
                    if (output.Filename is { } file) context.Write(file + ": ");
                    context.WriteLine($"binary file matches (found \"\\0\" byte around offset {binary})");
                    return true;
                }
                if (options.OnlyMatching && regex is not null)
                {
                    var previousEnd = -1;
                    foreach (var match in regex.EnumerateMatches(line))
                    {
                        // Ripgrep omits empty matches just after another match or at the physical end of input.
                        if (match.Length == 0 && (match.Index == previousEnd || (end < 0 && match.Index == line.Length))) continue;
                        output.Match(lineNumber, line.Slice(match.Index, match.Length));
                        previousEnd = match.Index + match.Length;
                    }
                    // If the only match was at EOF, ripgrep prints the unterminated line itself.
                    if (previousEnd < 0) output.Match(lineNumber, line);
                }
                else
                {
                    output.Match(lineNumber, line);
                }
            }
            if (length == 0) break;
            if (entry.Depth == 0 && binary < 0) offset += Encoding.UTF8.GetByteCount(buffer.AsSpan(0, length + carry - chunk.Length));
            carry = chunk.Length;
            chunk.CopyTo(buffer);
        }
        if (options.Count && count > 0) context.WriteLine(output.Filename is null ? count.ToString() : $"{entry.Display}:{count}");
        return count > 0;
    }

    private sealed class RipgrepOutput(ShellContext context, RipgrepOptions options)
    {
        private readonly Queue<string> _before = new();
        private int _buffered;
        private int _lastLine;
        private int _remaining;
        private bool _printed;

        internal string? Filename { get; private set; }

        internal void BeginFile(string? filename)
        {
            Filename = filename;
            _before.Clear();
            _buffered = 0;
            _lastLine = 0;
            _remaining = 0;
        }

        internal void Miss(int number, ReadOnlySpan<char> line)
        {
            if (_remaining > 0)
            {
                Write(number, line, "-");
                _remaining--;
            }
            else if (options.Before > 0)
            {
                if (_before.Count == options.Before) _buffered -= _before.Dequeue().Length;
                // Keep complete lines for downstream filters, with a bound independent of the context count.
                _buffered += line.Length;
                if (_buffered > 8 * 1024 * 1024) throw new IOException("Search context exceeds 8 Mi characters.");
                _before.Enqueue(line.ToString());
            }
        }

        internal void Match(int number, ReadOnlySpan<char> line)
        {
            if (options.HasContext)
            {
                if (_printed && (_lastLine == 0 || number - _before.Count > _lastLine + 1)) context.WriteLine("--");
                while (_before.Count > 0) Write(number - _before.Count, _before.Dequeue(), "-");
                _buffered = 0;
                _remaining = options.After;
            }
            Write(number, line, ":");
        }

        private void Write(int number, ReadOnlySpan<char> line, string separator)
        {
            if (Filename is not null) context.Write(Filename + separator);
            if (options.Numbers) context.Write(number + separator);
            context.Write(line);
            context.Write("\n");
            _lastLine = number;
            _printed = true;
        }
    }
}
