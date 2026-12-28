using System.Globalization;

namespace Octopus.FreeHand.Shell;

internal static partial class FileCommands
{
    internal static ShellCommand? TryPlan(string[] args) => args[0] switch
    {
        "ls" => PlanList(args),
        "cat" => PlanCat(args),
        "head" or "tail" => PlanEnds(args),
        "wc" when args.Length > 1 && args[1] is "-c" or "-l" && HasFile(args, 2) =>
            ReadFile(args, (context, file) => Count(context, file, args[^1], args[1] == "-c")),
        "sed" when args.Length > 2 && args[1] == "-n" && HasFile(args, 3) => PlanPrint(args),
        "grep" => PlanGrep(args),
        _ => null,
    };

    private static bool HasFile(string[] args, int index) =>
        args[^1] is not ("" or "-") && (index == args.Length - 1 && !args[^1].StartsWith('-')
            || index == args.Length - 2 && args[index] == "--");

    private static ShellCommand? PlanCat(string[] args)
    {
        var start = args.Length > 1 && args[1] == "--" ? 2 : 1;
        if (start == args.Length) return null;
        foreach (var arg in args.AsSpan(start))
        {
            if (arg is "" or "-" || start == 1 && arg.StartsWith('-')) return null;
        }
        return context =>
        {
            var status = 0;
            foreach (var name in args.AsSpan(start))
            {
                status |= ReadFile(context, "cat", name, static (ctx, file) =>
                {
                    if (ctx.CountBytes is not { } count) return Print(ctx, file, 1, long.MaxValue);
                    count(file.Length);
                    return 0;
                });
            }
            return status;
        };
    }

    private static ShellCommand? PlanEnds(string[] args)
    {
        var count = 10L;
        var index = 1;
        if (args.Length > 1 && args[1].StartsWith('-') && args[1] != "--")
        {
            var digits = args[1] switch
            {
                "-n" when args.Length > 2 => args[++index].AsSpan(),
                _ when args[1].StartsWith("-n", StringComparison.Ordinal) => args[1].AsSpan(2),
                _ => args[1].AsSpan(1),
            };
            index++;
            if (!Number(digits, out count)) return null;
        }
        if (!HasFile(args, index)) return null;
        return args[0] == "head"
            ? ReadFile(args, (context, file) => Print(context, file, 1, count))
            : ReadFile(args, (context, file) => Tail(context, file, count));
    }

    private static ShellCommand? PlanPrint(string[] args)
    {
        if (PrintRange(args[2]) is not { } range) return null;
        return ReadFile(args, (context, file) => Print(context, file, range.First, range.Last));
    }

    internal static (long First, long Last)? PrintRange(string expression)
    {
        if (!expression.EndsWith('p')) return null;
        var range = expression.AsSpan(..^1);
        var comma = range.IndexOf(',');
        if (!Number(comma < 0 ? range : range[..comma], out var first) || first == 0) return null;
        var last = first;
        if (comma >= 0 && (!Number(range[(comma + 1)..], out last) || last < first)) return null;
        return (first, last);
    }

    private static bool Number(ReadOnlySpan<char> value, out long result) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out result);

    private static ShellCommand ReadFile(string[] args, Func<ShellContext, FileStream, int> run) =>
        context => ReadFile(context, args[0], args[^1], run);

    private static int ReadFile(ShellContext context, string command, string name, Func<ShellContext, FileStream, int> run)
    {
        context.Token.ThrowIfCancellationRequested();
        var path = context.ResolvePath(name);
        try
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return run(context, file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            var directory = Directory.Exists(path);
            var reason = directory ? "Is a directory" : Reason(error);
            var quoted = name.Contains(' ') ? $"'{name}'" : name;
            context.ErrorLine(command switch
            {
                "head" or "tail" when directory => $"{command}: error reading '{name}': {reason}",
                "head" or "tail" => $"{command}: cannot open '{name}' for reading: {reason}",
                "sed" when directory => $"sed: read error on {name}: {reason}",
                "sed" => $"sed: can't read {name}: {reason}",
                "grep" => $"grep: {name}: {reason}",
                _ => $"{command}: {quoted}: {reason}",
            });
            if (directory && command == "wc") context.WriteLine($"0 {name}");
            if (directory && command == "sed") return 4;
            return command is "grep" or "sed" ? 2 : 1;
        }
    }

    private static string Reason(Exception error) => error switch
    {
        FileNotFoundException or DirectoryNotFoundException => "No such file or directory",
        UnauthorizedAccessException => "Permission denied",
        _ => error.Message,
    };
}
