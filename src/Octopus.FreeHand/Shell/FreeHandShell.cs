using System.Diagnostics;
using System.Text;
using Octopus.Platform;

namespace Octopus.FreeHand.Shell;

public interface IFreeHandShell
{
    // Start synchronously so the caller can serialize process creation with permission changes.
    Task<BashResult> RunAsync(string executable, string workingDirectory, BashRequest request, CancellationToken cancellationToken);

    // Non-streaming implementations can return all their output in the final result.
    Task<BashResult> RunBackgroundAsync(string executable, string workingDirectory, BashRequest request,
        Action<ReadOnlyMemory<char>> writeOutput, CancellationToken cancellationToken) =>
        RunAsync(executable, workingDirectory, request, cancellationToken);
}

public sealed class FreeHandShell(TimeProvider? timeProvider = null) : IFreeHandShell
{
    internal const int OutputLimit = 40_000;
    private const string TruncationMarker = "\n…\n";

    // Inheriting only these variables also excludes provider credentials, shell functions and startup hooks.
    private static readonly string[] InheritedVariables =
    [
        "PATH", "HOME", "USER", "LOGNAME", "SHELL", "LANG", "LC_ALL", "LC_CTYPE", "TZ", "TMPDIR", "TMP", "TEMP",
        "SystemRoot", "WINDIR", "COMSPEC", "PATHEXT", "USERPROFILE", "USERNAME", "HOMEDRIVE", "HOMEPATH",
        "LOCALAPPDATA", "APPDATA", "PROGRAMDATA", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432",
        "DOTNET_ROOT", "JAVA_HOME", "GOROOT", "GOPATH", "CARGO_HOME", "RUSTUP_HOME", "ANDROID_HOME",
    ];

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public static string BashPath(string path)
    {
        if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/')
        {
            return $"/{char.ToLowerInvariant(path[0])}{path[2..].Replace('\\', '/')}";
        }
        return path.StartsWith(@"\\", StringComparison.Ordinal) ? path.Replace('\\', '/') : path;
    }

    public Task<BashResult> RunAsync(string executable, string workingDirectory, BashRequest request, CancellationToken cancellationToken) =>
        StartAsync(executable, workingDirectory, request, null, cancellationToken);

    Task<BashResult> IFreeHandShell.RunBackgroundAsync(string executable, string workingDirectory, BashRequest request,
        Action<ReadOnlyMemory<char>> writeOutput, CancellationToken cancellationToken) =>
        StartAsync(executable, workingDirectory, request, writeOutput, cancellationToken);

    private Task<BashResult> StartAsync(string executable, string workingDirectory, BashRequest request,
        Action<ReadOnlyMemory<char>>? writeOutput, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(executable)) throw new ArgumentException("Expected an absolute Bash path.", nameof(executable));
        if (!Path.IsPathFullyQualified(workingDirectory) || !Directory.Exists(workingDirectory)) throw new DirectoryNotFoundException();
        if (request.Background != (writeOutput is not null) || request.TimeoutSeconds is < 1 or > 86400
            || string.IsNullOrWhiteSpace(request.Command) || request.Command.Contains('\0'))
        {
            throw new ArgumentException("Invalid Bash request.", nameof(request));
        }

        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.Environment.Clear();
        foreach (var name in InheritedVariables)
        {
            if (Environment.GetEnvironmentVariable(name) is { } value) info.Environment[name] = value;
        }
        if (Path.GetFileName(executable).Equals("bash.exe", StringComparison.OrdinalIgnoreCase)) info.Environment["LC_ALL"] = "C.UTF-8";
        info.ArgumentList.Add("--noprofile");
        info.ArgumentList.Add("--norc");
        info.ArgumentList.Add("-c");
        // Preserve the order of shell output while still draining diagnostics emitted before redirection.
        info.ArgumentList.Add("exec 2>&1\n" + request.Command.Replace("\r\n", "\n", StringComparison.Ordinal));

        cancellationToken.ThrowIfCancellationRequested();
        var process = OwnedProcess.Start(info);
        return MonitorAsync(process, request.TimeoutSeconds, writeOutput, cancellationToken);
    }

    private async Task<BashResult> MonitorAsync(OwnedProcess process, int timeoutSeconds,
        Action<ReadOnlyMemory<char>>? writeOutput, CancellationToken cancellationToken)
    {
        using var owned = process;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds), _timeProvider);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        owned.CloseStandardInput();
        var output = new StringBuilder();
        var truncated = false;
        async Task DrainAsync(Stream stream, CancellationToken token)
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            var buffer = new char[4096];
            try
            {
                while (await reader.ReadAsync(buffer, token).ConfigureAwait(false) is > 0 and var count)
                {
                    lock (output)
                    {
                        if (writeOutput is not null)
                        {
                            writeOutput(buffer.AsMemory(0, count));
                            continue;
                        }
                        output.Append(buffer, 0, count);
                        if (output.Length <= OutputLimit) continue;
                        output.Remove(OutputLimit / 2, output.Length - OutputLimit);
                        truncated = true;
                    }
                }
            }
            catch when (!token.IsCancellationRequested)
            {
                // A failed log writer must not leave a child blocked on a full pipe.
                await stop.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }

        var drain = Task.WhenAll(DrainAsync(owned.StandardOutput, stop.Token), DrainAsync(owned.StandardError, stop.Token));
        var timedOut = false;
        try
        {
            await owned.WaitForExitAsync(stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            timedOut = timeout.IsCancellationRequested;
        }
        // A child can outlive the shell and keep its output pipes open even after a normal exit.
        await owned.TerminateGroupAsync(TimeSpan.Zero, CancellationToken.None).ConfigureAwait(false);
        try
        {
            await drain.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (TimeoutException)
        {
            // A detached writer outside the process group must not hold up turn cancellation.
            lock (output)
            {
                writeOutput = null;
                truncated = true;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        var exitCode = timedOut ? null : owned.ExitCode;
        var status = timedOut ? BashStatus.TimedOut : exitCode == 0 ? BashStatus.Completed : BashStatus.Failed;
        lock (output)
        {
            if (truncated && output.Length == OutputLimit)
            {
                output.Remove(OutputLimit / 2, TruncationMarker.Length).Insert(OutputLimit / 2, TruncationMarker);
            }
            return new(status, exitCode, output.ToString().TrimEnd('\r', '\n'), truncated);
        }
    }
}
