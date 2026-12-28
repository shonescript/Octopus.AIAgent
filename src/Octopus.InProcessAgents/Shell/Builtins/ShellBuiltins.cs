namespace Octopus.FreeHand.Shell;

internal static class ShellBuiltins
{
    internal static ShellCommand? TryPlan(string command, string workingDirectory)
    {
        if (CommandParser.Parse(command) is not { } parts) return null;
        if (parts.Count == 1) return PlanSource(parts[0].Arguments, workingDirectory);

        // Preflight the entire list before any command executes. A pipe binds more tightly than && and ||.
        var commands = new List<(ShellOperator Before, ShellCommand Run)>();
        var directory = workingDirectory;
        for (var i = 0; i < parts.Count; i++)
        {
            var (before, args) = parts[i];
            if (args[0] == "cd")
            {
                // If cd fails, || could select a different directory than the one we used to validate Git options.
                if (parts.Exists(static part => part.Before == ShellOperator.Or)
                    || i + 1 == parts.Count || parts[i + 1].Before != ShellOperator.And)
                {
                    return null;
                }
                var path = args switch
                {
                    [_, var value] when !value.StartsWith('-') => value,
                    [_, "--", var value] when value != "-" => value,
                    _ => null,
                };
                if (string.IsNullOrEmpty(path) || !ShellContext.SupportsPath(path)) return null;
                try
                {
                    directory = ShellContext.ResolvePath(directory, path);
                }
                catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    return null;
                }
                var target = directory;
                commands.Add((before, context => ChangeDirectory(context, path, target)));
                continue;
            }

            if (PlanSource(args, directory) is not { } pipeline) return null;
            var byteSelection = SelectsBytes(args) ? i : -1;
            while (i + 1 < parts.Count && parts[i + 1].Before == ShellOperator.Pipe)
            {
                var next = parts[++i].Arguments;
                if (TextStage.TryPlan(next) is not { } filter) return null;
                // A byte slice can end mid-character. Only an adjacent counter can consume the original length.
                if (byteSelection >= 0 && i > byteSelection + 1 && next is ["wc", "-c"]) return null;
                if (byteSelection < 0 && SelectsBytes(next)) byteSelection = i;
                pipeline = TextStage.Pipe(pipeline, filter);
            }
            var current = directory;
            commands.Add((before, current == workingDirectory ? pipeline : context => pipeline(context.InDirectory(current))));
        }
        return context =>
        {
            var status = 0;
            foreach (var (before, run) in commands)
            {
                context.Token.ThrowIfCancellationRequested();
                if ((before == ShellOperator.And && status != 0) || (before == ShellOperator.Or && status == 0)) continue;
                status = run(context);
            }
            return status;
        };
    }

    private static bool SelectsBytes(string[] args) => args[0] == "cut"
        && Array.Exists(args, static arg => arg.StartsWith("-b", StringComparison.Ordinal) || arg.StartsWith("-c", StringComparison.Ordinal));

    private static int ChangeDirectory(ShellContext context, string path, string target)
    {
        if (Directory.Exists(target)) return 0;
        var reason = File.Exists(target) ? "Not a directory" : "No such file or directory";
        context.ErrorLine($"bash: line 2: cd: {path}: {reason}");
        return 1;
    }

    private static ShellCommand? PlanSource(string[] args, string workingDirectory)
    {
        if (args[0] is "echo" or "basename" or "dirname") return Text(args);
        if (!ShellContext.SupportsPath(workingDirectory)) return null;
        // Patterns may look like absolute paths, e.g. a word boundary or a URL fragment.
        if (args[0] is "rg" or "find") return SearchCommands.TryPlan(args);
        if (args[0] is "sort" or "uniq" or "cut") return TextStage.TryPlanFile(args);
        if (args[0] == "grep" ? !ShellContext.SupportsPath(args[^1]) : !Array.TrueForAll(args, ShellContext.SupportsPath)) return null;
        return args switch
        {
            ["pwd"] or ["pwd", "-L"] => PrintDirectory,
            ["test", var op, var path] => Test(op, path),
            ["[", var op, var path, "]"] => Test(op, path),
            ["ls" or "cat" or "head" or "tail" or "wc" or "grep" or "sed", ..] => FileCommands.TryPlan(args),
            ["git", ..] => GitCommands.TryPlan(args, workingDirectory),
            _ => null,
        };
    }

    private static int PrintDirectory(ShellContext context)
    {
        context.WriteLine(context.CurrentDirectory());
        return 0;
    }

    private static ShellCommand? Test(string op, string path)
    {
        if (op is not ("-f" or "-d" or "-e") || path.Length == 0) return null;
        return context =>
        {
            var full = context.ResolvePath(path);
            if (!Path.Exists(full)) return 1;
            if (File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint)
                && File.ResolveLinkTarget(full, returnFinalTarget: true) is { } target)
            {
                full = target.FullName;
            }
            var exists = op switch
            {
                "-f" => File.Exists(full),
                "-d" => Directory.Exists(full),
                _ => Path.Exists(full),
            };
            return exists ? 0 : 1;
        };
    }

    private static ShellCommand? Text(string[] args)
    {
        if (args[0] == "echo")
        {
            var start = args is [_, "-n", ..] ? 2 : 1;
            if (args.Length > start && args[start].StartsWith('-')) return null;
            return context =>
            {
                var value = string.Join(' ', args, start, args.Length - start);
                if (start == 1) context.WriteLine(value);
                else context.Write(value);
                return 0;
            };
        }

        var path = args switch
        {
            [_, var name] when !name.StartsWith('-') => name,
            [_, "--", var name] => name,
            _ => null,
        };
        if (string.IsNullOrEmpty(path) || path.Contains('\\') || path.StartsWith("//", StringComparison.Ordinal)) return null;
        var trimmed = path.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        var result = args[0] switch
        {
            "basename" => trimmed.Length == 0 ? "/" : trimmed[(slash + 1)..],
            _ when slash < 0 && trimmed.Length > 0 => ".",
            _ when slash <= 0 => "/",
            _ => trimmed[..slash].TrimEnd('/'),
        };
        return context =>
        {
            context.WriteLine(result);
            return 0;
        };
    }

    internal static async Task<BashResult> RunAsync(ShellCommand command, string workingDirectory, int timeoutSeconds,
        TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds), timeProvider);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        var output = new ShellOutputBuffer(stripInitialBom: true);
        var context = new ShellContext(workingDirectory, output, stop.Token, timeProvider);
        int? exitCode = null;
        try
        {
            // The caller holds its permission lock until we return a task. Native calls may also outlive cancellation.
            var work = Task.Run(() => command(context), stop.Token);
            exitCode = await work.WaitAsync(stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            lock (output) output.Append(error.Message);
            exitCode = 1;
        }
        cancellationToken.ThrowIfCancellationRequested();
        lock (output) return output.Result(exitCode, timeout.IsCancellationRequested);
    }
}
