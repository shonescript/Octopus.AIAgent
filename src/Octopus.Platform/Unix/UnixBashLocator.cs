namespace Octopus.Platform.Unix;

public sealed class UnixBashLocator(IExecutableLocator locator) : IBashLocator
{
    public string? FindBash()
    {
        // A GUI launch may have a minimal PATH. Probing for Bash must not source a login profile.
        var path = Environment.GetEnvironmentVariable("PATH") + ":/bin:/usr/bin:/opt/homebrew/bin:/usr/local/bin";
        return locator.FindAll("bash", path).FirstOrDefault(Path.IsPathFullyQualified);
    }
}
