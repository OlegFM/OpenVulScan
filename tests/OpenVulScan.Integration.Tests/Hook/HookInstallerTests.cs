using System.Text;
using Xunit;

namespace OpenVulScan.Tests;

public sealed class HookInstallerTests
{
    private const string Foreign = "#!/bin/sh\necho mine\n";

    private static async Task<GitRepository> OpenAsync(TempGitRepo temp) =>
        await GitRepository.OpenAsync(temp.Root, null, CancellationToken.None).ConfigureAwait(false)
            ?? throw new InvalidOperationException("not a repository");

    private static string HookPath(TempGitRepo temp) => Path.Combine(temp.HooksDirectory, "pre-commit");

    [Fact]
    public async Task InstallWritesScriptWithMarker()
    {
        using var temp = await TempGitRepo.CreateAsync();
        var repo = await OpenAsync(temp);

        var result = await HookInstaller.InstallAsync(repo, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        var bytes = await File.ReadAllBytesAsync(HookPath(temp));
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        var text = new UTF8Encoding(false).GetString(bytes);
        Assert.Equal(HookInstaller.BuildScript(), text);
        Assert.DoesNotContain('\r', text);
        Assert.Contains(HookInstaller.Marker, text, StringComparison.Ordinal);
        if (!OperatingSystem.IsWindows())
        {
            Assert.True(File.GetUnixFileMode(HookPath(temp)).HasFlag(UnixFileMode.UserExecute));
        }
    }

    [Fact]
    public async Task InstallIsIdempotent()
    {
        using var temp = await TempGitRepo.CreateAsync();
        var repo = await OpenAsync(temp);

        await HookInstaller.InstallAsync(repo, CancellationToken.None);
        var second = await HookInstaller.InstallAsync(repo, CancellationToken.None);

        Assert.Equal(0, second.ExitCode);
        Assert.Equal(HookInstaller.BuildScript(), await File.ReadAllTextAsync(HookPath(temp)));
    }

    [Fact]
    public async Task InstallRefusesForeignHook()
    {
        using var temp = await TempGitRepo.CreateAsync();
        await File.WriteAllTextAsync(HookPath(temp), Foreign);
        var repo = await OpenAsync(temp);

        var result = await HookInstaller.InstallAsync(repo, CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("dotnet ovs gate", result.Message, StringComparison.Ordinal);
        Assert.Equal(Foreign, await File.ReadAllTextAsync(HookPath(temp)));
    }

    [Fact]
    public async Task ForeignHookMentioningMarkerIsNotOurs()
    {
        using var temp = await TempGitRepo.CreateAsync();
        var foreign = "#!/bin/sh\necho mine\n" + HookInstaller.Marker + " copied comment\n";
        await File.WriteAllTextAsync(HookPath(temp), foreign);
        var repo = await OpenAsync(temp);

        var install = await HookInstaller.InstallAsync(repo, CancellationToken.None);
        var uninstall = await HookInstaller.UninstallAsync(repo, CancellationToken.None);

        Assert.Equal(1, install.ExitCode);
        Assert.Equal(1, uninstall.ExitCode);
        Assert.Equal(foreign, await File.ReadAllTextAsync(HookPath(temp)));
    }

    [Fact]
    public async Task InstallRespectsCoreHooksPath()
    {
        using var temp = await TempGitRepo.CreateAsync();
        var custom = Path.Combine(temp.Root, "custom-hooks");
        await temp.GitAsync("config", "core.hooksPath", custom);
        var repo = await OpenAsync(temp);

        var result = await HookInstaller.InstallAsync(repo, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.True(File.Exists(Path.Combine(custom, "pre-commit")));
        Assert.False(File.Exists(HookPath(temp)));
    }

    [Fact]
    public async Task InstallFromLinkedWorktreeWritesSharedHook()
    {
        using var temp = await TempGitRepo.CreateAsync();
        await temp.GitAsync("config", "--unset", "core.hooksPath");
        temp.WriteFile("a.txt", "a");
        await temp.CommitAllAsync("init");
        var linked = temp.Root + "-linked";
        await temp.GitAsync("worktree", "add", "-q", linked, "-b", "side");
        try
        {
            var repo = await GitRepository.OpenAsync(linked, null, CancellationToken.None);
            Assert.NotNull(repo);

            var result = await HookInstaller.InstallAsync(repo, CancellationToken.None);

            Assert.Equal(0, result.ExitCode);
            Assert.True(File.Exists(Path.Combine(temp.Root, ".git", "hooks", "pre-commit")));
        }
        finally
        {
            await temp.GitRawAsync("worktree", "remove", "--force", linked);
        }
    }

    [Fact]
    public async Task UninstallRemovesOnlyOwnHook()
    {
        using var temp = await TempGitRepo.CreateAsync();
        var repo = await OpenAsync(temp);

        var missing = await HookInstaller.UninstallAsync(repo, CancellationToken.None);
        Assert.Equal(0, missing.ExitCode);

        await HookInstaller.InstallAsync(repo, CancellationToken.None);
        var removed = await HookInstaller.UninstallAsync(repo, CancellationToken.None);
        Assert.Equal(0, removed.ExitCode);
        Assert.False(File.Exists(HookPath(temp)));

        await File.WriteAllTextAsync(HookPath(temp), Foreign);
        var foreign = await HookInstaller.UninstallAsync(repo, CancellationToken.None);
        Assert.Equal(1, foreign.ExitCode);
        Assert.Equal(Foreign, await File.ReadAllTextAsync(HookPath(temp)));
    }

    [Fact]
    public async Task HookAllowsCommitWithoutConfig()
    {
        using var temp = await TempGitRepo.CreateAsync();
        await HookInstaller.InstallAsync(await OpenAsync(temp), CancellationToken.None);
        temp.WriteFile("a.txt", "a");
        await temp.GitAsync("add", "-A");

        var commit = await temp.GitRawAsync("commit", "-q", "-m", "x");

        Assert.Equal(0, commit.ExitCode);
    }

    [Fact]
    public async Task HookBlocksCommitWhenToolIsMissing()
    {
        using var temp = await TempGitRepo.CreateAsync();
        await HookInstaller.InstallAsync(await OpenAsync(temp), CancellationToken.None);
        temp.WriteFile(".openvulscan.json", "{}");
        await temp.GitAsync("add", "-A");

        var commit = await temp.GitRawAsync("commit", "-q", "-m", "x");

        Assert.NotEqual(0, commit.ExitCode);
        Assert.Contains("dotnet tool restore", commit.Stderr, StringComparison.Ordinal);
        var head = await temp.GitRawAsync("rev-parse", "--verify", "-q", "HEAD");
        Assert.NotEqual(0, head.ExitCode);
    }
}
