using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace OpenVulScan.Tests;

public class BaselineFormatTests
{
    [Fact]
    public void SerializeWritesV2HeaderOrdinalSortLfWithoutBomOrTimestamp()
    {
        var entries = new List<BaselineEntry>
        {
            new("V3001", "src/a.cs", 3, 1, "AAAAAAAA"),
            new("V3001", "src/B.cs", 4, 2, "BBBBBBBB"),
        };

        var text = BaselineFile.Serialize(entries);

        Assert.StartsWith("# OpenVulScan baseline v2\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain('\r', text);
        Assert.DoesNotContain("Generated", text, StringComparison.Ordinal);
        var rows = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).ToList();
        Assert.Equal("V3001\tsrc/B.cs\t4\t2\tBBBBBBBB", rows[0]);
        Assert.Equal("V3001\tsrc/a.cs\t3\t1\tAAAAAAAA", rows[1]);
    }

    [Fact]
    public void WriteProducesUtf8WithoutBom()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "b.tsv");
        try
        {
            BaselineFile.Write(path, [new BaselineEntry("V3001", "a.cs", 1, 1, "AAAAAAAA")]);
            var bytes = File.ReadAllBytes(path);
            Assert.Equal((byte)'#', bytes[0]);
            Assert.DoesNotContain((byte)'\r', bytes);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void ParseReadsV1AndRebaseAddsSolutionDirectory()
    {
        var legacy = "# OpenVulScan suppression baseline\n# Generated: 2026-01-01T00:00:00Z\n\n" +
            "V3001\tsrc/Test.cs\t5\t9\tABCD1234\n";

        var document = BaselineFile.Parse(legacy);
        var rebased = BaselineFile.RebaseV1(document.Entries, "app");

        Assert.Equal(1, document.Version);
        Assert.Equal("src/Test.cs", Assert.Single(document.Entries).FilePath);
        var entry = Assert.Single(rebased);
        Assert.Equal("app/src/Test.cs", entry.FilePath);
        Assert.Equal(5, entry.Line);
    }

    [Fact]
    public void ParseRejectsUnknownVersion()
    {
        Assert.Throws<FormatException>(() => BaselineFile.Parse("# OpenVulScan baseline v3\n"));
    }

    [Fact]
    public void ParseRejectsConflictMarkers()
    {
        foreach (var marker in new[] { "<<<<<<< HEAD", "=======", ">>>>>>> branch" })
        {
            var text = BaselineFile.HeaderV2 + "\n" + marker + "\nV3001\ta.cs\t1\t1\tAAAAAAAA\n";
            var ex = Assert.Throws<FormatException>(() => BaselineFile.Parse(text));
            Assert.Equal("baseline contains merge conflict markers", ex.Message);
        }
    }

    [Fact]
    public void ParseRejectsRootedAndParentPaths()
    {
        foreach (var path in new[] { "//host/share/a.cs", "\\\\host\\share\\a.cs", "C:/a.cs", "/abs/a.cs", "src/../../a.cs" })
        {
            var text = BaselineFile.HeaderV2 + "\nV3001\t" + path + "\t1\t1\tAAAAAAAA\n";
            var ex = Assert.Throws<FormatException>(() => BaselineFile.Parse(text));
            Assert.Contains("baseline row 2: path must be repo-relative", ex.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ParseStripsLeadingByteOrderMarkSoV2HeaderIsRecognised()
    {
        var text = new string((char)0xFEFF, 1) + BaselineFile.HeaderV2 + "\nV3001\tsrc/a.cs\t1\t1\tAAAAAAAA\n";

        var document = BaselineFile.Parse(text);

        Assert.Equal(2, document.Version);
        Assert.Single(document.Entries);
    }

    [Fact]
    public void BaselinePathExistsNeverProbesPathsOutsideTheBase()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(root);
        try
        {
            Assert.True(BaselineFile.BaselinePathExists(root, "../outside.cs"));
            Assert.True(BaselineFile.BaselinePathExists(root, "//host/share/a.cs"));
            Assert.False(BaselineFile.BaselinePathExists(root, "missing.cs"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ParseDropsRootedAndParentRowsInV1()
    {
        var legacy = "# OpenVulScan suppression baseline\n" +
            "V3001\tsrc/Good.cs\t5\t1\tAAAAAAAA\n" +
            "V3001\t../Shared/X.cs\t5\t1\tAAAAAAAA\n" +
            "V3001\tC:/x.cs\t5\t1\tAAAAAAAA\n" +
            "V3001\t//h/s/x.cs\t5\t1\tAAAAAAAA\n";

        var document = BaselineFile.Parse(legacy);

        Assert.Equal(1, document.Version);
        Assert.Equal("src/Good.cs", Assert.Single(document.Entries).FilePath);
    }

    [Fact]
    public void SerializeRejectsEntriesParseWouldReject()
    {
        foreach (var path in new[] { "//host/share/a.cs", "C:/a.cs", "/abs/a.cs", "src/../../a.cs", "" })
        {
            Assert.Throws<ArgumentException>(
                () => BaselineFile.Serialize([new BaselineEntry("V3001", path, 1, 1, "AAAAAAAA")]));
        }
    }

    [Fact]
    public void ParseNormalisesBackslashPaths()
    {
        var text = BaselineFile.HeaderV2 + "\nV3001\tsrc\\a.cs\t1\t1\tAAAAAAAA\n";

        var document = BaselineFile.Parse(text);

        Assert.Equal(2, document.Version);
        Assert.Equal("src/a.cs", Assert.Single(document.Entries).FilePath);
    }

    [Fact]
    public void RoundTripPreservesEntries()
    {
        var entries = new List<BaselineEntry>
        {
            new("V3001", "src/B.cs", 4, 2, "BBBBBBBB"),
            new("V3002", "src/a.cs", 3, 1, "AAAAAAAA"),
        };

        var document = BaselineFile.Parse(BaselineFile.Serialize(entries));

        Assert.Equal(2, document.Version);
        Assert.Equal(entries, document.Entries);
    }

    [Fact]
    public void FingerprintIgnoresLineEndingsAndBom()
    {
        var crlf = Encoding.UTF8.GetBytes("int x = 1;\r\nint y = 2;\r\n");
        var lf = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("int x = 1;\nint y = 2;\n")).ToArray();

        Assert.Equal(Fingerprint(crlf), Fingerprint(lf));
    }

    private static string Fingerprint(byte[] bytes)
    {
        var text = SourceText.From(bytes, bytes.Length, Encoding.UTF8);
        var tree = CSharpSyntaxTree.ParseText(text, path: "t.cs");
        var diagnostic = Diagnostic.Create(
            new DiagnosticDescriptor("V3001", "T", "T", "T", DiagnosticSeverity.Warning, true),
            tree.GetRoot().DescendantTokens().First().GetLocation());
        return BaselineFile.ComputeFingerprint(diagnostic);
    }
}
