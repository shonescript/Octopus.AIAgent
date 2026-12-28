namespace Octopus.FreeHand.Shell;

internal static class ShellBuiltins
{
    internal static ShellCommand? TryPlan(string command, string workingDirectory)
    {
        if (CommandParser.Parse(command) is not { } args) return null;
        if (args[0] is "echo" or "basename" or "dirname") return Text(args);
        if (!ShellContext.SupportsPath(workingDirectory)) return null;
        // Patterns may look like absolute paths, e.g. a word boundary or a URL fragment.
        if (args[0] is "rg" or "find") return SearchCommands.TryPlan(args);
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
        var output = new ShellOutputBuffer();
        var context = new ShellContext(workingDirectory, output, stop.Token);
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
