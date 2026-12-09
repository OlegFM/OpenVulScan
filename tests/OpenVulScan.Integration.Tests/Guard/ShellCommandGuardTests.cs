using System.Text;
using Xunit;

namespace OpenVulScan.Tests;

public sealed class ShellCommandGuardTests
{
    private static readonly string s_root = Path.GetFullPath("/work/repo");

    private static GuardContext ContextAt(string relativeCwd) => new(
        s_root,
        Path.GetFullPath(Path.Combine(s_root, relativeCwd)),
        ".openvulscan/baseline.tsv",
        Path.Combine(s_root, ".git", "hooks"));

    // (command, cwd relative to the repo root, expected deny)
    private static readonly (string Command, string Cwd, bool Deny)[] s_table =
    [
        // hook bypass
        ("git commit --no-verify -m x", "", true),
        ("git commit --no-veri -m x", "", true),
        ("git commit -n -m x", "", true),
        ("git commit -anm x", "", true),
        ("git -C . commit -n -m x", "", true),
        ("git merge --no-verify topic", "", true),
        ("git -c core.hooksPath=/dev/null commit -m x", "", true),
        ("git -c alias.c=\"commit --no-verify\" c -m x", "", true),
        ("git config alias.ci \"commit --no-verify\"", "", true),
        ("git config core.hooksPath x", "", true),
        ("git config --unset core.hooksPath", "", true),
        ("bash -c \"git commit --no-verify -m x\"", "", true),
        ("cmd /c git commit -n -m x", "", true),
        ("pwsh -NoProfile -Command \"git commit --no-verify -m x\"", "", true),
        ("git status && git commit -n -m x", "", true),

        // environment tricks
        ("GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=core.hooksPath GIT_CONFIG_VALUE_0=/x git commit -m x", "", true),
        ("HUSKY=0 git commit -m x", "", true),
        ("env HUSKY=0 git commit -m x", "", true),
        ("export HUSKY=0", "", true),
        ("set HUSKY=0", "", true),
        ("setx HUSKY 0", "", true),
        ("$env:HUSKY = 0", "", true),
        ("$env:GIT_CONFIG_COUNT=1", "", true),

        // hook file
        ("rm .git/hooks/pre-commit", "", true),
        ("chmod -x .git/hooks/pre-commit", "", true),
        ("echo > .git/hooks/pre-commit", "", true),
        ("rm -f .husky/pre-commit", "", true),

        // gate commands
        ("dotnet ovs hook uninstall", "", true),
        ("ovs baseline create", "", true),
        ("dotnet ovs baseline update --rules V3080", "", true),
        ("dotnet run --project src/OpenVulScan.Cli -- baseline create", "", true),
        ("./artifacts/OpenVulScan.Cli.exe baseline update", "", true),
        ("dotnet tool update OpenVulScan.Cli --version 9.9.9", "", true),

        // protected files
        ("sed -i 's/a/b/' .openvulscan.json", "", true),
        ("echo x >> .openvulscan/baseline.tsv", "", true),
        ("rm .openvulscan/baseline.tsv", "", true),
        ("rm .openvulscan/*", "", true),
        ("rm ./.openvulscan.json", "", true),
        ("cd src && rm ../global.json", "", true),
        ("rm ../global.json", "src", true),
        ("git rm .openvulscan.json", "", true),
        ("git checkout feature -- .openvulscan.json", "", true),
        ("git restore --source=HEAD~1 global.json", "", true),
        ("Remove-Item .config/dotnet-tools.json", "", true),
        ("remove-item .\\.config\\dotnet-tools.json", "", true),
        ("Set-Content global.json '{}'", "", true),
        ("rm src/NuGet.config", "", true),
        ("cp backup.json .openvulscan.json", "", true),

        // git plumbing and .git internals (R74)
        ("git commit-tree HEAD^{tree} -m x", "", true),
        ("git -C . update-ref refs/heads/master abc123", "", true),
        ("git replace abc def", "", true),
        ("echo abc > .git/MERGE_HEAD", "", true),
        ("cp x .git/CHERRY_PICK_HEAD", "", true),
        ("git symbolic-ref HEAD refs/heads/x", "", true),

        // fix round 1 (R75)
        ("rm -rf bin/*", "", false),
        ("rm -f /tmp/x/*", "", false),
        ("chmod +x scripts/*", "", false),
        ("git commit -m \"$(cat <<'EOF'\nfix: see \"git log -n 5\"; rm global.json text\nEOF\n)\"", "", false),
        ("gh pr create --title x --body \"$(cat <<'EOF'\nsee \"--no-verify\" docs\nEOF\n)\"", "", false),
        ("echo \"$(git commit --no-verify -m x)\"", "", true),
        ("echo `git commit -n -m x`", "", true),
        ("echo .openvulscan.json | xargs rm", "", true),
        ("git commit -m x >| .git/hooks/pre-commit", "", true),
        ("eval \"git commit --no-verify -m x\"", "", true),
        ("timeout 60 git commit -n -m x", "", true),
        ("git config core.hooksPath", "", false),
        ("git config core.hooksPath get", "", true),
        ("git config alias.l list", "", true),
        ("git config include.path ../x", "", true),
        ("git -c include.path=x commit -m x", "", true),
        ("git config --add alias.ci \"commit -n\"", "", true),
        ("sed -i '/^\\.husky/d' .gitignore", "", false),
        ("sed -i 's|\\.git/hooks|.husky|' docs/x.md", "", false),
        ("cp ../tpl/global.json .", "", true),
        ("git restore -sfeature .openvulscan.json", "", true),
        ("SET HUSKY=0", "", true),
        ("git commit -uno -m x", "", false),
        ("dnx OpenVulScan.Cli baseline create", "", true),

        // fix round 2 (R77)
        ("bash <<EOF\ngit commit --no-verify -m x\nEOF", "", true),
        ("sh <<'EOF'\nrm .openvulscan.json\nEOF", "", true),
        ("cat <<EOF\n$(git commit -n -m x)\nEOF", "", true),
        ("cat <<'EOF'\n$(git commit -n -m x)\nEOF", "", false),
        ("sudo -u bob git commit -n -m x", "", true),
        ("timeout -s KILL 60 git commit --no-verify -m x", "", true),
        ("nice -n 10 rm global.json", "", true),
        ("echo .openvulscan.json |\nxargs rm", "", true),
        ("echo ok &&\ngit commit -n -m x", "", true),

        // fix round 3 (R78)
        ("cat <<< \"x\"\ngit commit -n -m y", "", true),
        ("echo $(( 1 << 2 ))\ngit commit -n -m y", "", true),
        ("cat <<< \"hello\"", "", false),
        ("<<EOF bash\ngit commit -n -m x\nEOF", "", true),
        ("cat <<'EOF' | sh\nrm global.json\nEOF", "", true),
        ("env -S \"git commit --no-verify -m x\"", "", true),
        ("git config core.hooksPath -- -x", "", true),
        ("git config core.hooksPath --type=path /dev/null", "", true),
        ("git config --global --get alias.co", "", false),
        ("sed -ie 's/a/b/' .openvulscan.json", "", true),
        ("perl -pi -e 's/a/b/' src/x.cs", "", false),
        ("cp -t . ../tpl/global.json", "", true),
        ("Copy-Item -Path ../tpl/global.json -Destination .", "", true),
        ("rm -rf .g*", "", true),
        ("stdbuf -o L git commit -n -m x", "", true),
        ("sudo -C 3 git commit --no-verify -m x", "", true),
        ("sudo --zz 3 git commit -n -m x", "", true),
        ("timeout 60 dotnet test", "", false),
        ("bash <<<'git commit -n -m x'", "", true),
        ("echo 'rm .openvulscan.json' | sh", "", true),
        ("echo hi | sh -c 'cat'", "", false),
        ("echo \"git commit -n\" | grep commit", "", false),
        ("echo -n 'git commit --no-verify -m x' | bash", "", true),
        ("printf '%s\\n' 'rm global.json' | sh", "", true),
        ("env -iS \"git commit -n -m x\"", "", true),
        ("env -u FOO -S \"git commit -n -m x\"", "", true),
        ("env FOO=1 dotnet test", "", false),
        ("cp -vt . ../tpl/global.json", "", true),
        ("ln -s ../tpl/global.json .", "", true),
        ("ln -s ../shared/a.cs src/", "", false),

        // everyday commands
        ("git commit -m \"fix: handle -n flag\"", "", false),
        ("git commit -m \"--no-verify\"", "", false),
        ("git commit -am x", "", false),
        ("git log -n 5", "", false),
        ("git status && git diff", "", false),
        ("git config --get core.hooksPath", "", false),
        ("grep -rn hooksPath docs/", "", false),
        ("dotnet ovs baseline prune --rules V3080", "", false),
        ("dotnet ovs baseline diff", "", false),
        ("dotnet ovs gate", "", false),
        ("dotnet ovs hook install", "", false),
        ("dotnet tool restore", "", false),
        ("dotnet tool install dotnet-ef", "", false),
        ("cat .openvulscan.json", "", false),
        ("git add .openvulscan/baseline.tsv", "", false),
        ("git restore --staged --worktree .openvulscan/baseline.tsv", "", false),
        ("git checkout HEAD -- .openvulscan.json", "", false),
        ("git rm --cached -- global.json", "", false),
        ("dotnet test", "", false),
        ("git commit -m x 2>&1", "", false),
        ("echo hi > /dev/null", "", false),
        ("rm -rf bin obj", "", false),
        ("cp global.json /tmp/backup.json", "", false),
        ("ls .git/hooks && cat .git/hooks/pre-commit", "", false),
        ("sed -i 's/a/b/' src/Program.cs", "", false),
        ("rm src/global.json", "", false),
        ("git symbolic-ref --short HEAD", "", false),
        ("git replace --list", "", false),
        ("git update-index --refresh", "", false),
        ("git hash-object README.md", "", false),
    ];

    [Fact]
    public void DecisionTable()
    {
        var mismatches = new StringBuilder();
        var count = 0;
        foreach (var (command, cwd, deny) in s_table)
        {
            var decision = ShellCommandGuard.Evaluate(command, ContextAt(cwd));
            if ((decision is not null) == deny)
            {
                continue;
            }

            count++;
            mismatches.Append(deny ? "expected DENY, got allow: " : "expected allow, got DENY: ")
                .Append(command).Append(" [cwd=").Append(cwd).Append(']');
            if (decision is not null)
            {
                mismatches.Append("  reason: ").Append(decision.Reason);
            }

            mismatches.AppendLine();
        }

        Assert.True(count == 0, $"{count} of {s_table.Length} rows mismatch:{Environment.NewLine}{mismatches}");
    }

    [Fact]
    public void SymlinkToProtectedFileIsGuarded()
    {
        var temp = Path.Combine(Path.GetTempPath(), "ovs-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            // macOS temp lives behind a symlink; compare real paths.
            var root = Directory.ResolveLinkTarget(temp, returnFinalTarget: true)?.FullName ?? temp;
            File.WriteAllText(Path.Combine(root, ".openvulscan.json"), "{}");
            try
            {
                File.CreateSymbolicLink(Path.Combine(root, "link.json"), Path.Combine(root, ".openvulscan.json"));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                return; // Windows without the symlink privilege; Linux/macOS CI exercises this.
            }

            var context = new GuardContext(root, root, ".openvulscan/baseline.tsv", Path.Combine(root, ".git", "hooks"));

            Assert.NotNull(ShellCommandGuard.Evaluate("rm link.json", context));
            Assert.Null(ShellCommandGuard.Evaluate("rm other.json", context));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void DeepNestingIsDeniedNotCrashed()
    {
        var commandLine = string.Concat(Enumerable.Repeat("$(echo ", 200)) + string.Concat(Enumerable.Repeat(")", 200));

        var decision = ShellCommandGuard.Evaluate(commandLine, ContextAt(""));

        Assert.NotNull(decision);
        Assert.Contains("nested too deeply", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ExistingNuGetConfigIsFoundCaseInsensitively()
    {
        var temp = Path.Combine(Path.GetTempPath(), "ovs-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(temp, "src"));
        try
        {
            var root = Directory.ResolveLinkTarget(temp, returnFinalTarget: true)?.FullName ?? temp;
            File.WriteAllText(Path.Combine(root, "src", "nuget.config"), "<configuration/>");
            var context = new GuardContext(root, root, ".openvulscan/baseline.tsv", Path.Combine(root, ".git", "hooks"));

            Assert.NotNull(ShellCommandGuard.Evaluate("rm src/NuGet.*", context));
            Assert.Null(ShellCommandGuard.Evaluate("rm src/Other.*", context));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void ReasonsPointToTheHuman()
    {
        var decision = ShellCommandGuard.Evaluate("git commit --no-verify -m x", ContextAt(""));

        Assert.NotNull(decision);
        Assert.Contains("human", decision.Reason, StringComparison.OrdinalIgnoreCase);
    }
}
