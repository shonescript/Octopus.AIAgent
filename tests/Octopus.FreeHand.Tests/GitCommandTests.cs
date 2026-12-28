using System.Buffers.Binary;
using LibGit2Sharp;
using Octopus.FreeHand.Shell;

namespace Octopus.FreeHand.Tests;

public sealed class GitCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus git 测试 ").FullName;

    public void Dispose()
    {
        // Git for Windows can leave read-only object files behind.
        foreach (var path in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData("git status")]
    [InlineData("git status -sb")]
    [InlineData("git status --short")]
    [InlineData("git status --porcelain")]
    [InlineData("git status --porcelain=v1 -z")]
    [InlineData("git status --porcelain=v2")]
    [InlineData("git status --porcelain=v2 --branch -z -uall")]
    [InlineData("git status --porcelain=2 -b -uno")]
    [InlineData("git status --short -- nested")]
    [InlineData("git status --short -- 'a file.txt' new.txt")]
    [InlineData("git status --porcelain=v2 -- 'a file.txt'")]
    [InlineData("git status --porcelain=v2 -s -- nested/")]
    [InlineData("git status --porcelain=2 -sb -- nested/.")]
    [InlineData("git status -bs --porcelain=v2 -- nested/")]
    [InlineData("git -C nested status --porcelain --short -- sub.txt")]
    [InlineData("git -C nested status --porcelain=v2 -z -s -- sub.txt")]
    [InlineData("git status --porcelain -- missing")]
    [InlineData("git --no-pager status -s")]
    [InlineData("git -C nested status --short -- sub.txt")]
    [InlineData("git -C nested status --porcelain=v2 -- .")]
    [InlineData("git -C nested status --porcelain=v2 -z -- .")]
    [InlineData("git -C nested --no-pager log -2 --format='%h %s' | head -n 1")]
    [InlineData("git -C nested log --pretty=format:%h | wc -l")]
    [InlineData("git -C nested log --format=%h | wc -l")]
    [InlineData("cd nested && git -C .. diff --numstat -- nested | wc -l")]
    [InlineData("git status -s -uall")]
    [InlineData("git diff")]
    [InlineData("git diff --stat")]
    [InlineData("git diff --name-only")]
    [InlineData("git diff --name-only -z")]
    [InlineData("git diff --name-status")]
    [InlineData("git diff --name-status -z -- 'a file.txt'")]
    [InlineData("git diff --name-status -- nested/")]
    [InlineData("git diff --numstat")]
    [InlineData("git --no-pager diff --numstat --cached -z")]
    [InlineData("git -C nested --no-pager diff --name-status HEAD -- .")]
    [InlineData("git diff --name-status --cached")]
    [InlineData("git diff HEAD --numstat")]
    [InlineData("git -C nested diff -- sub.txt")]
    [InlineData("git diff --cached")]
    [InlineData("git diff --cached --stat")]
    [InlineData("git diff --staged --name-only")]
    [InlineData("git diff HEAD")]
    [InlineData("git diff HEAD --stat")]
    [InlineData("git diff --name-only HEAD")]
    [InlineData("git diff HEAD -- 'a file.txt'")]
    [InlineData("git diff -- 'a file.txt'")]
    [InlineData("git diff --name-only -- missing.txt")]
    [InlineData("git log")]
    [InlineData("git log -1")]
    [InlineData("git log --oneline")]
    [InlineData("git log --oneline -n 1")]
    [InlineData("git log -n2 --oneline")]
    [InlineData("git log --max-count=1 --oneline")]
    [InlineData("git --no-pager log -1 --format=%H")]
    [InlineData("git -C nested log --pretty=format:'%h %an %ae %ad %s' --date=short")]
    [InlineData("git log --format='%H%x09%h%x09%P%x09%p%x09%T%x09%t%x1f%s%n%%'")]
    [InlineData("git log --format='%an|%ae|%al|%ad|%at|%ai|%aI|%as'")]
    [InlineData("git log --pretty=tformat:'%cn|%ce|%cl|%cd|%ct|%ci|%cI|%cs' --date=iso")]
    [InlineData("git log --pretty=format:'%s%n%b'")]
    [InlineData("git log --format='%B'")]
    [InlineData("git log -1 --date=iso-strict")]
    [InlineData("git -P -C nested -C .. branch --show-current")]
    [InlineData("git -C nested rev-parse --show-toplevel")]
    [InlineData("git branch --show-current")]
    [InlineData("git rev-parse HEAD")]
    [InlineData("git rev-parse --short HEAD")]
    [InlineData("git rev-parse --abbrev-ref HEAD")]
    [InlineData("git rev-parse --is-inside-work-tree")]
    [InlineData("git rev-parse --show-toplevel")]
    [InlineData("git ls-files")]
    [InlineData("git ls-files -z")]
    [InlineData("git ls-files -- 'a file.txt' nested")]
    [InlineData("git ls-files -- nested/")]
    [InlineData("git -C nested ls-files -- sub.txt")]
    [InlineData("git -C nested ls-files --full-name -- .")]
    [InlineData("git -C nested ls-files -- ../new.txt")]
    [InlineData("git -C nested ls-files -- ./")]
    public async Task ReadOnlyCommandsMatchGit(string command)
    {
        CreateRepository();
        await AssertMatchesGitAsync(command, _root, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("git diff -- sub.txt")]
    [InlineData("git status -s")]
    [InlineData("git status --porcelain")]
    [InlineData("git ls-files")]
    [InlineData("git ls-files --full-name")]
    [InlineData("git rev-parse --show-toplevel")]
    public async Task NestedWorkingDirectoryRespectsGitPathRules(string command)
    {
        CreateRepository();
        await AssertMatchesGitAsync(command, Path.Combine(_root, "nested"), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task UnbornAndDetachedHeadsKeepTheirDistinctSemantics()
    {
        var token = TestContext.Current.CancellationToken;
        Repository.Init(_root);
        using (var repository = new Repository(_root))
        {
            var branch = repository.Head.FriendlyName;
            var result = await BuiltinTest.RunAsync(_root, "git branch --show-current", token);
            Assert.Equal(branch, result.Output);
            var missing = await BuiltinTest.RunAsync(_root, "git rev-parse HEAD", token);
            Assert.Equal(128, missing.ExitCode);
            Assert.Equal(BashStatus.Failed, missing.Status);
            Write("first", "initial\n");
            var commit = CommitFile(repository, "first", "Initial commit");
            Commands.Checkout(repository, commit);
        }
        Assert.Empty((await BuiltinTest.RunAsync(_root, "git branch --show-current", token)).Output);
        Assert.Equal("HEAD", (await BuiltinTest.RunAsync(_root, "git rev-parse --abbrev-ref HEAD", token)).Output);
        await AssertMatchesGitAsync("git status --porcelain=v2 -b", _root, token);
    }

    [Fact]
    public async Task OutsideRepositoryReportsGitFailureWithoutStartingBash()
    {
        var result = await BuiltinTest.RunAsync(_root, "git status", TestContext.Current.CancellationToken);
        Assert.Equal(BashStatus.Failed, result.Status);
        Assert.Equal(128, result.ExitCode);
        Assert.Contains("not a git repository", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GitDiagnosticsBypassPipedFilters()
    {
        await AssertMatchesGitAsync("git status --porcelain=v2 | wc -l", _root, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task FileListingKeepsGitOrderOnCaseInsensitiveVolumes()
    {
        _ = Repository.Init(_root);
        using (var repository = new Repository(_root))
        {
            repository.Config.Set("core.ignorecase", true);
            Write("a.txt", "one");
            Write("B.txt", "two");
            Commands.Stage(repository, ["a.txt", "B.txt"]);
        }
        var result = await BuiltinTest.RunAsync(_root, "git ls-files", TestContext.Current.CancellationToken);
        Assert.Equal("B.txt\na.txt", result.Output);
    }

    [Fact]
    public async Task StatAbbreviatesLongPathsAndScalesBars()
    {
        var directory = new string('a', 40);
        var path = directory + "/a-long-filename.txt";
        Directory.CreateDirectory(Path.Combine(_root, directory));
        _ = Repository.Init(_root);
        using (var repository = new Repository(_root))
        {
            repository.Config.Set("core.autocrlf", false);
            Write(path, string.Concat(Enumerable.Repeat("before\n", 16)));
            CommitFile(repository, path, "Initial commit");
            Write(path, string.Concat(Enumerable.Repeat("after\n", 9)));
        }
        await AssertMatchesGitAsync("git diff --stat", _root, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task StatusDoesNotRefreshTheIndex()
    {
        var token = TestContext.Current.CancellationToken;
        CreateRepository();
        var index = Path.Combine(_root, ".git", "index");
        var before = await File.ReadAllBytesAsync(index, token);
        File.SetLastWriteTimeUtc(Path.Combine(_root, "new.txt"), DateTime.UtcNow.AddDays(-1));
        var result = await BuiltinTest.RunAsync(_root, "git status -s", token);
        Assert.Equal(BashStatus.Completed, result.Status);
        Assert.Equal(before, await File.ReadAllBytesAsync(index, token));
    }

    [Fact]
    public async Task StagedRemovalAndUntrackedReplacementHaveSeparateRows()
    {
        Repository.Init(_root);
        using (var repository = new Repository(_root))
        {
            Write("same", "one\n");
            CommitFile(repository, "same", "Add file");
            File.Delete(Path.Combine(_root, "same"));
            Commands.Stage(repository, "same");
            Write("same", "two\n");
        }
        await AssertMatchesGitAsync("git status -s", _root, TestContext.Current.CancellationToken);
        await AssertMatchesGitAsync("git status --porcelain=v2", _root, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("4")]
    [InlineData("10")]
    [InlineData("auto")]
    [InlineData("no")]
    public async Task ConfiguredAbbreviationMatchesGitAcrossCommands(string value)
    {
        var token = TestContext.Current.CancellationToken;
        CreateRepository();
        using (var repository = new Repository(_root)) repository.Config.Set("core.abbrev", value);
        await AssertMatchesGitAsync("git rev-parse --short HEAD", _root, token);
        await AssertMatchesGitAsync("git log --oneline -1", _root, token);
        if (value is "auto" or "no")
        {
            Assert.Null(ShellBuiltins.TryPlan("git diff", _root));
            Assert.Null(ShellBuiltins.TryPlan("git diff --cached --stat", _root));
            await AssertMatchesGitAsync("git diff --name-only", _root, token);
            return;
        }
        await AssertMatchesGitAsync("git diff", _root, token);
        await AssertMatchesGitAsync("git diff --cached", _root, token);
    }

    [Fact]
    public void LinkedWorktreeUsesCombinedFanoutCountsForAutomaticAbbreviation()
    {
        var packs = Directory.CreateDirectory(Path.Combine(_root, "objects", "pack")).FullName;
        var linked = Directory.CreateDirectory(Path.Combine(_root, "worktrees", "linked")).FullName;
        File.WriteAllText(Path.Combine(linked, "commondir"), "../..\n");
        var versionOne = new byte[256 * sizeof(uint)];
        BinaryPrimitives.WriteUInt32BigEndian(versionOne.AsSpan(^4), 16_383);
        File.WriteAllBytes(Path.Combine(packs, "pack-one.idx"), versionOne);
        Assert.Equal(7, GitCommands.EstimateAbbreviationLength(linked));
        var versionTwo = new byte[versionOne.Length + 8];
        BinaryPrimitives.WriteUInt32BigEndian(versionTwo, 0xff744f63);
        BinaryPrimitives.WriteUInt32BigEndian(versionTwo.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt32BigEndian(versionTwo.AsSpan(^4), 1);
        File.WriteAllBytes(Path.Combine(packs, "pack-two.idx"), versionTwo);
        Assert.Equal(8, GitCommands.EstimateAbbreviationLength(linked));
    }

    [Fact]
    public async Task LinkedWorktreeUsesItsOwnBranchIndexAndRoot()
    {
        var token = TestContext.Current.CancellationToken;
        CreateRepository();
        var setup = await BuiltinTest.BashAsync(_root, "git worktree add -q -b side linked HEAD", token);
        Assert.True(setup.ExitCode == 0, setup.Output);
        var linked = Path.Combine(_root, "linked");
        await AssertMatchesGitAsync("git branch --show-current", linked, token);
        await AssertMatchesGitAsync("git rev-parse --show-toplevel", linked, token);
        await AssertMatchesGitAsync("git status", linked, token);
        await AssertMatchesGitAsync("git ls-files", linked, token);
        await AssertMatchesGitAsync("git -C linked --no-pager status --porcelain=v2 --branch", _root, token);
    }

    [Theory]
    [InlineData("git diff --cached --numstat")]
    [InlineData("git diff --cached --name-status")]
    [InlineData("git status --porcelain=v2 -b")]
    public async Task DirectoryRenameKeepsPathAndSimilarityDetails(string command)
    {
        _ = Repository.Init(_root);
        using (var repository = new Repository(_root))
        {
            repository.Config.Set("core.autocrlf", false);
            Directory.CreateDirectory(Path.Combine(_root, "group"));
            Write("group/old", "line 1\nline 2\nline 3\nline 4\n");
            CommitFile(repository, "group/old", "Add file");
            File.Move(Path.Combine(_root, "group/old"), Path.Combine(_root, "group/new"));
            Write("group/new", "line 1\nline 2\nline 3\nchange\n");
            Commands.Stage(repository, ["group/old", "group/new"]);
        }
        await AssertMatchesGitAsync(command, _root, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("git status")]
    [InlineData("git status -sb")]
    [InlineData("git status --porcelain=v2 --branch")]
    [InlineData("git status --porcelain=v2 -z")]
    [InlineData("git diff --cached")]
    [InlineData("git diff --cached --stat")]
    [InlineData("git diff --cached --name-only")]
    [InlineData("git ls-files")]
    public async Task StagedFilesBeforeFirstCommitMatchGit(string command)
    {
        Repository.Init(_root);
        using (var repository = new Repository(_root))
        {
            repository.Config.Set("core.autocrlf", false);
            repository.Config.Set("core.quotepath", true);
            Write("测试.txt", "uncommitted\n");
            Commands.Stage(repository, "测试.txt");
        }
        await AssertMatchesGitAsync(command, _root, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("git status")]
    [InlineData("git status -s")]
    [InlineData("git status --porcelain=v2")]
    [InlineData("git status --porcelain=v2 -z")]
    [InlineData("git diff --name-status")]
    [InlineData("git diff --name-status --cached")]
    [InlineData("git diff --name-status --cached -z")]
    [InlineData("git diff --numstat")]
    [InlineData("git diff --numstat --cached")]
    [InlineData("git diff --numstat --cached -z")]
    [InlineData("git diff --stat")]
    [InlineData("git diff --cached --stat")]
    public async Task DeletionRenameAndBinaryChangesMatchGit(string command)
    {
        Repository.Init(_root);
        using (var repository = new Repository(_root))
        {
            repository.Config.Set("core.autocrlf", false);
            Write("before", "old name\n");
            CommitFile(repository, "before", "Add file");
            Write("removed", "uncommitted\n");
            CommitFile(repository, "removed", "Add file");
            File.WriteAllBytes(Path.Combine(_root, "raw.bin"), [0, 1, 2]);
            CommitFile(repository, "raw.bin", "Add binary file");
            File.Move(Path.Combine(_root, "before"), Path.Combine(_root, "after"));
            Commands.Stage(repository, ["before", "after"]);
            File.Delete(Path.Combine(_root, "removed"));
            File.WriteAllBytes(Path.Combine(_root, "raw.bin"), [0, 1, 2, 3]);
        }
        await AssertMatchesGitAsync(command, _root, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("git -C .git status --porcelain=v2")]
    [InlineData("git -C .git diff --name-status")]
    [InlineData("git -C .git diff --cached --name-status -- new.txt")]
    [InlineData("git -C .git ls-files -- new.txt")]
    public async Task MetadataDirectoryDoesNotActAsAWorkTree(string command)
    {
        CreateRepository();
        await AssertMatchesGitAsync(command, _root, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("git ls-files -- new.txt/")]
    [InlineData("git -C nested ls-files -- sub.txt/.")]
    [InlineData("git status -s -- nested/sub.txt/")]
    [InlineData("git diff --name-status -- 'a file.txt/'")]
    [InlineData("git diff --numstat -- nested/sub.txt/.")]
    public void DirectoryOnlyPathspecCannotMatchAnOrdinaryFile(string command)
    {
        CreateRepository();
        Assert.Null(ShellBuiltins.TryPlan(command, _root));
    }

    [Theory]
    [InlineData("git add .")]
    [InlineData("git branch new-branch")]
    [InlineData("git status --porcelain=v3")]
    [InlineData("git status --short -- '*.json'")]
    [InlineData("git ls-files -- ':!file'")]
    [InlineData("git log --pretty=format:'%d %s'")]
    [InlineData("git log --format='%ar'")]
    [InlineData("git log --format='%h' --date=relative")]
    [InlineData("git diff --name-status --stat")]
    [InlineData("git --no-pager -C . add file")]
    [InlineData("git -C missing-directory status")]
    [InlineData("git rev-parse HEAD~1")]
    [InlineData("git log --graph")]
    [InlineData("git diff HEAD~1")]
    [InlineData("git diff -- '*.cs'")]
    [InlineData("git ls-files --others")]
    [InlineData("git -c color.ui=always status")]
    public void UnsupportedSyntaxStaysWithBash(string command) => Assert.Null(ShellBuiltins.TryPlan(command, _root));

    private static async Task AssertMatchesGitAsync(string command, string directory, CancellationToken cancellationToken)
    {
        var actual = await BuiltinTest.RunAsync(directory, command, cancellationToken);
        var expected = await BuiltinTest.BashAsync(directory, command, cancellationToken);
        Assert.Equal(expected.Output, actual.Output);
        Assert.Equal(expected, actual);
    }

    private void CreateRepository()
    {
        Repository.Init(_root);
        using var repository = new Repository(_root);
        repository.Config.Set("core.autocrlf", false);
        repository.Config.Set("core.quotepath", true);
        repository.Config.Set("color.ui", "never");
        Write("a file.txt", "first\n");
        CommitFile(repository, "a file.txt", "First commit");
        Directory.CreateDirectory(Path.Combine(_root, "nested"));
        Write("nested/sub.txt", "one\ntwo\n");
        CommitFile(repository, "nested/sub.txt", "Second commit\n\nMore details.");
        Write("a file.txt", "first\nstaged\n");
        Write("new.txt", "new\n");
        Commands.Stage(repository, ["a file.txt", "new.txt"]);
        Write("a file.txt", "first\nstaged\nunstaged\n");
        Write("nested/sub.txt", "one\nthree\n");
        Write("extra space.txt", "untracked\n");
        Directory.CreateDirectory(Path.Combine(_root, "untracked"));
        Write("untracked/测试.txt", "untracked\n");
    }

    private static Commit CommitFile(Repository repository, string path, string message)
    {
        Commands.Stage(repository, path);
        var author = new Signature("Tester", "test@example.invalid", new DateTimeOffset(2025, 1, 2, 9, 30, 0, TimeSpan.FromHours(8)));
        return repository.Commit(message, author, author);
    }

    private void Write(string path, string content) => File.WriteAllText(Path.Combine(_root, path), content);
}
