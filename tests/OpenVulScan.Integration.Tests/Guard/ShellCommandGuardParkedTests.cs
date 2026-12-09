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
    ];

    [Fact]
    public void DecisionTable() => ShellCommandGuardTests.AssertTable(s_table);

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
        })
        {
            Assert.True(ShellCommandGuard.Evaluate(command, context) is not null, command);
        }

        Assert.Null(ShellCommandGuard.Evaluate("rm //nohost.invalid/share/x.txt", context));
        Assert.Null(ShellCommandGuard.Evaluate("Remove-Item Env:FOO", context));
    }
}
