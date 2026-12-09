using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;

namespace OpenVulScan;

internal sealed record BaselineEntry(
    string RuleCode,
    string FilePath,
    int Line,
    int Column,
    string Fingerprint);

internal sealed record BaselineDocument(int Version, IReadOnlyList<BaselineEntry> Entries);

internal static class BaselineFile
{
    public const string HeaderV2 = "# OpenVulScan baseline v2";

    private const char ByteOrderMark = (char)0xFEFF;

    private const string VersionPrefix = "# OpenVulScan baseline v";

    public static BaselineDocument Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        // A decoded staged blob can still carry a BOM; without this a v2 header is misread as v1.
        if (text.Length > 0 && text[0] == ByteOrderMark)
        {
            text = text[1..];
        }

        var version = 1;
        var headerSeen = false;
        var entries = new List<BaselineEntry>();

        var rowNumber = 0;
        foreach (var rawLine in text.Split('\n'))
        {
            rowNumber++;
            var line = rawLine.TrimEnd('\r');
            if (line.StartsWith("<<<<<<<", StringComparison.Ordinal)
                || line.StartsWith("=======", StringComparison.Ordinal)
                || line.StartsWith(">>>>>>>", StringComparison.Ordinal))
            {
                throw new FormatException("baseline contains merge conflict markers");
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (line.StartsWith('#'))
            {
                if (!headerSeen && line.StartsWith(VersionPrefix, StringComparison.Ordinal))
                {
                    headerSeen = true;
                    var versionText = line[VersionPrefix.Length..].Trim();
                    if (!int.TryParse(versionText, NumberStyles.None, CultureInfo.InvariantCulture, out version)
                        || version < 1 || version > 2)
                    {
                        throw new FormatException($"unsupported baseline version '{versionText}'");
                    }
                }

                continue;
            }

            var entry = ParseRow(line);
            if (entry is not null)
            {
                if (!IsRepoRelative(entry.FilePath))
                {
                    if (version < 2)
                    {
                        // Legacy rows outside the repo never matched; drop them so they are never probed.
                        continue;
                    }

                    throw new FormatException($"baseline row {rowNumber}: path must be repo-relative");
                }

                entries.Add(entry);
            }
        }

        return new BaselineDocument(version, entries);
    }

    public static IReadOnlyList<BaselineEntry> RebaseV1(
        IReadOnlyList<BaselineEntry> entries,
        string solutionDirectoryRelativeToRepo)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(solutionDirectoryRelativeToRepo);

        var prefix = solutionDirectoryRelativeToRepo.Replace('\\', '/').Trim('/');
        if (prefix.Length == 0 || prefix == ".")
        {
            return entries;
        }

        return entries.Select(e => e with { FilePath = prefix + "/" + e.FilePath }).ToList();
    }

    public static string Serialize(IReadOnlyList<BaselineEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var bad = entries.FirstOrDefault(e => !IsRepoRelative(e.FilePath));
        if (bad is not null)
        {
            throw new ArgumentException($"baseline path must be repo-relative: {bad.FilePath}", nameof(entries));
        }

        var sb = new StringBuilder();
        sb.Append(HeaderV2).Append('\n');
        foreach (var e in entries
            .OrderBy(e => e.RuleCode, StringComparer.Ordinal)
            .ThenBy(e => e.FilePath, StringComparer.Ordinal)
            .ThenBy(e => e.Line)
            .ThenBy(e => e.Column)
            .ThenBy(e => e.Fingerprint, StringComparer.Ordinal))
        {
            sb.Append(CultureInfo.InvariantCulture, $"{e.RuleCode}\t{e.FilePath}\t{e.Line}\t{e.Column}\t{e.Fingerprint}\n");
        }

        return sb.ToString();
    }

    /// <summary>Reads a baseline and rebases a legacy (v1) file onto the repository root.</summary>
    public static IReadOnlyList<BaselineEntry> ReadRebased(string path, string solutionDirectory, string pathBase)
    {
        var document = Read(path);
        if (document.Version >= 2)
        {
            return document.Entries;
        }

        var relative = RepoPaths.ToRepoRelative(pathBase, solutionDirectory) ?? string.Empty;
        return RebaseV1(document.Entries, relative);
    }

    public static BaselineDocument Read(string path)
    {
        return File.Exists(path)
            ? Parse(File.ReadAllText(path))
            : new BaselineDocument(2, []);
    }

    public static void Write(string path, IReadOnlyList<BaselineEntry> entries)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(path, Serialize(entries), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public static string ComputeFingerprint(Diagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        if (!diagnostic.Location.IsInSource)
        {
            return string.Empty;
        }

        var lineSpan = diagnostic.Location.GetLineSpan();
        var sourceText = diagnostic.Location.SourceTree?.GetText();
        if (sourceText is null)
        {
            return string.Empty;
        }

        var line = lineSpan.StartLinePosition.Line;
        if (line < 0 || line >= sourceText.Lines.Count)
        {
            return string.Empty;
        }

        var lineContent = sourceText.Lines[line].ToString();
        var normalized = Regex.Replace(lineContent, "\\s+", " ").Trim();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash)[..8];
    }

    /// <summary>True for a relative path without drive letter, root, UNC prefix or <c>..</c> segment.</summary>
    public static bool IsRepoRelative(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        var normalised = path.Replace('\\', '/');
        return normalised.Length > 0
            && normalised[0] != '/'
            && !(normalised.Length >= 2 && normalised[1] == ':')
            && !Path.IsPathRooted(normalised)
            && !normalised.Split('/').Contains("..");
    }

    /// <summary>
    /// True when the path is gone. A path that escapes the base is never probed (UNC paths would open an
    /// SMB connection) and counts as existing, so it can never become an orphan match.
    /// </summary>
    public static bool BaselinePathExists(string pathBase, string repoRelativePath)
    {
        var full = RepoPaths.ToFullPath(pathBase, repoRelativePath);
        return RepoPaths.ToRepoRelative(pathBase, full) is null || File.Exists(full);
    }

    internal static BaselineEntry? ParseRow(string line)
    {
        var parts = line.Split('\t');
        if (parts.Length < 4
            || !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var lineNum)
            || !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var columnNum))
        {
            return null;
        }

        var fingerprint = parts.Length > 4 ? parts[4] : string.Empty;
        return new BaselineEntry(parts[0], parts[1].Replace('\\', '/'), lineNum, columnNum, fingerprint);
    }
}
