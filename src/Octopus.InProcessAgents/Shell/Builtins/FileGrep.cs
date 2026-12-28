using System.Buffers;
using System.Globalization;
using System.Text;

namespace Octopus.FreeHand.Shell;

internal static partial class FileCommands
{
    private static readonly SearchValues<char> RegexSyntax = SearchValues.Create(@"^$.*+?[]\(){}|");

    // Git Bash's grep removes carriage returns when it detects DOS text in the input.
    private static Span<char> StripCr(Span<char> text)
    {
        var count = text.IndexOf('\r');
        if (count < 0) return text;
        foreach (var c in text[(count + 1)..])
        {
            if (c != '\r') text[count++] = c;
        }
        return text[..count];
    }

    private static ShellCommand? PlanGrep(string[] args)
    {
        if (ParseGrep(args, pipe: false) is not { } search) return null;
        return ReadFile(args, (context, file) => search.Run(context, file, args[^1]));
    }

    internal static Grep? ParseGrep(string[] args, bool pipe)
    {
        var flags = new HashSet<char>();
        var index = 1;
        while (index < args.Length && args[index].StartsWith('-') && args[index] != "--")
        {
            if (args[index] == "-") return null;
            foreach (var flag in args[index++].AsSpan(1))
            {
                if (flag is not ('F' or 'i' or 'v' or 'n' or 'c' or 'q')) return null;
                flags.Add(flag);
            }
        }
        var endOptions = index < args.Length && args[index] == "--";
        if (endOptions) index++;
        if (index >= args.Length) return null;
        var pattern = args[index++];
        var regex = !flags.Contains('F') && pattern.AsSpan().ContainsAny(RegexSyntax);
        if (regex && (args[0] != "rg" || !SearchCommands.SupportsRegex(pattern))) return null;
        if (pipe)
        {
            if (index != args.Length) return null;
        }
        else if (endOptions ? index != args.Length - 1 || args[^1] is "" or "-" : !HasFile(args, index))
        {
            return null;
        }
        var comparison = flags.Contains('i') ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return new(pattern, comparison, flags.Contains('v'), flags.Contains('n'), flags.Contains('c'), flags.Contains('q'), regex);
    }

    internal sealed record Grep(string Pattern, StringComparison Comparison, bool Invert, bool Numbers, bool CountOnly, bool Quiet, bool Regex)
    {
        internal int Run(ShellContext context, FileStream file, string name)
        {
            Span<byte> buffer = stackalloc byte[BlockSize];
            var chars = new char[BlockSize + Pattern.Length + 1];
            var decoder = Encoding.UTF8.GetDecoder();
            var end = file.Length;
            var firstByte = 0L;
            var line = 1L;
            var matches = 0L;
            var carry = 0;
            var found = false;
            var binary = false;
            var stripCr = false;
            while (file.Position < end)
            {
                context.Token.ThrowIfCancellationRequested();
                var position = file.Position;
                var read = file.Read(buffer[..(int)Math.Min(buffer.Length, end - position)]);
                if (read == 0) break;
                var bytes = buffer[..read];
                binary |= bytes.Contains((byte)0);
                if (position == 0 && ShellContext.IsGitBash) stripCr = bytes.IndexOf("\r\n"u8) >= 0;
                while (!bytes.IsEmpty)
                {
                    var lf = bytes.IndexOf((byte)'\n');
                    var part = lf < 0 ? bytes : bytes[..lf];
                    var complete = lf >= 0 || file.Position == end;
                    var length = decoder.GetChars(part, chars.AsSpan(carry), flush: complete);
                    var text = chars.AsSpan(0, carry + length);
                    if (stripCr) text = StripCr(text);
                    found |= text.Contains(Pattern, Comparison);
                    if (!complete)
                    {
                        // Keep only the suffix that could begin a match spanning two blocks.
                        carry = Math.Min(text.Length, Math.Max(Pattern.Length - 1, 0));
                        text[^carry..].CopyTo(chars);
                        break;
                    }
                    if (found != Invert)
                    {
                        if (Quiet) return 0;
                        matches++;
                        if (!CountOnly)
                        {
                            if (binary)
                            {
                                context.WriteLine(ShellContext.IsGitBash ? $"Binary file {name} matches" : $"grep: {name}: binary file matches");
                                return 0;
                            }
                            if (Numbers) context.Write(line.ToString(CultureInfo.InvariantCulture) + ":");
                            if (position == firstByte)
                            {
                                context.Write(text);
                                context.Write("\n");
                            }
                            else
                            {
                                // Re-read a selected line crossing a block boundary instead of keeping an unbounded string.
                                var next = file.Position;
                                file.Position = firstByte;
                                _ = Print(context, file, 1, 1, stripCr);
                                file.Position = next;
                                if (lf < 0) context.Write("\n");
                            }
                        }
                    }
                    line++;
                    found = false;
                    carry = 0;
                    var consumed = lf < 0 ? bytes.Length : lf + 1;
                    position += consumed;
                    firstByte = position;
                    bytes = bytes[consumed..];
                }
            }
            if (CountOnly && !Quiet) context.WriteLine(matches.ToString(CultureInfo.InvariantCulture));
            return matches == 0 ? 1 : 0;
        }
    }
}
