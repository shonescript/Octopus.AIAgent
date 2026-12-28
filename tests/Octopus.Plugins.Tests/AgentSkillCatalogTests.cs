using System.Text;
using Octopus.Agents.Memory;
using Octopus.Core.Plugins;
using Octopus.Core.Settings;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Skills;
using Xunit;

namespace Octopus.Plugins.Tests;

public sealed class AgentSkillCatalogTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("octopus-skills-").FullName;
    private readonly AgentCustomizationService _customizations;
    private readonly SkillLibraryService _library;
    private readonly string _project;
    private readonly PluginsDocument _state = new();
    private readonly List<CustomizationLocationSetting> _locations = [new() { Path = ".agents/skills", Enabled = true }];
    private readonly List<PluginPackage> _plugins = [];
    private readonly List<BundledSkill> _builtins = [];

    public AgentSkillCatalogTests()
    {
        _customizations = new AgentCustomizationService(_home);
        _library = new SkillLibraryService(Path.Combine(_home, "skills"), userHomeDirectory: _home);
        _project = Directory.CreateDirectory(Path.Combine(_home, "worktree")).FullName;
    }

    public void Dispose()
    {
        _library.Dispose();
        Directory.Delete(_home, recursive: true);
    }

    private IReadOnlyList<AgentSkill> Discover(string? root) =>
        AgentSkillCatalog.Discover(root, _customizations, _locations, _library, _builtins, _plugins, _state);

    private static string WriteSkill(string root, string name, string body)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        File.WriteAllText(Path.Combine(directory, "SKILL.md"),
            $"---\r\nname: Friendly {name}\r\ndescription: useful\r\n---\r\n{body}", Encoding.UTF8);
        return directory;
    }

    [Fact]
    public void TwoProjectsWithTwoWorktreesEach_ShareOnlyGlobalSkillsAndMemory()
    {
        var memory = new ProjectMemoryService(Path.Combine(_home, "memory", "global.md"));
        File.WriteAllText(Path.Combine(_home, "MEMORY.md"), "All worktrees");
        _library.SaveSkill(new SkillSaveRequest("shared", "", "1.0", "shared body", SkillInstallScope.UserGlobal));
        var catalogs = new List<IReadOnlyList<AgentSkill>>();
        foreach (var project in new[] { "project-one", "project-two" })
        {
            var main = Directory.CreateDirectory(Path.Combine(_home, project)).FullName;
            File.WriteAllText(Path.Combine(main, "AGENTS.md"), "main checkout only");
            WriteSkill(Path.Combine(main, ".agents", "skills"), "local", "main checkout only");
            foreach (var worktree in new[] { "alpha", "beta" })
            {
                var root = Directory.CreateDirectory(Path.Combine(main, "worktrees", worktree)).FullName;
                var marker = $"{project}-{worktree}";
                WriteSkill(Path.Combine(root, ".agents", "skills"), "local", marker);
                _library.SaveSkill(new SkillSaveRequest("project", "", "1.0", marker, SkillInstallScope.ProjectLocal, root));
                File.WriteAllText(Path.Combine(root, "AGENTS.md"), $"rules-{marker}");
                File.WriteAllText(Path.Combine(root, ".octopus", "memory.md"), $"memo-{marker}");

                var catalog = Discover(root);
                catalogs.Add(catalog);
                Assert.Equal(["local", "project", "shared"], catalog.Select(s => s.Name));
                foreach (var skill in catalog.Where(s => s.Scope == SkillInstallScope.ProjectLocal))
                {
                    var selected = AgentSkillCatalog.Resolve(catalog, catalog, skill.Id, null, load: true);
                    Assert.NotNull(selected);
                    Assert.Contains(marker, selected.Text);
                }
                var preview = AgentMemory.Preview(memory, _home, root);
                Assert.Empty(preview.Notices);
                Assert.Equal(["All worktrees", $"memo-{marker}", $"rules-{marker}"], preview.Fragments.Select(f => f.Text));
            }
        }
        Assert.Single(catalogs.Select(c => c[2].Id).Distinct());
        foreach (var previous in catalogs)
        {
            var approval = AgentSkillCatalog.Resolve(previous, previous, previous[0].Id, null, load: false);
            Assert.NotNull(approval);
            foreach (var current in catalogs.Where(c => c != previous))
            {
                Assert.Null(AgentSkillCatalog.Resolve(previous, current, previous[0].Id, null, load: true, approval.Version));
                Assert.Null(AgentSkillCatalog.Resolve(previous, current, previous[1].Id, null, load: true));
            }
        }
    }

    [Fact]
    public async Task Imported_project_skill_keeps_its_text_resources_local_to_the_worktree()
    {
        var directory = WriteSkill(_home, "import", "use the guide");
        File.WriteAllText(Path.Combine(directory, "guide.txt"), "Guide from folder");
        var result = await _library.ImportFromPathAsync(directory, SkillInstallScope.ProjectLocal, _project,
            TestContext.Current.CancellationToken);
        Assert.True(result.Succeeded, result.Error);
        var skills = Discover(_project);
        var skill = Assert.Single(skills);
        Assert.Equal("library/project", skill.Source);
        var call = AgentSkillCatalog.Resolve(skills, skills, skill.Id, "guide.txt", load: false);
        Assert.NotNull(call);
        var content = AgentSkillCatalog.Resolve(skills, Discover(_project), skill.Id, "guide.txt", load: true, call.Version);
        Assert.Equal("Guide from folder", content?.Text);
        Assert.Empty(Discover(null));
    }

    [Fact]
    public void Discover_UsesConfiguredOrderPerWorktreeAndKeepsDuplicateNamesBoundToTheirSources()
    {
        WriteSkill(Path.Combine(_project, ".agents", "skills"), "same", "local configured");
        WriteSkill(Path.Combine(_home, ".agents", "skills"), "same", "later location");
        _locations.Add(new CustomizationLocationSetting { Path = "~/.agents/skills", Enabled = true });
        _library.SaveSkill(new SkillSaveRequest("same", "", "1.0", "project", SkillInstallScope.ProjectLocal, _project));
        _library.SaveSkill(new SkillSaveRequest("same", "", "1.0", "global", SkillInstallScope.UserGlobal));
        _builtins.Add(new BundledSkill("same", WriteSkill(_home, "same", "builtin"), "builtin", "extra note"));
        var advertised = Discover(_project);
        Assert.Equal(["configured/project", "library/project", "library/user", "builtin"], advertised.Select(s => s.Source));
        Assert.Equal(advertised[0], Assert.Single(advertised, s => s.IsDefault));
        Assert.Equal("Friendly same", advertised[0].DisplayName);
        Assert.Equal("useful", advertised[0].Description);
        var refreshed = Discover(_project);
        Assert.Equal(advertised.Select(s => s.Id), refreshed.Select(s => s.Id));
        var builtin = AgentSkillCatalog.Resolve(advertised, refreshed, advertised[3].Id, null, load: true);
        Assert.NotNull(builtin);
        Assert.EndsWith("builtin\n\nextra note", builtin.Text);
        var other = Discover(Directory.CreateDirectory(Path.Combine(_home, "other")).FullName);
        Assert.Equal(["configured/user", "library/user", "builtin"], other.Select(s => s.Source));
        Assert.Equal(advertised[2].Id, other[1].Id);
        Assert.Null(AgentSkillCatalog.Resolve(advertised, other, advertised[0].Id, null, load: true));
        _locations.ForEach(location => location.Enabled = false);
        var disabled = Discover(_project);
        Assert.Equal("library/project", disabled.First(s => s.IsDefault).Source);
        Assert.Null(AgentSkillCatalog.Resolve(advertised, disabled, advertised[0].Id, null, load: true));
        _locations.Add(new CustomizationLocationSetting { Path = ".octopus/skills", Enabled = true });
        Assert.Equal(["configured/project", "library/user", "builtin"], Discover(_project).Select(s => s.Source));
    }

    [Fact]
    public void Resolve_RequiresAnAdvertisedResourceAndChecksItsVersionAfterApproval()
    {
        var directory = WriteSkill(Path.Combine(_project, ".agents", "skills"), "review", "private instructions");
        var docs = Directory.CreateDirectory(Path.Combine(directory, "docs")).FullName;
        var path = Path.Combine(docs, "说明.md");
        File.WriteAllText(path, "Resource text");
        var skills = Discover(_project);
        var skill = Assert.Single(skills);
        const string relative = "docs/说明.md";
        var approval = AgentSkillCatalog.Resolve(skills, skills, skill.Id, relative, load: false);
        Assert.NotNull(approval);
        Assert.Empty(approval.Text);
        Assert.Null(AgentSkillCatalog.Resolve(skills, skills, skill.Id, relative, load: true));
        var result = AgentSkillCatalog.Resolve(skills, Discover(_project), skill.Id, relative, load: true, approval.Version);
        Assert.NotNull(result);
        Assert.Equal("Resource text", result.Text);
        Assert.Null(AgentSkillCatalog.Resolve(skills, skills, skill.Id, null, load: true, approval.Version));
        Assert.Null(AgentSkillCatalog.Resolve([], skills, skill.Id, null, load: true));
        File.WriteAllText(path, "A changed resource");
        Assert.Null(AgentSkillCatalog.Resolve(skills, Discover(_project), skill.Id, relative, load: true, approval.Version));
        File.AppendAllText(Path.Combine(directory, "SKILL.md"), "updated");
        var changed = Discover(_project);
        Assert.Equal(skill.Id, changed[0].Id);
        Assert.NotEqual(skill.Version, changed[0].Version);
        Assert.Null(AgentSkillCatalog.Resolve(skills, changed, skill.Id, relative, load: true));
    }

    [Theory]
    [InlineData("SKILL.md", false)]
    [InlineData("SKILL.md", true)]
    [InlineData("guide.md", false)]
    [InlineData("guide.md", true)]
    public void Resolve_RejectsSameLengthChangesAfterTheModificationTimeIsRestored(string filename, bool replaceFile)
    {
        var directory = WriteSkill(Path.Combine(_project, ".agents", "skills"), "review", "read guide");
        var path = Path.Combine(directory, filename);
        var originalTime = DateTime.UnixEpoch.AddYears(50);
        File.WriteAllText(path, "original");
        File.SetLastWriteTimeUtc(path, originalTime);
        var advertised = Discover(_project);
        var id = Assert.Single(advertised).Id;
        var approval = AgentSkillCatalog.Resolve(advertised, advertised, id, filename, load: false);
        Assert.NotNull(approval);
        // Wait one filesystem clock tick. No read handle may keep the document locked during approval.
        Thread.Sleep(25);
        var target = replaceFile ? Path.Combine(directory, "replacement") : path;
        File.WriteAllText(target, "modified");
        File.SetLastWriteTimeUtc(target, originalTime);
        if (replaceFile) File.Move(target, path, overwrite: true);
        Assert.Equal(originalTime, File.GetLastWriteTimeUtc(path));
        Assert.Equal(8, new FileInfo(path).Length);
        var current = Discover(_project);
        Assert.Null(AgentSkillCatalog.Resolve(advertised, current, id, filename, load: true, approval.Version));
        var fresh = AgentSkillCatalog.Resolve(current, current, id, filename, load: false);
        Assert.NotNull(fresh);
        Assert.NotEqual(approval.Version, fresh.Version);
        Assert.Equal("modified", AgentSkillCatalog.Resolve(current, current, id, filename, load: true, fresh.Version)?.Text);
    }

    [Fact]
    public void Resolve_ChecksTheVersionOfTheSkillWhenApprovingOneOfItsReferences()
    {
        var directory = WriteSkill(Path.Combine(_project, ".agents", "skills"), "review", "first");
        var path = Path.Combine(directory, "SKILL.md");
        var modified = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(Path.Combine(directory, "note.txt"), "unchanged");
        var advertised = Discover(_project);
        var id = Assert.Single(advertised).Id;
        var approval = AgentSkillCatalog.Resolve(advertised, advertised, id, "note.txt", load: false);
        Assert.NotNull(approval);
        Thread.Sleep(25);
        WriteSkill(Path.Combine(_project, ".agents", "skills"), "review", "other");
        File.SetLastWriteTimeUtc(path, modified);
        Assert.Null(AgentSkillCatalog.Resolve(advertised, Discover(_project), id, "note.txt", load: true, approval.Version));
    }

    [Fact]
    public void Resolve_AnApprovedDirectoryCannotBeReplacedByALink()
    {
        var directory = WriteSkill(Path.Combine(_project, ".agents", "skills"), "review", "body");
        var refs = Directory.CreateDirectory(Path.Combine(directory, "refs")).FullName;
        var moved = Path.Combine(_home, "moved");
        File.WriteAllText(Path.Combine(refs, "guide.txt"), "Guide");
        var skills = Discover(_project);
        var id = Assert.Single(skills).Id;
        var approval = AgentSkillCatalog.Resolve(skills, skills, id, "refs/guide.txt", load: false);
        Assert.NotNull(approval);
        Directory.Move(refs, moved);
        try
        {
            Directory.CreateSymbolicLink(refs, moved);
        }
        catch (Exception e) when (e is UnauthorizedAccessException || e.HResult == unchecked((int)0x80070522))
        {
            Assert.Skip("The account cannot create symbolic links.");
        }
        Assert.Null(AgentSkillCatalog.Resolve(skills, Discover(_project), id, "refs/guide.txt", load: true, approval.Version));
    }

    [Fact]
    public void Resolve_LimitsReadsToPlainBoundedTextBelowTheSkill()
    {
        var directory = WriteSkill(Path.Combine(_project, ".agents", "skills"), "tools", "body");
        File.WriteAllText(Path.Combine(_project, "outside.txt"), "outside");
        File.WriteAllText(Path.Combine(directory, "oversize.txt"), new string('x', AgentResourceFile.MaximumBytes + 1));
        File.WriteAllBytes(Path.Combine(directory, "invalid.txt"), [0xff, 0xfe]);
        File.WriteAllText(Path.Combine(directory, "binary"), "a\0b");
        var skills = Discover(_project);
        var id = Assert.Single(skills).Id;
        var beforeReading = AgentSkillCatalog.Resolve(skills, skills, id, "invalid.txt", load: false);
        Assert.NotNull(beforeReading);
        Assert.Empty(beforeReading.Text);
        Assert.Null(AgentSkillCatalog.Resolve(skills, skills, id, "invalid.txt", load: true, beforeReading.Version));
        var binary = AgentSkillCatalog.Resolve(skills, skills, id, "binary", load: false);
        Assert.NotNull(binary);
        Assert.Null(AgentSkillCatalog.Resolve(skills, skills, id, "binary", load: true, binary.Version));
        foreach (var resource in new[] { "", "../../../outside.txt", "docs/../SKILL.md", "C:/file", "\\file", "SKILL.md:stream",
            "./SKILL.md", "oversize.txt", Path.Combine(_project, "outside.txt") })
        {
            Assert.Null(AgentSkillCatalog.Resolve(skills, skills, id, resource, load: false));
        }
        // Invalid bytes in the body do not affect discovery of its valid header.
        using (var file = File.Open(Path.Combine(directory, "SKILL.md"), FileMode.Append))
        {
            file.WriteByte(0xff);
        }
        var latest = Discover(_project);
        Assert.Equal("useful", Assert.Single(latest).Description);
        Assert.Null(AgentSkillCatalog.Resolve(latest, latest, id, null, load: true));
    }

    [Fact]
    public void Resolve_RejectsProjectLinksAndLinksInsideASkill()
    {
        var root = Path.Combine(_project, ".agents", "skills");
        var local = WriteSkill(root, "review", "local");
        var outside = WriteSkill(_home, "other", "unrelated");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(root, "external"), outside);
            Directory.CreateSymbolicLink(Path.Combine(local, "refs"), outside);
            File.CreateSymbolicLink(Path.Combine(local, "link.md"), Path.Combine(outside, "SKILL.md"));
        }
        catch (Exception e) when (e is UnauthorizedAccessException || e.HResult == unchecked((int)0x80070522))
        {
            Assert.Skip("The account cannot create symbolic links.");
        }
        var skills = Discover(_project);
        var id = Assert.Single(skills).Id;
        Assert.Null(AgentSkillCatalog.Resolve(skills, skills, id, "refs/SKILL.md", load: false));
        Assert.Null(AgentSkillCatalog.Resolve(skills, skills, id, "link.md", load: false));
    }

    [Fact]
    public void PluginSkill_RequiresEnabledPluginAndCurrentGrants()
    {
        const string plugin = "sample.docs";
        var folder = Path.Combine(_home, plugin);
        WriteSkill(folder, "docs", "Plugin skill");
        var manifest = new PluginManifest
        {
            Id = plugin,
            Name = "Documentation",
            Version = "1.0.0",
            Engines = new PluginEngines(1, null),
            Permissions = new PluginPermissions { Requests = [new PermissionRequest("git", PermissionRisk.Low, false, [])] },
            Contributes = new PluginContributions
            {
                Skills =
                [
                    new SkillContribution("docs", "Docs", null, "./docs/SKILL.md", PluginLocalized.Empty),
                    new SkillContribution("other", "Unsafe", null, "../other", PluginLocalized.Empty),
                ],
            },
        };
        WriteSkill(_home, "other", "not contributed");
        _plugins.Add(new PluginPackage(plugin, folder, PluginSource.Builtin, manifest, [], PluginStatus.Enabled));
        var skills = Discover(_project);
        var skill = Assert.Single(skills);
        Assert.Equal("plugin/sample.docs", skill.Source);
        _state.Plugins[plugin] = new PluginRecord { Enabled = true, Denied = ["git"] };
        Assert.Null(AgentSkillCatalog.Resolve(skills, Discover(_project), skill.Id, null, load: true));
        _state.Plugins[plugin] = new PluginRecord { Enabled = false };
        Assert.Empty(Discover(_project));
    }
}
