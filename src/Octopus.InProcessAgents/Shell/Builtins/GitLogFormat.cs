using System.Globalization;
using System.Text;
using LibGit2Sharp;

namespace Octopus.FreeHand.Shell;

internal static partial class GitCommands
{
    private sealed record LogFormat(List<(string Text, bool Literal)> Parts, bool Terminate);

    private static LogFormat? ParseLogFormat(string format)
    {
        // format: separates records, tformat: terminates them. This matters for consumers like wc -l.
        var terminate = !format.StartsWith("format:", StringComparison.Ordinal);
        if (!terminate) format = format[7..];
        else if (format.StartsWith("tformat:", StringComparison.Ordinal)) format = format[8..];
        else if (!format.Contains('%')) return null;

        var parts = new List<(string Text, bool Literal)>();
        var literal = new StringBuilder();
        for (var i = 0; i < format.Length; i++)
        {
            if (format[i] != '%')
            {
                literal.Append(format[i]);
                continue;
            }
            if (++i == format.Length) return null;
            var c = format[i];
            if (c is '%' or 'n')
            {
                literal.Append(c == '%' ? '%' : '\n');
                continue;
            }
            if (c == 'x')
            {
                if (i + 2 >= format.Length || !byte.TryParse(format.AsSpan(i + 1, 2), NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture, out var value) || value > 127)
                {
                    return null;
                }
                literal.Append((char)value);
                i += 2;
                continue;
            }
            if (literal.Length > 0)
            {
                parts.Add((literal.ToString(), true));
                literal.Clear();
            }
            if (c is 'a' or 'c')
            {
                if (++i == format.Length || !"nedtIils".Contains(format[i])) return null;
                parts.Add((format.Substring(i - 1, 2), false));
            }
            else if ("HhPpTtsbB".Contains(c))
            {
                parts.Add((c.ToString(), false));
            }
            else
            {
                return null;
            }
        }
        if (literal.Length > 0) parts.Add((literal.ToString(), true));
        return new(parts, terminate);
    }

    private static void WriteLogFormat(ShellContext context, LogFormat format, Commit commit, Func<GitObject, string> shortId, string date)
    {
        foreach (var (text, literal) in format.Parts)
        {
            if (literal)
            {
                context.Write(text);
                continue;
            }
            context.Write(text switch
            {
                "H" => commit.Sha,
                "h" => shortId(commit),
                "P" => string.Join(' ', commit.Parents.Select(p => p.Sha)),
                "p" => string.Join(' ', commit.Parents.Select(shortId)),
                "T" => commit.Tree.Sha,
                "t" => shortId(commit.Tree),
                "s" => commit.MessageShort,
                "B" => commit.Message,
                "b" => commit.Message.IndexOf("\n\n", StringComparison.Ordinal) is >= 0 and var index
                    ? commit.Message[(index + 2)..].TrimStart('\n')
                    : "",
                _ => FormatSignature(text[0] == 'a' ? commit.Author : commit.Committer, text[1], date),
            });
        }
    }

    private static string FormatSignature(Signature signature, char field, string date) => field switch
    {
        'n' => signature.Name,
        'e' => signature.Email,
        'l' => signature.Email.Split('@', 2)[0],
        's' => FormatLogDate(signature.When, "short"),
        't' => FormatLogDate(signature.When, "unix"),
        'i' => FormatLogDate(signature.When, "iso"),
        'I' => FormatLogDate(signature.When, "iso-strict"),
        _ => FormatLogDate(signature.When, date),
    };

    private static string FormatLogDate(DateTimeOffset timestamp, string date)
    {
        if (date == "short") return timestamp.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (date == "unix") return timestamp.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        if (date is "iso-strict" or "iso8601-strict") return timestamp.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
        var format = date is "iso" or "iso8601" ? "yyyy-MM-dd HH:mm:ss zzz" : "ddd MMM d HH:mm:ss yyyy zzz";
        var value = timestamp.ToString(format, CultureInfo.InvariantCulture);
        return value.Remove(value.Length - 3, 1);
    }
}
