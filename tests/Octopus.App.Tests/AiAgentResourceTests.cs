using AwAUI;
using Microsoft.Extensions.DependencyInjection;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.AiAgent;
using Octopus.App.Composition;
using Octopus.App.Settings.Skills;
using Octopus.Platform;
using Octopus.Plugins.Security;
using Octopus.Plugins.Skills;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class AiAgentResourceTests : IDisposable
{
    private readonly AwTestSession _session = AwTestApp.Fresh();
    private readonly string _project;

    public AiAgentResourceTests()
    {
        _project = Directory.CreateDirectory(Path.Combine(_session.Paths.Root, "worktree")).FullName;
        Directory.CreateDirectory(_session.Paths.Home);
        Directory.CreateDirectory(_session.Paths.DataDirectory);
        AwAppHost.Reset();
        AwAppHost.PlatformBackend = _session.Platform;
        AwAppHost.ConfigureOverrides = services =>
        {
            services.AddSingleton<IAppPaths>(_session.Paths);
            services.AddSingleton<ISettingsStore>(_session.Settings);
            services.AddSingleton(new UserHome(_session.Paths.Home));
            services.AddSingleton<ISecretStore>(new FileSecretStore(_session.Paths));
        };
    }

    public void Dispose()
    {
        AwAppHost.Reset();
        AwAppHost.ConfigureOverrides = null;
        AwAppHost.PlatformBackend = null;
        _session.Dispose();
    }

    [Fact]
    public void Registered_catalog_and_settings_share_priorities_and_reject_disappearing_skill_sources()
    {
        var resources = AwAppHost.Get<AiAgentResources>();
        var library = AwAppHost.Get<ISkillLibraryService>();
        Assert.Equal(Path.Combine(_session.Paths.DataDirectory, "skills"), library.GlobalLibraryDirectory);
        library.SaveSkill(new SkillSaveRequest("review", "Shared", "1.0", "library body", SkillInstallScope.UserGlobal));
        var folder = Directory.CreateDirectory(Path.Combine(_project, ".agents", "skills", "review")).FullName;
        File.WriteAllText(Path.Combine(folder, "SKILL.md"), "---\nname: review\ndescription: project rules\n---\nprivate body");
        File.WriteAllText(Path.Combine(folder, "guide.md"), "guide");

        var snapshot = resources.Discover(_project);
        var local = Assert.Single(snapshot.Skills, s => s.Name == "review" && s.IsDefault);
        var shared = Assert.Single(snapshot.Skills, s => s.Name == "review" && !s.IsDefault);
        Assert.Equal(AgentSkillOrigin.Configured, local.Origin);
        Assert.Equal(AgentSkillOrigin.Library, shared.Origin);
        Assert.Contains(local.Id, snapshot.SkillDirectory);
        Assert.DoesNotContain("private body", snapshot.SkillDirectory);
        Assert.Contains("private body", resources.Load(snapshot, local.Id).Text);
        var approval = resources.Describe(snapshot, local.Id, "guide.md");
        Assert.Empty(approval.Text);
        Assert.Equal("guide", resources.Load(snapshot, local.Id, "guide.md", approval.Version).Text);
        var builtin = Assert.Single(snapshot.Skills, s => s.Name == AwBuiltinSkills.Plugin && s.Origin == AgentSkillOrigin.Builtin);
        Assert.NotEmpty(resources.Load(snapshot, builtin.Id).Text);

        var page = new AwSkillsPageView { ProjectRoot = _project };
        using var mounted = _session.MountNode(page, new Size(1080, 720));
        _session.PumpFrames();
        Assert.NotNull(mounted.FindByAttribute("data-skill-id", local.Id));
        Assert.NotNull(mounted.FindByAttribute("data-skill-id", shared.Id));
        _session.Settings.Update(s => s.Agents.Customizations.SkillLocations.ForEach(l => l.Enabled = false));
        page.ScanSkills();
        _session.PumpFrames();
        Assert.Null(mounted.FindByAttribute("data-skill-id", local.Id));
        Assert.NotNull(mounted.FindByAttribute("data-skill-id", shared.Id));
        Assert.Throws<InvalidOperationException>(() => resources.Load(snapshot, local.Id, "guide.md", approval.Version));
        Assert.Equal(shared.Id, Assert.Single(resources.DiscoverSkills(_project), s => s.Name == "review").Id);
    }

    [Fact]
    public void Composer_keeps_skill_ids_in_both_pickers_and_distinguishes_a_matching_plugin_command()
    {
        AwAppHost.Get<ISkillLibraryService>().SaveSkill(
            new SkillSaveRequest("review", "Shared", "1.0", "library body", SkillInstallScope.UserGlobal));
        var snapshot = AwAppHost.Get<AiAgentResources>().Discover(_project);
        var skill = Assert.Single(snapshot.Skills, s => s.Name == "review");
        var composer = new AwComposerState { AgentId = "aiagent" };
        composer.SetAgentSkill(AwComposerState.SystemSkills, true);
        composer.ApplyAiAgentResources(snapshot);
        var picker = composer.MentionPicker;
        picker.PluginSlashCommandsProvider = static () =>
            [new AwMentionRow("plugin-review", "/review", "/review", AwMentionCategory.Commands, PluginSlashCommandId: "review")];
        picker.OpenSlashCommands("review");
        var row = Assert.Single(picker.DisplayRows, r => r.Source?.SkillName == skill.Id);
        Assert.Null(row.Source?.PluginSlashCommandId);
        Assert.Equal(skill.Id, picker.SelectedDisplayRow?.Source?.SkillName);
        Assert.False(string.IsNullOrWhiteSpace(row.BadgeText));
        Assert.Equal([AwMentionCategory.Skills, AwMentionCategory.Commands], picker.DisplayRows.Where(r => r.IsSectionHeader).Select(r => r.Category));
        Assert.Equal(2, picker.FilteredRows.Count);
        Assert.Contains(picker.DisplayRows, r => r.Source is { PluginSlashCommandId: "review", SkillName: null });
        picker.OpenMention("review");
        Assert.Contains(picker.DisplayRows, r => r.Category == AwMentionCategory.Skills && r.Source?.SkillName == skill.Id);
        composer.AddSkill(skill.Id);
        Assert.Equal(skill.Id, Assert.Single(composer.Skills));
        Assert.Equal("review", composer.SkillLabel(skill.Id));
    }

    [Fact]
    public void Tool_and_skill_choices_are_local_to_the_tab_and_reset_when_switching_agents()
    {
        var composer = new AwComposerState { AgentId = "aiagent" };
        composer.SetAgentSkill("office-pptx", true);
        composer.SetAgentSkill(AwComposerState.SystemSkills, true);
        composer.SetBuiltInTool("office", true);
        composer.AgentId = "AIAgent";
        Assert.True(composer.SystemSkillsEnabled);
        Assert.Contains("office", composer.SelectedBuiltInTools);
        var other = new AwComposerState { AgentId = "aiagent" };
        Assert.Empty(other.SelectedAgentSkills);
        Assert.Equal("bash", Assert.Single(other.SelectedBuiltInTools));

        composer.AgentId = "freehand";
        composer.SetAgentSkill("office-docx", true);
        composer.SetAgentSkill(AwComposerState.SystemSkills, true);
        composer.SetBuiltInTool("office", true);
        Assert.False(composer.CanUseSkills);
        Assert.Empty(composer.SelectedAgentSkills);
        Assert.Equal("bash", Assert.Single(composer.SelectedBuiltInTools));
        composer.MentionPicker.OpenSlashCommands();
        Assert.DoesNotContain(composer.MentionPicker.DisplayRows, row => row.Source?.SkillName is not null);
        composer.AgentId = "aiagent";
        Assert.Empty(composer.SelectedAgentSkills);
        composer.AgentId = "claude";
        Assert.True(composer.CanUseSkills);
    }

    [Fact]
    public void Disabling_system_skills_clears_draft_and_picker_even_if_an_older_discovery_finishes_later()
    {
        var resources = AwAppHost.Get<AiAgentResources>();
        AwAppHost.Get<ISkillLibraryService>().SaveSkill(
            new SkillSaveRequest("review", "Shared", "1.0", "library body", SkillInstallScope.UserGlobal));
        File.WriteAllText(Path.Combine(_project, "AGENTS.md"), "Worktree rules");
        var memoryOnly = resources.Discover(_project, includeSkills: false);
        Assert.Empty(memoryOnly.Skills);
        Assert.Empty(memoryOnly.SkillDirectory);
        Assert.Equal("Worktree rules", Assert.Single(memoryOnly.Memory).Text);
        var snapshot = resources.Discover(_project);
        var skill = Assert.Single(snapshot.Skills, s => s.Name == "review");
        var composer = new AwComposerState { AgentId = "aiagent" };
        var picker = composer.MentionPicker;
        picker.RefreshAiAgentResources = () => composer.ApplyAiAgentResources(snapshot);
        composer.ApplyAiAgentResources(memoryOnly);
        Assert.False(composer.CanUseSkills);
        Assert.Contains(memoryOnly.Memory[0].Source, composer.ContextSources, StringComparison.Ordinal);

        composer.SetAgentSkill("office-xlsx", true);
        Assert.False(composer.CanUseSkills);
        composer.SetAgentSkill(AwComposerState.SystemSkills, true);
        picker.OpenSlashCommands("review");
        Assert.Contains(picker.DisplayRows, row => row.Source?.SkillName == skill.Id);
        composer.AddSkill(skill.Id);
        Assert.Equal(skill.Id, Assert.Single(composer.Skills));

        composer.SetAgentSkill(AwComposerState.SystemSkills, false);
        Assert.Empty(composer.Skills);
        Assert.Equal("office-xlsx", Assert.Single(composer.SelectedAgentSkills));
        composer.ApplyAiAgentResources(snapshot);
        composer.AddSkill(skill.Id);
        Assert.False(composer.CanUseSkills);
        Assert.Empty(composer.Skills);
        Assert.NotNull(picker.AiAgentSkills);
        Assert.Empty(picker.AiAgentSkills);
        Assert.DoesNotContain(picker.DisplayRows, row => row.Source?.SkillName is not null);
        picker.OpenMention("review");
        Assert.DoesNotContain(picker.DisplayRows, row => row.Source?.SkillName is not null);

        composer.SetAgentSkill(AwComposerState.SystemSkills, true);
        Assert.Contains(picker.DisplayRows, row => row.Source?.SkillName == skill.Id);
        Assert.Empty(composer.Skills);
    }

    [Fact]
    public void Registered_memory_preview_and_model_snapshot_use_the_bound_worktree_and_reload_changes()
    {
        var resources = AwAppHost.Get<AiAgentResources>();
        var data = _session.Paths.DataDirectory;
        Directory.CreateDirectory(Path.Combine(data, "memory"));
        File.WriteAllText(Path.Combine(data, "memory", "global.md"), "Global");
        File.WriteAllText(Path.Combine(data, "MEMORY.md"), "Preferences");
        File.WriteAllText(Path.Combine(_project, "CLAUDE.md"), "Local");
        var snapshot = resources.Discover(_project);
        Assert.Equal(["Global", "Preferences", "Local"], snapshot.Memory.Select(m => m.Text));
        Assert.Contains(snapshot.Notices, n => n.Contains("CLAUDE.md", StringComparison.Ordinal));
        var page = new AwSkillsPageView { ProjectRoot = _project, InitialTab = "memory" };
        using var mounted = _session.MountNode(page, new Size(1080, 720));
        _session.PumpFrames();
        Assert.NotNull(mounted.FindByAttribute("data-slot", "aiagent-memory-preview"));
        Assert.NotNull(mounted.FindByAttribute("data-slot", "aiagent-memory-notice"));
        foreach (var fragment in snapshot.Memory)
        {
            Assert.NotNull(mounted.FindByAttribute("data-memory-source", fragment.Source));
        }
        Assert.False(File.Exists(Path.Combine(_project, "AGENTS.md")));
        File.WriteAllText(Path.Combine(_project, "AGENTS.md"), "New rules");
        File.WriteAllText(Path.Combine(data, "MEMORY.md"), "Global");
        Assert.Equal(["Global", "New rules"], resources.Discover(_project).Memory.Select(m => m.Text));
        Assert.Equal("Global", Assert.Single(resources.Discover(_session.Paths.Home).Memory).Text);
        File.WriteAllText(Path.Combine(_project, "AGENTS.md"), new string('x', 32_769));
        var truncated = resources.Discover(_project);
        Assert.Equal(32_768, truncated.Memory[^1].Text.Length);
        Assert.Contains(truncated.Notices, n => n.Contains("AGENTS.md", StringComparison.Ordinal));
    }
}
