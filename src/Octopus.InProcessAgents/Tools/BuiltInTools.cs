using System.Collections.Immutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using Octopus.FreeHand;

namespace Octopus.InProcessAgents;

public sealed record ToolResult(string Status, string Output);

internal record ToolHandler(AgentTool Declaration, Func<JsonElement, bool> Accepts,
    Func<string, JsonElement, CancellationToken, Task<ToolResult>> ExecuteAsync);

internal sealed record BuiltInTool(
    AgentTool Declaration, Func<JsonElement, bool> Accepts, Func<string, JsonElement, CancellationToken, ToolResult> Execute)
    : ToolHandler(Declaration, Accepts, (directory, args, token) => Task.FromResult(Execute(directory, args, token)))
{
    internal const int OutputLimit = 40_000;
}

public static class BuiltInTools
{
    public const string Bash = "bash";
    public const string Subagent = "subagent";
    public static ImmutableHashSet<string> DefaultSelection { get; } = [Bash];

    public static AgentTool SubagentDeclaration { get; } = new(Subagent,
        "Delegate one self-contained task to an isolated AIAgent using the same model and approved tool selection. "
        + "It cannot see this conversation or delegate again. Include necessary context and the expected deliverable. "
        + "Waits for the final report. Each tool call needs its own authorization. Up to four tasks per turn.",
        JsonElement.Parse("""
            {
              "type": "object",
              "properties": {"task": {"type": "string", "minLength": 1, "maxLength": 16384}},
              "required": ["task"],
              "additionalProperties": false
            }
            """), "Octopus");

    internal static bool AcceptsSubagent(JsonElement args) =>
        args.ValueKind == JsonValueKind.Object && args.EnumerateObject().Count() == 1
        && args.TryGetProperty("task", out var task) && task.ValueKind == JsonValueKind.String
        && task.GetString() is { Length: <= 16_384 } text && !string.IsNullOrWhiteSpace(text) && !text.Contains('\0');

    // Bash has a separate request protocol for background jobs, timeouts and streaming.
    internal static ImmutableArray<ToolHandler> Local { get; } =
    [
        TextFileTools.Read, TextFileTools.Write, TextFileTools.Edit,
        WorkspaceSearchTools.List, WorkspaceSearchTools.Glob, WorkspaceSearchTools.Grep,
        WebTools.Search, WebTools.Fetch,
        new BuiltInTool(OfficeTool.Declaration, OfficeTool.Accepts, static (directory, arguments, token) =>
        {
            var result = OfficeTool.Execute(directory, arguments, token);
            return new(result.Status, result.Output);
        }),
    ];

    // These tools need the live turn's approval callbacks and cannot run as standalone operations.
    public static ImmutableArray<string> Names { get; } = [Bash, .. Local.Select(tool => tool.Declaration.Name), JavaScriptTool.Name, Subagent];

    private static readonly ImmutableArray<string> FreeHandNames = Names.Remove(OfficeTool.Name).Remove(JavaScriptTool.Name).Remove(Subagent);

    public static ImmutableArray<string> ForAgent(bool isAiAgent) => isAiAgent ? Names : FreeHandNames;

    public static bool IsReserved(string name) => Names.Contains(name);

    internal static bool IsLocal(string name, string source) =>
        Local.Any(tool => tool.Declaration.Name == name && tool.Declaration.Source == source);

    private static ToolHandler? Resolve(AgentToolRequest request) =>
        Local.FirstOrDefault(tool => ReferenceEquals(tool.Declaration, request.Tool) && tool.Accepts(request.Arguments));

    public static bool Accepts(AgentToolRequest request)
    {
        if (ReferenceEquals(request.Tool, JavaScriptTool.Declaration)) return JavaScriptTool.Accepts(request.Arguments);
        if (ReferenceEquals(request.Tool, SubagentDeclaration)) return AcceptsSubagent(request.Arguments);
        return Resolve(request) is not null;
    }

    // Approval starts the operation under the policy lock. Keep all filesystem work on the worker.
    public static Task<ToolResult> ExecuteAsync(string directory, AgentToolRequest request, CancellationToken cancellationToken) =>
        ExecuteAsync(directory, request, forScript: false, cancellationToken);

    public static Task<ToolResult> ExecuteAsync(string directory, AgentToolRequest request, bool forScript, CancellationToken cancellationToken)
    {
        var tool = Resolve(request) ?? throw new ArgumentException("Invalid built-in tool request.", nameof(request));
        return Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var result = forScript && ReferenceEquals(tool, TextFileTools.Read)
                    ? TextFileTools.ReadFile(directory, request.Arguments, numberLines: false, cancellationToken)
                    : await tool.ExecuteAsync(directory, request.Arguments, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return result;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                or InvalidOperationException or NotSupportedException or RegexMatchTimeoutException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var message = error switch
                {
                    UnauthorizedAccessException => "Use an accessible workspace path without symbolic links.",
                    FileNotFoundException or DirectoryNotFoundException => "File or directory not found.",
                    IOException => "Could not access the file or directory.",
                    RegexMatchTimeoutException => "Search timed out. Narrow the pattern or search path.",
                    _ => error.Message,
                };
                return new ToolResult("Failed", message.Length > 2000 ? message[..2000] : message);
            }
        }, cancellationToken);
    }
}
