using System.Globalization;
using System.Text;

namespace OpenVulScan;

/// <summary>
/// Brace expansion as bash does it: "{a,b}" groups (nested ones too) and "{x..y[..step]}" sequences of integers or
/// single letters. A "{" without a comma or a valid sequence stays literal (groups inside it still expand), as does
/// "${". The word is parsed once and the alternatives are counted before any is built, so the cost is linear in the
/// word (times at most <see cref="MaxAlternatives"/>).
/// </summary>
internal static class ShellBraces
{
    /// <summary>"{a,b}{c,d}..." multiplies; past this many alternatives a word is not expanded (callers fail closed).</summary>
    public const int MaxAlternatives = 64;

    // Deeper group nesting is not expanded either (the parser recurses per level).
    private const int MaxDepth = 32;

    private const long OverCap = MaxAlternatives + 1;

    private const int MaxSequenceLength = 64;

    /// <summary>
    /// The alternatives of a path word, every brace counting (quoting is unknown here, so quoted braces expand too:
    /// more paths, the safe side); a sequence of more than <see cref="MaxAlternatives"/> values becomes "*" (a glob
    /// that over-matches). Null past the cap.
    /// </summary>
    public static List<string>? Expand(string word) => Expand(word, active: null, largeSequenceAsGlob: true);

    /// <summary>
    /// The alternatives of <paramref name="word"/> in bash's order (the word itself when nothing expands); null past
    /// the cap. Where <paramref name="active"/> is given only the braces and commas it marks (the unquoted ones) count.
    /// A sequence of more than <see cref="MaxAlternatives"/> values is "*" or, without
    /// <paramref name="largeSequenceAsGlob"/>, past the cap.
    /// </summary>
    public static List<string>? Expand(string word, bool[]? active, bool largeSequenceAsGlob)
    {
        ArgumentNullException.ThrowIfNull(word);
        if (!word.Contains('{', StringComparison.Ordinal))
        {
            return [word];
        }

        var parser = new Parser(word, active, largeSequenceAsGlob);
        var root = parser.Parse(0, word.Length, depth: 0);
        if (root is null || root.Count > MaxAlternatives)
        {
            return null;
        }

        if (!root.Expands)
        {
            return [word];
        }

        var alternatives = new List<string>((int)root.Count);
        var builder = new StringBuilder(word.Length);
        for (var k = 0; k < root.Count; k++)
        {
            builder.Clear();
            root.Append(builder, k, word);
            alternatives.Add(builder.ToString());
        }

        return alternatives;
    }

    /// <summary>
    /// A leading "{" that opens no group and a trailing "}" that closes none ("{Remove-Item", "global.json}"): PowerShell
    /// script blocks and bash groups written without spaces. Only braces marked in <paramref name="active"/> count.
    /// </summary>
    public static (bool LeadingOpen, bool TrailingClose) BlockBraces(string word, bool[] active)
    {
        ArgumentNullException.ThrowIfNull(word);
        ArgumentNullException.ThrowIfNull(active);
        if (word.Length < 2)
        {
            return (false, false);
        }

        var leadingOpen = word[0] == '{' && active[0];
        var opened = 0;
        for (var i = 0; i < word.Length - 1; i++)
        {
            if (!active[i])
            {
                continue;
            }

            if (word[i] == '{')
            {
                opened++;
            }
            else if (word[i] == '}' && opened > 0 && --opened == 0)
            {
                leadingOpen = false; // the first "{" (if any) is closed here
            }
        }

        var trailingClose = word[^1] == '}' && active[^1] && opened == 0;
        leadingOpen &= !(opened == 1 && word[^1] == '}' && active[^1]);
        return (leadingOpen, trailingClose);
    }

    // For each active "{" the index of its "}", or -1 (also for every other character).
    private static int[] MatchBraces(string text, bool[]? active)
    {
        var closeOf = new int[text.Length];
        Array.Fill(closeOf, -1);
        var opens = new Stack<int>();
        for (var i = 0; i < text.Length; i++)
        {
            if (active is not null && !active[i])
            {
                continue;
            }

            if (text[i] == '{')
            {
                opens.Push(i);
            }
            else if (text[i] == '}' && opens.Count > 0)
            {
                closeOf[opens.Pop()] = i;
            }
        }

        return closeOf;
    }

    private static long Add(long a, long b) => Math.Min(a + b, OverCap);

    private static long Multiply(long a, long b) => Math.Min(a * b, OverCap); // both <= OverCap: no overflow

    private sealed class Parser(string word, bool[]? active, bool largeSequenceAsGlob)
    {
        private readonly int[] _closeOf = MatchBraces(word, active);

        // A text range [start, end) as a node; null when groups nest deeper than MaxDepth.
        public Node? Parse(int start, int end, int depth)
        {
            if (depth > MaxDepth)
            {
                return null;
            }

            var node = new Node();
            var literalStart = start;
            var i = start;
            while (i < end)
            {
                var close = _closeOf[i];
                if (close < 0 || (i > 0 && word[i - 1] == '$'))
                {
                    i++;
                    continue;
                }

                var commas = Commas(i, close);
                Item? item;
                if (commas.Count > 0)
                {
                    var parts = new List<Node>(commas.Count + 1);
                    var partStart = i + 1;
                    foreach (var comma in commas.Append(close))
                    {
                        if (Parse(partStart, comma, depth + 1) is not { } part)
                        {
                            return null;
                        }

                        parts.Add(part);
                        partStart = comma + 1;
                    }

                    item = new Group(parts);
                }
                else
                {
                    item = Sequence(i + 1, close);
                }

                if (item is null)
                {
                    i++; // a literal "{"; groups inside it may still expand
                    continue;
                }

                node.Add(new Literal(literalStart, i));
                node.Add(item);
                i = close + 1;
                literalStart = i;
            }

            node.Add(new Literal(literalStart, end));
            node.Finish();
            return node;
        }

        // Active commas between "{" and its "}" outside nested pairs ("${...}" included).
        private List<int> Commas(int open, int close)
        {
            var commas = new List<int>();
            for (var j = open + 1; j < close; j++)
            {
                if (_closeOf[j] >= 0)
                {
                    j = _closeOf[j];
                }
                else if (word[j] == ',' && (active is null || active[j]))
                {
                    commas.Add(j);
                }
            }

            return commas;
        }

        // "x..y" or "x..y..step" with integers, or with single ASCII letters; null when the text is neither.
        private Values? Sequence(int start, int end)
        {
            // The longest valid sequence is three 19-character numbers and two "..": anything longer is literal text,
            // and is not copied (a deep nest of literal braces would copy its body once per level).
            if (end - start > MaxSequenceLength)
            {
                return null;
            }

            var parts = word[start..end].Split("..");
            if (parts.Length is not (2 or 3))
            {
                return null;
            }

            var step = 1L;
            if (parts.Length == 3)
            {
                if (!TryParseInteger(parts[2], out var increment, out _))
                {
                    return null;
                }

                step = increment == 0 ? 1 : Math.Abs(increment);
            }

            if (parts[0].Length == 1 && parts[1].Length == 1 && char.IsAsciiLetter(parts[0][0]) && char.IsAsciiLetter(parts[1][0]))
            {
                return Letters(parts[0][0], parts[1][0], step);
            }

            var fromParsed = TryParseInteger(parts[0], out var from, out var fromTooLong);
            var toParsed = TryParseInteger(parts[1], out var to, out var toTooLong);
            if (!fromParsed || !toParsed)
            {
                return fromTooLong || toTooLong ? Large() : null;
            }

            var count = (Math.Abs(to - from) / step) + 1; // |to - from| < 2e18: no overflow
            if (count > MaxAlternatives)
            {
                return Large();
            }

            var width = HasLeadingZero(parts[0]) || HasLeadingZero(parts[1]) ? Math.Max(parts[0].Length, parts[1].Length) : 0;
            var values = new List<string>((int)count);
            var direction = to >= from ? 1 : -1;
            for (var k = 0L; k < count; k++)
            {
                values.Add(Format(from + (direction * k * step), width));
            }

            return new Values(values);
        }

        private Values Large() => largeSequenceAsGlob ? new Values(["*"]) : new Values(null);

        private static Values Letters(char from, char to, long step)
        {
            var values = new List<string>();
            var direction = to >= from ? 1 : -1;
            for (long c = from; direction > 0 ? c <= to : c >= to; c += direction * step)
            {
                values.Add(((char)c).ToString());
            }

            return new Values(values);
        }

        // An optional sign and 1-18 digits (more cannot be checked cheaply: tooLong).
        private static bool TryParseInteger(string text, out long value, out bool tooLong)
        {
            value = 0;
            var digits = text.Length > 0 && text[0] is '-' or '+' ? text.AsSpan(1) : text.AsSpan();
            tooLong = digits.Length > 18 && digits.IndexOfAnyExceptInRange('0', '9') < 0;
            return digits.Length is > 0 and <= 18
                && digits.IndexOfAnyExceptInRange('0', '9') < 0
                && long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
        }

        private static bool HasLeadingZero(string text)
        {
            var digits = text.TrimStart('-', '+');
            return digits.Length > 1 && digits[0] == '0';
        }

        // bash pads to the wider endpoint ("{01..3}" is 01 02 03), the sign included.
        private static string Format(long value, int width)
        {
            var digits = Math.Abs(value).ToString(CultureInfo.InvariantCulture);
            return value < 0 ? "-" + digits.PadLeft(Math.Max(width - 1, 0), '0') : digits.PadLeft(width, '0');
        }
    }

    private abstract class Item
    {
        public long Count { get; protected set; } = 1;

        public abstract void Append(StringBuilder builder, long index, string word);
    }

    private sealed class Literal(int start, int end) : Item
    {
        public bool IsEmpty => end <= start;

        public override void Append(StringBuilder builder, long index, string word) => builder.Append(word, start, end - start);
    }

    // The values of a sequence; null values: more than the cap.
    private sealed class Values : Item
    {
        private readonly List<string>? _values;

        public Values(List<string>? values)
        {
            _values = values;
            Count = values?.Count ?? OverCap;
        }

        public override void Append(StringBuilder builder, long index, string word) => builder.Append(_values![(int)index]);
    }

    private sealed class Group : Item
    {
        private readonly List<Node> _parts;

        public Group(List<Node> parts)
        {
            _parts = parts;
            Count = parts.Aggregate(0L, (sum, part) => Add(sum, part.Count));
        }

        public override void Append(StringBuilder builder, long index, string word)
        {
            foreach (var part in _parts)
            {
                if (index < part.Count)
                {
                    part.Append(builder, index, word);
                    return;
                }

                index -= part.Count;
            }
        }
    }

    // A sequence of items; the left-most one varies slowest, as in bash.
    private sealed class Node : Item
    {
        private readonly List<Item> _items = [];
        private long[] _stride = [];

        // Whether anything other than literal text is inside (a group or a sequence).
        public bool Expands { get; private set; }

        public void Add(Item item)
        {
            if (item is Literal { IsEmpty: true })
            {
                return;
            }

            Expands |= item is not Literal;
            _items.Add(item);
        }

        public void Finish()
        {
            Count = _items.Aggregate(1L, (product, item) => Multiply(product, item.Count));
            if (Count > MaxAlternatives)
            {
                return;
            }

            _stride = new long[_items.Count];
            var stride = 1L;
            for (var i = _items.Count - 1; i >= 0; i--)
            {
                _stride[i] = stride;
                stride *= _items[i].Count;
            }
        }

        public override void Append(StringBuilder builder, long index, string word)
        {
            for (var i = 0; i < _items.Count; i++)
            {
                _items[i].Append(builder, index / _stride[i] % _items[i].Count, word);
            }
        }
    }
}
