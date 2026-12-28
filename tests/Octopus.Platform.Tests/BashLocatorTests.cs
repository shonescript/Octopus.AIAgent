using Octopus.Platform.Unix;
using Octopus.Platform.Windows;

namespace Octopus.Platform.Tests;

public sealed class BashLocatorTests
{
    [Fact]
    public void WindowsRejectsStandaloneShimsAndFindsGitThroughCmdAndUsrBin()
    {
        var root = Directory.CreateTempSubdirectory("octopus bash 测试 ").FullName;
        try
        {
            var locator = new WindowsBashLocator(new WindowsExecutableLocator(".exe"));
            var bin = Directory.CreateDirectory(Path.Combine(root, "bin")).FullName;
            var bash = Path.Combine(bin, "bash.exe");
            File.WriteAllText(bash, "");
            Assert.Null(locator.FindBash([root], bin));

            var usr = Directory.CreateDirectory(Path.Combine(root, "usr", "bin")).FullName;
            var cmd = Directory.CreateDirectory(Path.Combine(root, "cmd")).FullName;
            File.WriteAllText(Path.Combine(usr, "msys-2.0.dll"), "");
            File.WriteAllText(Path.Combine(usr, "bash.exe"), "");
            File.WriteAllText(Path.Combine(cmd, "git.exe"), "");
            Assert.Equal(bash, locator.FindBash([root], null));
            Assert.Equal(bash, locator.FindBash([], cmd));
            Assert.Equal(bash, locator.FindBash([], usr));
            Assert.Equal(bash, locator.FindBash([], bin));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void UnixRequiresAnAbsoluteExecutable()
    {
        var absolute = Path.Combine(Path.GetTempPath(), "bash");
        Assert.Null(new UnixBashLocator(new FixedExecutables([])).FindBash());
        Assert.Equal(absolute, new UnixBashLocator(new FixedExecutables(["bash", "./bash", absolute])).FindBash());
    }

    private sealed class FixedExecutables(IReadOnlyList<string> files) : IExecutableLocator
    {
        public IReadOnlyList<string> FindAll(string name, string? pathVariable) => name == "bash" ? files : [];
    }
}
