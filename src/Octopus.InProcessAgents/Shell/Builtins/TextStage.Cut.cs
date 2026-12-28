using System.Globalization;
using System.Text;

namespace Octopus.FreeHand.Shell;

internal abstract partial class TextStage
{
    private static Func<ShellContext, TextStage>? PlanCut(string[] args)
    {
        var fields = false;
        var suppress = false;
        char? delimiter = null;
        string? list = null;
        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "-s")
            {
                suppress = true;
                continue;
            }
            if (arg.Length < 2 || arg[0] != '-' || arg[1] is not ('f' or 'c' or 'b' or 'd')) return null;
            if (arg.Length == 2 && i + 1 == args.Length) return null;
            var value = arg.Length == 2 ? args[++i] : arg[2..];
            if (arg[1] == 'd')
            {
                if (value.Length != 1 || !char.IsAscii(value[0])) return null;
                delimiter = value[0];
                continue;
            }
            if (list is not null) return null;
            fields = arg[1] == 'f';
            list = value;
        }
        if (list is null || (!fields && (delimiter is not null || suppress))) return null;

        var ranges = new List<(int First, int Last)>();
        foreach (var part in list.Split(','))
        {
            if (part is "" or "-") return null;
            var dash = part.IndexOf('-');
            var first = 1;
            var last = int.MaxValue;
            var start = dash < 0 ? part.AsSpan() : part.AsSpan(0, dash);
            if (start.Length != 0 && !Position(start, out first)) return null;
            if (dash < 0) last = first;
            else if (dash + 1 < part.Length && !Position(part.AsSpan(dash + 1), out last)) return null;
            if (last < first) return null;
            ranges.Add((first, last));
        }
        ranges.Sort();
        return ctx => new Cut(ctx, fields, delimiter ?? '\t', suppress, ranges);

        static bool Position(ReadOnlySpan<char> text, out int value) =>
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > 0;
    }

    private sealed class Cut(ShellContext context, bool fields, char delimiter, bool suppress,
        List<(int First, int Last)> ranges) : Lines(context)
    {
        protected override void Line(string value, bool terminated)
        {
            if (!fields)
            {
                // In GNU cut both -c and -b select byte positions. Decode after merging adjacent selections.
                var bytes = Encoding.UTF8.GetBytes(value);
                var position = 0;
                var selected = 0;
                foreach (var (first, last) in ranges)
                {
                    if (first > bytes.Length) break;
                    var start = Math.Max(first - 1, position);
                    var end = Math.Min(bytes.Length, last);
                    if (end <= start) continue;
                    bytes.AsSpan(start, end - start).CopyTo(bytes.AsSpan(selected));
                    selected += end - start;
                    position = end;
                }
                if (Context.CountBytes is { } count) count(selected + 1);
                else Context.WriteLine(Encoding.UTF8.GetString(bytes, 0, selected));
                return;
            }
            if (!value.Contains(delimiter))
            {
                if (!suppress) Context.WriteLine(value);
                return;
            }
            var text = value.AsSpan();
            var range = 0;
            var number = 0;
            var printed = false;
            foreach (var field in text.Split(delimiter))
            {
                number++;
                while (range < ranges.Count && ranges[range].Last < number) range++;
                if (range == ranges.Count) break;
                if (ranges[range].First > number) continue;
                if (printed) Context.Write(delimiter.ToString());
                Context.Write(text[field]);
                printed = true;
            }
            Context.Write("\n");
        }
    }
}
