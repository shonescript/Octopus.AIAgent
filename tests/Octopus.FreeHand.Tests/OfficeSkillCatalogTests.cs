using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.InProcessAgents;

namespace Octopus.FreeHand.Tests;

public sealed class OfficeSkillCatalogTests
{
    private static readonly string[] Expected =
    [
        "office", "office-docx", "office-word-form", "office-academic-paper", "office-xlsx", "office-data-dashboard",
        "office-financial-model", "office-pptx", "office-pitch-deck", "morph-ppt", "morph-ppt-3d",
    ];

    public static TheoryData<string> SkillNames => [.. Expected];

    [Fact]
    public void CatalogIncludesEveryAdaptedGuideExactlyOnce()
    {
        Assert.Equal(Expected.Order(StringComparer.Ordinal), OfficeSkillCatalog.All.Select(s => s.Frontmatter.Name).Order(StringComparer.Ordinal));
        Assert.All(OfficeSkillCatalog.All, skill =>
        {
            Assert.False(string.IsNullOrWhiteSpace(skill.Frontmatter.Description));
            Assert.Equal("Apache-2.0", skill.Frontmatter.License);
        });
        Assert.Contains("office", BuiltInTools.ForAgent(isAiAgent: true));
        Assert.DoesNotContain("office", BuiltInTools.ForAgent(isAiAgent: false));
    }

    [Fact]
    public async Task AllGuidesFitTheInstructionBudgetAndKeepLiteralArguments()
    {
        var token = TestContext.Current.CancellationToken;
        var instructions = await OfficeSkillCatalog.InstructionsAsync(Expected.ToHashSet(StringComparer.Ordinal), true, token);
        Assert.InRange(instructions.Length, 1, 100_000);
        Assert.DoesNotContain("officecli", instructions, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("&quot;", instructions);
        Assert.Contains("""--prop text="Launch readiness" """, instructions);
        Assert.Contains("""--commands '[{"op":"set","path":""", instructions);
        Assert.Contains(@"--prop formula='H = -2 \times \frac{1}{2}", instructions);
        foreach (var name in Expected)
        {
            var one = await OfficeSkillCatalog.InstructionsAsync(new HashSet<string> { name }, true, token);
            Assert.Contains(Examples(one).First()[0], instructions);
        }
    }

    [Fact]
    public async Task EmptyAndUnrecognizedSelectionsAddNoInstructions()
    {
        var token = TestContext.Current.CancellationToken;
        Assert.Empty(await OfficeSkillCatalog.InstructionsAsync(new HashSet<string>(), true, token));
        Assert.Empty(await OfficeSkillCatalog.InstructionsAsync(new HashSet<string> { "other-skill" }, false, token));
    }

    [Fact]
    public async Task SelectingAGuideWithOfficeDisabledOnlyProvidesAdvice()
    {
        var token = TestContext.Current.CancellationToken;
        var selected = new HashSet<string> { "office-word-form" };
        var advice = await OfficeSkillCatalog.InstructionsAsync(selected, false, token);
        Assert.Contains("office tool is disabled", advice);
        Assert.Contains("office create booking.docx", advice);
        Assert.DoesNotContain("office create readiness.docx", advice);
        var enabled = await OfficeSkillCatalog.InstructionsAsync(selected, true, token);
        Assert.DoesNotContain("office tool is disabled", enabled);
    }

    [Fact]
    public async Task CancellationIsObservedEvenWhenInlineContentIsCached()
    {
        var token = TestContext.Current.CancellationToken;
        var selected = new HashSet<string> { "office" };
        Assert.NotEmpty(await OfficeSkillCatalog.InstructionsAsync(selected, true, token));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        await stop.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OfficeSkillCatalog.InstructionsAsync(selected, true, stop.Token));
        Assert.Equal(stop.Token, error.CancellationToken);
    }

    [Theory]
    [MemberData(nameof(SkillNames))]
    public async Task EachGuideCanBuildAndValidateItsFirstExampleIndependently(string name)
    {
        var token = TestContext.Current.CancellationToken;
        var instructions = await OfficeSkillCatalog.InstructionsAsync(new HashSet<string> { name }, true, token);
        var blocks = Examples(instructions).ToArray();
        Assert.NotEmpty(blocks);
        Assert.StartsWith("office create ", blocks[0][0]);
        Assert.StartsWith("office validate ", blocks[0][^1]);
        var workspace = Directory.CreateTempSubdirectory("office skills ");
        try
        {
            foreach (var command in blocks[0])
            {
                var result = await OfficeTool.ExecuteAsync(workspace.FullName, Arguments(command), token);
                Assert.True(result.Status == "Completed", $"{name}: {command} returned {result.Status}: {result.Output}");
                Assert.DoesNotContain("Unsupported properties", result.Output);
            }
            Assert.Single(workspace.EnumerateFiles());
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }

    private static JsonElement Arguments(string command) => JsonElement.Parse(new JsonObject { ["command"] = command }.ToJsonString());

    // Later examples may need user-supplied assets. Check their syntax without opening any referenced files.
    private static IEnumerable<string[]> Examples(string instructions)
    {
        var sections = instructions.Split("```", StringSplitOptions.None);
        Assert.True(sections.Length % 2 == 1, "Unclosed example block.");
        for (var i = 1; i < sections.Length; i += 2)
        {
            var lines = sections[i].Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal("text", lines[0]);
            var commands = lines[1..];
            Assert.NotEmpty(commands);
            foreach (var command in commands)
            {
                Assert.StartsWith("office ", command);
                var parts = OfficeCommand.Arguments(Arguments(command).GetProperty("command"));
                if (parts[0] == "help") Assert.NotEmpty(OfficeHelp.Run(parts));
                else Assert.NotNull(OfficeCommand.Parse(parts));
            }
            yield return commands;
        }
    }
}
