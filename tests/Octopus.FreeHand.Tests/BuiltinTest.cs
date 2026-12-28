using Octopus.FreeHand.Shell;
using Octopus.Platform;
using Octopus.Platform.Unix;
using Octopus.Platform.Windows;

namespace Octopus.FreeHand.Tests;

internal static class BuiltinTest
{
    internal static Task<BashResult> RunAsync(string directory, string command, CancellationToken cancellationToken)
    {
        var plan = ShellBuiltins.TryPlan(command, directory);
        Assert.NotNull(plan);
        return ShellBuiltins.RunAsync(plan, directory, 15, TimeProvider.System, cancellationToken);
    }

    internal static Task<BashResult> BashAsync(string directory, string command, CancellationToken cancellationToken)
    {
        IBashLocator locator = OperatingSystem.IsWindows()
            ? new WindowsBashLocator(new WindowsExecutableLocator())
            : new UnixBashLocator(new UnixExecutableLocator());
        var executable = locator.FindBash();
        Assert.SkipWhen(executable is null, "Bash is unavailable on this host.");
        // Prefix with the no-op builtin so the entire request must follow the real process path.
        var request = new BashRequest(Guid.NewGuid(), "call", ":\n" + command, "", 15, false);
        return new FreeHandShell().RunAsync(executable, directory, request, cancellationToken);
    }
}
