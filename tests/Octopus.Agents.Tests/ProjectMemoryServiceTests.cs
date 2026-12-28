using Octopus.Agents.Memory;
using Octopus.Core.Memory;

namespace Octopus.Agents.Tests;

/// <summary>Tests for Issue #79 cross-agent project memory (non-destructive AGENTS.md handling, 3-tier inheritance, and CLI/ACP launch injection).</summary>
public sealed class ProjectMemoryServiceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus-memory-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public void AgentMemory_PreviewsBothGlobalStoresAndWorktreeRules_WithoutWritingOrExpandingPointers()
    {
        var data = Path.Combine(_root, "data");
        var project = Path.Combine(_root, "project");
        var other = Path.Combine(_root, "other");
        var service = new ProjectMemoryService(Path.Combine(data, "memory", "global.md"));
        Assert.Empty(AgentMemory.Read(service, data, project));
        Assert.Empty(Directory.GetFileSystemEntries(_root));
        Directory.CreateDirectory(project);
        Directory.CreateDirectory(other);
        var instructions = Path.Combine(project, "AGENTS.md");
        File.WriteAllText(instructions, "Use English");
        Assert.True(service.SaveAndSync(project, "Global", "Project").Succeeded);
        File.AppendAllText(instructions, "\nKeep this too");
        var original = File.ReadAllText(instructions);
        File.WriteAllText(Path.Combine(data, "MEMORY.md"), "From settings");
        File.WriteAllText(Path.Combine(project, "CLAUDE.md"), "Ignored");
        File.WriteAllText(Path.Combine(other, "CLAUDE.md"), "@AGENTS.md");
        var effective = AgentMemory.Read(service, data, project);
        Assert.Equal(["memory/global.md", "MEMORY.md", ".octopus/memory.md", "AGENTS.md"], effective.Select(f => f.Source));
        Assert.Equal(["Global", "From settings", "Project"], effective.Take(3).Select(f => f.Text));
        Assert.Contains("Use English", effective[3].Text);
        Assert.Contains("Keep this too", effective[3].Text);
        Assert.DoesNotContain("memory-ref", effective[3].Text);
        Assert.Equal(original, File.ReadAllText(instructions));
        File.WriteAllText(Path.Combine(data, "MEMORY.md"), "Global\r\n");
        var duplicate = AgentMemory.Preview(service, data, other);
        Assert.Equal("Global", Assert.Single(duplicate.Fragments).Text);
        Assert.Contains(new AgentMemoryNotice("MEMORY.md", AgentMemoryIssue.Duplicate), duplicate.Notices);
        Assert.Contains(new AgentMemoryNotice("CLAUDE.md", AgentMemoryIssue.Pointer), duplicate.Notices);
        File.WriteAllText(Path.Combine(other, "CLAUDE.md"), "Alternate\n@another.md");
        var fallback = AgentMemory.Read(service, data, other);
        Assert.Equal(["Global", "Alternate\n@another.md"], fallback.Select(f => f.Text));
        Assert.Equal("CLAUDE.md", fallback[1].Source);
        Assert.Equal(effective[0].Version, fallback[0].Version);
    }

    [Fact]
    public void AgentMemory_IgnoresManagedStubsAndInvalidOrOversizedResources()
    {
        var project = Path.Combine(_root, "project");
        Directory.CreateDirectory(project);
        var service = new ProjectMemoryService(Path.Combine(_root, "memory", "global.md"));
        Assert.True(service.SaveAndSync(project, "", "Only project text").Succeeded);
        File.WriteAllBytes(Path.Combine(_root, "MEMORY.md"), [0xff, 0xfe]);
        File.WriteAllText(service.GlobalMemoryPath, new string('a', AgentResourceFile.MaximumBytes + 1));
        var preview = AgentMemory.Preview(service, _root, project);
        Assert.Equal("Only project text", Assert.Single(preview.Fragments).Text);
        Assert.Contains(new AgentMemoryNotice("memory/global.md", AgentMemoryIssue.TooLarge), preview.Notices);
        Assert.Contains(new AgentMemoryNotice("MEMORY.md", AgentMemoryIssue.Unreadable), preview.Notices);
        Assert.Contains(new AgentMemoryNotice("AGENTS.md", AgentMemoryIssue.Pointer), preview.Notices);
        File.AppendAllText(Path.Combine(project, "AGENTS.md"), "\nPreserve real instructions");
        Assert.Equal("Preserve real instructions", AgentMemory.Read(service, _root, project)[1].Text);
        Assert.Null(AgentResourceFile.Read(project, Path.Combine(_root, "MEMORY.md")));
    }

    [Fact]
    public void AgentMemory_DoesNotReadThroughLinkedProjectFilesOrFolders()
    {
        var service = new ProjectMemoryService(Path.Combine(_root, "memory", "global.md"));
        var project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
        var outside = Path.Combine(other, "memory.md");
        File.WriteAllText(outside, "Other project");
        File.WriteAllText(Path.Combine(project, "CLAUDE.md"), "In scope");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(project, ".octopus"), other);
            File.CreateSymbolicLink(Path.Combine(project, "AGENTS.md"), outside);
        }
        catch (Exception e) when (e is UnauthorizedAccessException || e.HResult == unchecked((int)0x80070522))
        {
            Assert.Skip("The account cannot create symbolic links.");
        }
        var preview = AgentMemory.Preview(service, _root, project);
        var fragment = Assert.Single(preview.Fragments);
        Assert.Equal("CLAUDE.md", fragment.Source);
        Assert.Equal("In scope", fragment.Text);
        Assert.Contains(new AgentMemoryNotice(".octopus/memory.md", AgentMemoryIssue.UnsafePath), preview.Notices);
        Assert.Contains(new AgentMemoryNotice("AGENTS.md", AgentMemoryIssue.UnsafePath), preview.Notices);
        Assert.Contains(new AgentMemoryNotice("CLAUDE.md", AgentMemoryIssue.Fallback), preview.Notices);
    }

    [Theory]
    [InlineData("AGENTS.md")]
    [InlineData("CLAUDE.md")]
    public void AgentMemory_ReadsOnlyTheInstructionPrefixAndReportsItsSource(string file)
    {
        var service = new ProjectMemoryService(Path.Combine(_root, "memory", "global.md"));
        var path = Path.Combine(_root, file);
        var prefix = new string('文', AgentMemory.InstructionLimit);
        File.WriteAllText(path, "\uFEFF" + prefix);
        var exact = AgentMemory.Preview(service, _root, _root);
        Assert.Equal(prefix, Assert.Single(exact.Fragments).Text);
        Assert.DoesNotContain(exact.Notices, n => n.Issue == AgentMemoryIssue.Truncated);

        File.AppendAllText(path, new string('x', AgentResourceFile.MaximumBytes));
        var preview = AgentMemory.Preview(service, _root, _root);
        Assert.Equal(prefix, Assert.Single(preview.Fragments).Text);
        Assert.Contains(new AgentMemoryNotice(file, AgentMemoryIssue.Truncated), preview.Notices);

        File.WriteAllText(path, prefix[..^1] + "🐙");
        Assert.Equal(prefix[..^1], Assert.Single(AgentMemory.Read(service, _root, _root)).Text);
    }

    [Fact]
    public void Issue79_ReferenceMode_NeverOverwritesUserAgentsMd_And_IsIdempotent()
    {
        var globalPath = Path.Combine(_root, "data", "memory", "global.md");
        var projectDir = Path.Combine(_root, "project");
        Directory.CreateDirectory(projectDir);

        var userAgentsPath = Path.Combine(projectDir, "AGENTS.md");
        File.WriteAllText(userAgentsPath, "# Custom Repo Rules\n- Never touch legacy/\n");

        var service = new ProjectMemoryService(globalPath);
        var state = service.Inspect(projectDir);
        Assert.True(state.HasExistingUserAgentsMd);
        Assert.False(state.ExistingAgentsMdReferencesOctopus);

        var res1 = service.SaveAndSync(projectDir, "Always write unit tests.", "Use pnpm instead of npm.", ProjectMemoryConflictStrategy.Reference);
        Assert.True(res1.Succeeded, res1.Error);
        Assert.Contains(userAgentsPath, res1.PreservedUserFiles);

        var agentsAfter1 = File.ReadAllText(userAgentsPath);
        Assert.Contains("Never touch legacy/", agentsAfter1);
        Assert.Contains("@.octopus/memory.md", agentsAfter1);
        Assert.Equal("@AGENTS.md\n", File.ReadAllText(Path.Combine(projectDir, "CLAUDE.md")));

        // Saving again must not duplicate the reference block
        var res2 = service.SaveAndSync(projectDir, "Always write unit tests.", "Use pnpm instead of npm.", ProjectMemoryConflictStrategy.Reference);
        Assert.True(res2.Succeeded);
        var agentsAfter2 = File.ReadAllText(userAgentsPath);
        Assert.Equal(agentsAfter1, agentsAfter2);
    }

    [Fact]
    public void Issue79_MergeMode_BacksUpUserAgentsMd_And_SeparateMode_LeavesRepoUntouched()
    {
        var globalPath = Path.Combine(_root, "data2", "memory", "global.md");
        var projMerge = Path.Combine(_root, "proj-merge");
        var projSeparate = Path.Combine(_root, "proj-separate");
        Directory.CreateDirectory(projMerge);
        Directory.CreateDirectory(projSeparate);

        File.WriteAllText(Path.Combine(projMerge, "AGENTS.md"), "Handwritten rule 1\n");
        File.WriteAllText(Path.Combine(projSeparate, "AGENTS.md"), "Untouched rule\n");

        var service = new ProjectMemoryService(globalPath);

        var mergeRes = service.SaveAndSync(projMerge, "Global rule", "Extra project rule", ProjectMemoryConflictStrategy.Merge);
        Assert.True(mergeRes.Succeeded, mergeRes.Error);
        Assert.True(File.Exists(Path.Combine(projMerge, ".octopus", "AGENTS.md.bak")));
        var mergedMemory = File.ReadAllText(Path.Combine(projMerge, ".octopus", "memory.md"));
        Assert.Contains("Handwritten rule 1", mergedMemory);
        Assert.Contains("Extra project rule", mergedMemory);

        var sepRes = service.SaveAndSync(projSeparate, "Global rule", "Standalone project rule", ProjectMemoryConflictStrategy.Separate);
        Assert.True(sepRes.Succeeded);
        Assert.Equal("Untouched rule\n", File.ReadAllText(Path.Combine(projSeparate, "AGENTS.md")));
        Assert.False(File.Exists(Path.Combine(projSeparate, "CLAUDE.md")));
    }

    [Fact]
    public void Issue79_ThreeTierInheritance_And_CliAcpLaunchInjection()
    {
        var globalPath = Path.Combine(_root, "data3", "memory", "global.md");
        var projectDir = Path.Combine(_root, "proj3");
        var cacheDir = Path.Combine(_root, "cache3");
        Directory.CreateDirectory(projectDir);

        var service = new ProjectMemoryService(globalPath);
        service.SaveAndSync(projectDir, "Global preference: concise answers.", "Project rule: use pnpm.", ProjectMemoryConflictStrategy.Separate);

        var effective = service.BuildEffectiveMemoryMarkdown(projectDir, "Bot role: release manager.");
        Assert.Contains("Global preference: concise answers.", effective);
        Assert.Contains("Project rule: use pnpm.", effective);
        Assert.Contains("Bot role: release manager.", effective);

        var claudeAttachment = service.PlanCliAttachment("claude", projectDir, cacheDir);
        Assert.NotNull(claudeAttachment);
        Assert.Contains("--append-system-prompt", claudeAttachment.Arguments);
        Assert.True(claudeAttachment.Environment.ContainsKey("OCTOPUS_SHARED_MEMORY_FILE"));

        var openCodeAttachment = service.PlanCliAttachment("opencode", projectDir, cacheDir);
        Assert.NotNull(openCodeAttachment);
        Assert.True(openCodeAttachment.Environment.TryGetValue("OPENCODE_CONFIG_CONTENT", out var ocJson));
        Assert.Contains("instructions", ocJson);
        Assert.Contains("memory.md", ocJson);

        var acpEnv = service.BuildAcpLaunchEnv("opencode", projectDir, cacheDir);
        Assert.NotNull(acpEnv);
        Assert.True(acpEnv.ContainsKey("OPENCODE_CONFIG_CONTENT"));
        Assert.True(acpEnv.ContainsKey("OCTOPUS_SHARED_MEMORY_FILE"));
    }
}
