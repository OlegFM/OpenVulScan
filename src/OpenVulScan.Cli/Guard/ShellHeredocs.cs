using System.Text;

namespace OpenVulScan;

/// <summary>
/// Heredocs of the shell scanner: the delimiter is read where <c>&lt;&lt;</c> stands, the body at the next line. A body
/// is data unless a shell reads it (then it is scanned as a command line) or its delimiter is unquoted (then only its
/// substitutions run).
/// </summary>
internal static partial class ShellTokenizer
{
    private sealed partial class Scanner
    {
        // "<<WORD", "<<'WORD'", "<<\"WORD\"", "<<-WORD": remember the delimiter; the body starts at the next line.
        private void ReadHeredocStart()
        {
            FlushWord();
            Position += 2;
            var stripTabs = Peek(0) == '-';
            Position += stripTabs ? 1 : 0;
            while (Peek(0) is ' ' or '\t')
            {
                Position++;
            }

            var delimiter = new StringBuilder();
            var quoted = false;
            while (Position < text.Length && !s_wordEnd.Contains(text[Position]))
            {
                if (text[Position] is '\'' or '"')
                {
                    quoted = true;
                    var quote = text[Position++];
                    while (Position < text.Length && text[Position] != quote)
                    {
                        delimiter.Append(text[Position++]);
                    }
                }
                else if (text[Position] != '\\')
                {
                    delimiter.Append(text[Position]);
                }
                else
                {
                    quoted = true;
                }

                Position++;
            }

            // Whether a shell reads the body is known once the pipeline has ended (EmitCommand fills _readerPipelines).
            _heredocs.Add(new Heredoc(delimiter.ToString(), stripTabs, Expands: !quoted, _pipelineId));
            _heredocsInPipeline++;
        }

        // The body is data, except where a shell runs it or the delimiter is unquoted (then only its substitutions run).
        private void SkipHeredocBodies()
        {
            foreach (var heredoc in _heredocs)
            {
                GuardDeadline.Check();
                var body = new StringBuilder();
                while (Position < text.Length)
                {
                    var lineEnd = text.IndexOf('\n', Position);
                    var line = lineEnd < 0 ? text[Position..] : text[Position..lineEnd];
                    Position = lineEnd < 0 ? text.Length : lineEnd + 1;
                    line = line.TrimEnd('\r');
                    if ((heredoc.StripTabs ? line.TrimStart('\t') : line) == heredoc.Delimiter)
                    {
                        break;
                    }

                    body.Append(line).Append('\n');
                }

                var nested = Nested(body.ToString());
                if (_readerPipelines.Contains(heredoc.Pipeline))
                {
                    nested.ScanCommands(untilCloseParen: false);
                }
                else if (heredoc.Expands)
                {
                    nested.ScanSubstitutions();
                }
            }

            _heredocs.Clear();
        }

        // Only $(...) and backticks of text that is otherwise data.
        private void ScanSubstitutions()
        {
            CheckDepth();
            while (Position < text.Length)
            {
                if (text[Position] == '\\')
                {
                    Position += 2;
                }
                else if (text[Position] == '$' && Peek(1) == '(')
                {
                    ReadSubstitution();
                }
                else if (text[Position] == '`')
                {
                    ReadBackticks();
                }
                else
                {
                    Position++;
                }
            }
        }

        private readonly record struct Heredoc(string Delimiter, bool StripTabs, bool Expands, int Pipeline);
    }
}
