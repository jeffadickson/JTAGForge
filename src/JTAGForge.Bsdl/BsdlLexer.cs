using System.Text;
using RailwayForge;

namespace JTAGForge.Bsdl;

internal enum BsdlTokenKind
{
    Identifier,
    Integer,
    String,
    Punct,
}

internal readonly record struct BsdlToken(BsdlTokenKind Kind, string Text, int Line, int Column);

/// <summary>Clean-room VHDL-subset tokenizer for BSDL with 1-based line/column tracking.</summary>
internal static class BsdlLexer
{
    private const string PunctChars = "():;,&.=<>'+-*/|[]";

    public static Result<IReadOnlyList<BsdlToken>, JtagError> Tokenize(string text)
    {
        var tokens = new List<BsdlToken>();
        int i = 0, line = 1, col = 1;

        void Advance()
        {
            if (text[i] == '\n') { line++; col = 1; } else { col++; }
            i++;
        }

        while (i < text.Length)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c)) { Advance(); continue; }

            if (c == '-' && i + 1 < text.Length && text[i + 1] == '-')
            {
                while (i < text.Length && text[i] != '\n') Advance();
                continue;
            }

            int tl = line, tc = col;
            if (c == '"')
            {
                var sb = new StringBuilder();
                Advance();
                bool closed = false;
                while (i < text.Length)
                {
                    if (text[i] == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"')
                        {
                            sb.Append('"');
                            Advance();
                            Advance();
                            continue;
                        }

                        Advance();
                        closed = true;
                        break;
                    }

                    if (text[i] == '\n')
                        break;
                    sb.Append(text[i]);
                    Advance();
                }

                if (!closed)
                    return new JtagError.BsdlParse(tl, tc, "Unterminated string literal.");
                tokens.Add(new BsdlToken(BsdlTokenKind.String, sb.ToString(), tl, tc));
                continue;
            }

            if (char.IsLetter(c) && c < 128 || c == '_')
            {
                int start = i;
                while (i < text.Length && (text[i] < 128 && char.IsLetterOrDigit(text[i]) || text[i] == '_')) Advance();
                tokens.Add(new BsdlToken(BsdlTokenKind.Identifier, text[start..i], tl, tc));
                continue;
            }

            if (c is >= '0' and <= '9')
            {
                int start = i;
                while (i < text.Length && text[i] is >= '0' and <= '9') Advance();
                tokens.Add(new BsdlToken(BsdlTokenKind.Integer, text[start..i], tl, tc));
                continue;
            }

            if (PunctChars.Contains(c))
            {
                if (c == ':' && i + 1 < text.Length && text[i + 1] == '=')
                {
                    Advance();
                    Advance();
                    tokens.Add(new BsdlToken(BsdlTokenKind.Punct, ":=", tl, tc));
                    continue;
                }

                Advance();
                tokens.Add(new BsdlToken(BsdlTokenKind.Punct, c.ToString(), tl, tc));
                continue;
            }

            return new JtagError.BsdlParse(tl, tc, $"Unexpected character '{c}'.");
        }

        return tokens;
    }
}
