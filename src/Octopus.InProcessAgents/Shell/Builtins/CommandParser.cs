using System.Text;

namespace Octopus.FreeHand.Shell;

internal enum ShellOperator { Start, And, Or, Pipe }

internal readonly record struct CommandPart(ShellOperator Before, string[] Arguments);

internal static class CommandParser
{
    // Keep control operators separate from literal words, including quoted and escaped operators.
    internal static List<CommandPart>? Parse(string command)
    {
        if (command.Length > 32_768 || command.AsSpan().IndexOfAny('\n', '\r', '\0') >= 0) return null;
        var words = new List<string>();
        var parts = new List<CommandPart>();
        var before = ShellOperator.Start;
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

            if (c is ' ' or '\t' or '|' or '&')
            {
                if (started)
                {
                    words.Add(word.ToString());
                    word.Clear();
                    started = false;
                }
                if (c is '|' or '&')
                {
                    if (words.Count == 0 || parts.Count >= 31) return null;
                    parts.Add(new(before, [.. words]));
                    words.Clear();
                    if (i + 1 < command.Length && command[i + 1] == c)
                    {
                        before = c == '&' ? ShellOperator.And : ShellOperator.Or;
                        i++;
                    }
                    else if (c == '|')
                    {
                        before = ShellOperator.Pipe;
                    }
                    else
                    {
                        return null;
                    }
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
                if (c is ';' or '<' or '>' or '(' or ')' or '$' or '`' or '*' or '?' or '{' or '}' or '~'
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
        if (words.Count == 0) return null;
        parts.Add(new(before, [.. words]));
        return parts;
    }
}
