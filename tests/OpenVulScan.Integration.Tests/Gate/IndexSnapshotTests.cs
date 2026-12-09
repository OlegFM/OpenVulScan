using Xunit;

namespace OpenVulScan.Tests;

public sealed class IndexSnapshotTests
{
    private static readonly CancellationToken s_ct = CancellationToken.None;

    private static async Task<IndexSnapshot> SnapshotAsync(
        TempGitRepo temp, IReadOnlyDictionary<string, string?>? environment = null)
    {
        var repo = await GitRepository.OpenAsync(temp.Root, environment, s_ct).ConfigureAwait(false);
        Assert.NotNull(repo);
        return await IndexSnapshotBuilder.BuildAsync(repo, s_ct).ConfigureAwait(false);
    }

    private static string Full(TempGitRepo temp, string relative) =>
        Path.GetFullPath(Path.Combine(temp.Root, relative));

    [Fact]
    public async Task PartiallyStagedFileOverlaysIndexText()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("a.cs", "class A { }\n");
        await temp.CommitAllAsync("init");
        temp.WriteFile("a.cs", "class A { int x; }\n");
        await temp.GitAsync("add", "a.cs");
        temp.WriteFile("a.cs", "class A { int x; int y; }\n");

        var snapshot = await SnapshotAsync(temp);

        Assert.Equal("class A { int x; }\n", snapshot.Overlay[Full(temp, "a.cs")]);
        Assert.Equal([new GitChange('M', "a.cs", null)], snapshot.StagedChanges);
        Assert.Contains("a.cs", snapshot.IndexPaths);
    }

    [Fact]
    public async Task UntrackedCsFileIsRemoved()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("a.cs", "class A { }\n");
        await temp.CommitAllAsync("init");
        temp.WriteFile("scratch.cs", "class S { }\n");
        temp.WriteFile("notes.txt", "x\n");

        var snapshot = await SnapshotAsync(temp);

        var entry = Assert.Single(snapshot.Overlay);
        Assert.Equal(Full(temp, "scratch.cs"), entry.Key);
        Assert.Null(entry.Value);
    }

    [Fact]
    public async Task UnstagedDeletionOverlaysIndexText()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("a.cs", "class A { }\n");
        temp.WriteFile("README.md", "doc\n");
        await temp.CommitAllAsync("init");
        temp.DeleteFile("a.cs");
        temp.DeleteFile("README.md");

        var snapshot = await SnapshotAsync(temp);

        var entry = Assert.Single(snapshot.Overlay);
        Assert.Equal(Full(temp, "a.cs"), entry.Key);
        Assert.Equal("class A { }\n", entry.Value);
    }

    [Fact]
    public async Task UnstagedCsprojChangeIsReported()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("src/App.csproj", "<Project />\n");
        temp.WriteFile("src/Other.csproj", "<Project />\n");
        await temp.CommitAllAsync("init");
        temp.WriteFile("src/App.csproj", "<Project><!-- x --></Project>\n");

        var snapshot = await SnapshotAsync(temp);

        Assert.Equal(["src/App.csproj"], snapshot.UnstagedProjectFiles);
        Assert.Empty(snapshot.Overlay);
    }

    [Fact]
    public async Task UnstagedTrackedNuGetConfigIsReported()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("NuGet.config", "<configuration />\n");
        temp.WriteFile("src/App.csproj", "<Project />\n");
        await temp.CommitAllAsync("init");
        temp.WriteFile("NuGet.config", "<configuration><!-- x --></configuration>\n");

        var snapshot = await SnapshotAsync(temp);

        Assert.Equal(["NuGet.config"], snapshot.UnstagedProjectFiles);
    }

    [Fact]
    public async Task UnstagedTrackedEvaluationFilesAreReported()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("Directory.Build.props", "<Project />\n");
        temp.WriteFile("sub/Directory.Packages.props", "<Project />\n");
        temp.WriteFile("global.json", "{}\n");
        await temp.CommitAllAsync("init");
        temp.WriteFile("Directory.Build.props", "<Project><!-- x --></Project>\n");
        temp.WriteFile("sub/Directory.Packages.props", "<Project><!-- x --></Project>\n");
        temp.WriteFile("global.json", "{ \"a\": 1 }\n");

        var snapshot = await SnapshotAsync(temp);

        Assert.Equal(
            ["Directory.Build.props", "global.json", "sub/Directory.Packages.props"], snapshot.UnstagedProjectFiles);
    }

    [Fact]
    public async Task UntrackedDirectoryBuildPropsIsReported()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("src/App.csproj", "<Project />\n");
        await temp.CommitAllAsync("init");
        temp.WriteFile("Directory.Build.props", "<Project />\n");

        var snapshot = await SnapshotAsync(temp);

        Assert.Equal(["Directory.Build.props"], snapshot.UnstagedProjectFiles);
    }

    [Fact]
    public async Task UntrackedScratchProjectIsIgnored()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("src/App.csproj", "<Project />\n");
        await temp.CommitAllAsync("init");
        temp.WriteFile("scratch/Scratch.csproj", "<Project />\n");

        var snapshot = await SnapshotAsync(temp);

        Assert.Empty(snapshot.UnstagedProjectFiles);
    }

    [Fact]
    public async Task GitignoredFileIsNotTouched()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile(".gitignore", "obj/\nDirectory.Build.props\n");
        temp.WriteFile("a.cs", "class A { }\n");
        await temp.CommitAllAsync("init");
        temp.WriteFile("obj/Gen.cs", "class G { }\n");
        temp.WriteFile("Directory.Build.props", "<Project />\n");

        var snapshot = await SnapshotAsync(temp);

        Assert.Empty(snapshot.Overlay);
        Assert.Empty(snapshot.UnstagedProjectFiles);
    }

    [Fact]
    public async Task SnapshotHonoursGitIndexFile()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("a.cs", "class A { }\n");
        await temp.CommitAllAsync("init");

        // An alternate index (as `git commit <paths>` uses) that stages a different text of a.cs.
        var alternate = Path.Combine(temp.Root, ".git", "alt-index");
        var environment = new Dictionary<string, string?> { ["GIT_INDEX_FILE"] = alternate };
        File.Copy(Path.Combine(temp.Root, ".git", "index"), alternate);
        temp.WriteFile("a.cs", "class A { int alt; }\n");
        var update = await ProcessRunner.RunAsync(
            GitExecutable.FullPath, ["add", "a.cs"], temp.Root, environment, s_ct);
        Assert.Equal(0, update.ExitCode);
        temp.WriteFile("a.cs", "class A { int work; }\n");

        var snapshot = await SnapshotAsync(temp, environment);

        Assert.Equal("class A { int alt; }\n", snapshot.Overlay[Full(temp, "a.cs")]);
        Assert.Equal([new GitChange('M', "a.cs", null)], snapshot.StagedChanges);
    }

    [Fact]
    public async Task AutocrlfWorkingTreeIsNotReportedAsUnstaged()
    {
        using var temp = await TempGitRepo.CreateAsync();
        await temp.GitAsync("config", "core.autocrlf", "true");
        temp.WriteFile("a.cs", "class A\n{\n}\n");
        await temp.CommitAllAsync("init");
        temp.WriteFile("a.cs", "class A\r\n{\r\n}\r\n");

        var snapshot = await SnapshotAsync(temp);

        Assert.Empty(snapshot.Overlay);
    }
}
