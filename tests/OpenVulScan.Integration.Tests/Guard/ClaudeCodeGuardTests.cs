using System.Text;
using System.Text.Json;
using Xunit;

namespace OpenVulScan.Tests;

public sealed class ClaudeCodeGuardTests
{
    private static string Hook(string tool, object input, string cwd) =>
        JsonSerializer.Serialize(new { tool_name = tool, tool_input = input, cwd });

    private static async Task<TempGitRepo> AdoptedRepoAsync()
    {
        var repo = await TempGitRepo.CreateAsync().ConfigureAwait(false);
        repo.WriteFile(".openvulscan.json", "{ \"solution\": \"App.slnx\" }");
        return repo;
    }

    private static string? Read(string path) => File.Exists(path) ? File.ReadAllText(path) : null;

    [Fact]
    public async Task NoConfigAllowsEverything()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var json = Hook("Bash", new { command = "git commit --no-verify -m x" }, repo.Root);

        Assert.Null(await ClaudeCodeGuard.EvaluateAsync(json, Read, CancellationToken.None));
    }

    [Fact]
    public async Task BashDenyProducesHookJson()
    {
        using var repo = await AdoptedRepoAsync();
        var json = Hook("Bash", new { command = "git commit --no-verify -m x" }, repo.Root);

        var decision = await ClaudeCodeGuard.EvaluateAsync(json, Read, CancellationToken.None);

        Assert.NotNull(decision);
        var output = ClaudeCodeGuard.FormatDeny(decision);
        using var document = JsonDocument.Parse(output);
        var specific = document.RootElement.GetProperty("hookSpecificOutput");
        Assert.Equal("PreToolUse", specific.GetProperty("hookEventName").GetString());
        Assert.Equal("deny", specific.GetProperty("permissionDecision").GetString());
        Assert.Equal(decision.Reason, specific.GetProperty("permissionDecisionReason").GetString());
        Assert.Single(document.RootElement.EnumerateObject());
        Assert.Equal(3, specific.EnumerateObject().Count());
    }

    [Fact]
    public async Task PowerShellToolIsChecked()
    {
        using var repo = await AdoptedRepoAsync();
        var json = Hook("PowerShell", new { command = "git commit --no-verify -m x" }, repo.Root);

        Assert.NotNull(await ClaudeCodeGuard.EvaluateAsync(json, Read, CancellationToken.None));
    }

    [Fact]
    public async Task HarmlessBashIsAllowed()
    {
        using var repo = await AdoptedRepoAsync();
        var json = Hook("Bash", new { command = "git status" }, repo.Root);

        Assert.Null(await ClaudeCodeGuard.EvaluateAsync(json, Read, CancellationToken.None));
    }

    [Fact]
    public async Task EditOfConfigIsDenied()
    {
        using var repo = await AdoptedRepoAsync();
        var json = Hook(
            "Edit", new { file_path = Path.Combine(repo.Root, ".openvulscan.json"), old_string = "a", new_string = "b" }, repo.Root);

        Assert.NotNull(await ClaudeCodeGuard.EvaluateAsync(json, Read, CancellationToken.None));
    }

    [Fact]
    public async Task MalformedInputIsDenied()
    {
        var decision = await ClaudeCodeGuard.EvaluateAsync("{ not json", Read, CancellationToken.None);

        Assert.NotNull(decision);
        Assert.Contains("could not read", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownToolIsAllowed()
    {
        using var repo = await AdoptedRepoAsync();
        var json = Hook("Read", new { file_path = Path.Combine(repo.Root, ".openvulscan.json") }, repo.Root);

        Assert.Null(await ClaudeCodeGuard.EvaluateAsync(json, Read, CancellationToken.None));
    }

    [Fact]
    public async Task ExecuteWritesDenyJsonWithoutBomAndExitsZero()
    {
        using var repo = await AdoptedRepoAsync();
        var json = Hook("Bash", new { command = "git commit --no-verify -m x" }, repo.Root);
        using var stdin = new MemoryStream(Encoding.UTF8.GetBytes(json));
        using var stdout = new MemoryStream();

        var exit = await GuardCommand.ExecuteAsync(stdin, stdout, CancellationToken.None);

        Assert.Equal(0, exit);
        var bytes = stdout.ToArray();
        Assert.NotEmpty(bytes);
        Assert.NotEqual(0xEF, bytes[0]);
        Assert.Contains("\"permissionDecision\":\"deny\"", Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecutePrintsNothingOnAllow()
    {
        using var stdin = new MemoryStream(Encoding.UTF8.GetBytes(Hook("Read", new { }, Path.GetTempPath())));
        using var stdout = new MemoryStream();

        var exit = await GuardCommand.ExecuteAsync(stdin, stdout, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Empty(stdout.ToArray());
    }

    [Fact]
    public async Task EditInOtherAdoptedRepoIsCheckedAgainstThatRepo()
    {
        using var a = await AdoptedRepoAsync();
        using var b = await AdoptedRepoAsync();
        var json = Hook("Write", new { file_path = Path.Combine(b.Root, ".openvulscan.json"), content = "{}" }, a.Root);

        Assert.NotNull(await ClaudeCodeGuard.EvaluateAsync(json, Read, CancellationToken.None));
    }

    [Fact]
    public async Task EditWithCwdOutsideAnyRepoIsCheckedByFileRepo()
    {
        using var repo = await AdoptedRepoAsync();
        var json = Hook("Write", new { file_path = Path.Combine(repo.Root, ".openvulscan.json"), content = "{}" }, Path.GetTempPath());

        Assert.NotNull(await ClaudeCodeGuard.EvaluateAsync(json, Read, CancellationToken.None));
    }

    [Fact]
    public async Task EditCreatingFileInNewDirectoryOfAdoptedRepoIsChecked()
    {
        using var repo = await AdoptedRepoAsync();
        var json = Hook(
            "Write", new { file_path = Path.Combine(repo.Root, "new", "dir", "A.cs"), content = "// ovs:disable V3080\nclass A { }\n" }, Path.GetTempPath());

        Assert.NotNull(await ClaudeCodeGuard.EvaluateAsync(json, Read, CancellationToken.None));
    }

    [Fact]
    public async Task MalformedEditInputIsDenied()
    {
        using var repo = await AdoptedRepoAsync();
        var json = Hook("Edit", "text", repo.Root);

        var decision = await ClaudeCodeGuard.EvaluateAsync(json, Read, CancellationToken.None);

        Assert.NotNull(decision);
        Assert.Contains("could not read", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadFileFailureIsDenied()
    {
        using var repo = await AdoptedRepoAsync();
        var json = Hook("Bash", new { command = "git status" }, repo.Root);

        Assert.NotNull(await ClaudeCodeGuard.EvaluateAsync(json, _ => throw new IOException("locked"), CancellationToken.None));
    }

    [Fact]
    public async Task StrayCancellationExceptionIsDenied()
    {
        using var repo = await AdoptedRepoAsync();
        var json = Hook("Bash", new { command = "git status" }, repo.Root);

        Assert.NotNull(await ClaudeCodeGuard.EvaluateAsync(json, _ => throw new OperationCanceledException(), CancellationToken.None));
    }

    [Fact]
    public async Task OversizedStdinIsDeniedWithExitZero()
    {
        using var stdin = new MemoryStream(new byte[(8 * 1024 * 1024) + 1]);
        using var stdout = new MemoryStream();

        var exit = await GuardCommand.ExecuteAsync(stdin, stdout, CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Contains("\"permissionDecision\":\"deny\"", Encoding.UTF8.GetString(stdout.ToArray()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteToHooksPathOutsideWorkTreeIsDenied()
    {
        using var repo = await AdoptedRepoAsync();
        var hooks = Path.Combine(Path.GetTempPath(), "ovs-hooks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(hooks);
        try
        {
            await repo.GitAsync("config", "core.hooksPath", hooks);
            var json = Hook("Write", new { file_path = Path.Combine(hooks, "pre-push"), content = "#!/bin/sh\n" }, repo.Root);

            Assert.NotNull(await ClaudeCodeGuard.EvaluateAsync(json, Read, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(hooks, recursive: true);
        }
    }

    [Fact]
    public async Task SymlinkOutsideAnyRepoToConfigIsDenied()
    {
        using var repo = await AdoptedRepoAsync();
        var outside = Path.Combine(Path.GetTempPath(), "ovs-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            var link = Path.Combine(outside, "link.json");
            try
            {
                File.CreateSymbolicLink(link, Path.Combine(repo.Root, ".openvulscan.json"));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                return; // symlink creation not permitted here
            }

            var json = Hook("Write", new { file_path = link, content = "{}" }, Path.GetTempPath());

            Assert.NotNull(await ClaudeCodeGuard.EvaluateAsync(json, Read, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task LeadingByteOrderMarkIsIgnored()
    {
        using var repo = await AdoptedRepoAsync();
        var json = "\uFEFF" + Hook("Bash", new { command = "git commit --no-verify -m x" }, repo.Root);

        Assert.NotNull(await ClaudeCodeGuard.EvaluateAsync(json, Read, CancellationToken.None));
    }

    [Fact]
    public async Task DevicePrefixPathOfConfigIsDenied()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var repo = await AdoptedRepoAsync();
        var json = Hook("Write", new { file_path = @"\\?\" + repo.Root.Replace('/', '\\') + @"\.openvulscan.json", content = "{}" }, repo.Root);

        Assert.NotNull(await ClaudeCodeGuard.EvaluateAsync(json, Read, CancellationToken.None));
    }

    [Fact]
    public async Task SymlinkInsideRepoToFileOutsideIsCheckedForSilencing()
    {
        using var repo = await AdoptedRepoAsync();
        var outside = Path.Combine(Path.GetTempPath(), "ovs-target-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            var target = Path.Combine(outside, "A.cs");
            await File.WriteAllTextAsync(target, "class A { }\n");
            var link = Path.Combine(repo.Root, "A.cs");
            try
            {
                File.CreateSymbolicLink(link, target);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                return; // symlink creation not permitted here
            }

            var silencing = Hook("Edit", new { file_path = link, old_string = "class A { }", new_string = "// ovs:disable V3080\nclass A { }" }, repo.Root);
            var plain = Hook("Edit", new { file_path = link, old_string = "class A { }", new_string = "class A { int x; }" }, repo.Root);

            Assert.NotNull(await ClaudeCodeGuard.EvaluateAsync(silencing, Read, CancellationToken.None));
            Assert.Null(await ClaudeCodeGuard.EvaluateAsync(plain, Read, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task SymlinkInsideRepoIsCheckedForSilencingWithCwdOutsideAnyRepo()
    {
        using var repo = await AdoptedRepoAsync();
        var outside = Path.Combine(Path.GetTempPath(), "ovs-target-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            var target = Path.Combine(outside, "A.cs");
            await File.WriteAllTextAsync(target, "class A { }\n");
            var link = Path.Combine(repo.Root, "A.cs");
            try
            {
                File.CreateSymbolicLink(link, target);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                return; // symlink creation not permitted here
            }

            // The working directory is outside any repository: only the repository the path is written in can tell.
            var silencing = Hook("Edit", new { file_path = link, old_string = "class A { }", new_string = "// ovs:disable V3080\nclass A { }" }, outside);
            var plain = Hook("Edit", new { file_path = link, old_string = "class A { }", new_string = "class A { int x; }" }, outside);

            Assert.NotNull(await ClaudeCodeGuard.EvaluateAsync(silencing, Read, CancellationToken.None));
            Assert.Null(await ClaudeCodeGuard.EvaluateAsync(plain, Read, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task NetworkPathEditIsJudgedByItsMarkers()
    {
        // "//host/share" is a UNC path only on Windows; elsewhere a leading "//" is "/" and shares are mounted local paths:
        // the normal repository rules judge the edit.
        if (!OperatingSystem.IsWindows())
        {
            using var repo = await AdoptedRepoAsync();
            var path = "/" + repo.Root + "/src/A.cs";
            var unixSilencing = Hook("Write", new { file_path = path, content = "// ovs:disable V3080\nclass A { }\n" }, repo.Root);
            var unixPlain = Hook("Write", new { file_path = path, content = "class A { }\n" }, repo.Root);

            Assert.NotNull(await ClaudeCodeGuard.EvaluateAsync(unixSilencing, Read, CancellationToken.None));
            Assert.Null(await ClaudeCodeGuard.EvaluateAsync(unixPlain, Read, CancellationToken.None));
            return;
        }

        var cwd = Path.GetTempPath();
        var silencing = Hook("Write", new { file_path = "//nohost.invalid/share/src/A.cs", content = "// ovs:disable V3080\nclass A { }\n" }, cwd);
        var plain = Hook("Write", new { file_path = "//nohost.invalid/share/src/A.cs", content = "class A { }\n" }, cwd);

        Assert.NotNull(await ClaudeCodeGuard.EvaluateAsync(silencing, _ => null, CancellationToken.None));
        Assert.Null(await ClaudeCodeGuard.EvaluateAsync(plain, _ => null, CancellationToken.None));
    }

    [Fact]
    public void NetworkPathsAreNotProbedForTheNearestDirectory() =>
        // On Windows the admin share usually exists, so a probe would find it; a network lookup can take seconds.
        Assert.Null(ClaudeCodeGuard.NearestExistingDirectory("//localhost/C$/Windows/x.cs"));

    [Fact]
    public async Task SilencingEditOutsideAnyRepoIsAllowedEvenWithCwdInAdoptedRepo()
    {
        using var repo = await AdoptedRepoAsync();
        var outside = Path.Combine(Path.GetTempPath(), "ovs-free-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            var json = Hook("Write", new { file_path = Path.Combine(outside, "A.cs"), content = "// ovs:disable V3080\nclass A { }\n" }, repo.Root);

            Assert.Null(await ClaudeCodeGuard.EvaluateAsync(json, Read, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task GitFailureReasonCarriesTheMessageOnOneLine()
    {
        using var repo = await AdoptedRepoAsync();
        var json = Hook("Bash", new { command = "git status" }, repo.Root);

        var decision = await ClaudeCodeGuard.EvaluateAsync(
            json, _ => throw new GitException("fatal: bad object\n  second line\n" + new string('x', 400)), CancellationToken.None);

        Assert.NotNull(decision);
        Assert.Contains("fatal: bad object second line", decision.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', decision.Reason);
        Assert.True(decision.Reason.Length < 450, decision.Reason);
    }
}
