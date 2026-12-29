using System.Text;
using System.Text.Json;
using Octopus.AiAgent;
using Octopus.App.AgentGui.InProcess;
using Octopus.App.AgentGui.Live;
using Octopus.App.Localization;
using Octopus.FreeHand;
using Octopus.InProcessAgents;
using Octopus.Plugins.Skills;
using Octopus.Runtime.AiAgent;

namespace Octopus.App.AgentGui.AiAgent;

internal sealed record AiAgentOperation(
    string Source, string Name, string Detail, string Version, CancellationToken Revoked,
    Func<CancellationToken, Task<AiAgentMcpResult>> ExecuteAsync, string? ArgumentsPreview = null);

internal sealed record AiAgentTurnContext(
    string Instructions,
    IReadOnlyList<AgentTool> Tools,
    Func<AgentToolRequest, AiAgentOperation?> Resolve);

// The MCP client belongs to the live session. The catalog and dispatch table belong to a single turn.
internal sealed class AiAgentSessionServices(
    AiAgentResources resources, string directory, AiAgentMcpSession mcp, Action<AiAgentResourceSnapshot, bool> publishResources) : IAsyncDisposable
{
    private const int InstructionLimit = 124_000;
    private static readonly AgentTool LoadSkill = new("load_skill",
        "Read an available skill's SKILL.md by exact id, or a text resource relative to that skill's directory.",
        JsonElement.Parse("""
            {"type":"object","properties":{"id":{"type":"string","minLength":1,"maxLength":512},
              "resource":{"type":"string","minLength":1,"maxLength":4096}},"required":["id"],"additionalProperties":false}
            """), "Octopus");

    internal void SetSelection(IReadOnlyList<string>? names) => mcp.SetSelection(names);

    internal async Task<AiAgentTurnContext> PrepareAsync(
        InProcessSubmission input, AiAgentDefinition definition, Action omitted, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var desktop = definition.AllowsContext("desktop");
        var useSystemSkills = input.SkillSelection.Contains(AwComposerState.SystemSkills);
        var loadSkills = useSystemSkills && definition.AllowsTool(LoadSkill.Name);
        var snapshot = desktop ? resources.Discover(directory, includeSkills: useSystemSkills)
            : new AiAgentResourceSnapshot(directory, loadSkills ? resources.DiscoverSkills(directory) : [], []);
        publishResources(snapshot, useSystemSkills);
        var instructions = new StringBuilder();
        foreach (var fragment in snapshot.Memory)
        {
            instructions.Append("\n[Memory: ").Append(fragment.Source).Append("]\n").Append(fragment.Text);
        }
        if (desktop && input.RoleInstructions is { Length: > 0 } role) instructions.Append("\n\n").Append(role);
        if (desktop && input.PluginContext is { Length: > 0 } context) instructions.Append("\n\n[Plugin context]\n").Append(context);
        if (desktop && input.SkillSelection.Any(name => name != AwComposerState.SystemSkills) && definition.AllowsTool(OfficeTool.Name))
        {
            var guides = await OfficeSkillCatalog.InstructionsAsync(input.SkillSelection, input.BuiltInSelection.Contains(OfficeTool.Name),
                cancellationToken).ConfigureAwait(false);
            instructions.Append("\n\n").Append(guides);
        }
        foreach (var id in desktop && useSystemSkills ? input.Skills.Distinct(StringComparer.Ordinal) : [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            var skill = resources.Load(snapshot, id);
            instructions.Append("\n\n[Selected skill: ").Append(skill.Name).Append(" | ").Append(skill.Source).Append("]\n").Append(skill.Text);
        }
        if (instructions.Length > InstructionLimit)
        {
            throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.AiAgentContextLimit));
        }
        var declarations = new List<AgentTool>();
        if (loadSkills && snapshot.Skills.Count > 0)
        {
            declarations.Add(LoadSkill);
            foreach (var line in snapshot.SkillDirectory.Split('\n'))
            {
                if (instructions.Length + line.Length + 1 > InstructionLimit)
                {
                    omitted();
                    break;
                }
                instructions.Append('\n').Append(line);
            }
        }

        var discoverMcp = definition.AllowedTools is null || definition.AllowedTools.Any(name => name.StartsWith("mcp_", StringComparison.Ordinal));
        var tools = discoverMcp ? await mcp.DiscoverAsync(cancellationToken).ConfigureAwait(false) : [];
        var dispatch = new Dictionary<string, AiAgentMcpTool>(StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            if (!definition.AllowsTool(tool.Name) || !dispatch.TryAdd(tool.Name, tool)) continue;
            declarations.Add(new(tool.Name, $"{tool.ServerName} / {tool.ToolName}: {tool.Description}",
                JsonElement.Parse(tool.InputSchemaJson), tool.Source));
        }

        return new(instructions.ToString(), declarations, Resolve);

        AiAgentOperation? Resolve(AgentToolRequest request)
        {
            if (request.Tool.Name == LoadSkill.Name)
            {
                if (!loadSkills) return null;
                var id = request.Arguments.GetProperty("id").GetString();
                var path = request.Arguments.TryGetProperty("resource", out var value) ? value.GetString() : null;
                if (string.IsNullOrEmpty(id)) return null;
                AgentSkillContent info;
                try
                {
                    info = resources.Describe(snapshot, id, path);
                }
                catch (InvalidOperationException)
                {
                    return null;
                }
                return new(info.Source, LoadSkill.Name, $"{info.Name} · {info.Resource}", info.Version, default, ct =>
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var content = resources.Load(snapshot, id, path, info.Version);
                        return Task.FromResult(new AiAgentMcpResult(true, "Completed", content.Text));
                    }
                    catch (InvalidOperationException)
                    {
                        return Task.FromResult(new AiAgentMcpResult(false, "Revoked",
                            AppLangResources.Get(AppLangResourceKind.AiAgentSkillUnavailable)));
                    }
                });
            }

            if (!dispatch.TryGetValue(request.Tool.Name, out var target) || target.Revoked.IsCancellationRequested) return null;
            var arguments = request.Arguments.GetRawText();
            return new($"{target.Source} · {target.ServerName}", target.ToolName, target.Target, target.Version, target.Revoked,
                ct => mcp.CallAsync(target, arguments, ct), AiAgentMcpSession.RedactArguments(arguments));
        }
    }

    internal static AiAgentOperation? ResolveExtension(AgentToolRequest request, AiAgentToolRegistration registration)
    {
        if (registration.Revoked.IsCancellationRequested) return null;
        var detail = InProcessHistory.Clean(request.Tool.Description);
        return new(request.Tool.Source, request.Tool.Name, detail, registration.Version, registration.Revoked, async token =>
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var output = await registration.ExecuteAsync(request, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                const int limit = 40_000;
                var text = InProcessHistory.Clean(output);
                if (text.Length <= limit) return new(true, "Completed", text);
                var count = char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
                return new(true, "Truncated", text[..count]);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException
                or HttpRequestException or TimeoutException or JsonException or NotSupportedException or InvalidDataException)
            {
                // Extension diagnostics can include arguments or credentials. Report only the outcome to the model and history.
                return new(false, "Failed", AppLangResources.Get(AppLangResourceKind.AiAgentToolFailed));
            }
        }, AiAgentMcpSession.RedactArguments(request.Arguments.GetRawText()));
    }

    internal static string? TaskMemory(IReadOnlyList<AgentMessage> messages, IReadOnlyList<AwWorkflowTaskItem> tasks)
    {
        // Checkpoints are derived from the validated model context each time. The UI timeline can contain deleted turns.
        if (messages.Count < 2 || messages.LastOrDefault(static m => m.Role == "user")?.Content is not { } text
            || !AwSessionTaskMemory.IsContinuation(text.Trim()))
        {
            return null;
        }
        var history = messages.Select(static message => new AwTimelineMessageItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Kind = message.Role == "user" ? AwTimelineItemKind.User : AwTimelineItemKind.Assistant,
            Text = message.Content,
        });
        return new AwSessionTaskMemory().Advance(history, tasks).Render();
    }

    public ValueTask DisposeAsync() => mcp.DisposeAsync();
}
