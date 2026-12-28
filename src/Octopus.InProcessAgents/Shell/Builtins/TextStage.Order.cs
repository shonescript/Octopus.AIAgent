using System.Globalization;

namespace Octopus.FreeHand.Shell;

internal abstract partial class TextStage
{
    private static Func<ShellContext, TextStage>? PlanOrder(string[] args)
    {
        var sort = args[0] == "sort";
        var allowed = sort ? "nru" : "cidu";
        var flags = new HashSet<char>();
        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith('-') || arg.Length == 1) return null;
            foreach (var flag in arg.AsSpan(1))
            {
                if (!allowed.Contains(flag)) return null;
                flags.Add(flag);
            }
        }
        if (sort) return ctx => new Sort(ctx, flags.Contains('n'), flags.Contains('r'), flags.Contains('u'));
        if (flags.Contains('u') && flags.Contains('d')) return null;
        return ctx => new Unique(ctx, flags.Contains('c'), flags.Contains('i'), flags.Contains('d'), flags.Contains('u'));
    }

    private sealed class Unique(ShellContext context, bool counts, bool ignoreCase, bool duplicates, bool singles) : Lines(context)
    {
        private string? _previous;
        private long _count;

        protected override void Line(string value, bool terminated)
        {
            if (!value.Equals(_previous, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                Flush();
                _previous = value;
                _count = 0;
            }
            _count++;
        }

        private void Flush()
        {
            if (_previous is null || (duplicates && _count == 1) || (singles && _count != 1)) return;
            if (counts) Context.Write(_count.ToString(CultureInfo.InvariantCulture).PadLeft(7) + " ");
            Context.WriteLine(_previous);
        }

        protected override int Complete()
        {
            Flush();
            return 0;
        }
    }

    private sealed class Sort(ShellContext context, bool numeric, bool reverse, bool unique) : Lines(context), IComparer<string>
    {
        private readonly List<string> _lines = [];
        private int _size;

        protected override void Line(string value, bool terminated)
        {
            // Include the per-line storage in the budget so a stream of empty records is bounded too.
            _size += value.Length + 16;
            if (_size > 16 * 1024 * 1024) CloseInput("Input exceeds the in-process sort limit.");
            _lines.Add(value);
        }

        public int Compare(string? x, string? y)
        {
            if (reverse) (x, y) = (y, x);
            if (numeric)
            {
                var comparison = CompareNumbers(x, y);
                if (comparison != 0 || unique) return comparison;
            }
            return string.CompareOrdinal(x, y);
        }

        // GNU sort -n compares digits without rounding. A missing numeric prefix has value zero.
        private static int CompareNumbers(ReadOnlySpan<char> x, ReadOnlySpan<char> y)
        {
            var left = Number(x);
            var right = Number(y);
            var sign = left.Sign.CompareTo(right.Sign);
            if (sign != 0 || left.Sign == 0) return sign;
            var comparison = left.Integer.Length.CompareTo(right.Integer.Length);
            if (comparison == 0) comparison = left.Integer.SequenceCompareTo(right.Integer);
            if (comparison == 0) comparison = left.Fraction.SequenceCompareTo(right.Fraction);
            return left.Sign * comparison;
        }

        private readonly ref struct NumericKey(int sign, ReadOnlySpan<char> integer, ReadOnlySpan<char> fraction)
        {
            internal int Sign { get; } = sign;
            internal ReadOnlySpan<char> Integer { get; } = integer;
            internal ReadOnlySpan<char> Fraction { get; } = fraction;
        }

        private static NumericKey Number(ReadOnlySpan<char> value)
        {
            value = value.TrimStart(" \t");
            var negative = value.StartsWith('-');
            if (negative) value = value[1..];
            var digits = 0;
            while (digits < value.Length && char.IsAsciiDigit(value[digits])) digits++;
            var integer = value[..digits].TrimStart('0');
            var fraction = ReadOnlySpan<char>.Empty;
            if (digits < value.Length && value[digits] == '.')
            {
                var start = ++digits;
                while (digits < value.Length && char.IsAsciiDigit(value[digits])) digits++;
                fraction = value[start..digits].TrimEnd('0');
            }
            var sign = integer.IsEmpty && fraction.IsEmpty ? 0 : negative ? -1 : 1;
            return new(sign, integer, fraction);
        }

        protected override int Complete()
        {
            // Stable ordering preserves the first record with each numeric key under -nu.
            Context.Token.ThrowIfCancellationRequested();
            string? previous = null;
            foreach (var line in _lines.Order(this))
            {
                Context.Token.ThrowIfCancellationRequested();
                if (unique && previous is not null && Compare(previous, line) == 0) continue;
                Context.WriteLine(line);
                previous = line;
            }
            return 0;
        }
    }
}
