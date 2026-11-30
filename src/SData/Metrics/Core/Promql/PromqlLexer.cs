using System.Buffers;
using System.Text;

namespace SData.Metrics.Promql;

/// <summary>
/// PromQL 词法单元.
/// </summary>
public enum PromqlTokenKind
{
    /// <summary>标识符/关键字（metric 名、函数名、by/without/offset）.</summary>
    Ident,

    /// <summary>数字字面量.</summary>
    Number,

    /// <summary>带引号字符串.</summary>
    String,

    /// <summary>{</summary>
    LBrace,

    /// <summary>}</summary>
    RBrace,

    /// <summary>(</summary>
    LParen,

    /// <summary>)</summary>
    RParen,

    /// <summary>[</summary>
    LBracket,

    /// <summary>]</summary>
    RBracket,

    /// <summary>,</summary>
    Comma,

    /// <summary>=</summary>
    Eq,

    /// <summary>!=</summary>
    Neq,

    /// <summary>=~</summary>
    RegexMatch,

    /// <summary>!~</summary>
    RegexNotMatch,

    /// <summary>输入结束.</summary>
    Eof,
}

/// <summary>
/// PromQL 词素.
/// </summary>
public readonly record struct PromqlToken(PromqlTokenKind Kind, string Text, int Position);

/// <summary>
/// PromQL 子集词法分析（标识符/数字/字符串/符号；非法字符中文报错）.
/// </summary>
public static class PromqlLexer
{
    /// <summary>
    /// 分词.
    /// </summary>
    /// <param name="input">表达式.</param>
    /// <returns>token 序列（末尾含 Eof）.</returns>
    public static List<PromqlToken> Tokenize(string input)
    {
        var tokens = new List<PromqlToken>();
        var i = 0;
        while (i < input.Length)
        {
            var c = input[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            // 标识符：PromQL metric 名与函数名（含 :）
            if (char.IsLetter(c) || c == '_' || c == ':')
            {
                var start = i;
                while (i < input.Length && (char.IsLetterOrDigit(input[i]) || input[i] == '_' || input[i] == ':'))
                {
                    i++;
                }

                tokens.Add(new PromqlToken(PromqlTokenKind.Ident, input[start..i], start));
                continue;
            }

            // 数字（含科学计数法与 .5 形态）
            if (char.IsDigit(c) || (c == '.' && i + 1 < input.Length && char.IsDigit(input[i + 1])))
            {
                var start = i;
                while (i < input.Length && (char.IsDigit(input[i]) || input[i] == '.'))
                {
                    i++;
                }

                if (i < input.Length && (input[i] is 'e' or 'E'))
                {
                    var mark = i;
                    i++;
                    if (i < input.Length && input[i] is '+' or '-')
                    {
                        i++;
                    }

                    if (i >= input.Length || !char.IsDigit(input[i]))
                    {
                        i = mark;
                    }
                    else
                    {
                        while (i < input.Length && char.IsDigit(input[i]))
                        {
                            i++;
                        }
                    }
                }

                tokens.Add(new PromqlToken(PromqlTokenKind.Number, input[start..i], start));
                continue;
            }

            if (c is '"' or '\'' or '`')
            {
                var start = i;
                var value = ReadString(input, ref i);
                tokens.Add(new PromqlToken(PromqlTokenKind.String, value, start));
                continue;
            }

            switch (c)
            {
                case '{':
                    tokens.Add(new PromqlToken(PromqlTokenKind.LBrace, "{", i));
                    i++;
                    break;
                case '}':
                    tokens.Add(new PromqlToken(PromqlTokenKind.RBrace, "}", i));
                    i++;
                    break;
                case '(':
                    tokens.Add(new PromqlToken(PromqlTokenKind.LParen, "(", i));
                    i++;
                    break;
                case ')':
                    tokens.Add(new PromqlToken(PromqlTokenKind.RParen, ")", i));
                    i++;
                    break;
                case '[':
                    tokens.Add(new PromqlToken(PromqlTokenKind.LBracket, "[", i));
                    i++;
                    break;
                case ']':
                    tokens.Add(new PromqlToken(PromqlTokenKind.RBracket, "]", i));
                    i++;
                    break;
                case ',':
                    tokens.Add(new PromqlToken(PromqlTokenKind.Comma, ",", i));
                    i++;
                    break;
                case '=' when i + 1 < input.Length && input[i + 1] == '~':
                    tokens.Add(new PromqlToken(PromqlTokenKind.RegexMatch, "=~", i));
                    i += 2;
                    break;
                case '!' when i + 1 < input.Length && input[i + 1] == '~':
                    tokens.Add(new PromqlToken(PromqlTokenKind.RegexNotMatch, "!~", i));
                    i += 2;
                    break;
                case '!' when i + 1 < input.Length && input[i + 1] == '=':
                    tokens.Add(new PromqlToken(PromqlTokenKind.Neq, "!=", i));
                    i += 2;
                    break;
                case '=':
                    tokens.Add(new PromqlToken(PromqlTokenKind.Eq, "=", i));
                    i++;
                    break;
                default:
                    throw new PromqlParseException(i, $"非法字符 \"{c}\"");
            }
        }

        tokens.Add(new PromqlToken(PromqlTokenKind.Eof, string.Empty, input.Length));
        return tokens;
    }

    private static string ReadString(string input, ref int i)
    {
        var start = i;
        var quote = input[i++];
        if (quote == '`')
        {
            var end = input.IndexOf(quote, i);
            if (end < 0)
            {
                throw new PromqlParseException(start, "字符串未闭合");
            }

            i = end + 1;
            return input[(start + 1)..end];
        }

        StringBuilder? decoded = null;
        while (true)
        {
            var offset = input.AsSpan(i).IndexOfAny(quote, '\\', '\n');
            if (offset < 0)
            {
                throw new PromqlParseException(start, "字符串未闭合");
            }

            var end = i + offset;
            if (input[end] == quote)
            {
                var value = decoded is null ? input[i..end] : decoded.Append(input, i, offset).ToString();
                i = end + 1;
                return value;
            }

            if (input[end] == '\n')
            {
                throw new PromqlParseException(end, "字符串未闭合");
            }

            decoded ??= new StringBuilder();
            decoded.Append(input, i, offset);
            i = end;
            AppendEscape(input, quote, decoded, ref i);
        }
    }

    private static void AppendEscape(string input, char quote, StringBuilder decoded, ref int i)
    {
        var start = i++;
        if (i == input.Length)
        {
            throw new PromqlParseException(start, "字符串转义不完整");
        }

        var kind = input[i];
        if (IsByteEscape(kind))
        {
            AppendUtf8Escape(input, decoded, start, ref i);
            return;
        }

        i++;
        if (kind is 'u' or 'U')
        {
            var scalar = ReadEscapeNumber(input, kind == 'u' ? 4 : 8, 16, start, ref i);
            if (scalar > 0x10FFFF || !Rune.TryCreate((int)scalar, out var rune))
            {
                throw new PromqlParseException(start, "Unicode 转义不是有效码点");
            }

            AppendRune(decoded, rune);
            return;
        }

        decoded.Append(kind switch
        {
            'a' => '\a',
            'b' => '\b',
            'f' => '\f',
            'n' => '\n',
            'r' => '\r',
            't' => '\t',
            'v' => '\v',
            '\\' => '\\',
            _ when kind == quote => quote,
            _ => throw new PromqlParseException(start, $"未知的字符串转义 \\{kind}"),
        });
    }

    private static bool IsByteEscape(char kind) => kind is 'x' or (>= '0' and <= '7');

    private static void AppendUtf8Escape(string input, StringBuilder decoded, int start, ref int i)
    {
        var first = ReadEscapedByte(input, start, ref i);
        if (first < 0x80)
        {
            decoded.Append((char)first);
            return;
        }

        Span<byte> bytes = stackalloc byte[4];
        bytes[0] = first;
        for (var length = 1; length <= bytes.Length; length++)
        {
            var status = Rune.DecodeFromUtf8(bytes[..length], out var rune, out _);
            if (status == OperationStatus.Done)
            {
                AppendRune(decoded, rune);
                return;
            }

            if (status != OperationStatus.NeedMoreData || length == bytes.Length
                || i + 1 >= input.Length || input[i] != '\\' || !IsByteEscape(input[i + 1]))
            {
                break;
            }

            var nextEscape = i++;
            bytes[length] = ReadEscapedByte(input, nextEscape, ref i);
        }

        throw new PromqlParseException(start, "字节转义不是有效的 UTF-8");
    }

    private static byte ReadEscapedByte(string input, int start, ref int i)
    {
        var hex = input[i] == 'x';
        if (hex)
        {
            i++;
        }

        var value = ReadEscapeNumber(input, hex ? 2 : 3, hex ? 16u : 8u, start, ref i);
        if (value > byte.MaxValue)
        {
            throw new PromqlParseException(start, "字节转义超出单字节范围");
        }

        return (byte)value;
    }

    private static uint ReadEscapeNumber(string input, int digits, uint radix, int start, ref int i)
    {
        if (input.Length - i < digits)
        {
            throw new PromqlParseException(start, "数字转义格式无效或不完整");
        }

        uint value = 0;
        for (var j = 0; j < digits; j++)
        {
            var c = input[i++];
            var digit = c switch
            {
                >= '0' and <= '9' => (uint)(c - '0'),
                >= 'a' and <= 'f' => (uint)(c - 'a' + 10),
                >= 'A' and <= 'F' => (uint)(c - 'A' + 10),
                _ => uint.MaxValue,
            };
            if (digit >= radix)
            {
                throw new PromqlParseException(start, "数字转义格式无效或不完整");
            }

            value = (value * radix) + digit;
        }

        return value;
    }

    private static void AppendRune(StringBuilder decoded, Rune rune)
    {
        Span<char> chars = stackalloc char[2];
        var length = rune.EncodeToUtf16(chars);
        decoded.Append(chars[..length]);
    }
}
