namespace OpenVulScan;

/// <summary>The quoting rules of the shell scanner: single, double and ANSI-C (<c>$'...'</c>) quotes.</summary>
internal static partial class ShellTokenizer
{
    private sealed partial class Scanner
    {
        private void ReadSingleQuoted()
        {
            _inWord = true;
            var close = text.IndexOf('\'', Position + 1);
            var end = close < 0 ? text.Length : close;
            _word.Append(text, Position + 1, end - Position - 1);
            Position = Math.Min(end + 1, text.Length);
        }

        // $'...' (Position on the quote): bash decodes the backslash escapes, so the word is what the program receives
        // ($'\x2d\x2dno-verify' is --no-verify). Unknown escapes stay as they are.
        private void ReadAnsiCQuoted()
        {
            _inWord = true;
            Position++;
            while (Position < text.Length && text[Position] != '\'')
            {
                var c = text[Position++];
                if (c != '\\' || Position >= text.Length)
                {
                    _word.Append(c);
                    continue;
                }

                var escape = text[Position++];
                switch (escape)
                {
                    case 'x':
                        AppendCode(escape, radix: 16, maxDigits: 2);
                        break;
                    case 'u':
                        AppendCode(escape, radix: 16, maxDigits: 4);
                        break;
                    case 'U':
                        AppendCode(escape, radix: 16, maxDigits: 8);
                        break;
                    case >= '0' and <= '7':
                        Position--;
                        AppendCode(escape, radix: 8, maxDigits: 3);
                        break;
                    default:
                        AppendSimpleEscape(escape);
                        break;
                }
            }

            Position = Math.Min(Position + 1, text.Length);
        }

        // The digits of \xHH, \uHHHH, \UHHHHHHHH or the octal \NNN; without digits the escape stays literal.
        private void AppendCode(char escape, int radix, int maxDigits)
        {
            long value = 0;
            var digits = 0;
            for (; digits < maxDigits && Position < text.Length; digits++)
            {
                var c = text[Position];
                var digit = char.IsAsciiDigit(c) ? c - '0' : char.IsAsciiHexDigit(c) ? (c | 0x20) - 'a' + 10 : radix;
                if (digit >= radix)
                {
                    break;
                }

                value = (value * radix) + digit;
                Position++;
            }

            if (digits == 0)
            {
                _word.Append('\\').Append(escape);
            }
            else if (value <= 0x10FFFF && (value < 0xD800 || value > 0xDFFF))
            {
                _word.Append(char.ConvertFromUtf32((int)value));
            }
            else
            {
                _word.Append('�');
            }
        }

        private void AppendSimpleEscape(char escape)
        {
            char? decoded = escape switch
            {
                'n' => '\n',
                't' => '\t',
                'r' => '\r',
                'a' => '\a',
                'b' => '\b',
                'e' or 'E' => '\u001b',
                'f' => '\f',
                'v' => '\v',
                '\\' or '\'' or '"' or '?' => escape,
                _ => null,
            };

            if (decoded is { } value)
            {
                _word.Append(value);
            }
            else
            {
                _word.Append('\\').Append(escape);
            }
        }

        // Position is just after the opening quote; leaves it after the closing one.
        private void ReadDoubleQuoted()
        {
            while (Position < text.Length)
            {
                var c = text[Position];
                if (c == '"')
                {
                    Position++;
                    return;
                }

                if (c == '\\' && Peek(1) is '"' or '\\' or '$' or '`')
                {
                    _word.Append(text[Position + 1]);
                    Position += 2;
                }
                else if (c == '$' && Peek(1) == '(')
                {
                    ReadSubstitution();
                }
                else if (c == '`')
                {
                    ReadBackticks();
                }
                else
                {
                    _word.Append(c);
                    Position++;
                }
            }
        }
    }
}
