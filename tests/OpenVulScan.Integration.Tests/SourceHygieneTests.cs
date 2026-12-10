using Xunit;

namespace OpenVulScan.Tests;

/// <summary>
/// C# sources must not carry invisible characters that change how code reads (Trojan Source, CVE-2021-42574):
/// write them as escapes (<c>\u202E</c>) instead.
/// </summary>
public sealed class SourceHygieneTests
{
    [Fact]
    public void SourceFilesHaveNoBidiOrControlCharacters()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var hits = new List<string>();
        foreach (var directory in new[] { "src", "tests" })
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(root, directory), "*.cs", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(root, file);
                if (relative.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
                {
                    continue;
                }

                var lines = File.ReadAllLines(file);
                for (var i = 0; i < lines.Length; i++)
                {
                    if (lines[i].Any(IsSuspicious))
                    {
                        hits.Add($"{relative}:{i + 1}");
                    }
                }
            }
        }

        Assert.Empty(hits);
    }

    private static bool IsSuspicious(char c) =>
        (char.IsControl(c) && c is not ('\t' or '\r' or '\n'))
        || c is >= (char)0x202A and <= (char)0x202E or >= (char)0x2066 and <= (char)0x2069;
}
