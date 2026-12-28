using System.Text;

namespace Octopus.FreeHand.Shell;

internal sealed class ShellOutputBuffer(bool stripInitialBom = false)
{
    private const int Half = FreeHandShell.OutputLimit / 2;
    private const string Marker = "\n…\n";
    private readonly StringBuilder _text = new();
    private char[]? _tail;
    private int _next;

    // Keep the final half in a ring once full. Line-oriented commands can emit millions of small writes.
    internal void Append(ReadOnlySpan<char> text)
    {
        // Process streams already pass through a BOM-aware reader. In-process pipes must preserve the BOM until here.
        if (stripInitialBom && !text.IsEmpty)
        {
            stripInitialBom = false;
            if (text[0] == '\uFEFF') text = text[1..];
        }
        if (_tail is null)
        {
            var count = Math.Min(text.Length, FreeHandShell.OutputLimit - _text.Length);
            _text.Append(text[..count]);
            if (text.Length == count) return;
            _tail = new char[Half];
            _text.CopyTo(Half, _tail, 0, Half);
            _text.Length = Half;
            text = text[count..];
        }

        if (text.Length >= Half)
        {
            text[^Half..].CopyTo(_tail);
            _next = 0;
            return;
        }
        var first = Math.Min(Half - _next, text.Length);
        text[..first].CopyTo(_tail.AsSpan(_next));
        text[first..].CopyTo(_tail);
        _next = (_next + text.Length) % Half;
    }

    internal BashResult Result(int? exitCode, bool timedOut, bool truncated = false)
    {
        var status = timedOut ? BashStatus.TimedOut : exitCode == 0 ? BashStatus.Completed : BashStatus.Failed;
        var text = _text.ToString();
        if (_tail is not null)
        {
            var end = string.Concat(_tail.AsSpan(_next), _tail.AsSpan(0, _next));
            text = string.Concat(text, Marker, end.AsSpan(Marker.Length));
        }
        return new(status, timedOut ? null : exitCode, text.TrimEnd('\r', '\n'), truncated || _tail is not null);
    }
}
