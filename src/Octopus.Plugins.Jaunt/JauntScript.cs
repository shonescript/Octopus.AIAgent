using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Jaunt;

namespace Octopus.Plugins.Jaunt;

public static class JauntScript
{
    private const int MaxCodeLength = 128 * 1024;
    private const int MaxOutputLength = 128 * 1024;
    private const int MaxStringLength = 1024 * 1024;
    private static readonly TimeSpan TimeBudget = TimeSpan.FromSeconds(5);

    public static Task<string> RunAsync(string code, IReadOnlyCollection<string> functions,
        Func<string, JsonElement, CancellationToken, Task<string>> invokeAsync, CancellationToken cancellationToken) =>
        Task.Run(() => EvaluateAsync(code, functions, invokeAsync, cancellationToken), cancellationToken);

    private static async Task<string> EvaluateAsync(string code, IReadOnlyCollection<string> functions,
        Func<string, JsonElement, CancellationToken, Task<string>> invokeAsync, CancellationToken cancellationToken)
    {
        if (code.Length > MaxCodeLength) throw new InvalidDataException($"JavaScript source exceeds {MaxCodeLength} characters.");

        var output = new StringBuilder();
        var hasLine = false;
        string? rejection = null;
        ExceptionDispatchInfo? failure = null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var engine = new JsEngine(new JsEngineOptions
        {
            Profile = JsProfile.Standard,
            CompileOptions = new JsCompileOptions
            {
                MaxSourceLength = MaxCodeLength,
                MaxNestingDepth = 256,
                MaxNodes = 100_000,
                Timeout = TimeBudget,
            },
            Limits = new JsLimits
            {
                MaxInstructions = 10_000_000,
                MaxTrackedBytes = 64 * 1024 * 1024,
                MaxStackDepth = 512,
                MaxPendingJobs = 4096,
                MaxOutputBytes = 4 * MaxOutputLength,
                MaxStringLength = MaxStringLength,
            },
            UnhandledRejection = error => rejection ??= error.Reason,
        });

        // Bind names directly. No plugin SDK, module resolver or other host objects are installed in this realm.
        var stringify = JsValue.Undefined;
        var clock = new Stopwatch();
        foreach (var name in functions)
        {
            engine.SetFunction(name, (ref JsCallContext context) => Invoke(name, ref context), 0);
        }
        engine.SetFunction("console", Log, 0);

        clock.Start();
        budget.CancelAfter(TimeBudget);
        try
        {
            using var execution = engine.BeginExecution(new JsExecutionOptions { Mode = JsExecutionMode.Async }, budget.Token);
            stringify = execution.Evaluate("""
                globalThis.console = (write => ({log:write, info:write, warn:write, error:write, debug:write}))(console);
                JSON.stringify;
                """);
            var result = execution.Evaluate(code);
            if (result.IsPromise) result = await execution.AwaitAsync(result).ConfigureAwait(false);
            var last = result.IsObject && !result.IsFunction ? execution.ToJsonString(result) : result.ToString();
            execution.Complete();
            budget.Token.ThrowIfCancellationRequested();
            if (rejection is not null) throw new InvalidDataException($"Unhandled JavaScript rejection: {rejection}");
            if (!result.IsUndefined) Append(last, newLine: true);
            failure?.Throw();
            return output.ToString();
        }
        catch (Exception error) when (error is JsCompileException or JsException or JsLimitExceededException or JsAsyncRequiredException
            or JsConversionException or JsEngineFaultedException or OperationCanceledException)
        {
            failure?.Throw();
            cancellationToken.ThrowIfCancellationRequested();
            var message = error switch
            {
                JsCompileException parse => $"{parse.Code} at {parse.Line}:{parse.Column}: {parse.Description}",
                JsException js => $"{js.Name}: {js.ErrorMessage}",
                JsLimitExceededException limit => $"JavaScript {limit.Kind} limit exceeded.",
                JsEngineFaultedException fault => $"JavaScript engine stopped ({fault.Code}).",
                OperationCanceledException => "JavaScript execution timed out.",
                _ => error.Message,
            };
            throw new InvalidDataException(message);
        }

        JsValue Invoke(string name, ref JsCallContext context)
        {
            if (budget.IsCancellationRequested) return JsValue.Undefined;
            var serialized = context.Call(stringify, JsValue.Undefined, [context.CreateArray(context.Arguments)]);
            if (!serialized.IsString) throw context.TypeError("Expected JSON arguments.");
            JsonElement arguments;
            try
            {
                arguments = JsonElement.Parse(serialized.AsString());
            }
            catch (JsonException)
            {
                throw context.TypeError("Expected JSON arguments with at most 64 levels.");
            }
            if (arguments.ValueKind != JsonValueKind.Array) throw context.TypeError("Expected a JSON argument array.");

            // A synchronous JS call can wait for human approval. Only charge the time spent outside the host.
            budget.CancelAfter(Timeout.InfiniteTimeSpan);
            clock.Stop();
            if (budget.IsCancellationRequested || clock.Elapsed >= TimeBudget)
            {
                budget.Cancel();
                return JsValue.Undefined;
            }
            try
            {
                // The host owns cancellation and must finish its cleanup before the script can release its session.
                var value = invokeAsync(name, arguments, cancellationToken).GetAwaiter().GetResult();
                if (value.Length > MaxStringLength) throw new InvalidDataException("JavaScript host result exceeds the string limit.");
                budget.CancelAfter(TimeBudget - clock.Elapsed);
                clock.Start();
                return JsValue.From(value);
            }
            catch (Exception error)
            {
                // Abort the entire execution. Only the C# caller may observe or handle an exception from its callback.
                failure = ExceptionDispatchInfo.Capture(error);
                budget.Cancel();
                return JsValue.Undefined;
            }
        }

        JsValue Log(ref JsCallContext context)
        {
            if (budget.IsCancellationRequested) return JsValue.Undefined;
            for (var i = 0; i < context.ArgumentCount; i++)
            {
                var value = context[i];
                if (value.IsObject && !value.IsFunction) value = context.Call(stringify, JsValue.Undefined, [value]);
                if (!Append(value.ToString(), i == 0)) break;
            }
            if (context.ArgumentCount == 0) Append("", newLine: true);
            return JsValue.Undefined;
        }

        bool Append(string text, bool newLine)
        {
            if (hasLine) output.Append(newLine ? '\n' : ' ');
            hasLine = true;
            if (text.Length > MaxOutputLength - output.Length)
            {
                failure ??= ExceptionDispatchInfo.Capture(new InvalidDataException($"JavaScript output exceeds {MaxOutputLength} characters."));
                budget.Cancel();
                return false;
            }
            output.Append(text);
            return true;
        }
    }
}
