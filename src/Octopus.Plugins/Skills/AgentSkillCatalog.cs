using System.Security.Cryptography;
using System.Text;
using Octopus.Agents.Memory;
using Octopus.Core.Plugins;
using Octopus.Core.Settings;
using Octopus.FileSystem;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Runtime;

namespace Octopus.Plugins.Skills;

public enum AgentSkillOrigin
{
    Configured,
    Library,
    Builtin,
    Plugin,
}

public sealed record BundledSkill(string Name, string DirectoryPath, string Description, string? ExtraInstructions = null);

public sealed record AgentSkill(
    string Id,
    string Name,
    string DisplayName,
    string Description,
    string Source,
    string Version,
    bool IsDefault,
    AgentSkillOrigin Origin,
    SkillInstallScope Scope,
    string DirectoryPath)
{
    internal string Boundary { get; init; } = "";
    internal SkillFileStamp? FileStamp { get; init; }
    internal string? ExtraInstructions { get; init; }
}

public sealed record AgentSkillContent(string Id, string Name, string Source, string Resource, string Version, string Text);

internal sealed record SkillFileStamp(string Attributes, string? Identity);

/// <summary>Per-worktree view of skills. Metadata is safe to list without loading the instructions or referenced files.</summary>
public static class AgentSkillCatalog
{
    private const string Instructions = "SKILL.md";

    public static IReadOnlyList<AgentSkill> Discover(
        string? projectRoot,
        AgentCustomizationService? customizations,
        IEnumerable<CustomizationLocationSetting> locations,
        ISkillLibraryService library,
        IEnumerable<BundledSkill> builtins,
        IEnumerable<PluginPackage> packages,
        PluginsDocument state)
    {
        var skills = new List<AgentSkill>();
        var seenDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot)) projectRoot = null;
        var enabled = locations.Where(l => l is { Enabled: true } && !string.IsNullOrWhiteSpace(l.Path)).Select(l => l.Path);
        foreach (var item in customizations?.Discover(CustomizationKind.Skill, enabled, projectRoot, skillMetadataOnly: true) ?? [])
        {
            AddDirectory(item, AgentSkillOrigin.Configured);
        }
        if (library.GetProjectLibraryDirectory(projectRoot) is { } local)
        {
            AddLibrary(local, SkillInstallScope.ProjectLocal);
        }
        AddLibrary(library.GlobalLibraryDirectory, SkillInstallScope.UserGlobal);

        foreach (var builtin in builtins)
        {
            Add(builtin.Name, builtin.Name, builtin.Description, builtin.DirectoryPath, builtin.DirectoryPath, AgentSkillOrigin.Builtin,
                SkillInstallScope.UserGlobal, "builtin", extraInstructions: builtin.ExtraInstructions);
        }

        foreach (var package in packages)
        {
            if (package is not { Status: PluginStatus.Enabled, Manifest: { } manifest } || manifest.Contributes.Skills.Count == 0) continue;
            var record = state.Find(package.Id);
            var builtin = package.Source == PluginSource.Builtin;
            if (!(record?.Enabled ?? builtin)) continue;
            var grants = new PluginGrants(manifest, record, builtin, package.Source);
            if (manifest.Permissions.Requests.Any(r => !r.Optional && !grants.IsGranted(r))) continue;
            foreach (var contribution in manifest.Contributes.Skills)
            {
                var path = contribution.Path.Replace('\\', '/').TrimEnd('/');
                if (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
                if (!ValidResource(path)) continue;
                var directory = Path.Combine(package.Directory, path);
                if (Path.GetFileName(directory).Equals(Instructions, StringComparison.OrdinalIgnoreCase))
                {
                    directory = Path.GetDirectoryName(directory) ?? "";
                }
                if (!AgentResourceFile.IsSafeDirectory(package.Directory, directory)) continue;
                var header = AgentResourceFile.Read(package.Directory, Path.Combine(directory, Instructions), headerOnly: true);
                if (header is null) continue;
                var description = contribution.Description ?? SkillMarkdownCodec.Parse(header, contribution.Id).Description;
                Add(contribution.Id, contribution.Name, description, package.Directory, directory, AgentSkillOrigin.Plugin,
                    SkillInstallScope.UserGlobal, $"plugin/{package.Id}", manifest.Version);
            }
        }
        return skills;

        void AddLibrary(string root, SkillInstallScope scope)
        {
            foreach (var item in AgentCustomizationService.DiscoverSkillMetadata(root, scope, projectRoot))
            {
                AddDirectory(item, AgentSkillOrigin.Library);
            }
        }

        void AddDirectory(DiscoveredCustomization item, AgentSkillOrigin origin)
        {
            var project = item.Scope == SkillInstallScope.ProjectLocal;
            var source = origin == AgentSkillOrigin.Library ? "library" : "configured";
            Add(item.Name, item.DisplayName, item.Description, project ? projectRoot ?? item.LocationRoot : item.LocationRoot,
                item.SourcePath, origin, item.Scope, source + (project ? "/project" : "/user"));
        }

        void Add(string name, string displayName, string description, string boundary, string directory, AgentSkillOrigin origin,
            SkillInstallScope scope, string source, string? packageVersion = null, string? extraInstructions = null)
        {
            var stamp = InspectFile(boundary, Path.Combine(directory, Instructions));
            if (stamp is null || string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl)) return;
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            if (!seenDirectories.Add(path)) return;
            // Bind picks to a specific origin and path. A newly installed skill with the same name cannot take over a draft.
            var id = "skill_" + Digest($"{source}\0{name}\0{path}")[..24];
            var version = Digest($"{id}\0{stamp.Attributes}\0{stamp.Identity}\0{displayName}\0{description}\0{packageVersion}\0{extraInstructions}");
            skills.Add(new AgentSkill(id, name, SingleLine(displayName), SingleLine(description), source, version, seenNames.Add(name),
                origin, scope, path)
            {
                Boundary = boundary,
                FileStamp = stamp,
                ExtraInstructions = extraInstructions,
            });
        }
    }

    // Use both lists to reject stale picks even if their source was disabled or moved while the approval was pending.
    public static AgentSkillContent? Resolve(
        IReadOnlyList<AgentSkill> advertised,
        IReadOnlyList<AgentSkill> current,
        string id,
        string? resource,
        bool load,
        string? expectedVersion = null)
    {
        var skill = current.FirstOrDefault(s => s.Id == id);
        if (skill is null || !advertised.Any(s => s.Id == id && s.Version == skill.Version)) return null;
        var explicitSelection = load && expectedVersion is null && resource is null;
        if (load && !explicitSelection && expectedVersion is null) return null;
        resource ??= Instructions;
        var document = Path.Combine(skill.DirectoryPath, Instructions);
        if (!ValidResource(resource) || skill.FileStamp is not { } original || InspectFile(skill.Boundary, document) != original)
        {
            return null;
        }
        var path = Path.Combine(skill.DirectoryPath, resource);
        var stamp = resource == Instructions ? original : InspectFile(skill.DirectoryPath, path);
        // On filesystems without native identity metadata the user can still attach a skill, but we cannot bind a delayed tool approval.
        if (stamp is null || (!explicitSelection && (stamp.Identity is null || original.Identity is null))) return null;
        var version = Digest($"{skill.Version}\0{resource}\0{stamp.Attributes}\0{stamp.Identity}");
        if (expectedVersion is not null && version != expectedVersion) return null;
        var text = "";
        if (load)
        {
            // Do not read an attachment until the host has approved this resource and version.
            var content = AgentResourceFile.Read(skill.Boundary, path, expectedStamp: stamp.Attributes,
                verifyHandle: handle => OwnedDirectoryReader.GetFileVersion(handle) == stamp.Identity);
            if (string.IsNullOrWhiteSpace(content) || InspectFile(skill.Boundary, path) != stamp
                || (resource != Instructions && InspectFile(skill.Boundary, document) != original))
            {
                return null;
            }
            text = resource == Instructions && !string.IsNullOrWhiteSpace(skill.ExtraInstructions)
                ? content + "\n\n" + skill.ExtraInstructions
                : content;
        }
        return new AgentSkillContent(id, skill.Name, skill.Source, resource, version, text);
    }

    private static SkillFileStamp? InspectFile(string root, string path)
    {
        var attributes = AgentResourceFile.Inspect(root, path, out var length);
        if (attributes is null || length <= 0) return null;
        try
        {
            // No content is read and no handle is held while the person decides.
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return new SkillFileStamp(attributes, OwnedDirectoryReader.GetFileVersion(handle));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool ValidResource(string resource) =>
        resource.Length is > 0 and <= 4096 && !Path.IsPathRooted(resource)
        && !resource.Contains('\\') && !resource.Contains(':') && !resource.Any(char.IsControl)
        && resource.Split('/').All(part => part.Length is > 0 and <= 255 && !part.EndsWith('.') && !part.EndsWith(' '));

    private static string SingleLine(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Digest(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
