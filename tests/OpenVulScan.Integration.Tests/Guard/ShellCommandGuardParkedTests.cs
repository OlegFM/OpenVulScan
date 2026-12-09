using Xunit;

namespace OpenVulScan.Tests;

/// <summary>The parked round-5 findings of the shell guard (ruling R81, fix wave ovs-tri.27) and Task 23's T9 / M-b.</summary>
public sealed class ShellCommandGuardParkedTests
{
    // 66 empty alternatives: past the brace cap of 64, and they vanish in bash.
    private static readonly string s_empties = "{" + new string(',', 65) + "}";

    private static string Words(string prefix, int count) => string.Join(',', Enumerable.Range(1, count).Select(i => prefix + i));

    // (command, cwd relative to the repo root, expected deny)
    private static readonly (string Command, string Cwd, bool Deny)[] s_table =
    [
        // C1: PowerShell arrays written with a space after the comma
        ("Copy-Item ..\\tpl\\README.md, ..\\tpl\\global.json .", "", true),
        ("Copy-Item ../tpl/README.md, ../tpl/NuGet.config, ../tpl/x.txt .", "", true),
        ("Set-Content -Path a.txt, global.json -Value x", "", true),
        ("Set-Content a.txt, global.json x", "", true),
        ("Add-Content -Path a.txt, .openvulscan.json -Value x", "", true),
        ("Move-Item a.json, global.json, b.json ../x", "", true),
        ("Set-Content -Path a.txt , global.json -Value x", "", true),
        ("Copy-Item -Path ../tpl/a.json ,../tpl/global.json .", "", true),
        ("Out-File -FilePath a.txt, global.json", "", true),
        ("Copy-Item -Zz . ../tpl/global.json", "", true), // -Zz may take "." as its value: the source lands here
        ("Copy-Item src/a.cs, src/b.cs ../backup", "", false),
        ("Remove-Item bin, obj -Recurse -Force", "", false),
        ("Set-Content -Path out.txt -Value a, b, c", "", false),

        // I1/S1: a brace in argument position is literal in bash and a script block in PowerShell; both readings count
        ("rm foo} global.json", "", true),
        ("rm x} .openvulscan.json", "", true),
        ("rm -f } global.json", "", true),
        ("rm -f { global.json }", "", true),
        ("git commit -m fix} -n", "", true),
        ("git commit -am wip} --no-verify", "", true),
        ("git commit -m x { -n }", "", true),
        ("git commit -m x }{ -n", "", true),
        ("cp ../tpl/global.json { .", "", true),
        ("bash -s x} <<EOF\ngit commit -n -m x\nEOF", "", true),
        ("bash -s x} <<< 'git commit -n -m x'", "", true),
        ("echo global.json x} | xargs rm", "", true),
        ("echo { hi }", "", false),
        ("ls | xargs -I{} echo {}", "", false),
        ("if ($x) { Write-Host ok } else { Write-Host no }", "", false),
        ("try { dotnet build } catch { Write-Error $_ }", "", false),
        ("{ echo a; echo b; } > out.txt", "", false),
        ("echo x | { bash; }", "", false),

        // I2: script blocks glued to the command word
        ("Get-ChildItem | %{ Remove-Item global.json }", "", true),
        ("Get-ChildItem | %{Remove-Item global.json}", "", true),
        ("Get-ChildItem | ?{Remove-Item global.json}", "", true),
        (".{ Remove-Item global.json }", "", true),
        ("Get-ChildItem | ForEach-Object{Remove-Item global.json}", "", true),
        ("Get-ChildItem | Where-Object{Remove-Item global.json}", "", true),
        ("pwsh -c \"Get-ChildItem | %{ Remove-Item global.json }\"", "", true),
        ("pwsh -NoProfile -Command \"Get-ChildItem *.cs | %{ $_.FullName }\"", "", false),
        ("@{ a = 1 } | ConvertTo-Json", "", false),
        ("echo ${HOME}", "", false),

        // I3/S2: words past the brace cap stay as typed; that is safe only for data
        ("git commit {" + Words("a", 65) + ",}-n -m x", "", true),
        ("git commit {" + Words("a", 65) + ",}--no-verify -m x", "", true),
        ("git commit -m x {,}-n" + s_empties, "", true),
        ("git commit -m x {{,}-n," + s_empties + "}", "", true),
        ("git commit -m x {\\-n," + s_empties + "}", "", true),
        ("git commit -m x {," + Words("a", 32) + "}{,\\-n}", "", true),
        ("git -c {core.hooksPath=/dev/null," + s_empties + "} commit -m x", "", true),
        ("ovs {baseline,create," + s_empties + "}", "", true),
        ("dotnet ovs {baseline,create," + s_empties + "}", "", true),
        ("ovs {hook,uninstall," + s_empties + "}", "", true),
        ("dotnet {tool,install,OpenVulScan.Cli," + s_empties + "}", "", true),
        ("git config {alias.ci," + s_empties + "} \"commit -n\"", "", true),
        ("export {HUSKY=0," + s_empties + "}", "", true),
        ("echo {rm," + Words("a", 64) + "} global.json | xargs git", "", true),
        ("echo {1..100}", "", false),
        ("git commit -m feat {x,y,z}{1,2,3}{a,b}{c,d}{e,f}{g,h}{i,j}", "", false),

        // S3: PowerShell alias arrays and Unicode dashes
        ("rm a.cs,global.json", "", true),
        ("rm –Path:global.json", "", true),
        ("cp –Destination:. ../tpl/global.json", "", true),
        ("cp ../tpl/global.json,a.json .", "", true),

        // I4: xargs is excluded from the stdin-shell checks only as the first word of the chain
        ("echo 'git commit -n -m x' | env -u xargs bash", "", true),
        ("echo 'git commit -n -m x' | sudo -u xargs bash", "", true),
        ("env -u xargs bash <<EOF\ngit commit -n -m x\nEOF", "", true),
        ("ls | X=1 xargs sh", "", false),

        // I5: xargs splits its input on blanks
        ("echo 'commit -n -m x' | xargs git", "", true),
        ("echo 'global.json other.txt' | xargs rm", "", true),
        ("seq 1 10 | xargs -n1 echo", "", false),

        // M1: for / select / case heads hold data (only the option-dash rule applies)
        ("for i in {1..100}; do echo $i; done", "", false),
        ("select x in {1..100}; do echo $x; done", "", false),
        ("for i in {1..100}; do git commit -n -m x; done", "", true),
        ("for i in {,}-n" + s_empties + "; do echo; done", "", true),

        // Tee-Object writes its -FilePath / -LiteralPath
        ("'x' | Tee-Object -FilePath global.json", "", true),
        ("Tee-Object -LiteralPath .openvulscan.json -InputObject x", "", true),
        ("'x' | Tee-Object global.json", "", true),
        ("'x' | Tee-Object -FilePath out.txt", "", false),
        ("Get-Process | Tee-Object -Variable procs", "", false),

        // M2: "<<" is a shift only after let / declare / typeset / local as the program word
        ("cat local <<'EOF'\nrm global.json is a doc line\nEOF", "", false),
        ("echo declare <<'EOF'\ngit commit -n -m x\nEOF", "", false),
        ("let x=1<<2\ngit commit -n -m x", "", true),
        ("if let x=1<<2; then :; fi\ngit commit -n -m x", "", true),

        // R85 F1: a quoted comma is no array comma; both the joined and the word-by-word reading count
        ("Set-Content -Value 'x,' global.json", "", true),
        ("Add-Content -Value \"a,\" .openvulscan.json", "", true),
        ("Out-File -InputObject 'x,' global.json", "", true),
        ("Copy-Item -Filter 'a,' ../tpl/global.json .", "", true),
        ("Set-Content -Value \"a, b\" -Path out.txt", "", false),
        ("Remove-Item {global.json," + Words("a", 65) + "}", "", true),
        ("rm x,/../global.json", "", true),

        // R85 F3 (all platforms): a "??" segment is a glob only as the last one
        ("rm ??", "", false),

        // R85 F4: a Unicode dash makes the POSIX reading of cp / mv ambiguous
        ("cp \u2013Destination . ../tpl/global.json", "", true),
        ("mv \u2014Destination . ../tpl/global.json", "", true),

        // R85 F5: bash does not brace-expand a here-string word; the script it feeds does
        ("bash <<< {git,commit,-n,-m,x}", "", true),
        ("cat <<< {a,b}", "", false),

        // R85 F6: xargs anywhere in the wrapper chain
        ("echo global.json | sudo xargs rm", "", true),
        ("echo global.json | X=1 xargs rm", "", true),
        ("echo global.json | nice xargs rm", "", true),
        ("echo global.json | command xargs rm", "", true),
        ("find . -name '*.tmp' | xargs rm", "", false),

        // R85 P1: paths a pipeline binds to a PowerShell writer come from a Get-ChildItem / Get-Item producer
        ("Get-ChildItem global.json | Remove-Item", "", true),
        ("ls *.json | rm", "", true),
        ("gci | Remove-Item", "", true),
        ("Get-Item global.json | Remove-Item", "", true),
        ("gci -Recurse | Remove-Item", "", true),
        ("Get-ChildItem -Recurse -Filter *.json | Remove-Item", "", true),
        ("gci -ErrorAction SilentlyContinue | Remove-Item", "", true),
        ("gci ../tpl/*.json | Copy-Item -Destination .", "", true),
        ("gci global.json | Set-Content -Value x", "", true),
        ("Get-Content list.txt | Remove-Item", "", true),
        ("Get-ChildItem -Recurse -Filter *.tmp | Remove-Item", "", false),
        ("gci bin | Remove-Item -Recurse", "", false),
        ("Get-ChildItem bin -Recurse | Remove-Item -Recurse -Force", "", false),
        ("gci bin -ErrorAction SilentlyContinue -r | Remove-Item -Recurse", "", false),
        ("gci -Name ../tpl | Remove-Item", "", true),
        ("gci -Zz bin | Remove-Item", "", true),
        ("gci .. -Recurse -Filter *.tmp | Remove-Item", "src", false),
        ("gci .. -Recurse | Remove-Item", "src", true),
        ("gci .husky -Recurse -Filter *.tmp | Remove-Item", "", true),
        ("Get-ChildItem src -Recurse -Include *.bak, *.orig | Remove-Item", "", false),
        ("Remove-Item -Recurse -Force bin,obj", "", false),
        ("Get-ChildItem *.cs | ForEach-Object { Remove-Item $_ }", "", false),
        ("Get-Content a.txt | Set-Content b.txt", "", false),
        ("dotnet build | Tee-Object -FilePath build.log", "", false),

        // R85 P2: a PowerShell writer with no path operand and no pipeline (parenthesised or computed arguments)
        ("Remove-Item ('global.json')", "", true),
        ("ri('global.json')", "", true),
        ("Clear-Content (Get-ChildItem *.json)", "", true),

        // R86 N1: rm / rmdir are Remove-Item to PowerShell: only a source path of its own keeps the pipe from binding one
        ("ls global.json | rm -ErrorAction SilentlyContinue", "", true),
        ("ls global.json | rm -ea 0", "", true),
        ("Get-ChildItem global.json | rm -Confirm:$false", "", true),
        ("gci *.json | rmdir -Force:$true", "", true),
        ("ls global.json | rm -Force -ErrorAction:Ignore", "", true),
        ("gci bin | rm -r -fo", "", false),

        // R86 N2: -NewName / -Destination / -Name are no source; a piped Rename-Item / Move-Item checks its producer
        ("Get-ChildItem global.json | Rename-Item -NewName global.json.bak", "", true),
        ("gci global.json | rni -NewName x", "", true),
        ("gci .openvulscan.json | ren -NewName x.json", "", true),
        ("gci global.json | Rename-Item a.txt b.txt", "", true),
        ("gci global.json | Move-Item -Destination ../x", "", true),
        ("New-Item -Name x.txt -ItemType File", "", false),
        ("Rename-Item a.txt -NewName b.txt", "", false),

        // R86 N3: a producer's path arrays are split
        ("Get-ChildItem bin,global.json | Remove-Item", "", true),
        ("gi a.txt,global.json | ri", "", true),
        ("gci -Path bin,global.json | ri", "", true),
        ("gci bin, global.json | ri", "", true),
        ("gci bin,. -Recurse | Remove-Item -Recurse", "", true),
        ("gci bin,obj | Remove-Item -Recurse", "", false),

        // R86 N5: a ForEach-Object block whose writer takes $_ / $PSItem as its path writes the producer's items
        ("Get-ChildItem *.json | ForEach-Object { Remove-Item $_ }", "", true),
        ("gci *.json | % { ri $_.FullName }", "", true),
        ("echo global.json | ForEach-Object { Remove-Item $_ }", "", true),
        ("gci *.json | foreach { Remove-Item -Path $PSItem }", "", true),
        ("gci ../tpl/*.json | % { Copy-Item $_ -Destination . }", "", true),
        ("gci *.json | Where-Object { $_.Length -gt 0 } | ForEach-Object { Remove-Item $_ }", "", true),
        ("gci src -Recurse -Filter *.tmp | ForEach-Object { Remove-Item $_.FullName }", "", false),
        ("gci *.json | % { Set-Content -Path out.txt -Value $_ }", "", false),
        ("gci *.json | %{ri $_}", "", true),
        ("gci global.json | % { Rename-Item $_ -NewName x }", "", true),

        // R86 N6: with -Recurse and no -Filter / -Include a wildcard leaf is the name pattern at every depth, and a
        // matching directory brings its contents
        ("Get-ChildItem -Recurse *.tmp | Remove-Item", "", false),
        ("ls -r *.log | rm", "", false),
        ("gci -r -include bin,obj -Directory | ri -r -fo", "", false),
        ("gci -Recurse -Path c* | Remove-Item", "", true),
        ("gci -r .g* | ri -r", "", true),
        ("gci -Recurse -Force -Filter .git | Remove-Item -Recurse -Force", "", true),

        // R86 (7): xargs -I / -i / --replace building a command string
        ("echo 'rm global.json' | xargs -I{} sh -c '{}'", "", true),
        ("echo global.json | xargs -i bash -c 'rm {}'", "", true),
        ("echo global.json | xargs -I % pwsh -c 'Remove-Item %'", "", true),
        ("echo x | xargs -I{} eval {}", "", true),
        ("find . -name '*.tmp' | xargs -I{} rm {}", "", false),
        ("echo x | xargs -I{} echo {}", "", false),
    ];

    [Fact]
    public void DecisionTable() => ShellCommandGuardTests.AssertTable(s_table);

    [Fact]
    public void LongPowerShellArrayIsJoinedInLinearTime()
    {
        // 80000 array items: joining them one by one into a string was quadratic (about 5 s, past the 2 s budget).
        var command = "Set-Content -Path out.txt -Value " + string.Join(", ", Enumerable.Range(0, 80_000).Select(i => "f" + i));

        Assert.Null(ShellCommandGuard.Evaluate(command, ShellCommandGuardTests.ContextAt(string.Empty)));
    }

    [Fact]
    public void WindowsAdminSharesOfAnyHostAndNtPrefixesAreDenied()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.GetFullPath("/work/repo");
        var rest = root[3..];
        var context = ShellCommandGuardTests.ContextAt(string.Empty);
        foreach (var command in new[]
        {
            $@"Set-Content -LiteralPath '\\myhost.example.com\{root[0]}$\{rest}\global.json' x",
            $"rm //10.0.0.5/{char.ToLowerInvariant(root[0])}$/{rest.Replace('\\', '/')}/.openvulscan.json",
            @"Remove-Item '\\127.0.0.2\c$\temp\x.txt'",
            @"Remove-Item '\\localhost.\c$\temp\x.txt'",
            $@"Remove-Item '\??\{root}\global.json'",
            $@"Remove-Item '{root}\src\C:\x.txt'",
            $@"Remove-Item '\??\UNC\localhost\{root[0]}$\{rest}\global.json'",
            $@"rm '\??\UNC\localhost\{root[0]}$\{rest}\.openvulscan.json'",
            $@"cmd /c del ""\??\UNC\localhost\{root[0]}$\{rest}\global.json""",
            @"Remove-Item '\??\GLOBALROOT\Device\HarddiskVolume3\work\repo\global.json'",
            @"Remove-Item '\??\UNC\otherhost\c$\work\x.txt'",
            @"Remove-Item 'C:\x\??\y\z.txt'",
        })
        {
            Assert.True(ShellCommandGuard.Evaluate(command, context) is not null, command);
        }

        Assert.Null(ShellCommandGuard.Evaluate("rm //nohost.invalid/share/x.txt", context));
        Assert.Null(ShellCommandGuard.Evaluate("Remove-Item Env:FOO", context));
    }
}
