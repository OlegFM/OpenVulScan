using System.Globalization;
using System.Text;

namespace OpenVulScan;

/// <summary>
/// Bidi override and isolate controls (U+202A to U+202E, U+2066 to U+2069): invisible characters that reorder text in
/// a terminal or an editor (Trojan Source, CVE-2021-42574). Output meant for people shows them as escapes.
/// </summary>
public static class BidiText
{
    public static bool IsControl(char c) => c is >= (char)0x202A and <= (char)0x202E or >= (char)0x2066 and <= (char)0x2069;

    /// <summary>
    /// The JSON text with every bidi control written as a <c>\uXXXX</c> escape. Outside strings JSON text is ASCII,
    /// so each such character sits inside a string, where the escape stands for the same character.
    /// </summary>
    public static string EscapeInJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (!json.Any(IsControl))
        {
            return json;
        }

        var builder = new StringBuilder(json.Length + 16);
        foreach (var c in json)
        {
            if (IsControl(c))
            {
                builder.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:X4}");
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }
}
