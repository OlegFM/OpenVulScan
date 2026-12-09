using System.Text;
using Xunit;

namespace OpenVulScan.Tests;

public sealed class PolicyInputBuilderTests
{
    private const string Baseline = ".openvulscan/baseline.tsv";

    private static readonly CancellationToken s_ct = CancellationToken.None;

    private static string Lines(params string[] lines) => string.Join('\n', lines) + "\n";

    private static async Task<GitRepository> OpenAsync(TempGitRepo temp)
    {
        var repo = await GitRepository.OpenAsync(temp.Root, null, s_ct).ConfigureAwait(false);
        Assert.NotNull(repo);
        return repo;
    }

    private static async Task<PolicyInput> BuildStagedAsync(TempGitRepo temp, params string[] exclude) =>
        await PolicyInputBuilder.BuildStagedAsync(await OpenAsync(temp).ConfigureAwait(false), Baseline, exclude, s_ct)
            .ConfigureAwait(false);

    private static List<(PolicyViolationKind Kind, string Path, int? Line)> Summary(
        IReadOnlyList<PolicyViolation> violations) =>
        violations.Select(v => (v.Kind, v.Path, v.Line)).ToList();

    private static List<(PolicyViolationKind Kind, string Path, int? Line)> Expect(
        params (PolicyViolationKind Kind, string Path, int? Line)[] items) => [.. items];

    private static readonly string s_suppressedAtThree = Lines(
        "class C", "{", "    // ovs:disable-next-line V3080", "    int a;", "    int b;", "    int c;", "    int d;",
        "    int e;", "    int f;", "    int g;", "    int h;", "}");

    [Fact]
    public async Task StagedInputMarksMovedSuppression()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("src/C.cs", s_suppressedAtThree);
        await temp.CommitAllAsync("init");
        temp.WriteFile(
            "src/C.cs",
            Lines(
                "class C", "{", "    int a;", "    int b;", "    int c;", "    int d;", "    int e;", "    int f;",
                "    int g;", "    // ovs:disable-next-line V3080", "    int h;", "}"));
        await temp.GitAsync("add", "src/C.cs");

        var input = await BuildStagedAsync(temp);

        var file = Assert.Single(input.Files);
        Assert.Equal(s_suppressedAtThree, file.OldText);
        Assert.Equal([10], file.AddedLines.Order());
        Assert.Equal([3], file.RemovedLines.Order());
        Assert.Empty(file.OtherParentTexts);
        Assert.Contains("src/C.cs", input.NewSidePaths);
        Assert.Equal(
            Expect((PolicyViolationKind.SuppressionAdded, "src/C.cs", 10), (PolicyViolationKind.SuppressionAdded, "src/C.cs", 11)),
            Summary(PolicyChecker.Check(input)));
    }

    [Fact]
    public async Task IntraLineWhitespaceChangeActivatingSuppressMessageIsViolation()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile(
            "src/C.cs",
            Lines(
                "class C", "{", "    [SuppressMessage(\"OpenVulScan\", \"V30 80\")]", "    void M() { }",
                "    [SuppressMessage(\"Open VulScan\", \"V3080\")]", "    void N() { }", "}"));
        temp.WriteFile(
            "src/App/App.csproj",
            Lines("<Project Sdk=\"Microsoft.NET.Sdk\">", "  <ItemGroup>", "    <Compile Remove=\"Legacy /**\" />", "  </ItemGroup>", "</Project>"));
        await temp.CommitAllAsync("init");

        // Whitespace removed inside lines: the whitespace-insensitive diff reports nothing (ruling R36).
        temp.WriteFile(
            "src/C.cs",
            Lines(
                "class C", "{", "    [SuppressMessage(\"OpenVulScan\", \"V3080\")]", "    void M() { }",
                "    [SuppressMessage(\"OpenVulScan\", \"V3080\")]", "    void N() { }", "}"));
        temp.WriteFile(
            "src/App/App.csproj",
            Lines("<Project Sdk=\"Microsoft.NET.Sdk\">", "  <ItemGroup>", "    <Compile Remove=\"Legacy/**\" />", "  </ItemGroup>", "</Project>"));
        await temp.GitAsync("add", "-A");

        var input = await BuildStagedAsync(temp);

        Assert.Equal(
            Expect(
                (PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 3),
                (PolicyViolationKind.SuppressionAdded, "src/C.cs", 3),
                (PolicyViolationKind.SuppressionAdded, "src/C.cs", 5)),
            Summary(PolicyChecker.Check(input)));
        Assert.All(input.Files, f => Assert.Contains(3, f.AddedLines));
    }

    [Fact]
    public async Task Utf16ChangeCountsAsAdded()
    {
        using var temp = await TempGitRepo.CreateAsync();
        var utf16 = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
        temp.WriteFile("src/E.cs", Lines("class E { }"));
        await File.WriteAllTextAsync(
            Path.Combine(temp.Root, "src", "G.cs"), Lines("// ovs:disable-block V3080", "class G { }"), utf16, s_ct);
        await temp.CommitAllAsync("init");

        // A modified UTF-16 file, and a UTF-8 file re-encoded as UTF-16: git's byte-level lines are not trusted.
        await File.WriteAllTextAsync(
            Path.Combine(temp.Root, "src", "G.cs"), Lines("// ovs:disable-block V3080", "class G { }", "class H { }"), utf16, s_ct);
        await File.WriteAllTextAsync(Path.Combine(temp.Root, "src", "E.cs"), Lines("class E { }", "class F { }"), utf16, s_ct);
        await temp.GitAsync("add", "-A");

        var input = await BuildStagedAsync(temp);

        Assert.Equal(["src/E.cs", "src/G.cs"], input.Files.Select(f => f.Change.Path));
        Assert.All(input.Files, f => Assert.True(f.TreatedAsAdded));
        Assert.All(input.Files, f => Assert.NotNull(f.OldText));
        Assert.All(input.Files, f => Assert.Equal(Enumerable.Range(1, new GitLines(f.OldText!).Count), f.RemovedLines.Order()));
        Assert.Equal([1, 2, 3], input.Files[1].AddedLines.Order());
        Assert.Equal(
            Expect((PolicyViolationKind.SuppressionAdded, "src/G.cs", 1)),
            Summary(PolicyChecker.Check(input)));
    }

    [Fact]
    public async Task LoneCarriageReturnCountsAsAdded()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("src/C.cs", "// ovs:disable-next-line V3080\rclass C { }\nclass D { }\n");
        await temp.CommitAllAsync("init");
        temp.WriteFile("src/C.cs", "// ovs:disable-next-line V3080\rclass C { }\nclass D { int x; }\n");
        await temp.GitAsync("add", "-A");

        var input = await BuildStagedAsync(temp);

        var file = Assert.Single(input.Files);
        Assert.True(file.TreatedAsAdded);
        Assert.NotNull(file.OldText);
        Assert.Equal([1, 2], file.RemovedLines.Order());
        Assert.Equal([1, 2], file.AddedLines.Order());
        Assert.Equal(
            Expect((PolicyViolationKind.SuppressionAdded, "src/C.cs", 1)),
            Summary(PolicyChecker.Check(input)));
    }

    [Fact]
    public async Task SolutionEntryRemovalWithLoneCarriageReturnIsViolation()
    {
        // Ruling R54: the AsAdded paths keep the old text, so the removed project entry is still seen.
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("src/Lib/Lib.csproj", "<Project />\n");
        temp.WriteFile(
            "All.sln",
            "# header\rcomment\nProject(\"{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}\") = \"Lib\", \"src\\Lib\\Lib.csproj\", \"{1}\"\nEndProject\n");
        await temp.CommitAllAsync("init");
        temp.WriteFile("All.sln", "# header\rcomment\n");
        await temp.GitAsync("add", "-A");

        var input = await BuildStagedAsync(temp);

        var file = Assert.Single(input.Files);
        Assert.NotNull(file.OldText);
        var violation = Assert.Single(PolicyChecker.Check(input));
        Assert.Equal((PolicyViolationKind.SilencingRouteAdded, "All.sln"), (violation.Kind, violation.Path));
    }

    [Fact]
    public async Task SolutionEntryRemovalInUtf16SolutionIsViolation()
    {
        using var temp = await TempGitRepo.CreateAsync();
        var utf16 = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
        temp.WriteFile("src/Lib/Lib.csproj", "<Project />\n");
        await File.WriteAllTextAsync(
            Path.Combine(temp.Root, "All.slnx"),
            Lines("<Solution>", "  <Project Path=\"src/App/App.csproj\" />", "  <Project Path=\"src/Lib/Lib.csproj\" />", "</Solution>"),
            utf16,
            s_ct);
        await temp.CommitAllAsync("init");
        await File.WriteAllTextAsync(
            Path.Combine(temp.Root, "All.slnx"),
            Lines("<Solution>", "  <Project Path=\"src/App/App.csproj\" />", "</Solution>"),
            utf16,
            s_ct);
        await temp.GitAsync("add", "-A");

        var input = await BuildStagedAsync(temp);

        Assert.NotNull(Assert.Single(input.Files).OldText);
        var violation = Assert.Single(PolicyChecker.Check(input));
        Assert.Equal((PolicyViolationKind.SilencingRouteAdded, "All.slnx"), (violation.Kind, violation.Path));
    }

    [Fact]
    public async Task UnicodeLineBreakCountsAsAdded()
    {
        // Ruling R57: Roslyn breaks lines at U+0085, U+2028 and U+2029, git does not, so git's line numbers would
        // not be the finding lines. Old side (U+0085), new side (U+2028) and both sides (U+2029).
        const char nextLine = (char)0x85;
        const char lineSeparator = (char)0x2028;
        const char paragraphSeparator = (char)0x2029;
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("src/A.cs", $"class A {{ }}{nextLine}// a\nclass B {{ }}\n");
        temp.WriteFile("src/B.cs", "class C { }\nclass D { }\n");
        temp.WriteFile("src/C.cs", $"class E {{ }}{paragraphSeparator}// e\nclass F {{ }}\n");
        await temp.CommitAllAsync("init");
        temp.WriteFile("src/A.cs", "class A { }\n// a\nclass B { int x; }\n");
        temp.WriteFile("src/B.cs", $"class C {{ }}{lineSeparator}// c\nclass D {{ int x; }}\n");
        temp.WriteFile("src/C.cs", $"class E {{ }}{paragraphSeparator}// e\nclass F {{ int x; }}\n");
        await temp.GitAsync("add", "-A");

        var input = await BuildStagedAsync(temp);

        Assert.Equal(["src/A.cs", "src/B.cs", "src/C.cs"], input.Files.Select(f => f.Change.Path));
        Assert.All(input.Files, f => Assert.True(f.TreatedAsAdded));
        Assert.All(input.Files, f => Assert.NotNull(f.OldText));
        Assert.Equal([1, 2, 3], input.Files[0].AddedLines.Order());
        Assert.Equal([1, 2], input.Files[1].AddedLines.Order());
        Assert.Equal([1, 2], input.Files[2].AddedLines.Order());
    }

    [Fact]
    public async Task GitlinksAreViolations()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("src/A.cs", "class A { }\n");
        await temp.CommitAllAsync("init");
        var head = (await temp.GitAsync("rev-parse", "HEAD")).TrimEnd('\n');
        await temp.GitAsync("update-index", "--add", "--cacheinfo", "160000," + head + ",lib/sub");

        var staged = await BuildStagedAsync(temp);

        Assert.Equal(["lib/sub"], staged.GitlinkPaths);
        Assert.Empty(staged.SymlinkPaths);
        Assert.Equal(
            Expect((PolicyViolationKind.SilencingRouteAdded, "lib/sub", null)),
            Summary(PolicyChecker.Check(staged)));

        await temp.GitAsync("commit", "-q", "-m", "submodule");
        var range = await PolicyInputBuilder.BuildRangeAsync(await OpenAsync(temp), "HEAD~1", "HEAD", Baseline, [], s_ct);
        Assert.Equal(["lib/sub"], range.GitlinkPaths);
    }

    [Fact]
    public async Task ReindentedSuppressionIsNotViolation()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile(
            "src/C.cs",
            Lines(
                "namespace App",
                "{",
                "    [SuppressMessage(\"OpenVulScan\", \"V3080\")]",
                "    class C",
                "    {",
                "        void M()",
                "        {",
                "            // ovs:disable-next-line V3080",
                "            Foo();",
                "        }",
                "    }",
                "}"));
        await temp.CommitAllAsync("init");

        // File-scoped namespace: the member-level directive goes from 12 to 8 spaces and the type-level attribute
        // from 4 to none. The policy diff ignores all whitespace (A9, ruling R35), so neither line counts as added.
        temp.WriteFile(
            "src/C.cs",
            Lines(
                "namespace App;",
                "",
                "[SuppressMessage(\"OpenVulScan\", \"V3080\")]",
                "class C",
                "{",
                "    void M()",
                "    {",
                "        // ovs:disable-next-line V3080",
                "        Foo();",
                "    }",
                "}"));
        await temp.GitAsync("add", "src/C.cs");

        var input = await BuildStagedAsync(temp);

        var file = Assert.Single(input.Files);
        Assert.DoesNotContain(3, file.AddedLines);
        Assert.DoesNotContain(8, file.AddedLines);
        Assert.Empty(PolicyChecker.Check(input));
    }

    [Fact]
    public async Task Utf16FilesAreDecoded()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("src/A.cs", "class A { }\n");
        await temp.CommitAllAsync("init");
        var utf16 = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
        await File.WriteAllTextAsync(
            Path.Combine(temp.Root, "src", "G.cs"), Lines("// <auto-generated/>", "class G { }"), utf16, s_ct);
        await File.WriteAllTextAsync(
            Path.Combine(temp.Root, "src", "App.csproj"),
            Lines("<Project Sdk=\"Microsoft.NET.Sdk\">", "  <ItemGroup>", "    <Compile Remove=\"Legacy/**\" />", "  </ItemGroup>", "</Project>"),
            utf16,
            s_ct);
        await temp.GitAsync("add", "-A");

        var violations = PolicyChecker.Check(await BuildStagedAsync(temp));

        Assert.Equal(
            Expect(
                (PolicyViolationKind.SilencingRouteAdded, "src/App.csproj", 3),
                (PolicyViolationKind.SilencingRouteAdded, "src/G.cs", 1)),
            Summary(violations));
    }

    [Fact]
    public async Task SymlinksAreViolationsWhateverTheirPath()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("src/A.cs", "class A { }\n");
        await temp.CommitAllAsync("init");
        temp.WriteFile("target.txt", "../outside");
        var blob = (await temp.GitAsync("hash-object", "-w", "target.txt")).TrimEnd('\n');
        temp.DeleteFile("target.txt");
        await temp.GitAsync("update-index", "--add", "--cacheinfo", "120000," + blob + ",src/Legacy");
        temp.WriteFile("src/A.cs", "class A { int x; }\n");
        await temp.GitAsync("add", "src/A.cs");

        var staged = await BuildStagedAsync(temp, "src/**");

        Assert.Empty(staged.Files);
        Assert.Equal(["src/Legacy"], staged.SymlinkPaths);
        Assert.Equal(
            Expect((PolicyViolationKind.SilencingRouteAdded, "src/Legacy", null)),
            Summary(PolicyChecker.Check(staged)));

        await temp.GitAsync("commit", "-q", "-m", "link");
        var range = await PolicyInputBuilder.BuildRangeAsync(await OpenAsync(temp), "HEAD~1", "HEAD", Baseline, [], s_ct);
        Assert.Equal(["src/Legacy"], range.SymlinkPaths);

        // Deleting the link is not a new route.
        await temp.GitAsync("rm", "-q", "--cached", "src/Legacy");
        Assert.Empty((await BuildStagedAsync(temp)).SymlinkPaths);
    }

    [Fact]
    public async Task ExcludedPathIsIgnored()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("src/A.cs", "class A { }\n");
        await temp.CommitAllAsync("init");
        temp.WriteFile("tests/Fixtures/F.cs", Lines("// ovs:disable-block", "class F { }"));
        await temp.GitAsync("add", "-A");

        var input = await BuildStagedAsync(temp, "tests/Fixtures/**");

        Assert.Empty(input.Files);
        Assert.Empty(PolicyChecker.Check(input));
        Assert.Single((await BuildStagedAsync(temp)).Files);
    }

    [Fact]
    public async Task ExcludedProtectedFileAndBaselineAreStillChecked()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile(".openvulscan.json", "{}\n");
        temp.WriteFile("global.json", "{}\n");
        temp.WriteFile(Baseline, Lines("# OpenVulScan baseline v2", "V3080\tsrc/A.cs\t1\t1\tABCD1234"));
        await temp.CommitAllAsync("init");
        temp.WriteFile(".openvulscan.json", "{ \"exclude\": [\"**\"] }\n");
        temp.WriteFile("global.json", "{ \"sdk\": { \"version\": \"10.0.100\" } }\n");
        temp.WriteFile(
            Baseline,
            Lines("# OpenVulScan baseline v2", "V3080\tsrc/A.cs\t1\t1\tABCD1234", "V3080\tsrc/B.cs\t1\t1\t0000FFFF"));
        await temp.GitAsync("add", "-A");

        var violations = PolicyChecker.Check(await BuildStagedAsync(temp, "**", "**/*.json", ".openvulscan/**"));

        Assert.Equal(
            Expect(
                (PolicyViolationKind.ProtectedFileChanged, ".openvulscan.json", null),
                (PolicyViolationKind.BaselineGrew, Baseline, null),
                (PolicyViolationKind.ProtectedFileChanged, "global.json", null)),
            Summary(violations));
    }

    [Fact]
    public async Task ExcludedPropsFileIsStillChecked()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("eng/common.props", Lines("<Project>", "</Project>"));
        await temp.CommitAllAsync("init");
        temp.WriteFile(
            "eng/common.props",
            Lines("<Project>", "  <ItemGroup>", "    <Compile Remove=\"Legacy/**\" />", "  </ItemGroup>", "</Project>"));
        await temp.GitAsync("add", "-A");

        var violations = PolicyChecker.Check(await BuildStagedAsync(temp, "eng/**"));

        Assert.Equal(Expect((PolicyViolationKind.SilencingRouteAdded, "eng/common.props", 3)), Summary(violations));
    }

    [Fact]
    public async Task RenameFromExcludedPathCountsAsAdded()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile(
            "tests/Fixtures/Foo.cs",
            Lines("// ovs:disable-block", "class Foo", "{", "    void M() { }", "}"));
        await temp.CommitAllAsync("fixture");
        Directory.CreateDirectory(Path.Combine(temp.Root, "src"));
        await temp.GitAsync("mv", "tests/Fixtures/Foo.cs", "src/Foo.cs");

        var input = await BuildStagedAsync(temp, "tests/Fixtures/**");

        var file = Assert.Single(input.Files);
        Assert.Equal(new GitChange('R', "src/Foo.cs", "tests/Fixtures/Foo.cs"), file.Change);
        Assert.Null(file.OldText);
        Assert.Equal([1, 2, 3, 4, 5], file.AddedLines.Order());
        Assert.Empty(file.RemovedLines);
        Assert.Equal(
            Expect((PolicyViolationKind.SuppressionAdded, "src/Foo.cs", 1)),
            Summary(PolicyChecker.Check(input)));
    }

    [Fact]
    public async Task RenameFromNonCSharpFileCountsAsAdded()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("notes.txt", Lines("// ovs:disable-block", "class Foo", "{", "    void M() { }", "}"));
        await temp.CommitAllAsync("notes");
        Directory.CreateDirectory(Path.Combine(temp.Root, "src", "App"));
        await temp.GitAsync("mv", "notes.txt", "src/App/Foo.cs");

        var input = await BuildStagedAsync(temp);

        var file = Assert.Single(input.Files);
        Assert.Equal("notes.txt", file.Change.OldPath);
        Assert.Null(file.OldText);
        Assert.Equal(
            Expect((PolicyViolationKind.SuppressionAdded, "src/App/Foo.cs", 1)),
            Summary(PolicyChecker.Check(input)));
    }

    [Fact]
    public async Task MergeInputCarriesOtherParentTexts()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("src/A.cs", Lines("class A", "{", "    void M() { }", "}"));
        temp.WriteFile("src/B.cs", "class B { }\n");
        await temp.CommitAllAsync("init");
        await temp.GitAsync("checkout", "-q", "-b", "feature");
        var theirs = Lines("class A", "{", "    // ovs:disable-next-line V3080", "    void M() { }", "}");
        temp.WriteFile("src/A.cs", theirs);
        await temp.CommitAllAsync("human suppression");
        await temp.GitAsync("checkout", "-q", "master");
        temp.WriteFile("src/B.cs", "class B { int x; }\n");
        await temp.CommitAllAsync("other work");
        await temp.GitAsync("merge", "-q", "--no-ff", "--no-commit", "feature");

        var input = await BuildStagedAsync(temp);

        var file = Assert.Single(input.Files);
        Assert.Equal("src/A.cs", file.Change.Path);
        Assert.Equal([3], file.AddedLines.Order());
        Assert.Equal([theirs], file.OtherParentTexts);
        Assert.Empty(PolicyChecker.Check(input));
    }

    [Fact]
    public async Task RangeInputMarksAddedSuppression()
    {
        using var temp = await TempGitRepo.CreateAsync();
        temp.WriteFile("src/A.cs", Lines("class A", "{", "}"));
        await temp.CommitAllAsync("init");
        temp.WriteFile("src/A.cs", Lines("class A", "{", "    // ovs:disable V3080", "}"));
        temp.WriteFile("docs/readme.md", "text\n");
        await temp.CommitAllAsync("suppress");
        var repo = await OpenAsync(temp);

        var input = await PolicyInputBuilder.BuildRangeAsync(repo, "HEAD~1", "HEAD", Baseline, [], s_ct);

        var file = Assert.Single(input.Files);
        Assert.Equal(Lines("class A", "{", "}"), file.OldText);
        Assert.Empty(file.OtherParentTexts);
        Assert.Equal(["docs/readme.md", "src/A.cs"], input.NewSidePaths.Order(StringComparer.Ordinal));
        Assert.Equal(
            Expect((PolicyViolationKind.SuppressionAdded, "src/A.cs", 3)),
            Summary(PolicyChecker.Check(input)));
    }
}
