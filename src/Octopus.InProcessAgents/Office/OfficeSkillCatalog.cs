using System.Collections.Immutable;
using System.Net;
using System.Text;
using Microsoft.Agents.AI;

namespace Octopus.InProcessAgents;

// Adapted from the pinned OfficeCLI skills (Apache-2.0). Only text is embedded. The agent never needs
// the submodule, a skill directory or script execution at runtime.
public static class OfficeSkillCatalog
{
    private const string Guidance = """
        Apply the selected Office guides to relevant requests only. Each example line is the command value
        for one call to the in-process office tool, e.g. {"command":"office view report.docx text"}.
        You may also send an array of literal arguments. Use workspace paths and supply only the user's data.
        Use office help <format> <element> for supported properties. Do not run these commands in a shell,
        install external programs, or attempt to bypass a missing tool or a denied operation.
        Inspect existing files before changes. Check results and report any unverified rendering or calculation.
        """;

    public static ImmutableArray<AgentInlineSkill> All { get; } =
    [
        Create("office", "Choose the appropriate format and inspect, create, edit and validate Office documents."),
        Create("office-docx", "Write and revise Word documents, reports, tables and styles."),
        Create("office-word-form", "Inspect, fill and construct structured Word forms and content controls."),
        Create("office-academic-paper", "Prepare academic papers with citations, equations, cross-references and a bibliography."),
        Create("office-xlsx", "Build and edit Excel workbooks, formulas, styles and charts."),
        Create("office-data-dashboard", "Turn tabular data into an Excel dashboard with KPIs, trends and charts."),
        Create("office-financial-model", "Build linked, auditable financial models and scenario analyses in Excel."),
        Create("office-pptx", "Plan, design and edit PowerPoint slides with consistent visual hierarchy."),
        Create("office-pitch-deck", "Build an investor pitch deck with evidence, financials and an explicit ask."),
        Create("morph-ppt", "Design continuous motion across PowerPoint slides with Morph transitions."),
        Create("morph-ppt-3d", "Design PowerPoint Morph scenes with existing 3D models, camera views and layout."),
    ];

    private static AgentInlineSkill Create(string name, string description)
    {
        using var stream = typeof(OfficeSkillCatalog).Assembly.GetManifestResourceStream($"OfficeSkills.{name}.md")
            ?? throw new InvalidDataException($"Missing embedded Office skill: {name}");
        using var reader = new StreamReader(stream);
        return new(name, description, reader.ReadToEnd(), license: "Apache-2.0");
    }

    public static async Task<string> InstructionsAsync(IReadOnlySet<string> selected, bool officeAvailable, CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        foreach (var skill in All)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!selected.Contains(skill.Frontmatter.Name)) continue;
            if (text.Length == 0)
            {
                text.AppendLine(Guidance);
                if (!officeAvailable)
                {
                    text.AppendLine("The office tool is disabled. Use these guides for advice only. Ask the user to enable office before editing.");
                }
            }
            // MAF encodes the inline instructions as XML. The model needs literal quotes and operators for command arguments.
            var content = await skill.GetContentAsync(cancellationToken).ConfigureAwait(false);
            text.AppendLine().AppendLine(WebUtility.HtmlDecode(content));
        }
        return text.ToString();
    }
}
