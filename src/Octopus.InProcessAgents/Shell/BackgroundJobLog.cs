using System.Text;

namespace Octopus.FreeHand.Shell;

internal sealed class BackgroundJobLog(string path, Func<string, string> redact) : IDisposable
{
    private const int MaxBytes = 1024 * 1024;
    private static ReadOnlySpan<byte> TruncationMarker => "\n…\n"u8;
    private readonly FileStream _file = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
    private readonly StringBuilder _line = new();
    private readonly StringBuilder _preview = new();
    private bool _privateKey;
    private bool _received;
    private bool _capped;
    private bool _truncated;

    public void Dispose() => _file.Dispose();

    internal void Append(ReadOnlyMemory<char> chunk)
    {
        // Pipe reads can split a credential at any byte. Publish only complete, redacted lines.
        var remaining = chunk.Span;
        _received = true;
        while (!remaining.IsEmpty && !_capped)
        {
            var newline = remaining.IndexOf('\n');
            var count = Math.Min(newline < 0 ? remaining.Length : newline + 1, MaxBytes - _line.Length);
            _line.Append(remaining[..count]);
            remaining = remaining[count..];
            if (newline < 0 && _line.Length < MaxBytes) break;
            WriteLine(clip: newline < 0 || count <= newline);
        }
        if (!_capped) _file.Flush();
    }

    private void WriteLine(bool clip = false)
    {
        var line = _line.ToString();
        _line.Clear();
        // Suppress the entire block, even if the command exits before the footer.
        var begins = line.Contains("-----BEGIN ", StringComparison.Ordinal) && line.Contains("PRIVATE KEY-----", StringComparison.Ordinal);
        if (begins || _privateKey)
        {
            _privateKey = !line.Contains("-----END ", StringComparison.Ordinal) || !line.Contains("PRIVATE KEY-----", StringComparison.Ordinal);
            if (!begins) return;
            line = "[REDACTED PRIVATE KEY]\n";
        }
        var clean = redact(line);
        var previewCount = Math.Min(clean.Length, FreeHandShell.OutputLimit - _preview.Length);
        if (previewCount < clean.Length) _truncated = true;
        _preview.Append(clean.AsSpan(0, previewCount));

        var bytes = Encoding.UTF8.GetBytes(clean);
        var available = MaxBytes - TruncationMarker.Length - (int)_file.Position;
        if (!clip && bytes.Length <= available)
        {
            _file.Write(bytes);
            return;
        }

        // Leave a well-formed UTF-8 prefix for readers tailing the live log.
        available = Math.Min(available, bytes.Length);
        while (available > 0 && available < bytes.Length && (bytes[available] & 0xc0) == 0x80) available--;
        _file.Write(bytes.AsSpan(0, available));
        _file.Write(TruncationMarker);
        _file.Flush();
        _capped = true;
    }

    internal BashResult Complete(BashResult result)
    {
        if (!_received) Append(result.Output.AsMemory());
        if (_line.Length > 0) WriteLine();
        if (_preview.Length > 0 && char.IsHighSurrogate(_preview[^1])) _preview.Length--;
        return result with { Output = _preview.ToString().TrimEnd('\r', '\n'), Truncated = result.Truncated || _truncated || _capped };
    }
}
