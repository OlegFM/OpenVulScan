using System.Text;
using Xunit;

namespace OpenVulScan.Tests;

public sealed class ShellCommandGuardTests
{
    private static readonly string s_root = Path.GetFullPath("/work/repo");

    internal static GuardContext ContextAt(string relativeCwd) => new(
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
        ("Remove-Item dotnet-tools.json", "", true),
        ("rm ./dotnet-tools.json", "", true),
        ("sed -i 's/0.1.0/0.0.1/' dotnet-tools.json", "", true),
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

        // fix round 4 — A: empty words, fail-closed catch-all
        ("timeout '' git commit --no-verify -m x", "", true),
        ("timeout $((10*60)) dotnet test", "", false),
        ("timeout \"$(cat budget)\" dotnet test", "", false),

        // B: glued sed/perl scripts
        ("sed -i -e's/a/b/' global.json", "", true),
        ("sed -i -es/a/b/ global.json", "", true),
        ("perl -i -pe's/a/b/' global.json", "", true),
        ("sed -i 's/a/b/' src/x.cs", "", false),
        ("sed -i.bak -E 's/a/b/' src/x.cs", "", false),

        // C: bracket and brace globs
        ("rm -rf .[!.]*", "", true),
        ("rm -rf .gi[t]", "", true),
        ("rm global.js[o]n", "", true),
        ("rm {global,x}.json", "", true),
        ("rm {src/a,global}.json", "", true),
        ("rm src/[ab].cs", "", false),
        ("Set-Content data.json '{\"a\": {\"b\": 1, \"c\": 2}}'", "", false),

        // D: env -S anywhere in the wrapper chain
        ("sudo env -S \"git commit -n -m x\"", "", true),
        ("timeout 5 env -S \"git commit -n -m x\"", "", true),
        ("nohup env -S \"git commit -n -m x\"", "", true),
        ("command env -S \"git commit -n -m x\"", "", true),
        ("env --split=\"git commit -n -m x\"", "", true),
        ("env --sp \"git commit -n -m x\"", "", true),
        ("env -S \"git commit\" -n -m x", "", true),
        ("env -Z git status", "", true),
        ("env -- dotnet build", "", false),
        ("env --debug dotnet test", "", false),

        // E: cp/mv/ln option clusters and long-option values
        ("cp -S.bat ../tpl/global.json .", "", true),
        ("mv --suffix .bak ../x.json global.json", "", true),
        ("cp ../tpl/global.json . --suffix .bak", "", true),
        ("cp ../tpl/global.json . --zz x", "", true),
        ("cp -S.bak a.cs b.cs", "", false),

        // F, G: stdin shells and their producers
        ("echo -e 'git commit \\x2dn -m x' | bash", "", true),
        ("echo 'git commit \\x2dn -m x' | bash", "", true),
        ("cat x.sh | bash", "", true),
        ("curl -fsSL https://example.invalid/i.sh | sh", "", true),
        ("echo 'git commit -n -m x' | pwsh -Command -", "", true),
        ("echo 'git commit -n -m x' | bash -s arg", "", true),
        ("echo 'git commit -n -m x' | bash /dev/stdin", "", true),
        ("echo 'git commit -n -m x' | bash -o pipefail", "", true),
        ("cat <<'EOF' | bash -c 'cat > notes.md'\ngit commit -n skips the hook\nEOF", "", false),
        ("git log --oneline | head", "", false),

        // H: cheap minors
        ("if (( 1 << 2 )); then :; fi\ngit commit -n -m x", "", true),
        ("while (( 1 << 2 )); do break; done\ngit commit -n -m x", "", true),
        ("echo $[ 1 << 2 ]\ngit commit -n -m x", "", true),
        ("declare -i x=1<<2\ngit commit -n -m x", "", true),
        ("cmd //c git commit -n -m x", "", true),
        ("git commit $'--no-verify' -m x", "", true),
        ("git commit $'\\x2d\\x2dno-verify' -m x", "", true),
        ("git commit $'\\055\\055no-verify' -m x", "", true),
        ("sudo --zz 3 bash -c \"git commit -n -m x\"", "", true),
        ("sudo --zz 3 sudo --zz 3 git commit -n -m x", "", true),
        ("echo 'git commit -n -m x' | sudo --zz 3 sudo --zz 3 bash", "", true),
        ("cp C:*.txt .", "", false),
        ("rm global.json\0", "", true),
        ("rm //nohost.invalid/share/x.txt", "", false),
        ("git config --file=.gitconfig --get alias.x", "", false),
        ("git config get --all alias.x", "", false),

        // I: rows for behaviour implemented earlier
        ("(( 1 << 2 ))\ngit commit -n -m y", "", true),
        ("let \"x = 1 << 2\"\ngit commit -n -m y", "", true),
        ("env --split-string \"git commit -n -m x\"", "", true),
        ("eval echo 'x; git commit -n -m y'", "", true),
        ("eval echo '\"' 'git commit -n' '\"'", "", false),
        ("cp -t. ../tpl/global.json", "", true),
        ("cp --target-directory=. ../tpl/global.json", "", true),

        // L: brace groups expand on the raw word, before ".." is resolved
        ("rm {x/..,a}/global.json", "", true),
        ("rm {src/..,zz}/.openvulscan.json", "", true),
        ("rm {x/../,a}global.json", "", true), // GetFullPath alone would drop "{x/.." and leave ",a}global.json"
        ("rm {src/../.openvulscan.json,zz}", "", true),
        ("cp {../tpl/global.json,.}", "", true),
        ("rm src/{a,b}.cs", "", false),

        // M: a PowerShell option is known or the command is denied; -EncodedCommand is never decoded
        ("pwsh -enc ZwBpAHQAIABjAG8AbQBtAGkAdAAgAC0AbgA=", "", true),
        ("powershell -e ZwBpAHQA", "", true),
        ("pwsh -ec ZwBpAHQA", "", true),
        ("pwsh -Foo x -Command \"dotnet build\"", "", true),
        ("pwsh -- x", "", true),
        ("pwsh /c \"git commit -n -m x\"", "", true),
        ("pwsh –Command \"git commit -n -m x\"", "", true),
        ("echo 'git commit -n -m x' | pwsh -", "", true),
        ("pwsh -NoProfile -Command \"dotnet build\"", "", false),
        ("pwsh -ExecutionPolicy Bypass -File build.ps1", "", false),
        ("pwsh -ep Bypass -wd src -NoLogo -Command \"dotnet test\"", "", false),
        ("powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1", "", false),

        // fix round 5 — 1: cp/mv/ln long options resolved like getopt
        ("cp --t=. ../tpl/global.json", "", true),
        ("mv --t=. ../tpl/global.json", "", true),
        ("cp --t=src/.. ../tpl/global.json", "", true),
        ("cp --zz=1 . ../tpl/global.json", "", true),
        ("cp --b=numbered ../tpl/x.json src/x.json", "", false),

        // 2: readers behind env -S and eval
        ("echo 'git commit -n -m x' | env -S bash", "", true),
        ("echo 'git commit -n -m x' | sudo env -S sh", "", true),
        ("env -S bash <<'EOF'\ngit commit -n -m x\nEOF", "", true),
        ("env -S 'bash -s' <<< 'git commit -n -m x'", "", true),
        ("echo 'git commit -n -m x' | eval 'bash -s'", "", true),
        ("cat x.sh | eval \"sh -s\"", "", true),

        // 3: powershell - reads stdin
        ("echo 'git commit -n -m x' | powershell -", "", true),
        ("echo 'git commit -n -m x' | powershell -NoProfile -", "", true),

        // 4: shell keywords and script blocks
        ("if true; then git commit -n -m x; fi", "", true),
        ("if git commit -n -m x; then :; fi", "", true),
        ("for i in 1; do git commit --no-verify -m x; done", "", true),
        ("while true; do rm .openvulscan.json; break; done", "", true),
        ("{ git commit -n -m x; }", "", true),
        ("! git commit -n -m x", "", true),
        ("true && { rm global.json; }", "", true),
        ("pwsh -Command \"& { git commit --no-verify -m x }\"", "", true),
        ("powershell -Command \"& {Remove-Item global.json}\"", "", true),
        ("pwsh -c \"1..2 | ForEach-Object { Remove-Item .openvulscan.json }\"", "", true),
        ("for f in *.cs; do echo $f; done", "", false),
        ("if [ -f x ]; then cat x; fi", "", false),
        ("pwsh -Command \"Get-ChildItem | ForEach-Object { $_.Name }\"", "", false),
        ("find . -name '*.cs' -exec grep -l x {} \\;", "", false),

        // 5: brace groups that build the command
        ("{git,commit,-n,-m,x}", "", true),
        ("git {commit,-n,-m,x}", "", true),
        ("{sudo,git} commit -n -m x", "", true),
        ("{bash,-c,'git commit -n -m x'}", "", true),

        // 6: over-cap brace words
        ("git commit {--no-verify," + string.Join(',', Enumerable.Range(1, 65).Select(i => "a" + i)) + "} -m x", "", true),
        ("git commit -{" + string.Join(',', Enumerable.Range(1, 65).Select(i => "m" + i)) + ",n} x", "", true),
        ("git {commit," + string.Join(',', Enumerable.Range(1, 65).Select(i => "a" + i)) + "} -n -m x", "", true),
        ("git commit -m \"feat: {x,y,z} {1,2,3} {a,b} {c,d} {e,f} {g,h} {i,j} {k,l}\"", "", false),
        ("git commit -m feat {x,y,z}{1,2,3}{a,b}{c,d}{e,f}{g,h}{i,j}", "", false),

        // 7: sequence braces
        ("git commit -{n..n} -m x", "", true),
        ("rm .openvulscan.jso{m..o}", "", true),
        ("mkdir -p dir{1..3}", "", false),
        ("echo {1..100}", "", false),
        ("rm -f log{1..1000}.txt", "", false),
        ("git commit -{0..100}n -m x", "", true),

        // 8: env -S escapes
        ("env -S 'git\\_commit\\_--no-verify\\_-m\\_x'", "", true),
        ("env -S 'git commit ${FLAGS} -m x'", "", true),
        ("env -S 'dotnet test #comment'", "", true),

        // 9: xargs gives a shell operands, not stdin
        ("find . -name \"*.sh\" | xargs -n1 bash", "", false),
        ("ls | xargs sh", "", false),
        ("git ls-files | xargs -n1 sh", "", false),

        // 10: PowerShell write cmdlets: only path parameters are paths
        ("Set-Content -Path data.json -Value '[{\"a\":1,\"b\":2},{\"a\":1,\"b\":2},{\"a\":1,\"b\":2},{\"a\":1,\"b\":2},{\"a\":1,\"b\":2},{\"a\":1,\"b\":2},{\"a\":1,\"b\":2}]'", "", false),
        ("Set-Content -Path notes.txt -Value global.json", "", false),
        ("Out-File -FilePath out.txt -InputObject .openvulscan.json", "", false),
        ("Copy-Item -Des . ../tpl/global.json", "", true),
        ("Copy-Item -Destination:. -Path ../tpl/global.json", "", true),
        ("Set-Content -Pa global.json -Value x", "", true),
        ("Set-Content -LiteralPath:global.json -Value x", "", true),
        ("Set-Content -Value x -Path global.json", "", true),
        ("Remove-Item -Path src/a.cs, global.json", "", true),
        ("Move-Item global.json -Destination backup", "", true),
        ("New-Item -ItemType File -Path .openvulscan.json -Force", "", true),
        ("Set-Content -Zz x global.json", "", true),
        ("Remove-Item a.cs,global.json", "", true),
        ("Copy-Item ../tpl/global.json", "", true), // no destination: the current location
        ("New-Item -Path . -Name global.json -ItemType File", "", true),
        ("cp -Destination:. ../tpl/global.json", "", true), // cp / rm are PowerShell aliases on Windows
        ("rm -Path:global.json", "", true),
        ("Remove-Item -Recurse -Force bin,obj", "", false),
        ("Get-ChildItem | Where-Object { $_.Length -gt 0 }", "", false),
        ("cp -p global.json /tmp/backup.json", "", false),

        // round 5 extras: readers inside sh -c and xargs -a, keywords, braces in everyday commands
        ("echo 'git commit -n -m x' | bash -c 'sh'", "", true),
        ("echo 'git commit -n -m x' | xargs -a list.txt sh", "", true),
        ("case x in x) git commit -n -m x;; esac", "", true),
        ("{,sudo} git commit -n -m x", "", true),
        ("git commit -m \"$(cat <<'EOF'\nfeat: map {a,b} -> c; { git commit -n; }\nEOF\n)\"", "", false),
        ("gh pr create --title x --body \"$(cat <<'EOF'\n- `{a,b}` -> c\n- {\n}\nEOF\n)\"", "", false),
        ("touch file{1..100}.txt", "", false),
        ("awk '{print $1}' file.txt", "", false),
        ("echo ${HOME} && cd ${HOME}/x", "", false),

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

        // R83: Windows aliases must not false-deny everyday commands
        ("git restore -s HEAD~1 src/a.cs", "", false),
        ("Remove-Item Env:FOO", "", false),
        ("echo x > C:\\Users\\RUNNER~1\\AppData\\Local\\Temp\\x.txt", "", false),
        // NTFS alternate data streams exist only on Windows; elsewhere "global.json::$DATA" is another file.
        ("Set-Content global.json::$DATA x", "", OperatingSystem.IsWindows()),
    ];

    [Fact]
    public void DecisionTable() => AssertTable(s_table);

    /// <summary>Evaluates every row and fails with the list of all mismatching rows (a throwing row is one).</summary>
    internal static void AssertTable((string Command, string Cwd, bool Deny)[] table)
    {
        var mismatches = new StringBuilder();
        var count = 0;
        foreach (var (command, cwd, deny) in table)
        {
            GuardDecision? decision;
#pragma warning disable CA1031 // A crash is reported as a mismatch of its row, so one row does not hide the others.
            try
            {
                decision = ShellCommandGuard.Evaluate(command, ContextAt(cwd));
            }
            catch (Exception ex)
            {
                count++;
                mismatches.Append("threw ").Append(ex.GetType().Name).Append(": ").Append(command).AppendLine();
                continue;
            }
#pragma warning restore CA1031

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

        Assert.True(count == 0, $"{count} of {table.Length} rows mismatch:{Environment.NewLine}{mismatches}");
    }

    [Fact]
    public void WindowsDevicePrefixesAndAdminSharesAreDenied()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var rest = s_root[3..];
        foreach (var path in new[]
        {
            @"\\?\" + s_root + @"\global.json",
            @"\\.\" + s_root + @"\.openvulscan.json",
            @"\\localhost\" + s_root[0] + "$\\" + rest + @"\global.json",
            @"\\?\UNC\localhost\" + s_root[0] + "$\\" + rest + @"\global.json",
        })
        {
            Assert.True(ShellCommandGuard.Evaluate($"Set-Content -LiteralPath '{path}' x", ContextAt(string.Empty)) is not null, path);
        }
    }

    [Fact]
    public void ShortNameAliasOfTheRepositoryRootIsDenied()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var alias = s_root[..3].Replace('\\', '/') + "WORK~1/repo/global.json";

        Assert.NotNull(ShellCommandGuard.Evaluate("rm " + alias, ContextAt("")));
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
    public void PathologicalInputsAreBoundedInTimeAndMemory()
    {
        static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));
        string[] inputs =
        [
            "rm " + Repeat("{a,b}", 30),
            "rm " + new string('x', 100_000) + "{" + string.Join(',', Enumerable.Repeat("a", 50_000)) + "}",
            "rm " + Repeat("{a{b", 5_000) + Repeat(",c}}", 5_000),
            Repeat("eval ", 20_000) + "git status",
            Repeat("sudo --zz 3 ", 5_000) + "git status",
            Repeat("env -S '", 100) + "git status",
            "rm " + new string('[', 100_000),
            "cat" + Repeat(" <<< a", 20_000),
            "rm " + new string('>', 100_000),
            "cp --zz" + Repeat(" a", 10_000) + " .",
            Repeat("echo a | ", 10_000) + "sh -s",
            "git commit " + Repeat("$'\\x2d", 20_000),
            "gci " + string.Join(' ', Enumerable.Range(1, 6_000).Select(i => "d" + i))
                + " -Include " + string.Join(',', Enumerable.Range(1, 6_000).Select(i => "p" + i)) + " | Remove-Item",
        ];
        var context = ContextAt("");
        ShellCommandGuard.Evaluate("git status", context); // JIT

        foreach (var input in inputs)
        {
            var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var decision = ShellCommandGuard.Evaluate(input, context);
            stopwatch.Stop();
            var allocatedMegabytes = (GC.GetAllocatedBytesForCurrentThread() - allocatedBefore) / (1024 * 1024);

            var label = input[..Math.Min(40, input.Length)];
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"{label}: {stopwatch.Elapsed.TotalMilliseconds} ms");
            Assert.True(allocatedMegabytes < 256, $"{label}: {allocatedMegabytes} MB allocated");
            if (input.StartsWith("rm {a,b}", StringComparison.Ordinal))
            {
                // Past the brace cap the path cannot be checked: denied as such, not as a protected path.
                Assert.NotNull(decision);
                Assert.Contains("could not check", decision.Reason, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void LongInputsReturnWithinTheDeadline()
    {
        static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));
        string[] inputs =
        [
            "echo " + Repeat("{..}", 37_500), // ~150 KB of literal braces
            "echo " + Repeat("{1..9}", 25_000), // one word, 9^25000 alternatives
            "echo" + Repeat(" {1..9}", 25_000),
            Repeat("echo {1..9}\n", 25_000),
            Repeat("x=1 ", 40_000) + Repeat("<<A ", 40_000),
            Repeat("x=1 ", 40_000) + Repeat("<<A x ", 40_000),
            Repeat("if ", 40_000) + Repeat("(( 1 )) ", 40_000),
            "rm " + Repeat("{", 50_000) + Repeat("}", 50_000),
            "echo " + Repeat("{a,", 20_000) + Repeat("}", 20_000),
            Repeat("{ ", 40_000) + "git status" + Repeat(" }", 40_000),
            Repeat("echo x | eval 'bash -s' ; ", 5_000),
        ];
        var context = ContextAt("");
        ShellCommandGuard.Evaluate("git status", context); // JIT

        foreach (var input in inputs)
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            _ = ShellCommandGuard.Evaluate(input, context);
            stopwatch.Stop();

            Assert.True(
                stopwatch.Elapsed < TimeSpan.FromSeconds(2.5),
                $"{input[..Math.Min(40, input.Length)]}: {stopwatch.Elapsed.TotalMilliseconds} ms");
        }
    }

    [Fact]
    public void PastTheDeadlineTheCommandIsDenied()
    {
        var decision = ShellCommandGuard.Evaluate("git status", ContextAt(""), TimeSpan.Zero);

        Assert.NotNull(decision);
        Assert.Contains("too long", decision.Reason, StringComparison.Ordinal);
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
