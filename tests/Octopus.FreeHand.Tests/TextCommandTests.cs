using Octopus.FreeHand.Shell;

namespace Octopus.FreeHand.Tests;

public sealed class TextCommandTests : IDisposable
{
    private const string Names = "pear\r\napple\r\napple\r\nbanana\r\npear\r\napple";
    private const string Numbers = "10\n-2\n2.50\n2.5\n  02.5\n-0.23\n -5\n0\n\n  \n10 cats\n2.001\n15\n";
    private const string Repeated = "One\r\none\r\nONE\r\n中\r\n中\r\nOne\r\n\r\n\r\n end \r\nlast";
    private const string Fields = "one:二:three\r\nno delimiter\r\n:two:\r\na::c:d\n::\n\nx:y\n尾:末";
    private readonly string _root = Directory.CreateTempSubdirectory("octopus text 测试 ").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("sort 'a file'", Names)]
    [InlineData("sort -u 'a file'", Names)]
    [InlineData("sort -r 'a file'", Names)]
    [InlineData("cat 'a file' | sort -ru", Names)]
    [InlineData("sort -n 'a file'", Numbers)]
    [InlineData("cat 'a file' | sort -n -r", Numbers)]
    [InlineData("sort -nru 'a file'", Numbers)]
    [InlineData("cat 'a file' | sort -nu", Numbers)]
    [InlineData("uniq 'a file'", Repeated)]
    [InlineData("uniq -i 'a file'", Repeated)]
    [InlineData("uniq -d 'a file'", Repeated)]
    [InlineData("uniq -u 'a file'", Repeated)]
    [InlineData("cat 'a file' | uniq -id", Repeated)]
    [InlineData("cat 'a file' | uniq -i -u", Repeated)]
    [InlineData("cut -d: -f1,3 'a file'", Fields)]
    [InlineData("cut -d ':' -f 1-2 'a file'", Fields)]
    [InlineData("cut -s -d: -f2- 'a file'", Fields)]
    [InlineData("cat 'a file' | cut -d: -f1,3 -s", Fields)]
    [InlineData("cat 'a file' | cut -d: -f2-", Fields)]
    [InlineData("cut -f2 'a file'", "one\t二\nsingle\nthree\tfour\tfive\n\t\n")]
    [InlineData("cat 'a file' | cut -c1-3", Names)]
    [InlineData("cut -c 2- 'a file'", Names)]
    [InlineData("cut -b1-3 'a file'", "中文\nabc\né!\r\nz")]
    [InlineData("cat 'a file' | cut -b 2-4", "a中文\napple\nxyz")]
    [InlineData("cut -b1,2-3,3-5 'a file'", "中ab\nxyz")]
    [InlineData("cut -b1-2 'a file'", "中文\néclair\nend")]
    [InlineData("cut -d: -f3,1-2,2 'a file'", Fields)]
    [InlineData("sort 'a file'", "")]
    [InlineData("uniq 'a file'", "")]
    [InlineData("cut -c1 'a file'", "")]
    public async Task FileAndPipelineResultsMatchBash(string command, string input)
    {
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(Path.Combine(_root, "a file"), input, token);
        var actual = await BuiltinTest.RunAsync(_root, command, token);
        Assert.Equal(await BuiltinTest.BashAsync(_root, command, token), actual);
    }

    [Theory]
    [InlineData("sort -ru -- -input")]
    [InlineData("uniq -d -- -input")]
    [InlineData("cut -d: -f2 -- -input")]
    public async Task EndOfOptionsAllowsDashPrefixedFiles(string command)
    {
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(Path.Combine(_root, "-input"), "b:y\na:x\na:x\nb:y\n", token);
        var actual = await BuiltinTest.RunAsync(_root, command, token);
        Assert.Equal(await BuiltinTest.BashAsync(_root, command, token), actual);
    }

    [Theory]
    [InlineData("sort -u input")]
    [InlineData("cat input | uniq -d")]
    [InlineData("cut -d: -f2 input")]
    public async Task RecordsCrossingReadBuffersRemainIntact(string command)
    {
        var token = TestContext.Current.CancellationToken;
        var record = new string('x', 8191) + "中:part";
        await File.WriteAllTextAsync(Path.Combine(_root, "input"), $"{record}\n{record}\nother:end", token);
        var actual = await BuiltinTest.RunAsync(_root, command, token);
        Assert.Equal(await BuiltinTest.BashAsync(_root, command, token), actual);
    }

    [Theory]
    [InlineData("uniq -c input")]
    [InlineData("uniq -ci input")]
    [InlineData("cat input | uniq -cid")]
    [InlineData("cat input | uniq -ci -u")]
    public async Task CountsArePerAdjacentGroupAndPreserveTheFirstSpelling(string command)
    {
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(Path.Combine(_root, "input"), Repeated, token);
        var actual = await BuiltinTest.RunAsync(_root, command, token);
        var expected = await BuiltinTest.BashAsync(_root, command, token);
        // BSD and GNU uniq pad counts to different widths.
        if (OperatingSystem.IsMacOS())
        {
            Assert.Equal(expected.ExitCode, actual.ExitCode);
            Assert.Equal(expected.Output.Split('\n').Select(line => line.TrimStart()), actual.Output.Split('\n').Select(line => line.TrimStart()));
        }
        else
        {
            Assert.Equal(expected, actual);
        }
    }

    [Theory]
    [InlineData("sort -o output input")]
    [InlineData("sort --output=output input")]
    [InlineData("sort first second")]
    [InlineData("cat input | sort -o output")]
    [InlineData("uniq input output")]
    [InlineData("uniq -du input")]
    [InlineData("cat input | uniq -d -u")]
    [InlineData("cut -d: -f1 first second")]
    [InlineData("cut -d:: -f1 input")]
    [InlineData("cut -f0 input")]
    [InlineData("cat input | cut -b3-1")]
    [InlineData("cut -f1 -c2 input")]
    public void UnsupportedOrWritingFormsStayWithBash(string command) =>
        Assert.Null(ShellBuiltins.TryPlan(command, _root));
}
