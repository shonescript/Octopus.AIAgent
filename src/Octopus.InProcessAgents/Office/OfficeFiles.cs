namespace Octopus.InProcessAgents;

internal static class OfficeFiles
{
    internal static string Resolve(string directory, string file) => WorkspacePath.Resolve(directory, file);

    internal static OfficeResult Export(string directory, string output, Func<string, OfficeResult> save, CancellationToken token) =>
        Publish(directory, output, false, save, token);

    internal static OfficeResult Publish(string directory, string path, bool overwrite, Func<string, OfficeResult> save, CancellationToken token) =>
        WorkspacePath.Publish(directory, path, overwrite, save, token);
}
