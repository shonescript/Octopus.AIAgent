using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Octopus.FreeHand.Shell;

// A filter receives stdout directly from the producer. Only the last stage writes to the bounded UI buffer.
internal abstract partial class TextStage(ShellContext context)
{
    protected ShellContext Context => context;
    protected abstract void Write(ReadOnlySpan<char> chunk);
    protected virtual int Finish() => 0;

    // A downstream limit or early exit must pass through upstream file and search error handlers unchanged.
    private sealed class EndOfPipeException(TextStage reader, string? diagnostic = null) : Exception
    {
        internal TextStage Reader => reader;
        internal string? Diagnostic => diagnostic;
    }

    protected void CloseInput(string? diagnostic = null) => throw new EndOfPipeException(this, diagnostic);

    internal static ShellCommand Pipe(ShellCommand source, Func<ShellContext, TextStage> create) => context =>
    {
        TextStage stage;
        try
        {
            stage = create(context);
        }
        catch (Exception error) when (error is RegexParseException or NotSupportedException)
        {
            context.ErrorLine("rg: " + error.Message);
            return 2;
        }
        try
        {
            // Bash's default pipeline status is the exit code of the rightmost command.
            _ = source(context.PipeTo(stage.Write, stage is Count { Bytes: true } counter ? counter.AddBytes : null));
            return stage.Finish();
        }
        catch (EndOfPipeException end) when (end.Reader == stage)
        {
            // An early reader such as head closes just its own upstream, including nested pipelines.
            if (end.Diagnostic is null) return stage.Finish();
            context.ErrorLine(end.Diagnostic);
            return 2;
        }
    };

    internal static ShellCommand? TryPlanFile(string[] args)
    {
        if (args.Length < 2 || args[^1] is "" or "-" || !ShellContext.SupportsPath(args[^1])) return null;
        var end = args.Length - 1;
        if (args[end - 1] == "--") end--;
        else if (args[^1].StartsWith('-')) return null;
        var factory = TryPlan(args[..end]);
        if (factory is null) return null;
        return ctx =>
        {
            var stage = factory(ctx);
            var path = ctx.ResolvePath(args[^1]);
            try
            {
                using var reader = new StreamReader(path, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false);
                Span<char> buffer = stackalloc char[8192];
                while (reader.Read(buffer) is > 0 and var count)
                {
                    ctx.Token.ThrowIfCancellationRequested();
                    stage.Write(buffer[..count]);
                }
                return stage.Finish();
            }
            catch (EndOfPipeException end) when (end.Reader == stage && end.Diagnostic is not null)
            {
                ctx.ErrorLine(end.Diagnostic);
                return 2;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                var message = error is FileNotFoundException or DirectoryNotFoundException ? "No such file or directory" : error.Message;
                ctx.ErrorLine($"{args[0]}: {args[^1]}: {message}");
                return args[0] == "sort" ? 2 : 1;
            }
        };
    }

    internal static Func<ShellContext, TextStage>? TryPlan(string[] args) => args switch
    {
        ["wc", "-l"] => static ctx => new Count(ctx, false),
        ["wc", "-c"] => static ctx => new Count(ctx, true),
        ["head" or "tail", ..] => PlanEnds(args),
        ["sort" or "uniq", ..] => PlanOrder(args),
        ["cut", ..] => PlanCut(args),
        ["grep" or "rg", ..] when FileCommands.ParseGrep(args, pipe: true) is { } search =>
            ctx => new MatchLines(ctx, search, args[0] == "rg"),
        ["sed", "-n", var range] when FileCommands.PrintRange(range) is { } bounds => ctx => new Print(ctx, bounds.First, bounds.Last),
        _ => null,
    };

    private static Func<ShellContext, TextStage>? PlanEnds(string[] args)
    {
        var count = 10;
        if (args.Length != 1)
        {
            var digits = args switch
            {
                [_, "-n", var n] => n.AsSpan(),
                [_, var n] when n.StartsWith("-n", StringComparison.Ordinal) => n.AsSpan(2),
                [_, var n] when n.StartsWith('-') => n.AsSpan(1),
                _ => default,
            };
            if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out count)) return null;
        }
        return args[0] == "head" ? ctx => new Head(ctx, count) : ctx => new Tail(ctx, count);
    }

    private sealed class Count(ShellContext context, bool bytes) : TextStage(context)
    {
        private long _total;

        internal bool Bytes => bytes;

        internal void AddBytes(long count) => _total += count;

        protected override void Write(ReadOnlySpan<char> chunk) =>
            _total += bytes ? Encoding.UTF8.GetByteCount(chunk) : chunk.Count('\n');

        protected override int Finish()
        {
            Context.WriteLine(_total.ToString(CultureInfo.InvariantCulture));
            return 0;
        }
    }

    private sealed class Head(ShellContext context, int remaining) : TextStage(context)
    {
        protected override void Write(ReadOnlySpan<char> chunk)
        {
            if (remaining == 0) CloseInput();
            var start = 0;
            while (chunk[start..].IndexOf('\n') is >= 0 and var offset)
            {
                start += offset + 1;
                if (--remaining != 0) continue;
                Context.Write(chunk[..start]);
                CloseInput();
            }
            Context.Write(chunk);
        }
    }

    private abstract class Lines(ShellContext context) : TextStage(context)
    {
        private readonly StringBuilder _pending = new();

        protected abstract void Line(string value, bool terminated);

        protected sealed override void Write(ReadOnlySpan<char> chunk)
        {
            while (!chunk.IsEmpty)
            {
                var end = chunk.IndexOf('\n');
                var length = end < 0 ? chunk.Length : end;
                if (_pending.Length + length > 8 * 1024 * 1024) CloseInput("Pipeline line exceeds 8 Mi characters.");
                if (end < 0)
                {
                    _pending.Append(chunk);
                    return;
                }
                var line = _pending.Length == 0 ? chunk[..end].ToString() : _pending.Append(chunk[..end]).ToString();
                _pending.Clear();
                Line(line, true);
                chunk = chunk[(end + 1)..];
            }
        }

        protected sealed override int Finish()
        {
            if (_pending.Length > 0) Line(_pending.ToString(), false);
            return Complete();
        }

        protected virtual int Complete() => 0;
    }

    private sealed class Tail(ShellContext context, int count) : Lines(context)
    {
        private readonly Queue<string> _lines = [];
        private int _size;
        private bool _terminated;

        protected override void Line(string value, bool terminated)
        {
            if (count == 0) return;
            if (_lines.Count == count) _size -= _lines.Dequeue().Length + 16;
            _lines.Enqueue(value);
            _size += value.Length + 16;
            _terminated = terminated;
            if (_size > 16 * 1024 * 1024) CloseInput("Input exceeds the in-process tail limit.");
        }

        protected override int Complete()
        {
            while (_lines.TryDequeue(out var line))
            {
                Context.Write(line);
                if (_terminated || _lines.Count > 0) Context.Write("\n");
            }
            return 0;
        }
    }

    private sealed class Print(ShellContext context, long first, long last) : Lines(context)
    {
        private long _number;

        protected override void Line(string value, bool terminated)
        {
            if (++_number < first || _number > last) return;
            Context.Write(value);
            if (terminated) Context.Write("\n");
        }
    }

    private sealed class MatchLines(ShellContext context, FileCommands.Grep search, bool ripgrep) : Lines(context)
    {
        private readonly Regex? _regex = search.Regex
            ? new Regex(search.Pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant |
                (search.Comparison == StringComparison.OrdinalIgnoreCase ? RegexOptions.IgnoreCase : 0), TimeSpan.FromSeconds(1))
            : null;
        private long _number;
        private long _matches;

        protected override void Line(string value, bool terminated)
        {
            _number++;
            if (!ripgrep && ShellContext.IsGitBash && value.EndsWith('\r')) value = value[..^1];
            try
            {
                if ((_regex?.IsMatch(value) ?? value.Contains(search.Pattern, search.Comparison)) == search.Invert) return;
            }
            catch (RegexMatchTimeoutException)
            {
                CloseInput("rg: regular expression timed out");
            }
            _matches++;
            if (search.Quiet)
            {
                if (terminated) CloseInput();
                return;
            }
            if (search.CountOnly) return;
            if (search.Numbers) Context.Write($"{_number}:");
            Context.WriteLine(value);
        }

        protected override int Complete()
        {
            if (!search.Quiet && search.CountOnly && (!ripgrep || _matches > 0)) Context.WriteLine(_matches.ToString(CultureInfo.InvariantCulture));
            return _matches > 0 ? 0 : 1;
        }
    }
}
