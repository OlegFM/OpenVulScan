using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenVulScan;

/// <summary>
/// Parses <c>git diff</c> unified output into per-file added/removed line numbers. Hunk bodies are consumed by
/// the counts in their headers, so content lines that look like headers are never misread. Anything git is
/// not expected to print throws <see cref="GitException"/> (fail closed).
/// </summary>
internal static partial class UnifiedDiffParser
{
    private const string DiffHeader = "diff --git ";
    private const string DevNull = "/dev/null";

    private static readonly string[] s_extendedHeaders =
    [
        "old mode ", "new mode ", "deleted file mode ", "new file mode ", "copy from ", "copy to ",
        "rename from ", "rename to ", "similarity index ", "dissimilarity index ", "index ",
    ];

    /// <summary>
    /// Returns one entry per path that has a section with <c>---</c>/<c>+++</c> headers (pure renames, mode
    /// changes and empty new files have none and yield no entry). Sections for the same path are merged.
    /// </summary>
    public static IReadOnlyList<GitFileLineChanges> Parse(string diff)
    {
        ArgumentNullException.ThrowIfNull(diff);

        var result = new List<GitFileLineChanges>();
        if (diff.Length == 0)
        {
            return result;
        }

        if (diff[^1] != '\n')
        {
            throw new GitException("Unified diff does not end with a newline.");
        }

        var lines = diff[..^1].Split('\n');
        var i = 0;
        while (i < lines.Length)
        {
            if (!lines[i].StartsWith(DiffHeader, StringComparison.Ordinal))
            {
                throw Unexpected(lines[i]);
            }

            i++;
            while (i < lines.Length && IsExtendedHeader(lines[i]))
            {
                i++;
            }

            if (i == lines.Length || lines[i].StartsWith(DiffHeader, StringComparison.Ordinal))
            {
                continue;
            }

            if (lines[i].StartsWith("Binary files ", StringComparison.Ordinal))
            {
                throw new GitException($"Binary diff cannot be parsed into lines: {lines[i]}");
            }

            if (!lines[i].StartsWith("--- ", StringComparison.Ordinal)
                || i + 1 == lines.Length
                || !lines[i + 1].StartsWith("+++ ", StringComparison.Ordinal))
            {
                throw Unexpected(lines[i]);
            }

            var oldPath = ParseHeaderPath(lines[i], "a/");
            var newPath = ParseHeaderPath(lines[i + 1], "b/");
            if (oldPath is null && newPath is null)
            {
                throw Unexpected(lines[i]);
            }

            i += 2;
            var added = new HashSet<int>();
            var removed = new HashSet<int>();
            while (i < lines.Length && lines[i].StartsWith("@@ ", StringComparison.Ordinal))
            {
                i = ParseHunk(lines, i, added, removed);
            }

            if (i < lines.Length && !lines[i].StartsWith(DiffHeader, StringComparison.Ordinal))
            {
                throw Unexpected(lines[i]);
            }

            var renamed = oldPath is not null && newPath is not null && oldPath != newPath;
            Add(result, new GitFileLineChanges(newPath ?? oldPath!, renamed ? oldPath : null, added, removed));
        }

        return result;
    }

    /// <summary>
    /// Appends <paramref name="section"/>, or merges it into the entry for the same path: a type change
    /// (<c>T</c>) prints a delete section and an add section for one path.
    /// </summary>
    private static void Add(List<GitFileLineChanges> result, GitFileLineChanges section)
    {
        var index = result.FindIndex(f => f.Path == section.Path);
        if (index < 0)
        {
            result.Add(section);
            return;
        }

        var existing = result[index];
        if (existing.OldPath is not null && section.OldPath is not null && existing.OldPath != section.OldPath)
        {
            throw new GitException(
                $"Unified diff has sections for '{section.Path}' from both '{existing.OldPath}' and '{section.OldPath}'.");
        }

        result[index] = new GitFileLineChanges(
            existing.Path,
            existing.OldPath ?? section.OldPath,
            existing.AddedLines.Union(section.AddedLines).ToHashSet(),
            existing.RemovedLines.Union(section.RemovedLines).ToHashSet());
    }

    [GeneratedRegex(@"^@@ -([0-9]+)(?:,([0-9]+))? \+([0-9]+)(?:,([0-9]+))? @@", RegexOptions.CultureInvariant)]
    private static partial Regex HunkHeader();

    /// <summary>Consumes the hunk starting at <paramref name="start"/> and returns the index after it.</summary>
    private static int ParseHunk(string[] lines, int start, HashSet<int> added, HashSet<int> removed)
    {
        var match = HunkHeader().Match(lines[start]);
        if (!match.Success)
        {
            throw Unexpected(lines[start]);
        }

        var oldLine = ParseNumber(match.Groups[1], lines[start]);
        var oldRemaining = match.Groups[2].Success ? ParseNumber(match.Groups[2], lines[start]) : 1;
        var newLine = ParseNumber(match.Groups[3], lines[start]);
        var newRemaining = match.Groups[4].Success ? ParseNumber(match.Groups[4], lines[start]) : 1;
        if ((oldRemaining > 0 && oldLine == 0) || (newRemaining > 0 && newLine == 0))
        {
            throw Unexpected(lines[start]);
        }

        var i = start + 1;
        while (oldRemaining > 0 || newRemaining > 0)
        {
            if (i == lines.Length)
            {
                throw new GitException($"Unified diff ends inside the hunk '{lines[start]}'.");
            }

            var line = lines[i++];
            var kind = line.Length == 0 ? '\0' : line[0];
            switch (kind)
            {
                case '-' when oldRemaining > 0:
                    removed.Add(oldLine++);
                    oldRemaining--;
                    break;
                case '+' when newRemaining > 0:
                    added.Add(newLine++);
                    newRemaining--;
                    break;
                case ' ' when oldRemaining > 0 && newRemaining > 0:
                    oldLine++;
                    newLine++;
                    oldRemaining--;
                    newRemaining--;
                    break;
                case '\\':
                    break;
                default:
                    throw new GitException($"Line '{line}' does not fit the hunk '{lines[start]}'.");
            }
        }

        // "\ No newline at end of file" after the last line of the hunk.
        while (i < lines.Length && lines[i].StartsWith('\\'))
        {
            i++;
        }

        return i;
    }

    private static int ParseNumber(Group group, string header) =>
        int.TryParse(group.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw Unexpected(header);

    private static bool IsExtendedHeader(string line)
    {
        foreach (var prefix in s_extendedHeaders)
        {
            if (line.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Path of a <c>---</c>/<c>+++</c> header line without its prefix, or null for <c>/dev/null</c>.
    /// git appends one TAB when the name contains a space and C-quotes names with special characters.
    /// </summary>
    private static string? ParseHeaderPath(string line, string prefix)
    {
        var raw = line[4..];
        if (raw.EndsWith('\t'))
        {
            raw = raw[..^1];
        }

        if (raw == DevNull)
        {
            return null;
        }

        if (raw.StartsWith('"'))
        {
            raw = Unquote(raw, line);
        }

        if (raw.Length <= prefix.Length || !raw.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw Unexpected(line);
        }

        return raw[prefix.Length..];
    }

    /// <summary>Reverses git's C-style quoting: <c>\a \b \t \n \v \f \r \" \\</c> and octal <c>\NNN</c> bytes.</summary>
    private static string Unquote(string quoted, string line)
    {
        if (quoted.Length < 2 || quoted[^1] != '"')
        {
            throw Unexpected(line);
        }

        var body = quoted[1..^1];
        var bytes = new List<byte>(body.Length);
        var runStart = 0;
        for (var k = 0; k < body.Length; k++)
        {
            if (body[k] == '"')
            {
                throw Unexpected(line);
            }

            if (body[k] != '\\')
            {
                continue;
            }

            bytes.AddRange(Encoding.UTF8.GetBytes(body[runStart..k]));
            if (++k == body.Length)
            {
                throw Unexpected(line);
            }

            switch (body[k])
            {
                case 'a': bytes.Add(0x07); break;
                case 'b': bytes.Add(0x08); break;
                case 't': bytes.Add(0x09); break;
                case 'n': bytes.Add(0x0A); break;
                case 'v': bytes.Add(0x0B); break;
                case 'f': bytes.Add(0x0C); break;
                case 'r': bytes.Add(0x0D); break;
                case '"': bytes.Add((byte)'"'); break;
                case '\\': bytes.Add((byte)'\\'); break;
                case >= '0' and <= '3'
                    when k + 2 < body.Length && IsOctal(body[k + 1]) && IsOctal(body[k + 2]):
                    bytes.Add((byte)(((body[k] - '0') << 6) | ((body[k + 1] - '0') << 3) | (body[k + 2] - '0')));
                    k += 2;
                    break;
                default:
                    throw Unexpected(line);
            }

            runStart = k + 1;
        }

        bytes.AddRange(Encoding.UTF8.GetBytes(body[runStart..]));
        return NameStatusParser.DecodeStrict(bytes.ToArray());
    }

    private static bool IsOctal(char c) => c is >= '0' and <= '7';

    private static GitException Unexpected(string line) =>
        new($"Unexpected line in git diff output: '{line}'.");
}
