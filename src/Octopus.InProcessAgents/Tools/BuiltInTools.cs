using System.Collections.Immutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using Octopus.FreeHand;

namespace Octopus.InProcessAgents;

public sealed record ToolResult(string Status, string Output);

internal sealed record BuiltInTool(
    AgentTool Declaration, Func<JsonElement, bool> Accepts, Func<string, JsonElement, CancellationToken, ToolResult> Execute)
{
    internal const int OutputLimit = 40_000;
}

public static class BuiltInTools
{
    public const string Bash = "bash";
    public static ImmutableHashSet<string> DefaultSelection { get; } = [Bash];

    // Bash has a separate request protocol for background jobs, timeouts and streaming.
    internal static ImmutableArray<BuiltInTool> Local { get; } =
    [
        TextFileTools.Read, TextFileTools.Write, TextFileTools.Edit,
        WorkspaceSearchTools.List, WorkspaceSearchTools.Glob, WorkspaceSearchTools.Grep,
        new(OfficeTool.Declaration, OfficeTool.Accepts, static (directory, arguments, token) =>
        {
            var result = OfficeTool.Execute(directory, arguments, token);
            return new(result.Status, result.Output);
        }),
    ];

    // JavaScript needs the live turn's approval callbacks. It cannot run as a standalone file operation.
    public static ImmutableArray<string> Names { get; } = [Bash, .. Local.Select(tool => tool.Declaration.Name), JavaScriptTool.Name];

    private static readonly ImmutableArray<string> FreeHandNames = Names.Remove(OfficeTool.Name).Remove(JavaScriptTool.Name);

    public static ImmutableArray<string> ForAgent(bool isAiAgent) => isAiAgent ? Names : FreeHandNames;

    public static bool IsReserved(string name) => Names.Contains(name);

    internal static bool IsLocal(string name, string source) =>
        Local.Any(tool => tool.Declaration.Name == name && tool.Declaration.Source == source);

    private static BuiltInTool? Resolve(AgentToolRequest request) =>
        Local.FirstOrDefault(tool => ReferenceEquals(tool.Declaration, request.Tool) && tool.Accepts(request.Arguments));

    public static bool Accepts(AgentToolRequest request) => ReferenceEquals(request.Tool, JavaScriptTool.Declaration)
        ? JavaScriptTool.Accepts(request.Arguments) : Resolve(request) is not null;

    // Approval starts the operation under the policy lock. Keep all filesystem work on the worker.
    public static Task<ToolResult> ExecuteAsync(string directory, AgentToolRequest request, CancellationToken cancellationToken) =>
        ExecuteAsync(directory, request, forScript: false, cancellationToken);

    public static Task<ToolResult> ExecuteAsync(string directory, AgentToolRequest request, bool forScript, CancellationToken cancellationToken)
    {
        var tool = Resolve(request) ?? throw new ArgumentException("Invalid built-in tool request.", nameof(request));
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var result = forScript && ReferenceEquals(tool, TextFileTools.Read)
                    ? TextFileTools.ReadFile(directory, request.Arguments, numberLines: false, cancellationToken)
                    : tool.Execute(directory, request.Arguments, cancellationToken);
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
