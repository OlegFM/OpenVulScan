using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenVulScan;

/// <summary>
/// Glob matching on repo-relative paths. Anchored at the root; <c>**</c> as a whole segment matches
/// zero or more segments, <c>*</c> any characters except <c>/</c>, <c>?</c> one character except
/// <c>/</c>. Backslashes count as <c>/</c>; matching ignores case.
/// </summary>
internal static class PathGlob
{
    private static readonly ConcurrentDictionary<string, Regex> s_cache = new(StringComparer.Ordinal);

    public static bool IsMatch(string relativePath, string pattern)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        ArgumentNullException.ThrowIfNull(pattern);

        var path = relativePath.Replace('\\', '/');
        return s_cache.GetOrAdd(pattern, Compile).IsMatch(path);
    }

    private static Regex Compile(string pattern)
    {
        var normalized = pattern.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        var segments = normalized.Split('/');
        var sb = new StringBuilder("^");
        for (var i = 0; i < segments.Length; i++)
        {
            var last = i == segments.Length - 1;
            var segment = segments[i];
            if (segment == "**")
            {
                sb.Append(last ? ".*" : "(?:[^/]+/)*");
                continue;
            }

            foreach (var c in segment)
            {
                sb.Append(c switch
                {
                    '*' => "[^/]*",
                    '?' => "[^/]",
                    _ => Regex.Escape(c.ToString()),
                });
            }

            if (!last)
            {
                sb.Append('/');
            }
        }

        sb.Append('$');
        return new Regex(
            sb.ToString(),
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline,
            TimeSpan.FromSeconds(5));
    }
}
