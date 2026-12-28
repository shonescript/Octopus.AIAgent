using System.Diagnostics;

namespace Octopus.FreeHand.Shell;

public sealed class BackgroundJobRegistry : IAsyncDisposable
{
    private sealed class Job(Guid turnId) : IDisposable
    {
        internal string Id { get; } = Guid.NewGuid().ToString("N");
        internal Guid TurnId { get; } = turnId;
        internal CancellationTokenSource Stop { get; } = new();
        internal TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task StopAsync() => Task.WhenAll(Stop.CancelAsync(), Done.Task);

        public void Dispose() => Stop.Dispose();
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Job> _jobs = new(StringComparer.Ordinal);
    private readonly string _directory;
    private readonly Func<string, string> _redact;
    private readonly TimeProvider _clock;
    private DateTimeOffset _nextCleanup;
    private bool _disposed;

    public BackgroundJobRegistry(string sessionDirectory, Func<string, string> redact, TimeProvider? timeProvider = null)
    {
        _directory = Path.GetFullPath(sessionDirectory);
        _redact = redact;
        _clock = timeProvider ?? TimeProvider.System;
        CleanExpiredLogs();
    }

    public bool HasActiveJobs
    {
        get { lock (_gate) return _jobs.Count != 0; }
    }

    public static string LogPath(string sessionDirectory, string jobId)
    {
        if (!ValidId(jobId)) throw new ArgumentException("Invalid FreeHand job identifier.", nameof(jobId));
        var directory = Path.Combine(sessionDirectory, "jobs");
        var path = Path.Combine(directory, jobId + ".log");
        if (IsLink(sessionDirectory) || IsLink(directory) || IsLink(path)) throw new IOException("Unexpected FreeHand job log link.");
        return path;
    }

    private static bool ValidId(string id) => id.Length == 32 && Guid.TryParseExact(id, "N", out _);

    private static bool IsLink(string path) =>
        (Directory.Exists(path) || File.Exists(path)) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    private void CleanExpiredLogs()
    {
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            if (now < _nextCleanup) return;
            _nextCleanup = now.AddDays(1);
        }
        CleanExpiredLogs(_directory, now, id =>
        {
            lock (_gate) return _jobs.ContainsKey(id);
        });
    }

    internal static void CleanExpiredLogs(string directory, DateTimeOffset now, Func<string, bool>? isActive = null)
    {
        try
        {
            var folder = Path.Combine(directory, "jobs");
            if (!Directory.Exists(folder) || IsLink(directory) || IsLink(folder)) return;
            var cutoff = now.AddDays(-7).UtcDateTime;
            foreach (var path in Directory.EnumerateFiles(folder, "*.log"))
            {
                var id = Path.GetFileNameWithoutExtension(path);
                if (!ValidId(id) || IsLink(path) || File.GetLastWriteTimeUtc(path) >= cutoff) continue;
                if (isActive?.Invoke(id) == true) continue;
                File.Delete(path);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A file being inspected elsewhere must not prevent opening the session.
            Trace.TraceWarning("FreeHand log cleanup failed ({0}).", error.GetType().Name);
        }
    }

    public Task<BashResult> StartAsync(IFreeHandShell shell, string executable, string workingDirectory, BashRequest request,
        Action<BashResult> started, Action<BashResult> finished, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!request.Background) throw new ArgumentException("Expected a background Bash request.", nameof(request));
        Job job;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            job = new Job(request.TurnId);
            _jobs.Add(job.Id, job);
        }

        BackgroundJobLog? log = null;
        try
        {
            CleanExpiredLogs();
            var path = LogPath(_directory, job.Id);
            Directory.CreateDirectory(Path.Combine(_directory, "jobs"));
            log = new BackgroundJobLog(path, _redact);
            // Only startup belongs to the initiating turn. Cancelling a later turn must not signal this process.
            cancellationToken.ThrowIfCancellationRequested();
            job.Stop.Token.ThrowIfCancellationRequested();
            var running = shell.RunBackgroundAsync(executable, workingDirectory, request, log.Append, job.Stop.Token);
            return AnnounceAsync(job, running, log, started, finished);
        }
        catch
        {
            try
            {
                if (log is not null)
                {
                    log.Dispose();
                    File.Delete(LogPath(_directory, job.Id));
                }
            }
            finally
            {
                Remove(job);
            }
            throw;
        }
    }

    private async Task<BashResult> AnnounceAsync(Job job, Task<BashResult> running, BackgroundJobLog log,
        Action<BashResult> started, Action<BashResult> finished)
    {
        var launch = new BashResult(BashStatus.BackgroundStarted, null, "", false, job.Id);
        try
        {
            // Publish the start before observing even an immediately completed process.
            started(launch);
        }
        catch
        {
            var stop = job.Stop.CancelAsync();
            await ObserveAsync(job, running, log, null).ConfigureAwait(false);
            await stop.ConfigureAwait(false);
            throw;
        }
        _ = ObserveAsync(job, running, log, finished);
        return launch;
    }

    private async Task ObserveAsync(Job job, Task<BashResult> running, BackgroundJobLog log, Action<BashResult>? finished)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        BashResult result;
        try
        {
            using (log)
            {
                try
                {
                    result = await running.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (job.Stop.IsCancellationRequested)
                {
                    result = new(BashStatus.Stopped, null, "", false);
                }
                result = log.Complete(result) with { JobId = job.Id };
            }
        }
        catch (Exception error)
        {
            // This detached monitor owns the terminal notification. Do not log shell text or user paths.
            Trace.TraceError("FreeHand background command failed ({0}).", error.GetType().Name);
            result = new(BashStatus.Failed, null, "", true, job.Id);
        }
        try
        {
            finished?.Invoke(result);
        }
        catch (Exception error)
        {
            Trace.TraceError("FreeHand job completion callback failed ({0}).", error.GetType().Name);
        }
        finally
        {
            Remove(job);
        }
    }

    private void Remove(Job job)
    {
        lock (_gate)
        {
            _jobs.Remove(job.Id);
            job.Dispose();
            job.Done.TrySetResult();
        }
    }

    public async Task<bool> StopAsync(string jobId)
    {
        Task stop;
        lock (_gate)
        {
            if (!_jobs.TryGetValue(jobId, out var job)) return false;
            stop = job.StopAsync();
        }
        await stop.ConfigureAwait(false);
        return true;
    }

    public Task StopTurnAsync(Guid turnId)
    {
        lock (_gate) return Task.WhenAll(_jobs.Values.Where(job => job.TurnId == turnId).Select(static job => job.StopAsync()));
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            return new(Task.WhenAll(_jobs.Values.Select(static job => job.StopAsync())));
        }
    }
}
