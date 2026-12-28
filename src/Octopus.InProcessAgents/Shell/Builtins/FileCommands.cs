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

    private static ShellCommand? PlanList(string[] args)
    {
        var hidden = false;
        var dots = false;
        var index = 1;
        while (index < args.Length && args[index].StartsWith('-') && args[index] != "--")
        {
            var flags = args[index++].AsSpan(1);
            if (flags.IsEmpty) return null;
            foreach (var flag in flags)
            {
                if (flag == '1') continue;
                if (flag is not ('a' or 'A')) return null;
                hidden = true;
                dots = flag == 'a';
            }
        }
        if (index == args.Length - 1 && args[index] == "--") index++;
        if (index < args.Length && !HasFile(args, index)) return null;
        var operand = index == args.Length ? "." : args[^1];
        return context => List(context, operand, hidden, dots);
    }

    private static int List(ShellContext context, string operand, bool hidden, bool dots)
    {
        context.Token.ThrowIfCancellationRequested();
        try
        {
            var path = context.ResolvePath(operand);
            if ((File.GetAttributes(path) & FileAttributes.Directory) == 0)
            {
                context.WriteLine(operand);
                return 0;
            }
            var names = new List<string>();
            if (dots) names.AddRange([".", ".."]);
            foreach (var entry in Directory.EnumerateFileSystemEntries(path))
            {
                context.Token.ThrowIfCancellationRequested();
                var name = Path.GetFileName(entry);
                if (hidden || !name.StartsWith('.')) names.Add(name);
            }
            names.Sort(StringComparer.Ordinal);
            foreach (var name in names)
            {
                context.Token.ThrowIfCancellationRequested();
                context.WriteLine(name);
            }
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            context.WriteLine($"ls: cannot access '{operand}': {Reason(error)}");
            return 2;
        }
    }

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
            var started = false;
            foreach (var name in args.AsSpan(start))
            {
                status |= ReadFile(context, "cat", name, CopyFile);
                started |= status != 0;
            }
            return status;

            int CopyFile(ShellContext ctx, FileStream file)
            {
                // Bash's output reader consumes a UTF-8 BOM only at the start of the combined stream.
                var result = Print(ctx, file, 1, long.MaxValue, keepBom: started);
                started |= file.Position != 0;
                return result;
            }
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
        if (!args[2].EndsWith('p')) return null;
        var range = args[2].AsSpan(..^1);
        var comma = range.IndexOf(',');
        if (!Number(comma < 0 ? range : range[..comma], out var first) || first == 0) return null;
        var last = first;
        if (comma >= 0 && (!Number(range[(comma + 1)..], out last) || last < first)) return null;
        return ReadFile(args, (context, file) => Print(context, file, first, last));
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
            context.WriteLine(command switch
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
