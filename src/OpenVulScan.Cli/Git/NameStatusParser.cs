using System.Text;

namespace OpenVulScan;

/// <summary>Parses NUL-separated git output (<c>--name-status -z</c>, <c>ls-files -z</c>, <c>ls-tree -z</c>).</summary>
internal static class NameStatusParser
{
    private const string KnownStatuses = "ACDMRTU";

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

    private static char ParseStatus(string status)
    {
        var letter = status[0];
        var score = status.AsSpan(1);
        var valid = KnownStatuses.Contains(letter, StringComparison.Ordinal)
            && (letter is 'R' or 'C' ? !score.IsEmpty && !score.ContainsAnyExceptInRange('0', '9') : score.IsEmpty);

        return valid ? letter : throw new GitException($"Unknown name-status token '{status}'.");
    }
}
