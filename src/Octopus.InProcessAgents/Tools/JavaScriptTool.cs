using System.Text.Json;
using Octopus.FreeHand;
using Octopus.FreeHand.Model;

namespace Octopus.InProcessAgents;

// The desktop supplies the Jaunt adapter. The agent library owns the set of host functions and their contracts.
public delegate Task<string> JavaScriptEvaluator(string code, IReadOnlyCollection<string> functions,
    Func<string, JsonElement, CancellationToken, Task<string>> invokeAsync, CancellationToken cancellationToken);

public static class JavaScriptTool
{
    public const string Name = "javascript";
    private const int MaxCalls = 64;

    public static AgentTool Declaration { get; } = new(Name,
        "Run JavaScript in a fresh Jaunt engine. Returns console output and the final expression (objects as JSON). "
        + "No Node.js, browser, imports or subagent calls. Enabled file, web, office and bash tools are synchronous functions returning text. "
        + "Pass one argument object matching the tool schema or positional arguments in schema order, e.g. "
        + "JSON.parse(read_file('data.json')), write_file('out.txt', text), grep({pattern:'TODO', path:'src'}), "
        + "office('office view report.docx text') or bash('pwd'). read_file returns text without line numbers. "
        + "Up to 64 calls, each separately authorized. A denial, failure or truncated input stops the script. "
        + "Previous changes are not rolled back.",
        JsonElement.Parse("""
            {
              "type": "object",
              "properties": {
                "code": { "type": "string", "minLength": 1, "maxLength": 131072, "description": "JavaScript source code." }
              },
              "required": ["code"],
              "additionalProperties": false
            }
            """), "Octopus");

    public static bool Accepts(JsonElement args) =>
        args.ValueKind == JsonValueKind.Object && args.EnumerateObject().Count() == 1
        && args.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String
        && code.GetString() is { Length: <= 131_072 } text && !string.IsNullOrWhiteSpace(text);

    public static async Task<ToolResult> ExecuteAsync(FreeHandTurn turn, AgentToolRequest request, JavaScriptEvaluator evaluateAsync,
        Func<AgentToolRequest, CancellationToken, Task<ToolResult>> invokeToolAsync,
        Func<BashRequest, CancellationToken, Task<BashResult>> invokeBashAsync, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (turn.TurnId != request.TurnId || !turn.LocalTools.Contains(Name) || !ReferenceEquals(request.Tool, Declaration)
            || !Accepts(request.Arguments))
        {
            throw new ArgumentException("Invalid JavaScript tool request.", nameof(request));
        }

        // Only the original built-in declarations are callable. Never forward a script-supplied name to extension dispatch.
        var functions = BuiltInTools.Local.Where(tool => turn.LocalTools.Contains(tool.Declaration.Name))
            .ToDictionary(tool => tool.Declaration.Name, StringComparer.Ordinal);
        var names = functions.Keys.ToList();
        if (turn.BashAvailable && !turn.SimulateBash) names.Add(BuiltInTools.Bash);
        var calls = 0;
        try
        {
            var output = await evaluateAsync(request.Arguments.GetProperty("code").GetString() ?? "", names, InvokeAsync, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (output.Length <= BuiltInTool.OutputLimit) return new("Completed", output);
            var limit = char.IsHighSurrogate(output[BuiltInTool.OutputLimit - 1]) ? BuiltInTool.OutputLimit - 1 : BuiltInTool.OutputLimit;
            return new("Truncated", output[..limit]);
        }
        catch (InvalidDataException error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new("Failed", error.Message.Length > 2000 ? error.Message[..2000] : error.Message);
        }

        async Task<string> InvokeAsync(string name, JsonElement args, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (++calls > MaxCalls) throw new InvalidDataException("JavaScript host call limit exceeded.");
            var id = $"js-{Guid.NewGuid():N}";
            if (name == BuiltInTools.Bash && turn.BashAvailable && !turn.SimulateBash)
            {
                var input = Bind(args, ["command", "description", "timeout_s", "background"]);
                var bash = ToolArguments.ParseBash(turn.TurnId, id, input);
                var result = await invokeBashAsync(bash, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (result.Status == BashStatus.BackgroundStarted) return $"BackgroundStarted: {result.JobId}";
                if (result.Truncated) throw new InvalidDataException("bash output truncated. Narrow the command.");
                if (result.Status != BashStatus.Completed)
                {
                    throw new InvalidDataException($"bash {result.Status} (exit {result.ExitCode}): {result.Output}");
                }
                return result.Output;
            }

            if (!functions.TryGetValue(name, out var tool)) throw new InvalidDataException("Unavailable JavaScript host function.");
            var parameters = tool.Declaration.Schema.GetProperty("properties").EnumerateObject().Select(p => p.Name);
            var arguments = ToolArguments.Encode(Bind(args, parameters));
            if (!tool.Accepts(arguments)) throw new InvalidDataException($"Invalid arguments for {name}. Check the tool schema.");
            var response = await invokeToolAsync(new(turn.TurnId, id, tool.Declaration, arguments), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (response.Status == "Truncated") throw new InvalidDataException($"{name} output truncated. Narrow the request.");
            if (response.Status != "Completed") throw new InvalidDataException($"{name} {response.Status}: {response.Output}");
            return response.Output;
        }
    }

    private static Dictionary<string, object?> Bind(JsonElement args, IEnumerable<string> parameters)
    {
        if (args.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Expected JavaScript arguments.");
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (args.GetArrayLength() == 1 && args[0].ValueKind == JsonValueKind.Object)
        {
            foreach (var property in args[0].EnumerateObject())
            {
                if (!values.TryAdd(property.Name, property.Value)) throw new InvalidDataException("Duplicate tool argument.");
            }
            return values;
        }
        using var names = parameters.GetEnumerator();
        foreach (var argument in args.EnumerateArray())
        {
            if (!names.MoveNext()) throw new InvalidDataException("Too many arguments for the selected tool.");
            values.Add(names.Current, argument);
        }
        return values;
    }
}
