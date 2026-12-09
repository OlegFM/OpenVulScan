using System.Text;

namespace OpenVulScan;

/// <summary>Parses NUL-separated git output (<c>--name-status -z</c>, <c>ls-files -z</c>, <c>ls-tree -z</c>).</summary>
internal static class NameStatusParser
{
    private const string KnownStatuses = "ACDMRTU";

    public const string SymlinkMode = "120000";

    public const string GitlinkMode = "160000";

    private static readonly UTF8Encoding s_strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Parses <c>git diff --name-status -z</c>: a status token (<c>R</c>/<c>C</c> followed by a similarity score,
    /// any other known letter alone) followed by one path, or two (old, new) for <c>R</c>/<c>C</c>.
    /// Anything else throws <see cref="GitException"/>.
    /// </summary>
    public static IReadOnlyList<GitChange> Parse(byte[] zOutput)
    {
        var tokens = SplitZ(zOutput);
        var changes = new List<GitChange>();

        for (var i = 0; i < tokens.Count;)
        {
            var status = tokens[i++];
            var letter = ParseStatus(status);

            if (letter is 'R' or 'C')
            {
                if (i + 2 > tokens.Count)
                {
                    throw new GitException($"Truncated name-status entry '{status}'.");
                }

                var oldPath = tokens[i++];
                var newPath = tokens[i++];
                changes.Add(new GitChange(letter, newPath, oldPath));
            }
            else
            {
                if (i + 1 > tokens.Count)
                {
                    throw new GitException($"Truncated name-status entry '{status}'.");
                }

                changes.Add(new GitChange(letter, tokens[i++], null));
            }
        }

        return changes;
    }

    /// <summary>
    /// Splits NUL-terminated output into UTF-8 strings. Every entry must be non-empty and terminated by NUL;
    /// invalid UTF-8 throws <see cref="GitException"/>.
    /// </summary>
    public static IReadOnlyList<string> SplitZ(byte[] zOutput)
    {
        ArgumentNullException.ThrowIfNull(zOutput);

        var entries = new List<string>();
        var start = 0;
        for (var i = 0; i < zOutput.Length; i++)
        {
            if (zOutput[i] != 0)
            {
                continue;
            }

            if (i == start)
            {
                throw new GitException("Empty entry in NUL-separated git output.");
            }

            entries.Add(DecodeStrict(zOutput.AsSpan(start, i - start)));
            start = i + 1;
        }

        if (start != zOutput.Length)
        {
            throw new GitException("NUL-separated git output does not end with NUL.");
        }

        return entries;
    }

    /// <summary>
    /// Paths whose mode is 120000 (a symbolic link) or 160000 (a gitlink), mapped to that mode, in
    /// <c>ls-files -s -z</c> output (<paramref name="indexFormat"/>: <c>mode SP oid SP stage TAB path</c>) or
    /// <c>ls-tree -r -z</c> output (<c>mode SP type SP oid TAB path</c>). Any entry of another shape throws
    /// <see cref="GitException"/>.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ParseLinkModes(byte[] zOutput, bool indexFormat)
    {
        var modes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in SplitZ(zOutput))
        {
            var tab = entry.IndexOf('\t', StringComparison.Ordinal);
            var fields = tab > 0 ? entry[..tab].Split(' ') : [];
            var valid = tab < entry.Length - 1
                && fields.Length == 3
                && fields[0].Length == 6
                && fields[0].All(c => c is >= '0' and <= '7')
                && (indexFormat
                    ? IsObjectId(fields[1]) && fields[2] is "0" or "1" or "2" or "3"
                    : fields[1] is "blob" or "tree" or "commit" && IsObjectId(fields[2]));
            if (!valid)
            {
                throw new GitException(indexFormat ? "Unexpected git ls-files -s entry." : "Unexpected git ls-tree entry.");
            }

            if (fields[0] is SymlinkMode or GitlinkMode)
            {
                modes[entry[(tab + 1)..]] = fields[0];
            }
        }

        return modes;
    }

    internal static string DecodeStrict(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return s_strictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw new GitException("git printed a path that is not valid UTF-8.", ex);
        }
    }

    private static bool IsObjectId(string value) =>
        value.Length is 40 or 64 && value.All(char.IsAsciiHexDigitLower);

    private static char ParseStatus(string status)
    {
        var letter = status[0];
        var score = status.AsSpan(1);
        var valid = KnownStatuses.Contains(letter, StringComparison.Ordinal)
            && (letter is 'R' or 'C' ? !score.IsEmpty && !score.ContainsAnyExceptInRange('0', '9') : score.IsEmpty);

        return valid ? letter : throw new GitException($"Unknown name-status token '{status}'.");
    }
}
