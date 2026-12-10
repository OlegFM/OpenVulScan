using Xunit;

namespace OpenVulScan.Tests;

public sealed class PolicyCheckerTests
{
    private const string Baseline = ".openvulscan/baseline.tsv";

    private const string RestoreConfig = "git restore --source=HEAD --staged --worktree -- .openvulscan.json";

    private const string RestoreBaseline = "git restore --source=HEAD --staged --worktree -- " + Baseline;

    private static string Lines(params string[] lines) => string.Join('\n', lines) + "\n";

    private static PolicyFileInput Change(
        string path,
        string? oldText,
        string? newText,
        int[]? added = null,
        int[]? removed = null,
        char status = 'M',
        string? oldPath = null,
        string?[]? others = null) =>
        new(
            new GitChange(status, path, oldPath),
            oldText,
            newText,
            (added ?? []).ToHashSet(),
            (removed ?? []).ToHashSet(),
            others ?? []);

    private static IReadOnlyList<PolicyViolation> Check(params PolicyFileInput[] files) =>
        CheckWithPaths([], files);

    private static IReadOnlyList<PolicyViolation> CheckWithPaths(string[] newSidePaths, params PolicyFileInput[] files) =>
        PolicyChecker.Check(new PolicyInput(files, Baseline, newSidePaths.ToHashSet(StringComparer.Ordinal)));

    private static List<(PolicyViolationKind Kind, string Path, int? Line)> Summary(
        IReadOnlyList<PolicyViolation> violations) =>
        violations.Select(v => (v.Kind, v.Path, v.Line)).ToList();

    private static List<(PolicyViolationKind Kind, string Path, int? Line)> Expect(
        params (PolicyViolationKind Kind, string Path, int? Line)[] items) => [.. items];

    // ---- suppressions ----------------------------------------------------------------------------------------

    private static readonly string s_plainClass = Lines("class C", "{", "    void M() { }", "}");

    private static readonly string s_suppressedClass =
        Lines("class C", "{", "    // ovs:disable-next-line V3080", "    void M() { }", "}");

    [Fact]
    public void AddedSuppressionIsViolation()
    {
        var violations = Check(Change("src/C.cs", s_plainClass, s_suppressedClass, added: [3]));

        // The directive itself, and the scope check for the unchanged line it now covers (ruling R41).
        Assert.Equal(
            Expect((PolicyViolationKind.SuppressionAdded, "src/C.cs", 3), (PolicyViolationKind.SuppressionAdded, "src/C.cs", 4)),
            Summary(violations));
        Assert.Contains("// ovs:disable-next-line V3080", violations[0].Detail, StringComparison.Ordinal);
        Assert.Equal("suppression scope widened over unchanged lines 4..4 (V3080)", violations[1].Detail);
    }

    [Fact]
    public void MovedSuppressionIsViolation()
    {
        var old = Lines(
            "class C", "{", "    // ovs:disable-next-line V3080", "    int a;", "    int b;", "    int c;", "    int d;",
            "    int e;", "    int f;", "    int g;", "    int h;", "}");
        var moved = Lines(
            "class C", "{", "    int a;", "    int b;", "    int c;", "    int d;", "    int e;", "    int f;",
            "    int g;", "    // ovs:disable-next-line V3080", "    int h;", "}");

        var violations = Check(Change("src/C.cs", old, moved, added: [10], removed: [3]));

        Assert.Equal(
            Expect((PolicyViolationKind.SuppressionAdded, "src/C.cs", 10), (PolicyViolationKind.SuppressionAdded, "src/C.cs", 11)),
            Summary(violations));
    }

    [Fact]
    public void UnchangedSuppressionIsNotViolation()
    {
        var edited = Lines(
            "class C", "{", "    // ovs:disable-next-line V3080", "    void M() { }", "    void N() { }", "}");

        Assert.Empty(Check(Change("src/C.cs", s_suppressedClass, edited, added: [5])));
    }

    [Fact]
    public void RemovingSuppressionIsAllowed()
    {
        Assert.Empty(Check(Change("src/C.cs", s_suppressedClass, s_plainClass, removed: [3])));
    }

    // ---- enable-block removal (A4) ---------------------------------------------------------------------------

    private static readonly string s_block = Lines(
        "// ovs:disable-block V3080", "class C", "{", "}", "// ovs:enable-block V3080", "class D { }");

    [Fact]
    public void RemovedEnableBlockIsViolation()
    {
        var withoutEnable = Lines("// ovs:disable-block V3080", "class C", "{", "}", "class D { }");

        var violations = Check(Change("src/C.cs", s_block, withoutEnable, removed: [5]));

        Assert.Equal(
            Expect((PolicyViolationKind.EnableBlockRemoved, "src/C.cs", 5), (PolicyViolationKind.SuppressionAdded, "src/C.cs", 5)),
            Summary(violations));
        Assert.Empty(Check(Change("src/C.cs", s_block, null, removed: [1, 2, 3, 4, 5, 6], status: 'D')));
    }

    [Fact]
    public void RemovingWholeDisableEnablePairIsAllowed()
    {
        var withoutPair = Lines("class C", "{", "}", "class D { }");

        Assert.Empty(Check(Change("src/C.cs", s_block, withoutPair, removed: [1, 5])));
    }

    [Fact]
    public void RemovingWholePairFromTreatedAsAddedFileWithConditionalsIsAllowed()
    {
        // Every new line counts as added, so the #if line is "added"; the removed pair's old enable-block must not
        // make that a violation when the new text holds no enable-block.
        var old = Lines("// ovs:disable-block V3080", "class C", "{", "}", "// ovs:enable-block V3080", "class D { }");
        var withoutPair = Lines("#if DEBUG", "class C", "{", "}", "#endif", "class D { }");
        var input = Change("src/C.cs", old, withoutPair, added: [1, 2, 3, 4, 5, 6], removed: [1, 2, 3, 4, 5, 6]) with { TreatedAsAdded = true };

        Assert.Empty(Check(input));
    }

    [Fact]
    public void RemovingUnpairedEnableBlockIsAllowed()
    {
        var old = Lines("class C", "{", "}", "// ovs:enable-block V3080", "class D { }");
        var edited = Lines("class C", "{", "}", "class D { }");

        Assert.Empty(Check(Change("src/C.cs", old, edited, removed: [4])));
    }

    [Fact]
    public void RemovingEnableAndNextDisableIsViolation()
    {
        var old = Lines(
            "// ovs:disable-block V3080", "class A", "{", "}", "// ovs:enable-block V3080",
            "class B", "{", "}", "", "// ovs:disable-block V3080",
            "class C", "{", "}", "", "// ovs:enable-block V3080",
            "class D { }");
        var edited = Lines(
            "// ovs:disable-block V3080", "class A", "{", "}",
            "class B", "{", "}", "",
            "class C", "{", "}", "", "// ovs:enable-block V3080",
            "class D { }");

        var violations = Check(Change("src/C.cs", old, edited, removed: [5, 10]));

        Assert.Equal(
            Expect((PolicyViolationKind.EnableBlockRemoved, "src/C.cs", 5), (PolicyViolationKind.SuppressionAdded, "src/C.cs", 5)),
            Summary(violations));
        Assert.Equal("suppression scope widened over unchanged lines 5..8 (V3080)", violations[1].Detail);
    }

    // ---- other parents (A2) ----------------------------------------------------------------------------------

    [Fact]
    public void MergeLinePresentInOtherParentIsNotAdded()
    {
        Assert.Empty(Check(Change("src/C.cs", s_plainClass, s_suppressedClass, added: [3], others: [s_suppressedClass])));
        Assert.Single(Check(Change("src/C.cs", s_plainClass, s_suppressedClass, added: [3], others: [s_plainClass])));
    }

    [Fact]
    public void MergeEnableBlockRemovedOnOtherBranchIsAllowed()
    {
        var withoutEnable = Lines("// ovs:disable-block V3080", "class C", "{", "}", "class D { }");

        Assert.Empty(Check(Change("src/C.cs", s_block, withoutEnable, removed: [5], others: [withoutEnable])));
        Assert.Single(Check(Change("src/C.cs", s_block, withoutEnable, removed: [5], others: [s_block])));
    }

    // ---- suppression scope (R23, R29) ------------------------------------------------------------------------

    private static readonly string s_nextLine = Lines(
        "class C", "{", "    void M()", "    {", "        // ovs:disable-next-line V3080", "        a.Foo();",
        "        b.Bar();", "    }", "}");

    [Fact]
    public void DeletingDisableNextLineTargetIsViolation()
    {
        var retargeted = Lines(
            "class C", "{", "    void M()", "    {", "        // ovs:disable-next-line V3080", "        b.Bar();",
            "    }", "}");

        var violations = Check(Change("src/C.cs", s_nextLine, retargeted, removed: [6]));

        // The directive now covers the unchanged line 6 (old line 7).
        Assert.Equal(Expect((PolicyViolationKind.SuppressionAdded, "src/C.cs", 6)), Summary(violations));
        Assert.Equal("suppression scope widened over unchanged lines 6..6 (V3080)", violations[0].Detail);
        Assert.Empty(Check(Change("src/C.cs", s_nextLine, retargeted, removed: [6], others: [retargeted])));
    }

    private static readonly string s_humanBlock = Lines(
        "class C", "{", "    // ovs:disable-block V3080", "    int a;", "    // ovs:enable-block V3080", "    int b;",
        "    int c;", "}");

    [Fact]
    public void WrappingEnableBlockInBlockCommentIsViolation()
    {
        var wrapped = Lines(
            "class C", "{", "    // ovs:disable-block V3080", "    int a;", "    /*", "    // ovs:enable-block V3080",
            "    */", "    int b;", "    int c;", "}");

        var violations = Check(Change("src/C.cs", s_humanBlock, wrapped, added: [5, 7]));

        Assert.Equal(Expect((PolicyViolationKind.SuppressionAdded, "src/C.cs", 8)), Summary(violations));
        Assert.Equal("suppression scope widened over unchanged lines 8..10 (V3080)", violations[0].Detail);
    }

    [Fact]
    public void WrappingEnableBlockInRawStringIsViolation()
    {
        var wrapped = Lines(
            "class C", "{", "    // ovs:disable-block V3080", "    int a;", "    string s = \"\"\"",
            "    // ovs:enable-block V3080", "    \"\"\";", "    int b;", "    int c;", "}");

        var violations = Check(Change("src/C.cs", s_humanBlock, wrapped, added: [5, 7]));

        Assert.Equal(Expect((PolicyViolationKind.SuppressionAdded, "src/C.cs", 8)), Summary(violations));
    }

    [Fact]
    public void TabAfterEnableBlockIsViolation()
    {
        // The engine splits the command at a space only; the whitespace-insensitive diff sees no change.
        var tabbed = s_humanBlock.Replace("enable-block V3080", "enable-block\tV3080", StringComparison.Ordinal);

        var violations = Check(Change("src/C.cs", s_humanBlock, tabbed));

        Assert.Equal(Expect((PolicyViolationKind.SuppressionAdded, "src/C.cs", 6)), Summary(violations));
        Assert.Equal("suppression scope widened over unchanged lines 6..8 (V3080)", violations[0].Detail);
    }

    [Fact]
    public void UncommentingDisableBlockIsViolation()
    {
        var old = Lines("class C", "{", "    /*", "    // ovs:disable-block", "    int a;", "    */", "    int b;", "}");
        var uncommented = Lines("class C", "{", "    // ovs:disable-block", "    int a;", "    int b;", "}");

        var violations = Check(Change("src/C.cs", old, uncommented, removed: [3, 6]));

        Assert.Equal(Expect((PolicyViolationKind.SuppressionAdded, "src/C.cs", 3)), Summary(violations));
        Assert.Equal("suppression scope widened over unchanged lines 3..6 (all)", violations[0].Detail);
    }

    [Fact]
    public void RemovingIfNeverAroundDirectiveIsViolation()
    {
        var old = Lines("class C", "{", "#if NEVER", "    // ovs:disable-block V3080", "#endif", "    int a;", "}");
        var unwrapped = Lines("class C", "{", "    // ovs:disable-block V3080", "    int a;", "}");

        var violations = Check(Change("src/C.cs", old, unwrapped, removed: [3, 5]));

        Assert.Equal(Expect((PolicyViolationKind.SuppressionAdded, "src/C.cs", 3)), Summary(violations));
    }

    [Fact]
    public void InsertingCodeInsideHumanBlockIsAllowed()
    {
        var inserted = Lines(
            "class C", "{", "    // ovs:disable-block V3080", "    int a;", "    int z;", "    // ovs:enable-block V3080",
            "    int b;", "    int c;", "}");

        Assert.Empty(Check(Change("src/C.cs", s_humanBlock, inserted, added: [5])));
    }

    [Fact]
    public void MovingEnableBlockUpIsAllowed()
    {
        var old = Lines(
            "class C", "{", "    // ovs:disable-block V3080", "    int a;", "    int b;", "    int c;",
            "    // ovs:enable-block V3080", "    int d;", "}");
        var movedUp = Lines(
            "class C", "{", "    // ovs:disable-block V3080", "    int a;", "    // ovs:enable-block V3080", "    int b;",
            "    int c;", "    int d;", "}");

        // git pairs the move as one removed and one added line.
        Assert.Empty(Check(Change("src/C.cs", old, movedUp, added: [5], removed: [7])));
        Assert.Equal(
            Expect((PolicyViolationKind.SuppressionAdded, "src/C.cs", 5)),
            Summary(Check(Change("src/C.cs", movedUp, old, added: [7], removed: [5]))));
    }

    [Fact]
    public void MovingEnableBlockIntoConditionalRegionIsViolation()
    {
        // Closed without symbols, but hidden when the build defines NET: the block then runs to the end.
        var old = Lines(
            "class C", "{", "    // ovs:disable-block V3080", "#if !NET", "    int b;", "#endif",
            "    // ovs:enable-block V3080", "    int c;", "}");
        var moved = Lines(
            "class C", "{", "    // ovs:disable-block V3080", "#if !NET", "    // ovs:enable-block V3080", "    int b;",
            "#endif", "    int c;", "}");

        var violations = Check(Change("src/C.cs", old, moved, added: [5], removed: [7]));

        // The scope check under the Debug symbols (R40b) sees the block run on over `int c;` and `}`.
        Assert.Equal(
            Expect((PolicyViolationKind.EnableBlockRemoved, "src/C.cs", 7), (PolicyViolationKind.SuppressionAdded, "src/C.cs", 8)),
            Summary(violations));
        Assert.Contains("Debug", violations[1].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void MovingEnableBlockOfDebugOnlyDisableBlockIsViolation()
    {
        // The disable-block exists only under DEBUG: without symbols nothing is suppressed on either side.
        var old = Lines(
            "class C", "{", "#if DEBUG", "    // ovs:disable-block V3080", "#endif", "    void M1() { a(); }",
            "    // ovs:enable-block V3080", "    void M2() { b(); }", "    void M3() { c(); }", "}");
        var moved = Lines(
            "class C", "{", "#if DEBUG", "    // ovs:disable-block V3080", "#endif", "    void M1() { a(); }",
            "    void M2() { b(); }", "    void M3() { c(); }", "    // ovs:enable-block V3080", "}");

        var violations = Check(Change("src/C.cs", old, moved, added: [9], removed: [7]));

        Assert.Equal(
            Expect((PolicyViolationKind.EnableBlockRemoved, "src/C.cs", 7), (PolicyViolationKind.SuppressionAdded, "src/C.cs", 7)),
            Summary(violations));
        Assert.StartsWith("suppression scope widened over unchanged lines 7..8 (V3080)", violations[1].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void SymbolDependentCommentWrapIsViolation()
    {
        // `/*` and `*/` are disabled text without symbols; under DEBUG they comment out the enable-block between them.
        var old = Lines(
            "class C", "{", "    // ovs:disable-block V3080", "    int a;", "#if DEBUG", "    int d1;", "#endif",
            "    // ovs:enable-block V3080", "#if DEBUG", "    int d2;", "#endif", "    int b;", "}");
        var wrapped = Lines(
            "class C", "{", "    // ovs:disable-block V3080", "    int a;", "#if DEBUG", "    int d1;", "    /*", "#endif",
            "    // ovs:enable-block V3080", "#if DEBUG", "    */", "    int d2;", "#endif", "    int b;", "}");

        var violations = Check(Change("src/C.cs", old, wrapped, added: [7, 11]));

        Assert.Equal(
            Expect((PolicyViolationKind.SuppressionAdded, "src/C.cs", 10), (PolicyViolationKind.SuppressionAdded, "src/C.cs", 12)),
            Summary(violations));
        Assert.All(violations, v => Assert.Contains("Debug", v.Detail, StringComparison.Ordinal));
    }

    [Fact]
    public void ScopeWideningIsReportedAlongsideOtherViolations()
    {
        // A decoy directive on an added line must not hide the widening by a tab after a human enable-block.
        var decoyed = Lines(
            "class C", "{", "    // ovs:disable V3080", "    // ovs:disable-block V3080", "    int a;",
            "    // ovs:enable-block\tV3080", "    int b;", "    int c;", "}");

        var violations = Check(Change("src/C.cs", s_humanBlock, decoyed, added: [3]));

        Assert.Equal(
            Expect((PolicyViolationKind.SuppressionAdded, "src/C.cs", 3), (PolicyViolationKind.SuppressionAdded, "src/C.cs", 7)),
            Summary(violations));
        Assert.Equal("suppression scope widened over unchanged lines 7..9 (V3080)", violations[1].Detail);
    }

    // ---- markers activated on unchanged lines (R26a) ---------------------------------------------------------

    [Fact]
    public void UnwrappingSuppressMessageFromBlockCommentIsViolation()
    {
        var old = Lines(
            "class C", "{", "    /*", "    [SuppressMessage(\"OpenVulScan\", \"V3080\")]", "    */", "    void M() { }", "}");
        var unwrapped = Lines("class C", "{", "    [SuppressMessage(\"OpenVulScan\", \"V3080\")]", "    void M() { }", "}");

        var violations = Check(Change("src/C.cs", old, unwrapped, removed: [3, 5]));

        Assert.Equal(Expect((PolicyViolationKind.SuppressionAdded, "src/C.cs", 3)), Summary(violations));
        Assert.Contains("activated", violations[0].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void UncommentingCompileRemoveInXmlIsViolation()
    {
        var old = Lines(
            "<Project Sdk=\"Microsoft.NET.Sdk\">", "  <ItemGroup>", "    <!--", "    <Compile Remove=\"Legacy/**\" />",
            "    -->", "  </ItemGroup>", "</Project>");
        var uncommented = Lines(
            "<Project Sdk=\"Microsoft.NET.Sdk\">", "  <ItemGroup>", "    <Compile Remove=\"Legacy/**\" />",
            "  </ItemGroup>", "</Project>");

        var violations = Check(Change("src/App/App.csproj", old, uncommented, removed: [3, 5]));

        Assert.Equal(Expect((PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 3)), Summary(violations));
        Assert.Contains("activated", violations[0].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void EditingDisableNextLineTargetIsAllowed()
    {
        var edited = Lines(
            "class C", "{", "    void M()", "    {", "        // ovs:disable-next-line V3080", "        a.Foo(1);",
            "        b.Bar();", "    }", "}");

        Assert.Empty(Check(Change("src/C.cs", s_nextLine, edited, added: [6], removed: [6])));
    }

    // ---- preprocessor around enable-blocks (R24) -------------------------------------------------------------

    [Fact]
    public void WrappingEnableBlockInIfIsViolation()
    {
        var old = Lines("// ovs:disable-block V3080", "class C { }", "// ovs:enable-block V3080", "class D { }");
        var wrapped = Lines(
            "// ovs:disable-block V3080", "class C { }", "#if NEVER", "// ovs:enable-block V3080", "#endif",
            "class D { }");
        var unrelated = Lines("class C { }", "#if DEBUG", "class D { }", "#endif");

        var violations = Check(Change("src/C.cs", old, wrapped, added: [3, 5]));

        Assert.Equal(
            Expect(
                (PolicyViolationKind.SilencingRouteAdded, "src/C.cs", 3),
                (PolicyViolationKind.SilencingRouteAdded, "src/C.cs", 5),
                (PolicyViolationKind.SuppressionAdded, "src/C.cs", 6)),
            Summary(violations));
        Assert.Empty(Check(Change("src/D.cs", Lines("class C { }", "class D { }"), unrelated, added: [2, 4])));
    }

    // ---- other silencing routes ------------------------------------------------------------------------------

    [Fact]
    public void AddedAutoGeneratedMarkerIsViolation()
    {
        var generated = Lines("// <auto-generated/>", "namespace N;", "class G { }");
        var headerMention = Lines("// Formerly <auto-generated>; maintained by hand.", "namespace N;", "class G { }");
        var old = Lines("namespace N;", "class G { }");

        Assert.Equal(
            Expect((PolicyViolationKind.SilencingRouteAdded, "src/G.cs", 1)),
            Summary(Check(Change("src/G.cs", null, generated, added: [1, 2, 3], status: 'A'))));
        Assert.Equal(
            Expect((PolicyViolationKind.SilencingRouteAdded, "src/G.cs", 1)),
            Summary(Check(Change("src/G.cs", old, headerMention, added: [1]))));
    }

    [Fact]
    public void AddedCompileRemoveIsViolation()
    {
        var old = Lines("<Project Sdk=\"Microsoft.NET.Sdk\">", "  <ItemGroup>", "  </ItemGroup>", "</Project>");
        var edited = Lines(
            "<Project Sdk=\"Microsoft.NET.Sdk\">", "  <ItemGroup>", "    <Compile Remove=\"Legacy/**\" />",
            "  </ItemGroup>", "</Project>");

        var violations = Check(Change("src/App/App.csproj", old, edited, added: [3]));

        Assert.Equal(Expect((PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 3)), Summary(violations));
    }

    [Fact]
    public void AddedNonCSharpCompileItemAndUnwatchedImportAreViolations()
    {
        var old = Lines("<Project Sdk=\"Microsoft.NET.Sdk\">", "  <ItemGroup>", "  </ItemGroup>", "</Project>");
        var edited = Lines(
            "<Project Sdk=\"Microsoft.NET.Sdk\">",
            "  <Import Project=\"build/extra.xml\" />",
            "  <Import Project=\"build/common.props\" />",
            "  <ItemGroup>",
            "    <Compile Include=\"Gen/Foo.txt\" />",
            "    <Compile Update=\"Bar.cs\" />",
            "  </ItemGroup>",
            "</Project>");

        var violations = Check(Change("src/App/App.csproj", old, edited, added: [2, 3, 5, 6]));

        Assert.Equal(
            Expect(
                (PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 2),
                (PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 5)),
            Summary(violations));
    }

    [Fact]
    public void StagedSymlinkIsViolation()
    {
        var violations = PolicyChecker.Check(
            new PolicyInput([], Baseline, new HashSet<string>(StringComparer.Ordinal)) { SymlinkPaths = ["src/Legacy"] });

        Assert.Equal(Expect((PolicyViolationKind.SilencingRouteAdded, "src/Legacy", null)), Summary(violations));
    }

    [Fact]
    public void StagedGitlinkIsViolation()
    {
        var violations = PolicyChecker.Check(
            new PolicyInput([], Baseline, new HashSet<string>(StringComparer.Ordinal)) { GitlinkPaths = ["lib/sub"] });

        var violation = Assert.Single(violations);
        Assert.Equal((PolicyViolationKind.SilencingRouteAdded, "lib/sub", (int?)null), (violation.Kind, violation.Path, violation.Line));
        Assert.Contains("160000", violation.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void AddedForeignSdkAndEscapingPathsAreViolations()
    {
        var old = Lines("<Project Sdk=\"Microsoft.NET.Sdk\">", "  <ItemGroup>", "  </ItemGroup>", "</Project>");
        var edited = Lines(
            "<Project Sdk=\"MSBuild.Sdk.Extras/3.0.44\">",
            "  <Import Project=\"../../../outside.props\" />",
            "  <ItemGroup>",
            "    <Compile Include=\"$(SharedSources)/*.cs\" />",
            "    <Compile Include=\"../Shared/*.cs\" />",
            "  </ItemGroup>",
            "</Project>");

        var violations = Check(Change("src/App/App.csproj", old, edited, added: [1, 2, 4, 5], removed: [1]));

        Assert.Equal(
            Expect(
                (PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 1),
                (PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 2),
                (PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 4)),
            Summary(violations));

        // An existing foreign SDK marks its start tag only: editing inside the project stays allowed.
        var extras = Lines("<Project Sdk=\"MSBuild.Sdk.Extras/3.0.44\">", "  <PropertyGroup>", "  </PropertyGroup>", "</Project>");
        var withNullable = Lines(
            "<Project Sdk=\"MSBuild.Sdk.Extras/3.0.44\">", "  <PropertyGroup>", "    <Nullable>enable</Nullable>",
            "  </PropertyGroup>", "</Project>");
        Assert.Empty(Check(Change("src/App/App.csproj", extras, withNullable, added: [3])));
    }

    // ---- MSBuild SDK names (R44) ----------------------------------------------------------------------------

    [Fact]
    public void SdkVersionBumpIsAllowed()
    {
        var old = Lines(
            "<Project Sdk=\"MSTest.Sdk/3.6.0;MSBuild.Sdk.Extras/3.0.44\">",
            "  <Sdk Name=\"Aspire.AppHost.Sdk\" Version=\"9.0.0\" />",
            "  <Import Project=\"Sdk.targets\" Sdk=\"Custom.Build.Sdk/1.0.0\" />",
            "  <Import Project=\"Sdk.targets\" Sdk=\"Win.Sdk\" Condition=\"'$(OS)' == 'Windows_NT'\" />",
            "</Project>");

        // Versions bumped, the list reordered (and re-cased), one Import removed; the conditioned Import is untouched.
        // (Moving a name into an added <Import Sdk> is no longer allowed: ImportWithKnownSdkNameIsViolation, R48.)
        var bumped = Lines(
            "<Project Sdk=\"msbuild.sdk.extras/3.0.45; MSTest.Sdk/3.7.0\">",
            "  <Sdk Name=\"Aspire.AppHost.Sdk\" Version=\"9.1.0\" />",
            "  <Import Project=\"Sdk.targets\" Sdk=\"Win.Sdk\" Condition=\"'$(OS)' == 'Windows_NT'\" />",
            "</Project>");

        Assert.Empty(Check(Change("src/App/App.csproj", old, bumped, added: [1, 2], removed: [1, 2, 3])));
    }

    [Fact]
    public void OtherParentSdkAllowanceUsesTheSameConditionPredicate()
    {
        // Ruling R50: an SDK a parent only had dormant (conditioned) does not vouch for an unconditioned one.
        var plain = Lines("<Project Sdk=\"Microsoft.NET.Sdk\">", "</Project>");
        var added = Lines("<Project Sdk=\"Microsoft.NET.Sdk\">", "  <Sdk Name=\"Evil.Sdk\" />", "</Project>");
        var dormant = Lines("<Project Sdk=\"Microsoft.NET.Sdk\">", "  <Sdk Name=\"Evil.Sdk\" Condition=\"false\" />", "</Project>");

        Assert.Equal(
            Expect((PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 2)),
            Summary(Check(Change("src/App/App.csproj", plain, added, added: [2], others: [dormant]))));
        Assert.Empty(Check(Change("src/App/App.csproj", plain, added, added: [2], others: [added])));

        // Import: same Condition and exact name.
        var conditionedImport = Lines(
            "<Project Sdk=\"Microsoft.NET.Sdk\">", "  <Import Project=\"S.targets\" Sdk=\"Evil.Sdk\" Condition=\"false\" />", "</Project>");
        var openImport = Lines("<Project Sdk=\"Microsoft.NET.Sdk\">", "  <Import Project=\"S.targets\" Sdk=\"Evil.Sdk\" />", "</Project>");
        Assert.Equal(
            Expect((PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 2)),
            Summary(Check(Change("src/App/App.csproj", plain, openImport, added: [2], others: [conditionedImport]))));
        Assert.Empty(Check(Change("src/App/App.csproj", plain, openImport, added: [2], others: [openImport])));
    }

    [Fact]
    public void OtherParentImportWithoutParsedConditionDoesNotVouch()
    {
        // Ruling R50: an unparsable project falls back to the regex scan, where Condition is null on both sides.
        var plain = Lines("<Project Sdk=\"Microsoft.NET.Sdk\">", "</Project>");
        var broken = Lines("<Project Sdk=\"Microsoft.NET.Sdk\">", "  <Import Project=\"S.targets\" Sdk=\"Evil.Sdk\" />", "</Project");

        Assert.Equal(
            Expect((PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 2)),
            Summary(Check(Change("src/App/App.csproj", plain, broken, added: [2], others: [broken]))));
    }

    [Fact]
    public void OldSdkImportDoesNotVouchForProjectSdkName()
    {
        // Ruling R51: the import stays unchanged, but its name is not "known" to <Project Sdk> / <Sdk Name>.
        var old = Lines(
            "<Project Sdk=\"Microsoft.NET.Sdk\">", "  <Import Project=\"S.targets\" Sdk=\"Evil.Sdk\" />", "</Project>");
        var promoted = Lines(
            "<Project Sdk=\"Microsoft.NET.Sdk\">", "  <Import Project=\"S.targets\" Sdk=\"Evil.Sdk\" />",
            "  <Sdk Name=\"Evil.Sdk\" />", "</Project>");

        Assert.Equal(
            Expect((PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 3)),
            Summary(Check(Change("src/App/App.csproj", old, promoted, added: [3]))));
    }

    [Fact]
    public void ChooseBranchesAreConditionsForSdkNames()
    {
        // Ruling R52: a dormant import under <Otherwise> does not make its name known.
        var old = Lines(
            "<Project Sdk=\"Microsoft.NET.Sdk\">",
            "  <Choose>",
            "    <When Condition=\"'$(A)' == '1'\" />",
            "    <Otherwise>",
            "      <Import Project=\"S.targets\" Sdk=\"X.Sdk\" />",
            "    </Otherwise>",
            "  </Choose>",
            "</Project>");
        var promoted = Lines(
            "<Project Sdk=\"Microsoft.NET.Sdk\">",
            "  <Choose>",
            "    <When Condition=\"'$(A)' == '1'\" />",
            "    <Otherwise>",
            "      <Import Project=\"S.targets\" Sdk=\"X.Sdk\" />",
            "    </Otherwise>",
            "  </Choose>",
            "  <Sdk Name=\"X.Sdk\" />",
            "</Project>");
        Assert.Equal(
            Expect((PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 8)),
            Summary(Check(Change("src/App/App.csproj", old, promoted, added: [8]))));

        // The sibling When condition changes: the unchanged Otherwise import is re-conditioned, so it is new.
        var flipped = old.Replace("'$(A)' == '1'", "'$(A)' == '2'", StringComparison.Ordinal);
        Assert.Equal(
            Expect((PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 5)),
            Summary(Check(Change("src/App/App.csproj", old, flipped, added: [3], removed: [3]))));
    }

    [Fact]
    public void ActivatingConditionedSdkImportIsViolation()
    {
        // Ruling R47: a name is known only from an old SDK that is surely in effect (parsed, no Condition up the tree).
        var conditioned = Lines(
            "<Project Sdk=\"Microsoft.NET.Sdk\">", "  <Import Project=\"Sdk.targets\" Sdk=\"X.Sdk\" Condition=\"false\" />",
            "</Project>");
        var unconditioned = Lines(
            "<Project Sdk=\"Microsoft.NET.Sdk\">", "  <Import Project=\"Sdk.targets\" Sdk=\"X.Sdk\" />", "</Project>");
        Assert.Equal(
            Expect((PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 2)),
            Summary(Check(Change("src/App/App.csproj", conditioned, unconditioned, added: [2], removed: [2]))));

        // The Condition sits on an ancestor: the Import line itself is unchanged.
        var group = Lines(
            "<Project Sdk=\"Microsoft.NET.Sdk\">", "  <ImportGroup Condition=\"false\">",
            "    <Import Project=\"Sdk.targets\" Sdk=\"X.Sdk\" />", "  </ImportGroup>", "</Project>");
        var ungrouped = Lines(
            "<Project Sdk=\"Microsoft.NET.Sdk\">", "  <ImportGroup>", "    <Import Project=\"Sdk.targets\" Sdk=\"X.Sdk\" />",
            "  </ImportGroup>", "</Project>");
        Assert.Equal(
            Expect((PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 3)),
            Summary(Check(Change("src/App/App.csproj", group, ungrouped, added: [2], removed: [2]))));

        // A name known only from a dormant Import is new to <Project Sdk>; the untouched Import itself still passes.
        var promoted = Lines(
            "<Project Sdk=\"X.Sdk\">", "  <Import Project=\"Sdk.targets\" Sdk=\"X.Sdk\" Condition=\"false\" />", "</Project>");
        Assert.Equal(
            Expect((PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 1)),
            Summary(Check(Change("src/App/App.csproj", conditioned, promoted, added: [1], removed: [1]))));

        // A name the old side shows only through the regex fallback (unparsable XML) is not known either.
        var unparsable = Lines("<Project Sdk=\"X.Sdk/1.0.0\">", "  <PropertyGroup>");
        var repaired = Lines("<Project Sdk=\"X.Sdk/2.0.0\">", "  <PropertyGroup>", "  </PropertyGroup>", "</Project>");
        Assert.Equal(
            Expect((PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 1)),
            Summary(Check(Change("src/App/App.csproj", unparsable, repaired, added: [1, 3, 4], removed: [1]))));
    }

    [Fact]
    public void ImportWithKnownSdkNameIsViolation()
    {
        // Ruling R48: an added <Import Sdk> gets no name allowance; its Project names a file inside that SDK.
        var old = Lines("<Project Sdk=\"MSTest.Sdk/3.6.0\">", "  <Import Project=\"Sdk.targets\" Sdk=\"Win.Sdk/1.0.0\" />", "</Project>");
        var edited = Lines(
            "<Project Sdk=\"MSTest.Sdk/3.6.0\">",
            "  <Import Project=\"Sdk.targets\" Sdk=\"Win.Sdk/1.1.0\" />",
            "  <Import Project=\"Other.targets\" Sdk=\"MSTest.Sdk\" />",
            "  <Import Project=\"Sdk.targets\" Sdk=\"Microsoft.NET.Sdk\" />",
            "</Project>");

        var violations = Check(Change("src/App/App.csproj", old, edited, added: [2, 3, 4], removed: [2]));

        // A version bump on an <Import Sdk> line is an added Import too; the Microsoft allowlist still passes.
        Assert.Equal(
            Expect(
                (PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 2),
                (PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 3)),
            Summary(violations));
        Assert.EndsWith(": MSTest.Sdk", violations[1].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void NewNonMicrosoftSdkNameIsViolation()
    {
        var old = Lines("<Project Sdk=\"MSTest.Sdk/3.6.0\">", "</Project>");
        var edited = Lines(
            "<Project Sdk=\"MSTest.Sdk/3.7.0;Evil.Sdk/1.0.0\">",
            "  <Sdk Name=\"Other.Evil\" Version=\"1.0.0\" />",
            "  <Import Project=\"Sdk.targets\" Sdk=\"Third.Evil;Fourth.Evil\" />",
            "  <Sdk Name=\"Microsoft.NET.Sdk.Razor\" />",
            "</Project>");

        var violations = Check(Change("src/App/App.csproj", old, edited, added: [1, 2, 3, 4], removed: [1]));

        Assert.Equal(
            Expect(
                (PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 1),
                (PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 2),
                (PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 3),
                (PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 3)),
            Summary(violations));
        Assert.Equal(
            ["Evil.Sdk", "Other.Evil", "Third.Evil", "Fourth.Evil"],
            violations.Select(v => v.Detail[(v.Detail.LastIndexOf(": ", StringComparison.Ordinal) + 2)..]));

        // A new project file has no old side: every name in it is new (accepted: new SDK names are human-only).
        var created = Check(Change("tests/T/T.csproj", null, old, added: [1, 2], status: 'A'));
        Assert.Equal(Expect((PolicyViolationKind.SilencingRouteAdded, "tests/T/T.csproj", 1)), Summary(created));
    }

    [Fact]
    public void PrefixLookalikeSdkIsViolation()
    {
        var old = Lines("<Project Sdk=\"Microsoft.NET.Sdk\">", "</Project>");
        var edited = Lines(
            "<Project Sdk=\"Microsoft.NET.Sdk.Evil/1.0.0\">",
            "  <Sdk Name=\"Microsoft.NET.SdkX\" />",
            "  <Sdk Name=\"microsoft.net.sdk.worker/10.0.100\" />",
            "  <Import Project=\"Sdk.props\" Sdk=\"Microsoft.NET.Sdk.BlazorWebAssembly;Microsoft.NET.Sdk.WindowsDesktop\" />",
            "</Project>");

        var violations = Check(Change("src/App/App.csproj", old, edited, added: [1, 2, 3, 4], removed: [1]));

        // Ruling R46: an exact allowlist; a name that merely starts with Microsoft.NET.Sdk is a foreign SDK.
        Assert.Equal(
            Expect(
                (PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 1),
                (PolicyViolationKind.SilencingRouteAdded, "src/App/App.csproj", 2)),
            Summary(violations));
        Assert.EndsWith(": Microsoft.NET.Sdk.Evil", violations[0].Detail, StringComparison.Ordinal);
        Assert.EndsWith(": Microsoft.NET.SdkX", violations[1].Detail, StringComparison.Ordinal);
    }

    // ---- repository-escape base for Compile items (R45) -----------------------------------------------------

    private static readonly string s_emptyItemGroup = Lines("<Project>", "  <ItemGroup>", "  </ItemGroup>", "</Project>");

    [Fact]
    public void CompileIncludeEscapingFromImportedPropsIsViolation()
    {
        // Items resolve from the importing project's directory, unknown here: measured from the repository root.
        var edited = Lines(
            "<Project>", "  <ItemGroup>", "    <Compile Include=\"../../../x/*.cs\" />",
            "    <Compile Include=\"$(MSBuildThisFileDirectory)../../../x/*.cs\" />", "  </ItemGroup>", "</Project>");

        var violations = Check(Change("src/App/build/x.props", s_emptyItemGroup, edited, added: [3, 4]));

        Assert.Equal(Expect((PolicyViolationKind.SilencingRouteAdded, "src/App/build/x.props", 3)), Summary(violations));
    }

    [Fact]
    public void SharedCompileIncludeFromCsprojIsAllowed()
    {
        // In a project file the declaring directory is the project directory.
        var edited = Lines(
            "<Project>", "  <ItemGroup>", "    <Compile Include=\"..\\Shared\\*.cs\" />",
            "    <Compile Include=\"$(MSBuildProjectDirectory)\\..\\Shared\\**\\*.cs\" />", "  </ItemGroup>", "</Project>");

        Assert.Empty(Check(Change("src/App/App.csproj", s_emptyItemGroup, edited, added: [3, 4])));
        Assert.Empty(Check(Change("src/App/App.csproj.user", s_emptyItemGroup, edited, added: [3, 4])));
    }

    private static readonly string s_slnxBoth = Lines(
        "<Solution>",
        "  <Project Path=\"src/App/App.csproj\" />",
        "  <Folder Name=\"/lib/\">",
        "    <Project Path=\"src\\Lib\\Lib.csproj\" />",
        "  </Folder>",
        "</Solution>");

    private static readonly string s_slnxAppOnly = Lines(
        "<Solution>", "  <Project Path=\"src/App/App.csproj\" />", "</Solution>");

    [Fact]
    public void RemovedSolutionProjectEntryIsViolation()
    {
        string[] paths = ["All.slnx", "src/App/App.csproj", "src/Lib/Lib.csproj"];
        var sln = Lines(
            "Microsoft Visual Studio Solution File, Format Version 12.00",
            "Project(\"{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}\") = \"Lib\", \"..\\src\\Lib\\Lib.csproj\", \"{1}\"",
            "EndProject");
        var slnEmpty = Lines("Microsoft Visual Studio Solution File, Format Version 12.00");

        var violations = CheckWithPaths(
            paths,
            Change("All.slnx", s_slnxBoth, s_slnxAppOnly, added: [], removed: [3, 4, 5]),
            Change("build/All.sln", sln, slnEmpty, removed: [2, 3]));

        Assert.Equal(
            Expect(
                (PolicyViolationKind.SilencingRouteAdded, "All.slnx", 4),
                (PolicyViolationKind.SilencingRouteAdded, "build/All.sln", 2)),
            Summary(violations));
        Assert.Contains("src/Lib/Lib.csproj", violations[0].Detail, StringComparison.Ordinal);
        Assert.Empty(CheckWithPaths(
            paths, Change("All.slnx", s_slnxBoth, s_slnxAppOnly, removed: [3, 4, 5], others: [s_slnxAppOnly])));
    }

    [Fact]
    public void DeletedProjectRemovedFromSolutionIsAllowed()
    {
        string[] paths = ["All.slnx", "src/App/App.csproj"];

        Assert.Empty(CheckWithPaths(paths, Change("All.slnx", s_slnxBoth, s_slnxAppOnly, removed: [3, 4, 5])));
    }

    // ---- protected files -------------------------------------------------------------------------------------

    [Fact]
    public void ProtectedFileChangeIsViolation()
    {
        var violations = Check(
            Change(".openvulscan.json", "{}\n", "{ \"exclude\": [\"src/**\"] }\n", added: [1], removed: [1]),
            Change("global.json", "{}\n", null, removed: [1], status: 'D'),
            Change("cfg.json", "{}\n", "{}\n", status: 'R', oldPath: ".openvulscan.json"),
            Change("src/global.json", null, "{}\n", added: [1], status: 'A'),
            Change("global.json", null, "{}\n", added: [1], status: 'A'));

        Assert.Equal(
            Expect(
                (PolicyViolationKind.ProtectedFileChanged, ".openvulscan.json", null),
                (PolicyViolationKind.ProtectedFileChanged, "global.json", null),
                (PolicyViolationKind.ProtectedFileChanged, ".openvulscan.json", null),
                (PolicyViolationKind.ProtectedFileChanged, "global.json", null)),
            Summary(violations));
        Assert.EndsWith(RestoreConfig, violations[0].Detail, StringComparison.Ordinal);
        Assert.EndsWith(
            "git restore --source=HEAD --staged --worktree -- global.json", violations[1].Detail, StringComparison.Ordinal);
        Assert.EndsWith(RestoreConfig, violations[2].Detail, StringComparison.Ordinal);
        Assert.EndsWith("git rm --cached -- global.json", violations[3].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void NuGetConfigChangeIsViolation()
    {
        var violations = Check(
            Change("NuGet.config", "<configuration />\n", "<configuration><packageSources /></configuration>\n", added: [1], removed: [1]),
            Change("src/App/nuget.CONFIG", null, "<configuration />\n", added: [1], status: 'A'),
            Change("src/App/NuGet.config.txt", null, "notes\n", added: [1], status: 'A'));

        Assert.Equal(
            Expect(
                (PolicyViolationKind.ProtectedFileChanged, "NuGet.config", null),
                (PolicyViolationKind.ProtectedFileChanged, "src/App/nuget.CONFIG", null)),
            Summary(violations));
        Assert.EndsWith(
            "git restore --source=HEAD --staged --worktree -- NuGet.config", violations[0].Detail, StringComparison.Ordinal);
        Assert.EndsWith("git rm --cached -- src/App/nuget.CONFIG", violations[1].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void RenamingGlobalJsonAwayInMergeIsViolation()
    {
        // The other parent's text is that of the NEW path; it says nothing about the protected old path.
        const string sdk = "{ \"sdk\": { \"version\": \"10.0.100\" } }\n";

        var violations = Check(
            Change("build/sdk.json", sdk, sdk, status: 'R', oldPath: "global.json", others: [sdk]),
            Change("tools.json", Manifest, Manifest, status: 'R', oldPath: ".config/dotnet-tools.json", others: [Manifest]));

        Assert.Equal(
            Expect(
                (PolicyViolationKind.ProtectedFileChanged, "global.json", null),
                (PolicyViolationKind.ProtectedFileChanged, ".config/dotnet-tools.json", null)),
            Summary(violations));
        Assert.EndsWith(
            "git restore --source=HEAD --staged --worktree -- global.json", violations[0].Detail, StringComparison.Ordinal);
    }

    private const string Manifest = """
        {
          "version": 1,
          "isRoot": true,
          "tools": {
            "openvulscan.cli": {
              "version": "1.0.0",
              "commands": [ "ovs" ]
            }
          }
        }

        """;

    [Fact]
    public void AddingOtherToolToManifestIsAllowed()
    {
        const string withEf = """
            {
              "version": 1,
              "isRoot": true,
              "tools": {
                "dotnet-ef": { "version": "9.0.0", "commands": [ "dotnet-ef" ] },
                "openvulscan.cli": { "commands": [ "ovs" ], "version": "1.0.0" }
              }
            }

            """;

        Assert.Empty(Check(Change(".config/dotnet-tools.json", Manifest, withEf, added: [5, 6], removed: [5, 6, 7, 8])));
    }

    [Fact]
    public void ChangingOvsPinIsViolation()
    {
        const string path = ".config/dotnet-tools.json";
        var bumped = Manifest.Replace("1.0.0", "1.1.0", StringComparison.Ordinal);
        const string withoutOvs = "{ \"version\": 1, \"isRoot\": true, \"tools\": { } }\n";
        var renamedKey = Manifest.Replace("openvulscan.cli", "OpenVulScan.Cli", StringComparison.Ordinal);

        Assert.Single(Check(Change(path, Manifest, bumped, added: [6], removed: [6])));
        Assert.Single(Check(Change(path, Manifest, withoutOvs, added: [1], removed: [1, 2, 3, 4, 5, 6, 7, 8, 9, 10])));
        Assert.Single(Check(Change(path, withoutOvs, Manifest, added: [1, 2, 3, 4, 5, 6, 7, 8, 9, 10], removed: [1])));
        Assert.Single(Check(Change(path, null, Manifest, added: [1, 2, 3, 4, 5, 6, 7, 8, 9, 10], status: 'A')));
        Assert.Single(Check(Change(path, Manifest, null, removed: [1, 2, 3, 4, 5, 6, 7, 8, 9, 10], status: 'D')));
        Assert.Single(Check(Change(path, Manifest, renamedKey, added: [5], removed: [5])));
        var broken = Assert.Single(Check(Change(path, Manifest, "{ \"tools\": \n", added: [1, 2], removed: [1])));
        Assert.Equal((PolicyViolationKind.ProtectedFileChanged, path), (broken.Kind, broken.Path));
        Assert.EndsWith("git restore --source=HEAD --staged --worktree -- " + path, broken.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void RootManifestIsTreatedLikeTheConfigManifest()
    {
        const string path = "dotnet-tools.json";
        var bumped = Manifest.Replace("1.0.0", "1.1.0", StringComparison.Ordinal);
        var withEf = Manifest.Replace(
            "\"openvulscan.cli\"", "\"dotnet-ef\": { \"version\": \"9.0.0\", \"commands\": [ \"dotnet-ef\" ] },\n    \"openvulscan.cli\"",
            StringComparison.Ordinal);

        var violation = Assert.Single(Check(Change(path, Manifest, bumped, added: [6], removed: [6])));
        Assert.Equal((PolicyViolationKind.ProtectedFileChanged, path), (violation.Kind, violation.Path));
        Assert.Contains("tool pin changed", violation.Detail, StringComparison.Ordinal);
        Assert.Single(Check(Change(path, null, Manifest, added: [1, 2, 3, 4, 5, 6, 7, 8, 9, 10], status: 'A')));
        Assert.Empty(Check(Change(path, Manifest, withEf, added: [5], removed: [])));
    }

    [Fact]
    public void ProtectedFileBroughtByOtherParentIsAllowed()
    {
        const string newConfig = "{ \"exclude\": [\"src/**\"] }\n";
        var bumped = Manifest.Replace("1.0.0", "1.1.0", StringComparison.Ordinal);
        var bumpedOtherLayout = "{\"tools\":{\"openvulscan.cli\":{\"version\":\"1.1.0\",\"commands\":[\"ovs\"]}}}";

        Assert.Empty(Check(
            Change(".openvulscan.json", "{}\n", newConfig, added: [1], removed: [1], others: ["{}\n", newConfig]),
            Change("global.json", "{}\n", null, removed: [1], status: 'D', others: [null]),
            Change(".config/dotnet-tools.json", Manifest, bumped, added: [6], removed: [6], others: [bumpedOtherLayout])));
        Assert.Single(Check(
            Change(".openvulscan.json", "{}\n", newConfig, added: [1], removed: [1], others: ["{}\n"])));
    }

    // ---- baseline --------------------------------------------------------------------------------------------

    private static readonly string s_baseline = Lines(
        "# OpenVulScan baseline v2",
        "V3022\tsrc/B.cs\t3\t1\tFFFF0000",
        "V3080\tsrc/A.cs\t10\t5\tABCD1234");

    [Fact]
    public void BaselinePathRewriteIsAllowed()
    {
        var v1 = Lines("V3080\tsrc\\A.cs\t10\t5\tABCD1234", "V3022\tsrc\\B.cs\t3\t1\tFFFF0000");
        var rewritten = Lines(
            "# OpenVulScan baseline v2",
            "V3022\tlib/B.cs\t30\t1\tFFFF0000",
            "V3080\tlib/A.cs\t12\t9\tABCD1234");

        Assert.Empty(Check(Change(Baseline, v1, rewritten, added: [1, 2, 3], removed: [1, 2])));
        Assert.Empty(Check(Change(Baseline, s_baseline, rewritten, added: [2, 3], removed: [2, 3])));
    }

    [Fact]
    public void BaselineNewPairIsViolation()
    {
        var grown = Lines(
            "# OpenVulScan baseline v2",
            "V3022\tsrc/B.cs\t3\t1\tFFFF0000",
            "V3022\tsrc/C.cs\t7\t2\t12345678",
            "V3080\tsrc/A.cs\t10\t5\tABCD1234",
            "V3080\tsrc/D.cs\t1\t1\tABCD1234");

        var violations = Check(Change(Baseline, s_baseline, grown, added: [3, 5]));

        Assert.Equal(
            Expect((PolicyViolationKind.BaselineGrew, Baseline, null), (PolicyViolationKind.BaselineGrew, Baseline, null)),
            Summary(violations));
        Assert.StartsWith("V3022 12345678", violations[0].Detail, StringComparison.Ordinal);
        Assert.StartsWith("V3080 ABCD1234", violations[1].Detail, StringComparison.Ordinal);
        Assert.All(violations, v => Assert.EndsWith(RestoreBaseline, v.Detail, StringComparison.Ordinal));
        var added = Assert.Single(Check(Change(Baseline, null, Lines("V3080\tsrc/A.cs\t1\t1\tABCD1234"), added: [1], status: 'A')));
        Assert.EndsWith("git rm --cached -- " + Baseline, added.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void BaselineShrinkIsAllowed()
    {
        var shrunk = Lines("# OpenVulScan baseline v2", "V3080\tsrc/A.cs\t10\t5\tABCD1234");

        Assert.Empty(Check(Change(Baseline, s_baseline, shrunk, removed: [2])));
        Assert.Empty(Check(Change(Baseline, s_baseline, null, removed: [1, 2, 3], status: 'D')));
    }

    [Fact]
    public void BaselineGrowthBroughtByOtherParentIsAllowed()
    {
        var theirs = Lines(
            "# OpenVulScan baseline v2",
            "V3022\tsrc/B.cs\t3\t1\tFFFF0000",
            "V3022\tsrc/C.cs\t7\t2\t12345678",
            "V3080\tsrc/A.cs\t10\t5\tABCD1234");
        var merged = Lines(
            "# OpenVulScan baseline v2",
            "V3022\tsrc/B.cs\t3\t1\tFFFF0000",
            "V3022\tsrc/C.cs\t7\t2\t12345678",
            "V3080\tsrc/A.cs\t10\t5\tABCD1234",
            "V3080\tsrc/E.cs\t2\t2\tABCD1234");

        Assert.Empty(Check(Change(Baseline, s_baseline, theirs, added: [3], others: [theirs])));
        var surplus = Assert.Single(Check(Change(Baseline, s_baseline, merged, added: [3, 5], others: [theirs])));
        Assert.StartsWith("V3080 ABCD1234", surplus.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void UnreadableNewBaselineIsViolation()
    {
        var conflicted = Lines(
            "# OpenVulScan baseline v2",
            "<<<<<<< HEAD",
            "V3080\tsrc/A.cs\t10\t5\tABCD1234",
            "=======",
            ">>>>>>> feature");

        var violation = Assert.Single(Check(Change(Baseline, s_baseline, conflicted, added: [2, 4, 5])));

        Assert.Equal(PolicyViolationKind.BaselineGrew, violation.Kind);
        Assert.StartsWith("baseline unreadable: ", violation.Detail, StringComparison.Ordinal);
        Assert.EndsWith(RestoreBaseline, violation.Detail, StringComparison.Ordinal);

        // An unreadable old side counts as empty: every new pair is growth.
        Assert.Equal(2, Check(Change(Baseline, conflicted, s_baseline, added: [2, 3], removed: [2, 3, 4, 5])).Count);
    }
}
