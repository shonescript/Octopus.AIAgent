using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Octopus.Platform.Windows;

public sealed class WindowsBashLocator(IExecutableLocator locator) : IBashLocator
{
    public string? FindBash()
    {
        var installed = FindBash(InstallRoots(), null);
        if (installed is not null) return installed;
        var path = Environment.GetEnvironmentVariable("PATH");
        try
        {
            path = WindowsLoginEnvironment.MergePath(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Keep the process PATH when registry access is unavailable.
        }
        return FindBash([], path);
    }

    internal string? FindBash(IEnumerable<string> installed, string? path)
    {
        // Git for Windows starts Bash with the required MSYS environment. Ignore standalone shims (including WSL).
        foreach (var root in installed.Concat(PathRoots(path)))
        {
            if (!Path.IsPathFullyQualified(root)) continue;
            var bash = Path.Combine(root, "bin", "bash.exe");
            if (File.Exists(bash) && File.Exists(Path.Combine(root, "usr", "bin", "msys-2.0.dll")))
            {
                return Path.GetFullPath(bash);
            }
        }
        return null;
    }

    private IEnumerable<string> PathRoots(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) yield break;
        foreach (var file in locator.FindAll("git.exe", path).Concat(locator.FindAll("bash.exe", path)))
        {
            if (!Path.IsPathFullyQualified(file) || Path.GetDirectoryName(file) is not { } bin) continue;
            // PATH may point to Git/cmd, Git/bin, Git/mingw64/bin or Git/usr/bin.
            if (Path.GetDirectoryName(bin) is not { } parent) continue;
            yield return parent;
            if (Path.GetDirectoryName(parent) is { } root) yield return root;
        }
    }

    private static IEnumerable<string> InstallRoots()
    {
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Git");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git");
        if (!OperatingSystem.IsWindows()) yield break;
        foreach (var hive in new[] { "HKEY_CURRENT_USER", "HKEY_LOCAL_MACHINE" })
        {
            if (RegisteredRoot(hive) is { } root) yield return root;
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? RegisteredRoot(string hive)
    {
        try
        {
            return Registry.GetValue(hive + @"\SOFTWARE\GitForWindows", "InstallPath", null) as string;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }
}
