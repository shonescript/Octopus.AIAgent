using System.Globalization;
using System.Text;

namespace Octopus.FreeHand.Shell;

internal static partial class FileCommands
{
    private const int BlockSize = 8192;
    private static readonly UTF8Encoding PlainUtf8 = new(encoderShouldEmitUTF8Identifier: false);

    // Split only at LF. ReadLine would also consume lone CR, and would hide a missing final newline.
    private static int Print(ShellContext context, FileStream file, long first, long last, bool stripCr = false, bool keepBom = false)
    {
        using var reader = new StreamReader(file, keepBom ? PlainUtf8 : Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        Span<char> buffer = stackalloc char[BlockSize];
        var skip = first - 1;
        var take = last - skip;
        while (take > 0)
        {
            context.Token.ThrowIfCancellationRequested();
            var count = reader.Read(buffer);
            if (count == 0) break;
            var text = stripCr ? StripCr(buffer[..count]) : buffer[..count];
            if (skip > 0) text = text[ThroughLines(text, ref skip)..];
            if (!text.IsEmpty) context.Write(take == long.MaxValue ? text : text[..ThroughLines(text, ref take)]);
        }
        return 0;
    }

    private static int ThroughLines(ReadOnlySpan<char> text, ref long lines)
    {
        var start = 0;
        while (lines > 0)
        {
            var index = text[start..].IndexOf('\n');
            if (index < 0) return text.Length;
            start += index + 1;
            lines--;
        }
        return start;
    }

    // Find the requested suffix by byte offset so tail -n 1 never buffers a whole file or even a whole line.
    private static int Tail(ShellContext context, FileStream file, long count)
    {
        if (count == 0) return 0;
        Span<byte> buffer = stackalloc byte[BlockSize];
        var end = file.Length;
        var position = end;
        while (position > 0)
        {
            context.Token.ThrowIfCancellationRequested();
            var bytes = buffer[..(int)Math.Min(position, buffer.Length)];
            position -= bytes.Length;
            file.Position = position;
            file.ReadExactly(bytes);
            if (file.Position == end && bytes[^1] == '\n') bytes = bytes[..^1];
            while (bytes.LastIndexOf((byte)'\n') is >= 0 and var index)
            {
                if (--count == 0)
                {
                    file.Position = position + index + 1;
                    return Print(context, file, 1, long.MaxValue);
                }
                bytes = bytes[..index];
            }
        }
        file.Position = 0;
        return Print(context, file, 1, long.MaxValue);
    }

    private static int Count(ShellContext context, FileStream file, string name, bool bytes)
    {
        var total = 0L;
        if (bytes)
        {
            total = file.Length;
        }
        else
        {
            Span<byte> buffer = stackalloc byte[BlockSize];
            while (file.Read(buffer) is > 0 and var count)
            {
                context.Token.ThrowIfCancellationRequested();
                total += buffer[..count].Count((byte)'\n');
            }
        }
        context.WriteLine($"{total.ToString(CultureInfo.InvariantCulture)} {name}");
        return 0;
    }
}
