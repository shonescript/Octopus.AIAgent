using System.Text;

namespace Octopus.FreeHand.Shell;

internal static class CommandParser
{
    // Recognize only a single literal argv. Unknown syntax must reach Bash with the original quoting intact.
    internal static string[]? Parse(string command)
    {
        if (command.Length > 32_768 || command.AsSpan().IndexOfAny('\n', '\r', '\0') >= 0) return null;
        var words = new List<string>();
        var word = new StringBuilder();
        var quote = '\0';
        var started = false;
        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                    continue;
                }
                if (quote == '"')
                {
                    if (c is '$' or '`') return null;
                    if (c == '\\' && i + 1 < command.Length && command[i + 1] is '"' or '\\' or '$' or '`') c = command[++i];
                }
                word.Append(c);
                continue;
            }

            if (c is ' ' or '\t')
            {
                if (started)
                {
                    words.Add(word.ToString());
                    word.Clear();
                    started = false;
                }
                continue;
            }
            if (c is '\'' or '"')
            {
                quote = c;
            }
            else if (c == '\\')
            {
                if (++i == command.Length) return null;
                word.Append(command[i]);
            }
            else
            {
                if (c is ';' or '&' or '|' or '<' or '>' or '(' or ')' or '$' or '`' or '*' or '?' or '{' or '}' or '~'
                    || (c == '#' && !started) || (c == '[' && (started || words.Count != 0)))
                {
                    return null;
                }
                word.Append(c);
            }
            started = true;
        }
        if (quote != '\0') return null;
        if (started) words.Add(word.ToString());
        return words.Count == 0 ? null : [.. words];
    }
}
