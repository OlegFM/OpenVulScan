using System.Text;
using Xunit;

namespace OpenVulScan.Tests;

public sealed class GitParserTests
{
    // ---- Inputs captured from real git 2.47.1.windows.1 (see the task 12 report for the commands) ----

    // `git -c core.quotepath=off diff --cached --name-status -z -M` after
    // `git mv "src/путь с пробелом/Файл.cs" "src/новый путь/Файл 2.cs"` plus a one-line edit.
    private const string CapturedRenameNameStatusHex =
        "52303735007372632fd0bfd183d182d18c20d18120d0bfd180d0bed0b1d0b5d0bbd0bed0bc2fd0a4d0b0d0b9d0bb2e6373" +
        "007372632fd0bdd0bed0b2d18bd0b920d0bfd183d182d18c2fd0a4d0b0d0b9d0bb20322e637300";

    // `git -c core.quotepath=off diff --name-status -z -M <empty tree> <tree>` where the tree (built with
    // `git mktree -z`) holds `back\slash.cs`, `say "hi".cs` and `tab<TAB>here.cs`.
    private const string CapturedQuotedNamesNameStatusHex =
        "41006261636b5c736c6173682e637300410073617920226869222e637300410074616209686572652e637300";

    // The unified diff of the same rename (`-c core.quotepath=off`, the GitRepository flags). Paths containing
    // a space end with a TAB in the `---`/`+++` headers.
    private const string CapturedRenameDiff =
        "diff --git a/src/путь с пробелом/Файл.cs b/src/новый путь/Файл 2.cs\n" +
        "similarity index 75%\n" +
        "rename from src/путь с пробелом/Файл.cs\n" +
        "rename to src/новый путь/Файл 2.cs\n" +
        "index 1b6139e..cbd6369 100644\n" +
        "--- a/src/путь с пробелом/Файл.cs\t\n" +
        "+++ b/src/новый путь/Файл 2.cs\t\n" +
        "@@ -4 +4 @@ class A\n" +
        "-    int y;\n" +
        "+    int w;\n";

    // The same diff with the default core.quotepath=on: non-ASCII bytes become C-quoted octal escapes.
    private const string CapturedRenameDiffQuotePathOn =
        "diff --git \"a/src/\\320\\277\\321\\203\\321\\202\\321\\214 \\321\\201 \\320\\277\\321\\200\\320\\276" +
        "\\320\\261\\320\\265\\320\\273\\320\\276\\320\\274/\\320\\244\\320\\260\\320\\271\\320\\273.cs\" " +
        "\"b/src/\\320\\275\\320\\276\\320\\262\\321\\213\\320\\271 \\320\\277\\321\\203\\321\\202\\321\\214/" +
        "\\320\\244\\320\\260\\320\\271\\320\\273 2.cs\"\n" +
        "similarity index 75%\n" +
        "rename from \"src/\\320\\277\\321\\203\\321\\202\\321\\214 \\321\\201 \\320\\277\\321\\200\\320\\276" +
        "\\320\\261\\320\\265\\320\\273\\320\\276\\320\\274/\\320\\244\\320\\260\\320\\271\\320\\273.cs\"\n" +
        "rename to \"src/\\320\\275\\320\\276\\320\\262\\321\\213\\320\\271 \\320\\277\\321\\203\\321\\202" +
        "\\321\\214/\\320\\244\\320\\260\\320\\271\\320\\273 2.cs\"\n" +
        "index 1b6139e..cbd6369 100644\n" +
        "--- \"a/src/\\320\\277\\321\\203\\321\\202\\321\\214 \\321\\201 \\320\\277\\321\\200\\320\\276" +
        "\\320\\261\\320\\265\\320\\273\\320\\276\\320\\274/\\320\\244\\320\\260\\320\\271\\320\\273.cs\"\t\n" +
        "+++ \"b/src/\\320\\275\\320\\276\\320\\262\\321\\213\\320\\271 \\320\\277\\321\\203\\321\\202" +
        "\\321\\214/\\320\\244\\320\\260\\320\\271\\320\\273 2.cs\"\t\n" +
        "@@ -4 +4 @@ class A\n" +
        "-    int y;\n" +
        "+    int w;\n";

    // `git -c core.quotepath=off diff <GitRepository flags> <empty tree> <tree>` for the quoted-names tree:
    // `"` `\` and TAB are C-quoted even with quotepath=off; the name with a space also gets the trailing TAB.
    private const string CapturedQuotedNamesDiff =
        "diff --git \"a/back\\\\slash.cs\" \"b/back\\\\slash.cs\"\n" +
        "new file mode 100644\n" +
        "index 0000000..587be6b\n" +
        "--- /dev/null\n" +
        "+++ \"b/back\\\\slash.cs\"\n" +
        "@@ -0,0 +1 @@\n" +
        "+x\n" +
        "diff --git \"a/say \\\"hi\\\".cs\" \"b/say \\\"hi\\\".cs\"\n" +
        "new file mode 100644\n" +
        "index 0000000..587be6b\n" +
        "--- /dev/null\n" +
        "+++ \"b/say \\\"hi\\\".cs\"\t\n" +
        "@@ -0,0 +1 @@\n" +
        "+x\n" +
        "diff --git \"a/tab\\there.cs\" \"b/tab\\there.cs\"\n" +
        "new file mode 100644\n" +
        "index 0000000..587be6b\n" +
        "--- /dev/null\n" +
        "+++ \"b/tab\\there.cs\"\n" +
        "@@ -0,0 +1 @@\n" +
        "+x\n";

    // A type change (`T`): `x.cs` committed as a symlink (`git update-index --add --cacheinfo 120000,<blob>,x.cs`,
    // target "target.cs"), then staged as a regular 3-line file. Name-status is `T\0x.cs\0`; the unified diff
    // (`-c core.quotepath=off diff --cached` + the GitRepository flags) prints a delete and an add of the same path.
    private const string CapturedTypeChangeDiff =
        "diff --git a/x.cs b/x.cs\n" +
        "deleted file mode 120000\n" +
        "index 933a985..0000000\n" +
        "--- a/x.cs\n" +
        "+++ /dev/null\n" +
        "@@ -1 +0,0 @@\n" +
        "-target.cs\n" +
        "\\ No newline at end of file\n" +
        "diff --git a/x.cs b/x.cs\n" +
        "new file mode 100644\n" +
        "index 0000000..d98355a\n" +
        "--- /dev/null\n" +
        "+++ b/x.cs\n" +
        "@@ -0,0 +1,3 @@\n" +
        "+class X\n" +
        "+{\n" +
        "+}\n";

    private const string OldCyrillicPath = "src/путь с пробелом/Файл.cs";
    private const string NewCyrillicPath = "src/новый путь/Файл 2.cs";

    [Fact]
    public void NameStatusParsesRenameDeleteAndModify()
    {
        var changes = NameStatusParser.Parse(Encoding.UTF8.GetBytes("R100\0old.cs\0new.cs\0M\0a.cs\0D\0b.cs\0"));

        Assert.Equal(
            [new GitChange('R', "new.cs", "old.cs"), new GitChange('M', "a.cs", null), new GitChange('D', "b.cs", null)],
            changes);
        Assert.Empty(NameStatusParser.Parse([]));
    }

    [Fact]
    public void MalformedNameStatusThrows()
    {
        // Truncated rename, missing final NUL, unknown status letter, score on a status that has none.
        foreach (var input in new[] { "R100\0old.cs\0", "M\0a.cs", "X\0a.cs\0", "M50\0a.cs\0", "\0a.cs\0" })
        {
            Assert.Throws<GitException>(() => NameStatusParser.Parse(Encoding.UTF8.GetBytes(input)));
        }

        Assert.Throws<GitException>(() => NameStatusParser.Parse([(byte)'M', 0, 0xFF, 0xFE, 0]));
    }

    [Fact]
    public void DiffParsesAddedAndRemovedLines()
    {
        const string diff =
            "diff --git a/a.cs b/a.cs\n" +
            "index 1111111..2222222 100644\n" +
            "--- a/a.cs\n" +
            "+++ b/a.cs\n" +
            "@@ -3,0 +4,2 @@\n" +
            "+++ b/looks-like-a-header.cs\n" +
            "+y\n" +
            "@@ -7,2 +6,0 @@ class C\n" +
            "--- a/looks-like-a-header.cs\n" +
            "-q\n" +
            "@@ -10 +11 @@ ctx\n" +
            "-old\n" +
            "\\ No newline at end of file\n" +
            "+new\n" +
            "\\ No newline at end of file\n" +
            "diff --git a/b.cs b/b.cs\n" +
            "index 3333333..4444444 100644\n" +
            "--- a/b.cs\n" +
            "+++ b/b.cs\n" +
            "@@ -1,3 +1,3 @@\n" +
            "-a\n" +
            "+A\n" +
            " b\n" +
            "-c\n" +
            "+C\n";

        var files = UnifiedDiffParser.Parse(diff);

        Assert.Equal(2, files.Count);
        Assert.Equal("a.cs", files[0].Path);
        Assert.Null(files[0].OldPath);
        Assert.Equal([4, 5, 11], files[0].AddedLines.Order());
        Assert.Equal([7, 8, 10], files[0].RemovedLines.Order());

        // A hunk fused by context (diff.interHunkContext) counts context lines on both sides.
        Assert.Equal("b.cs", files[1].Path);
        Assert.Equal([1, 3], files[1].AddedLines.Order());
        Assert.Equal([1, 3], files[1].RemovedLines.Order());
    }

    [Fact]
    public void DiffParsesNewAndDeletedFiles()
    {
        const string diff =
            "diff --git a/new.cs b/new.cs\n" +
            "new file mode 100644\n" +
            "index 0000000..1111111\n" +
            "--- /dev/null\n" +
            "+++ b/new.cs\n" +
            "@@ -0,0 +1,3 @@\n" +
            "+a\n" +
            "+b\n" +
            "+c\n" +
            "diff --git a/gone.cs b/gone.cs\n" +
            "deleted file mode 100644\n" +
            "index 1111111..0000000\n" +
            "--- a/gone.cs\n" +
            "+++ /dev/null\n" +
            "@@ -1,2 +0,0 @@\n" +
            "-a\n" +
            "-b\n" +
            "diff --git a/empty.cs b/empty.cs\n" +
            "new file mode 100644\n" +
            "index 0000000..e69de29\n" +
            "diff --git a/old.cs b/moved.cs\n" +
            "similarity index 100%\n" +
            "rename from old.cs\n" +
            "rename to moved.cs\n" +
            "diff --git a/run.sh b/run.sh\n" +
            "old mode 100644\n" +
            "new mode 100755\n";

        var files = UnifiedDiffParser.Parse(diff);

        Assert.Equal(2, files.Count);
        Assert.Equal("new.cs", files[0].Path);
        Assert.Null(files[0].OldPath);
        Assert.Equal([1, 2, 3], files[0].AddedLines.Order());
        Assert.Empty(files[0].RemovedLines);
        Assert.Equal("gone.cs", files[1].Path);
        Assert.Null(files[1].OldPath);
        Assert.Empty(files[1].AddedLines);
        Assert.Equal([1, 2], files[1].RemovedLines.Order());
        Assert.Empty(UnifiedDiffParser.Parse(string.Empty));
    }

    [Fact]
    public void ParsersHandleSpacesAndCyrillicPaths()
    {
        Assert.Equal(
            [new GitChange('R', NewCyrillicPath, OldCyrillicPath)],
            NameStatusParser.Parse(Convert.FromHexString(CapturedRenameNameStatusHex)));
        Assert.Equal(
            [
                new GitChange('A', "back\\slash.cs", null),
                new GitChange('A', "say \"hi\".cs", null),
                new GitChange('A', "tab\there.cs", null),
            ],
            NameStatusParser.Parse(Convert.FromHexString(CapturedQuotedNamesNameStatusHex)));

        foreach (var diff in new[] { CapturedRenameDiff, CapturedRenameDiffQuotePathOn })
        {
            var file = Assert.Single(UnifiedDiffParser.Parse(diff));
            Assert.Equal(NewCyrillicPath, file.Path);
            Assert.Equal(OldCyrillicPath, file.OldPath);
            Assert.Equal([4], file.AddedLines);
            Assert.Equal([4], file.RemovedLines);
        }

        var quoted = UnifiedDiffParser.Parse(CapturedQuotedNamesDiff);
        Assert.Equal(["back\\slash.cs", "say \"hi\".cs", "tab\there.cs"], quoted.Select(f => f.Path));
        Assert.All(quoted, f => Assert.Equal([1], f.AddedLines));
        Assert.All(quoted, f => Assert.Null(f.OldPath));
    }

    [Fact]
    public void TypeChangeSectionsAreMerged()
    {
        Assert.Equal([new GitChange('T', "x.cs", null)], NameStatusParser.Parse(Encoding.UTF8.GetBytes("T\0x.cs\0")));

        // One entry per path: old-side and new-side numbering stay separate.
        var file = Assert.Single(UnifiedDiffParser.Parse(CapturedTypeChangeDiff));
        Assert.Equal("x.cs", file.Path);
        Assert.Null(file.OldPath);
        Assert.Equal([1, 2, 3], file.AddedLines.Order());
        Assert.Equal([1], file.RemovedLines.Order());

        // Two sections for one path that disagree on where it came from cannot be merged.
        const string conflictingOrigins =
            "diff --git a/a.cs b/x.cs\nsimilarity index 90%\nrename from a.cs\nrename to x.cs\n" +
            "--- a/a.cs\n+++ b/x.cs\n@@ -1 +1 @@\n-p\n+q\n" +
            "diff --git a/b.cs b/x.cs\nsimilarity index 90%\nrename from b.cs\nrename to x.cs\n" +
            "--- a/b.cs\n+++ b/x.cs\n@@ -2 +2 @@\n-p\n+q\n";
        Assert.Throws<GitException>(() => UnifiedDiffParser.Parse(conflictingOrigins));
    }

    [Fact]
    public void BinaryDiffThrows()
    {
        const string diff =
            "diff --git a/logo.png b/logo.png\n" +
            "new file mode 100644\n" +
            "index 0000000..1111111\n" +
            "Binary files /dev/null and b/logo.png differ\n";

        var ex = Assert.Throws<GitException>(() => UnifiedDiffParser.Parse(diff));
        Assert.Contains("logo.png", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnparsableDiffThrows()
    {
        var inputs = new[]
        {
            // diff.noprefix output: no a/ b/ prefixes.
            "diff --git a.cs a.cs\nindex 1..2 100644\n--- a.cs\n+++ a.cs\n@@ -1 +1 @@\n-x\n+y\n",
            // diff.mnemonicPrefix output: i/ w/ prefixes.
            "diff --git i/a.cs w/a.cs\nindex 1..2 100644\n--- i/a.cs\n+++ w/a.cs\n@@ -1 +1 @@\n-x\n+y\n",
            // --- without +++.
            "diff --git a/a.cs b/a.cs\nindex 1..2 100644\n--- a/a.cs\n@@ -1 +1 @@\n-x\n+y\n",
            // Hunk shorter than its header says.
            "diff --git a/a.cs b/a.cs\nindex 1..2 100644\n--- a/a.cs\n+++ b/a.cs\n@@ -1,2 +1,2 @@\n-x\n+y\n",
            // Hunk longer than its header says.
            "diff --git a/a.cs b/a.cs\nindex 1..2 100644\n--- a/a.cs\n+++ b/a.cs\n@@ -1 +1 @@\n-x\n+y\n+z\n",
            // Malformed hunk header.
            "diff --git a/a.cs b/a.cs\nindex 1..2 100644\n--- a/a.cs\n+++ b/a.cs\n@@ -x +1 @@\n+y\n",
            // Unmerged path marker, unknown extended header, missing final newline, unterminated quote.
            "* Unmerged path a.cs\n",
            "diff --git a/a.cs b/a.cs\nGIT binary patch\nliteral 0\n",
            "diff --git a/a.cs b/a.cs\nindex 1..2 100644\n--- a/a.cs\n+++ b/a.cs\n@@ -1 +1 @@\n-x\n+y",
            "diff --git a/a.cs b/a.cs\nindex 1..2 100644\n--- \"a/a.cs\n+++ b/a.cs\n@@ -1 +1 @@\n-x\n+y\n",
        };

        foreach (var input in inputs)
        {
            Assert.Throws<GitException>(() => UnifiedDiffParser.Parse(input));
        }
    }

    [Fact]
    public void LinkParserReadsModesStrictly()
    {
        const string blob = "e69de29bb2d1d6434b8b29ae775ad8c2e48c5391";
        static byte[] Z(params string[] entries) => Encoding.UTF8.GetBytes(string.Concat(entries.Select(e => e + "\0")));
        static List<string> Modes(IReadOnlyDictionary<string, string> modes) =>
            modes.OrderBy(m => m.Key, StringComparer.Ordinal).Select(m => m.Key + "=" + m.Value).ToList();

        // ls-files -s -z: mode SP oid SP stage TAB path; ls-tree -r -z: mode SP type SP oid TAB path.
        var index = Z(
            $"100644 {blob} 0\tsrc/A.cs", $"120000 {blob} 0\tsrc/Legacy", $"120000 {blob} 2\tlink\twith tab",
            $"160000 {blob} 0\tlib/sub");
        var tree = Z($"100644 blob {blob}\tsrc/A.cs", $"120000 blob {blob}\tsrc/Legacy", $"160000 commit {blob}\tlib/sub");

        Assert.Equal(
            ["lib/sub=160000", "link\twith tab=120000", "src/Legacy=120000"],
            Modes(NameStatusParser.ParseLinkModes(index, indexFormat: true)));
        Assert.Equal(["lib/sub=160000", "src/Legacy=120000"], Modes(NameStatusParser.ParseLinkModes(tree, indexFormat: false)));
        Assert.Empty(NameStatusParser.ParseLinkModes([], indexFormat: true));

        string[] badIndex =
        [
            $"120000 {blob} 0 src/Legacy", $"12000 {blob} 0\tsrc/Legacy", $"120008 {blob} 0\tsrc/Legacy",
            $"120000 {blob} 4\tsrc/Legacy", $"120000 {blob.ToUpperInvariant()} 0\tsrc/Legacy", $"120000 {blob} 0\t",
            $"120000 blob {blob}\tsrc/Legacy", $"120000  {blob} 0\tsrc/Legacy",
        ];
        foreach (var entry in badIndex)
        {
            Assert.Throws<GitException>(() => NameStatusParser.ParseLinkModes(Z(entry), indexFormat: true));
        }

        Assert.Throws<GitException>(() => NameStatusParser.ParseLinkModes(Z($"120000 {blob} 0\tsrc/Legacy"), indexFormat: false));
        Assert.Throws<GitException>(() => NameStatusParser.ParseLinkModes(Z($"120000 link {blob}\tsrc/Legacy"), indexFormat: false));
        Assert.Throws<GitException>(
            () => NameStatusParser.ParseLinkModes(Encoding.UTF8.GetBytes($"120000 blob {blob}\tsrc/Legacy"), indexFormat: false));
    }
}
