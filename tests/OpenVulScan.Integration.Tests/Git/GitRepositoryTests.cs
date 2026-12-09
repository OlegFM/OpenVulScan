using Xunit;

namespace OpenVulScan.Tests;

public sealed class GitRepositoryTests
{
    private static readonly CancellationToken s_ct = CancellationToken.None;

    private static async Task<GitRepository> OpenAsync(
        string directory, IReadOnlyDictionary<string, string?>? environment = null)
    {
        var repo = await GitRepository.OpenAsync(directory, environment, s_ct).ConfigureAwait(false);
        Assert.NotNull(repo);
        return repo;
    }

    private static async Task<string> HeadAsync(TempGitRepo temp) =>
        (await temp.GitAsync("rev-parse", "HEAD").ConfigureAwait(false)).TrimEnd('\n');

    [Fact]
    public async Task TopLevelIsNormalisedFullPath()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("src/deep/a.cs", "class A { }\n");

        var repo = await OpenAsync(Path.Combine(temp.Root, "src", "deep"));

        Assert.Equal(Path.GetFullPath(temp.Root), repo.TopLevel);
        Assert.True(Path.IsPathFullyQualified(repo.TopLevel));
        if (OperatingSystem.IsWindows())
        {
            Assert.DoesNotContain('/', repo.TopLevel);
        }
    }

    [Fact]
    public async Task OpenReturnsNullOutsideRepository()
    {
        var parent = Path.Combine(Path.GetTempPath(), "ovs-nogit-" + Guid.NewGuid().ToString("N"));
        var directory = Directory.CreateDirectory(Path.Combine(parent, "work")).FullName;
        try
        {
            // The ceiling stops discovery at `parent`, even if the temp directory lives inside some repository.
            var environment = new Dictionary<string, string?>
            {
                ["GIT_CEILING_DIRECTORIES"] = parent,
                ["GIT_DIR"] = null,
            };

            Assert.Null(await GitRepository.OpenAsync(directory, environment, s_ct));
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    [Fact]
    public async Task StagedChangesListStagedFilesOnly()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("a.cs", "a\n");
        temp.WriteFile("b.cs", "b\n");
        await temp.CommitAllAsync("init");
        temp.WriteFile("a.cs", "a2\n");
        temp.WriteFile("d.cs", "d\n");
        await temp.GitAsync("add", "a.cs", "d.cs");
        temp.WriteFile("b.cs", "b2\n");
        temp.WriteFile("c.cs", "c\n");

        var repo = await OpenAsync(temp.Root);

        Assert.Equal(
            [new GitChange('M', "a.cs", null), new GitChange('A', "d.cs", null)],
            await repo.GetStagedChangesAsync(s_ct));
        Assert.Equal([new GitChange('M', "b.cs", null)], await repo.GetUnstagedChangesAsync(s_ct));
        Assert.Equal(["c.cs"], await repo.GetUntrackedFilesAsync(s_ct));
        Assert.Equal(["a.cs", "b.cs", "d.cs"], await repo.GetIndexPathsAsync(s_ct));
    }

    [Fact]
    public async Task ReadIndexFileReturnsStagedNotWorkingText()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("a.cs", "// v1\n");
        await temp.CommitAllAsync("init");
        temp.WriteFile("a.cs", "﻿// staged: путь\n");
        await temp.GitAsync("add", "a.cs");
        temp.WriteFile("a.cs", "// working\n");

        var repo = await OpenAsync(temp.Root);

        Assert.Equal("// staged: путь\n", await repo.ReadIndexFileAsync("a.cs", s_ct));
        Assert.Null(await repo.ReadIndexFileAsync("missing.cs", s_ct));

        // A file name that looks like a stage prefix is legal on Unix (git for Windows refuses ':' in paths).
        if (!OperatingSystem.IsWindows())
        {
            temp.WriteFile("1:x.cs", "// odd name\n");
            await temp.GitAsync("add", "1:x.cs");
            Assert.Equal("// odd name\n", await repo.ReadIndexFileAsync("1:x.cs", s_ct));
        }
    }

    [Fact]
    public async Task ReadCommitFileReturnsNullForMissingPathOrRev()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("a.cs", "// v1\n");
        await temp.CommitAllAsync("first");
        temp.WriteFile("a.cs", "// v2\n");
        await temp.CommitAllAsync("second");

        var repo = await OpenAsync(temp.Root);

        Assert.Equal("// v2\n", await repo.ReadCommitFileAsync("HEAD", "a.cs", s_ct));
        Assert.Equal("// v1\n", await repo.ReadCommitFileAsync("HEAD~1", "a.cs", s_ct));
        Assert.Null(await repo.ReadCommitFileAsync("HEAD", "missing.cs", s_ct));
        Assert.Null(await repo.ReadCommitFileAsync("no-such-rev", "a.cs", s_ct));
        Assert.Null(await repo.ReadCommitFileAsync("HEAD~5", "a.cs", s_ct));
    }

    [Fact]
    public async Task StagedChangesOnUnbornBranch()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("a.cs", "class A\n{\n}\n");
        await temp.GitAsync("add", "a.cs");

        var repo = await OpenAsync(temp.Root);

        Assert.Equal([new GitChange('A', "a.cs", null)], await repo.GetStagedChangesAsync(s_ct));
        var lines = Assert.Single(await repo.GetStagedLineChangesAsync(s_ct));
        Assert.Equal("a.cs", lines.Path);
        Assert.Equal([1, 2, 3], lines.AddedLines.Order());
        Assert.Empty(lines.RemovedLines);
        Assert.Null(await repo.ReadCommitFileAsync("HEAD", "a.cs", s_ct));
        Assert.Empty(await repo.GetOtherParentRevsAsync(s_ct));
    }

    [Fact]
    public async Task StagedChangesHonourGitIndexFile()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("a.cs", "a\n");
        await temp.CommitAllAsync("init");
        var alternateIndex = Path.Combine(temp.Root, ".git", "alternate-index");
        File.Copy(Path.Combine(temp.Root, ".git", "index"), alternateIndex);
        temp.WriteFile("b.cs", "b\n");
        var environment = new Dictionary<string, string?> { ["GIT_INDEX_FILE"] = alternateIndex };
        var add = await ProcessRunner.RunAsync("git", ["add", "b.cs"], temp.Root, environment, s_ct);
        Assert.Equal(0, add.ExitCode);

        var alternate = await OpenAsync(temp.Root, environment);
        var normal = await OpenAsync(temp.Root);

        Assert.Equal([new GitChange('A', "b.cs", null)], await alternate.GetStagedChangesAsync(s_ct));
        Assert.Equal("b\n", await alternate.ReadIndexFileAsync("b.cs", s_ct));
        Assert.Empty(await normal.GetStagedChangesAsync(s_ct));
        Assert.Null(await normal.ReadIndexFileAsync("b.cs", s_ct));
    }

    [Fact]
    public async Task StagedLineChangesForPathWithSpaces()
    {
        const string path = "src/путь с пробелом/Файл.cs";
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile(path, "class A\n{\n}\n");
        await temp.CommitAllAsync("init");
        temp.WriteFile(path, "class A\n{\n    int x;\n}\n");
        await temp.GitAsync("add", "-A");

        var repo = await OpenAsync(temp.Root);

        var change = Assert.Single(await repo.GetStagedChangesAsync(s_ct));
        Assert.Equal(new GitChange('M', path, null), change);
        var lines = Assert.Single(await repo.GetStagedLineChangesAsync(s_ct));
        Assert.Equal(change.Path, lines.Path);
        Assert.Null(lines.OldPath);
        Assert.Equal([3], lines.AddedLines);
        Assert.Empty(lines.RemovedLines);
        Assert.Equal([path], await repo.GetIndexPathsAsync(s_ct));
        Assert.Equal("class A\n{\n    int x;\n}\n", await repo.ReadIndexFileAsync(path, s_ct));
    }

    [Fact]
    public async Task LineChangesIgnoreUserDiffConfigAndAttributes()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("a.cs", "one\ntwo\nthree\nfour\nfive\n");
        await temp.CommitAllAsync("init");
        await temp.GitAsync("config", "diff.mnemonicPrefix", "true");
        await temp.GitAsync("config", "diff.noprefix", "true");
        await temp.GitAsync("config", "color.ui", "always");
        await temp.GitAsync("config", "diff.interHunkContext", "10");
        temp.WriteFile(".git/info/attributes", "*.cs -diff\n");
        temp.WriteFile("a.cs", "one\nADDED\ntwo\nthree\nfour\nFIVE\n");
        await temp.GitAsync("add", "a.cs");

        var repo = await OpenAsync(temp.Root);

        var staged = Assert.Single(await repo.GetStagedLineChangesAsync(s_ct));
        Assert.Equal("a.cs", staged.Path);
        Assert.Equal([2, 6], staged.AddedLines.Order());
        Assert.Equal([5], staged.RemovedLines);

        await temp.CommitAllAsync("change");
        var range = Assert.Single(await repo.GetRangeLineChangesAsync("HEAD~1", "HEAD", s_ct));
        Assert.Equal("a.cs", range.Path);
        Assert.Equal([2, 6], range.AddedLines.Order());
        Assert.Equal([5], range.RemovedLines);
    }

    [Fact]
    public async Task PureRenameHasNoLineChanges()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("old.cs", "class A\n{\n}\n");
        await temp.CommitAllAsync("init");
        await temp.GitAsync("mv", "old.cs", "new.cs");

        var repo = await OpenAsync(temp.Root);

        var change = Assert.Single(await repo.GetStagedChangesAsync(s_ct));
        Assert.Equal(new GitChange('R', "new.cs", "old.cs"), change);
        Assert.Empty(await repo.GetStagedLineChangesAsync(s_ct));

        await temp.CommitAllAsync("rename");
        Assert.Equal([change], await repo.GetRangeChangesAsync("HEAD~1", "HEAD", s_ct));
        Assert.Empty(await repo.GetRangeLineChangesAsync("HEAD~1", "HEAD", s_ct));
        Assert.Equal(["new.cs"], await repo.GetTreePathsAsync("HEAD", s_ct));
        Assert.Equal(["old.cs"], await repo.GetTreePathsAsync("HEAD~1", s_ct));
    }

    [Fact]
    public async Task ReindentedLineIsNotAdded()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("a.cs", "namespace N\n{\n    class A\n    {\n        int x;\n    }\n}\n");
        await temp.CommitAllAsync("init");
        // Block-scoped to file-scoped namespace: `int x;` moves from 8 to 4 spaces; `int y;` is new.
        temp.WriteFile("a.cs", "namespace N;\n\nclass A\n{\n    int x;\n    int y;\n}\n");
        await temp.GitAsync("add", "a.cs");

        var repo = await OpenAsync(temp.Root);

        var lines = Assert.Single(await repo.GetStagedLineChangesAsync(s_ct));
        Assert.DoesNotContain(5, lines.AddedLines);
        Assert.DoesNotContain(5, lines.RemovedLines);
        Assert.Contains(6, lines.AddedLines);
    }

    [Fact]
    public async Task OtherParentsDuringConflictedMergeCherryPickAndRevert()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("a.cs", "base\n");
        await temp.CommitAllAsync("base");
        await temp.GitAsync("checkout", "-q", "-b", "other");
        temp.WriteFile("a.cs", "other\n");
        await temp.CommitAllAsync("other");
        var other = await HeadAsync(temp);
        await temp.GitAsync("checkout", "-q", "master");
        temp.WriteFile("a.cs", "master 1\n");
        await temp.CommitAllAsync("master 1");
        var master1 = await HeadAsync(temp);
        temp.WriteFile("a.cs", "master 2\n");
        await temp.CommitAllAsync("master 2");

        var repo = await OpenAsync(temp.Root);
        Assert.Empty(await repo.GetOtherParentRevsAsync(s_ct));

        Assert.NotEqual(0, (await temp.GitRawAsync("merge", "--no-edit", "other")).ExitCode);
        Assert.Equal([other], await repo.GetOtherParentRevsAsync(s_ct));
        await temp.GitAsync("merge", "--abort");

        Assert.NotEqual(0, (await temp.GitRawAsync("cherry-pick", "other")).ExitCode);
        Assert.Equal([other], await repo.GetOtherParentRevsAsync(s_ct));
        await temp.GitAsync("cherry-pick", "--abort");

        Assert.NotEqual(0, (await temp.GitRawAsync("revert", "--no-edit", master1)).ExitCode);
        Assert.Equal([master1 + "^"], await repo.GetOtherParentRevsAsync(s_ct));
        await temp.GitAsync("revert", "--abort");

        Assert.Empty(await repo.GetOtherParentRevsAsync(s_ct));
    }

    [Fact]
    public async Task HooksDirectoryIsAbsoluteFromSubdirectory()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("src/deep/a.cs", "class A { }\n");

        var repo = await OpenAsync(Path.Combine(temp.Root, "src", "deep"));

        Assert.Equal(Path.GetFullPath(temp.HooksDirectory), await repo.GetHooksDirectoryAsync(s_ct));

        // A relative core.hooksPath is printed relative to the top level; the result must still be absolute.
        await temp.GitAsync("config", "core.hooksPath", ".githooks");
        var hooks = await repo.GetHooksDirectoryAsync(s_ct);
        Assert.True(Path.IsPathFullyQualified(hooks));
        Assert.Equal(Path.GetFullPath(Path.Combine(temp.Root, ".githooks")), hooks);
    }
}
