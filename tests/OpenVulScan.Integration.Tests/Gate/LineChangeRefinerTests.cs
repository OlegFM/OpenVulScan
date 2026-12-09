using Xunit;

namespace OpenVulScan.Tests;

public sealed class LineChangeRefinerTests
{
    private static readonly IReadOnlySet<int> s_none = new HashSet<int>();

    private static string Lines(params string[] lines) => string.Join('\n', lines) + "\n";

    [Fact]
    public void ReindentOnlyStaysUnchanged()
    {
        var old = "    int a;\n\tint b;  \r\nint c;\n";
        var reindented = "int a;\n  int b;\n        int c;\n";

        var refined = LineChangeRefiner.Refine(old, reindented, s_none, s_none);

        Assert.NotNull(refined);
        Assert.Empty(refined.Value.Added);
        Assert.Empty(refined.Value.Removed);

        var edited = LineChangeRefiner.Refine(Lines("a", "b", "c"), Lines("  a", "x", "c"), new HashSet<int> { 2 }, new HashSet<int> { 2 });
        Assert.NotNull(edited);
        Assert.Equal([2], edited.Value.Added);
        Assert.Equal([2], edited.Value.Removed);
    }

    [Fact]
    public void IntraLineWhitespaceChangeIsMarked()
    {
        // git -w pairs old 2 with new 1 and old 3 with new 2; "a  b" and "a b" differ inside the line.
        var refined = LineChangeRefiner.Refine(Lines("r", "a  b", "c"), Lines("a b", "c"), s_none, new HashSet<int> { 1 });

        Assert.NotNull(refined);
        Assert.Equal([1], refined.Value.Added.Order());
        Assert.Equal([1, 2], refined.Value.Removed.Order());
    }

    [Fact]
    public void DisagreeingUnchangedLineCountsAreNotTrusted()
    {
        Assert.Null(LineChangeRefiner.Refine(Lines("a", "b"), Lines("a"), s_none, s_none));
        Assert.Null(LineChangeRefiner.Refine(Lines("a"), Lines("a"), new HashSet<int> { 5 }, new HashSet<int> { 5 }));
    }

    [Fact]
    public void LoneCarriageReturnIsNotTrusted()
    {
        Assert.Null(LineChangeRefiner.Refine("a\rb\n", "a\rb\n", s_none, s_none));
        Assert.Null(LineChangeRefiner.Refine("a\n", "a\n\r", s_none, new HashSet<int>()));
        Assert.NotNull(LineChangeRefiner.Refine("a\r\nb\r\n", "a\r\nb\r\n", s_none, s_none));
    }
}
