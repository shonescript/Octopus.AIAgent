using Octopus.FreeHand.Shell;

namespace Octopus.FreeHand.Tests;

public sealed class FileBuiltinListTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("freehand listing ").FullName;

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData("ls -l")]
    [InlineData("ls -la")]
    [InlineData("ls -lh")]
    [InlineData("ls -lAht")]
    [InlineData("ls -ltr")]
    [InlineData("ls -ld .")]
    [InlineData("ls -l 'a file'")]
    public async Task LongListingMatchesGitBash(string command)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Null(ShellBuiltins.TryPlan(command, _root));
            return;
        }
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateDirectory(Path.Combine(_root, "folder")).FullName;
        Directory.CreateDirectory(Path.Combine(directory, "nested"));
        await File.WriteAllTextAsync(Path.Combine(directory, "a file"), "hello\n", token);
        await File.WriteAllTextAsync(Path.Combine(directory, "missing.sh"), "text", token);
        await File.WriteAllTextAsync(Path.Combine(directory, "run"), "#!/bin/sh\n", token);
        await File.WriteAllTextAsync(Path.Combine(directory, "go.cmd"), "@echo off\n", token);
        await File.WriteAllTextAsync(Path.Combine(directory, "go.bat"), "@echo off\n", token);
        await File.WriteAllTextAsync(Path.Combine(directory, "go.com"), "abc", token);
        await File.WriteAllTextAsync(Path.Combine(directory, "go.exe"), "abc", token);
        await File.WriteAllTextAsync(Path.Combine(directory, "go.dll"), "MZtest", token);
        await File.WriteAllTextAsync(Path.Combine(directory, ".hidden"), "hidden", token);
        await File.WriteAllTextAsync(Path.Combine(directory, "empty"), "", token);
        await File.WriteAllBytesAsync(Path.Combine(directory, "big"), new byte[15000], token);
        await File.WriteAllBytesAsync(Path.Combine(directory, "small"), new byte[1038], token);
        File.SetLastWriteTimeUtc(Path.Combine(directory, "a file"), new DateTime(2018, 1, 3, 0, 0, 0, DateTimeKind.Utc));
        File.SetAttributes(Path.Combine(directory, "small"), FileAttributes.ReadOnly);
        var actual = await BuiltinTest.RunAsync(directory, command, token);
        var expected = await BuiltinTest.BashAsync(directory, command, token);
        Assert.Equal(expected.Output, actual.Output);
        Assert.Equal(expected, actual);
    }
}
