using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Titanium.Web.Proxy.Pac.Scripting;

internal enum TokKind
{
    End,
    Identifier,
    Number,
    String,
    Punctuator,
    Keyword,
}

internal readonly struct Token
{
    public Token(TokKind kind, string text, double number, int position)
    {
        Kind = kind;
        Text = text;
        Number = number;
        Position = position;
    }

    public TokKind Kind { get; }

    public string Text { get; }

    public double Number { get; }

    public int Position { get; }

    public override string ToString() => Kind == TokKind.String ? "\"" + Text + "\"" : Text;
}

/// <summary>
///     Tokenizer for the proxy auto-configuration script subset. Comments are skipped, strings support
///     the usual escapes, and every token is bounded by the script length so a malformed input cannot
///     spin.
/// </summary>
internal sealed class PacLexer
{
    private static readonly string[] Keywords =
    [
        "var", "let", "const", "function", "return", "if", "else", "while", "for", "true", "false", "null",
        "undefined", "new", "typeof", "break", "continue",
    ];

    private static readonly string[] Punctuators =
    [
        "===", "!==", "==", "!=", "<=", ">=", "&&", "||", "++", "--", "+=", "-=", "=", "<", ">", "+", "-", "*",
        "/", "%", "!", "(", ")", "{", "}", "[", "]", ";", ",", ".", "?", ":", "&", "|",
    ];

    private readonly string source;
    private int position;

    public PacLexer(string source)
    {
        this.source = source;
    }

    public List<Token> Tokenize()
    {
        var tokens = new List<Token>();
        while (true)
        {
            var token = Next();
            tokens.Add(token);
            if (token.Kind == TokKind.End) break;
        }

        return tokens;
    }

    private Token Next()
    {
        SkipTrivia();
        if (position >= source.Length) return new Token(TokKind.End, string.Empty, 0, position);

        var start = position;
        var c = source[position];

        if (char.IsDigit(c) || (c == '.' && position + 1 < source.Length && char.IsDigit(source[position + 1])))
            return ReadNumber(start);

        if (c is '"' or '\'') return ReadString(start, c);

        if (char.IsLetter(c) || c is '_' or '$') return ReadIdentifier(start);

        foreach (var punctuator in Punctuators)
        {
            if (string.CompareOrdinal(source, position, punctuator, 0, punctuator.Length) != 0) continue;
            position += punctuator.Length;
            return new Token(TokKind.Punctuator, punctuator, 0, start);
        }

        throw new PacScriptException($"Unexpected character '{c}' at offset {start}.");
    }

    private Token ReadNumber(int start)
    {
        if (source[position] == '0' && position + 1 < source.Length && source[position + 1] is 'x' or 'X')
        {
            position += 2;
            while (position < source.Length && Uri.IsHexDigit(source[position])) position++;
            var hex = source[(start + 2)..position];
            var value = long.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : 0;
            return new Token(TokKind.Number, source[start..position], value, start);
        }

        while (position < source.Length && (char.IsDigit(source[position]) || source[position] == '.')) position++;
        if (position < source.Length && source[position] is 'e' or 'E')
        {
            var save = position;
            position++;
            if (position < source.Length && source[position] is '+' or '-') position++;
            if (position < source.Length && char.IsDigit(source[position]))
            {
                while (position < source.Length && char.IsDigit(source[position])) position++;
            }
            else
            {
                position = save;
            }
        }

        return new Token(TokKind.Number, source[start..position],
            double.Parse(source.AsSpan(start, position - start), CultureInfo.InvariantCulture), start);
    }

    private Token ReadString(int start, char quote)
    {
        position++;
        var builder = new StringBuilder();
        while (position < source.Length)
        {
            var c = source[position++];
            if (c == quote) return new Token(TokKind.String, builder.ToString(), 0, start);

            if (c != '\\')
            {
                builder.Append(c);
                continue;
            }

            if (position >= source.Length) break;
            var escape = source[position++];
            switch (escape)
            {
                case 'n':
                    builder.Append('\n');
                    break;
                case 'r':
                    builder.Append('\r');
                    break;
                case 't':
                    builder.Append('\t');
                    break;
                case 'b':
                    builder.Append('\b');
                    break;
                case 'f':
                    builder.Append('\f');
                    break;
                case '0':
                    builder.Append('\0');
                    break;
                case 'u' when position + 4 <= source.Length &&
                              ushort.TryParse(source.AsSpan(position, 4), NumberStyles.HexNumber,
                                  CultureInfo.InvariantCulture, out var code):
                    builder.Append((char)code);
                    position += 4;
                    break;
                case 'x' when position + 2 <= source.Length &&
                              byte.TryParse(source.AsSpan(position, 2), NumberStyles.HexNumber,
                                  CultureInfo.InvariantCulture, out var small):
                    builder.Append((char)small);
                    position += 2;
                    break;
                default:
                    builder.Append(escape);
                    break;
            }
        }

        throw new PacScriptException($"Unterminated string literal at offset {start}.");
    }

    private Token ReadIdentifier(int start)
    {
        while (position < source.Length && (char.IsLetterOrDigit(source[position]) || source[position] is '_' or '$'))
            position++;

        var text = source[start..position];
        return Array.IndexOf(Keywords, text) >= 0
            ? new Token(TokKind.Keyword, text, 0, start)
            : new Token(TokKind.Identifier, text, 0, start);
    }

    private void SkipTrivia()
    {
        while (position < source.Length)
        {
            var c = source[position];
            if (char.IsWhiteSpace(c))
            {
                position++;
                continue;
            }

            if (c == '/' && position + 1 < source.Length)
            {
                if (source[position + 1] == '/')
                {
                    while (position < source.Length && source[position] != '\n') position++;
                    continue;
                }

                if (source[position + 1] == '*')
                {
                    var end = source.IndexOf("*/", position + 2, StringComparison.Ordinal);
                    if (end < 0)
                        throw new PacScriptException($"Unterminated block comment at offset {position}.");
                    position = end + 2;
                    continue;
                }
            }

            break;
        }
    }
}
