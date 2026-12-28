using System.Globalization;
using System.IO.Enumeration;

namespace Octopus.FreeHand.Shell;

internal static partial class SearchCommands
{
    private static ShellCommand? PlanFind(string[] args)
    {
        var index = 1;
        var roots = new List<string>();
        while (index < args.Length && !args[index].StartsWith('-') && args[index] is not ("!" or "(" or ")"))
        {
            if (args[index] is "" or "," || !ShellContext.SupportsPath(args[index])) return null;
            roots.Add(args[index++]);
        }
        if (roots.Count == 0) roots.Add(".");

        // Bound recursion in both the expression parser and the generated short-circuit predicates.
        if (args.Length - index > 128) return null;
        var parser = new FindParser(args, index);
        var match = parser.Parse();
        if (match is null) return null;
        return context =>
        {
            var failed = false;
            var state = new FindState(context);
            foreach (var root in roots)
            {
                Walk(context, root, root, parser.MaxDepth, '/', Visit, ReportError);
            }
            return failed ? 1 : 0;

            bool Visit(Entry entry)
            {
                state.Prune = false;
                if (entry.Depth >= parser.MinDepth && match(entry, state) && !parser.Prints) context.WriteLine(entry.Display);
                return !entry.IsLink && !state.Prune;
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
                context.ErrorLine($"find: ‘{display}’: {reason}");
            }
        };
    }

    private sealed class FindState(ShellContext context)
    {
        internal ShellContext Context => context;
        internal bool Prune { get; set; }
    }

    private delegate bool FindPredicate(Entry entry, FindState state);

    private sealed class FindParser(string[] args, int start)
    {
        private int _index = start;
        private string? Current => _index < args.Length ? args[_index] : null;
        internal int MinDepth { get; private set; }
        internal int MaxDepth { get; private set; } = int.MaxValue;
        internal bool Prints { get; private set; }

        internal FindPredicate? Parse()
        {
            if (Current is null) return static (_, _) => true;
            var result = Or(filesOnly: false);
            return Current is null ? result : null;
        }

        private FindPredicate? Or(bool filesOnly)
        {
            var left = And(filesOnly);
            while (left is not null && Current is "-o" or "-or")
            {
                _index++;
                var previous = left;
                var right = And(filesOnly);
                if (right is null) return null;
                left = (entry, state) => previous(entry, state) || right(entry, state);
            }
            return left;
        }

        private FindPredicate? And(bool filesOnly)
        {
            FindPredicate? left = null;
            do
            {
                if (left is not null && Current is "-a" or "-and") _index++;
                var fileTest = Current == "-type" && _index + 1 < args.Length && args[_index + 1] == "f";
                var right = Term(filesOnly);
                if (right is null) return null;
                filesOnly |= fileTest;
                var previous = left;
                left = previous is null ? right : (entry, state) => previous(entry, state) && right(entry, state);
            }
            while (Current is not (null or "-o" or "-or" or ")"));
            return left;
        }

        private FindPredicate? Term(bool filesOnly)
        {
            if (Current is null) return null;
            var option = args[_index++];
            switch (option)
            {
                case "!" or "-not":
                    var negated = Term(filesOnly);
                    return negated is null ? null : (entry, state) => !negated(entry, state);
                case "(":
                    var nested = Or(filesOnly);
                    if (Current != ")") return null;
                    _index++;
                    return nested;
                case "-prune":
                    return static (_, state) => state.Prune = true;
                case "-print" or "-print0":
                    Prints = true;
                    return (entry, state) =>
                    {
                        state.Context.Write(entry.Display);
                        state.Context.Write(option == "-print" ? "\n" : "\0");
                        return true;
                    };
            }
            if (Current is null) return null;
            var value = args[_index++];
            switch (option)
            {
                case "-type" when value is "d" or "f" or "l":
                    return (entry, _) => value == (entry.IsLink ? "l" : entry.IsDirectory ? "d" : "f");
                case "-name" or "-iname" or "-path" or "-ipath" when value.AsSpan().IndexOfAny('[', ']', '\\') < 0:
                    var nameOnly = option is "-name" or "-iname";
                    if (nameOnly && value.Contains('/')) return null;
                    var ignoreCase = option is "-iname" or "-ipath";
                    return (entry, _) => FileSystemName.MatchesSimpleExpression(value, nameOnly ? entry.Name : entry.Display, ignoreCase);
                case "-mindepth" when TryNumber(value, out var min):
                    MinDepth = min;
                    return static (_, _) => true;
                case "-maxdepth" when TryNumber(value, out var max):
                    MaxDepth = max;
                    return static (_, _) => true;
                // FileInfo.Length is unavailable for directories. Only plan sizes guarded by an earlier -type f.
                case "-size" when filesOnly && value.Length > 0:
                    return Size(value);
                default:
                    return null;
            }
        }

        private static FindPredicate? Size(string value)
        {
            var unit = value[^1] switch
            {
                'c' => 1,
                'w' => 2,
                'k' => 1024,
                'M' => 1024 * 1024,
                'G' => 1024 * 1024 * 1024,
                _ => 512,
            };
            var digits = value.AsSpan();
            if (value[0] is '+' or '-') digits = digits[1..];
            if (!digits.IsEmpty && !char.IsAsciiDigit(value[^1]))
            {
                if (unit == 512 && value[^1] != 'b') return null;
                digits = digits[..^1];
            }
            if (!long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var size)) return null;
            return (entry, _) =>
            {
                var bytes = new FileInfo(entry.Path).Length;
                var units = bytes == 0 ? 0 : (bytes - 1) / unit + 1;
                return value[0] switch
                {
                    '+' => units > size,
                    '-' => units < size,
                    _ => units == size,
                };
            };
        }
    }
}
