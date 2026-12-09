using SysLense.Core.Logs;
using SysLense.Core.Text;
using System.Security.Cryptography;
using System.Text;

namespace SysLense.Agent.Sql;

/// <summary>
/// Redacts T-SQL before it is stored (SPEC §12): string, number, hex and money literals become placeholders
/// (<c>'?'</c>, <c>?</c>), comments are removed and whitespace is collapsed. Identifiers ([..], "..", names with
/// digits), variables (@p1) and keywords are kept, so the statement shape stays readable and groupable.
/// </summary>
internal static class SqlTextRedactor
{
    public const int MaxLength = 4000;

    public static string? Redact(string? sql, int maxLength = MaxLength)
    {
        if (string.IsNullOrEmpty(sql))
        {
            return sql;
        }

        var sb = new StringBuilder(Math.Min(sql.Length, maxLength + 16));
        var i = 0;
        var pendingSpace = false;

        void Emit(string text)
        {
            if (pendingSpace && sb.Length > 0)
            {
                sb.Append(' ');
            }

            pendingSpace = false;
            sb.Append(text);
        }

        while (i < sql.Length && sb.Length < maxLength)
        {
            var c = sql[i];
            var next = i + 1 < sql.Length ? sql[i + 1] : '\0';

            if (char.IsWhiteSpace(c))
            {
                pendingSpace = true;
                i++;
            }
            else if (c == '-' && next == '-')
            {
                // Line comment.
                while (i < sql.Length && sql[i] != '\n')
                {
                    i++;
                }

                pendingSpace = true;
            }
            else if (c == '/' && next == '*')
            {
                // Block comment (T-SQL block comments nest).
                var depth = 0;
                while (i < sql.Length)
                {
                    if (sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
                    {
                        depth++;
                        i += 2;
                    }
                    else if (sql[i] == '*' && i + 1 < sql.Length && sql[i + 1] == '/')
                    {
                        depth--;
                        i += 2;
                        if (depth == 0)
                        {
                            break;
                        }
                    }
                    else
                    {
                        i++;
                    }
                }

                pendingSpace = true;
            }
            else if (c == '\'' || ((c is 'N' or 'n') && next == '\'' && !PrecededByWordChar(sql, i)))
            {
                // String literal ('' escapes a quote).
                i += c == '\'' ? 1 : 2;
                while (i < sql.Length)
                {
                    if (sql[i] == '\'')
                    {
                        if (i + 1 < sql.Length && sql[i + 1] == '\'')
                        {
                            i += 2;
                            continue;
                        }

                        i++;
                        break;
                    }

                    i++;
                }

                Emit("'?'");
            }
            else if (c == '[')
            {
                var end = IndexOfClosing(sql, i, ']');
                Emit(sql[i..end]);
                i = end;
            }
            else if (c == '"')
            {
                var end = IndexOfClosing(sql, i, '"');
                Emit(sql[i..end]);
                i = end;
            }
            else if (c == '0' && next is 'x' or 'X' && !PrecededByWordChar(sql, i))
            {
                i += 2;
                while (i < sql.Length && Uri.IsHexDigit(sql[i]))
                {
                    i++;
                }

                Emit("?");
            }
            else if ((char.IsAsciiDigit(c) || (c is '.' or '$' && char.IsAsciiDigit(next))) && !PrecededByWordChar(sql, i))
            {
                // Number or money literal, including decimals and exponents (1.5e-3).
                i++;
                while (i < sql.Length && (char.IsAsciiDigit(sql[i]) || sql[i] == '.'))
                {
                    i++;
                }

                if (i < sql.Length && sql[i] is 'e' or 'E' && i + 1 < sql.Length && (char.IsAsciiDigit(sql[i + 1]) || sql[i + 1] is '+' or '-'))
                {
                    i += 2;
                    while (i < sql.Length && char.IsAsciiDigit(sql[i]))
                    {
                        i++;
                    }
                }

                Emit("?");
            }
            else if (char.IsLetter(c) || c is '_' or '@' or '#')
            {
                var start = i;
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] is '_' or '@' or '#' or '$'))
                {
                    i++;
                }

                Emit(sql[start..i]);
            }
            else
            {
                // Operators and punctuation: no space before , ) ; . or after ( .
                if (c is ',' or ')' or ';' or '.')
                {
                    pendingSpace = false;
                }

                Emit(c.ToString());
                if (c is '(' or '.')
                {
                    pendingSpace = false;
                }

                i++;
            }
        }

        var result = sb.ToString();
        return result.Length > maxLength ? result[..maxLength] : result;
    }

    /// <summary>16 hex characters of SHA-256 over the redacted text, for grouping statements without a query hash.</summary>
    public static string? Hash(string? redacted) =>
        string.IsNullOrEmpty(redacted) ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(redacted)))[..16];

    private static bool PrecededByWordChar(string s, int i) =>
        i > 0 && (char.IsLetterOrDigit(s[i - 1]) || s[i - 1] is '_' or '@' or '#' or '$');

    /// <summary>Index after the closing delimiter (doubled delimiters are escapes), or the end of the text.</summary>
    private static int IndexOfClosing(string s, int start, char close)
    {
        var i = start + 1;
        while (i < s.Length)
        {
            if (s[i] == close)
            {
                if (i + 1 < s.Length && s[i + 1] == close)
                {
                    i += 2;
                    continue;
                }

                return i + 1;
            }

            i++;
        }

        return s.Length;
    }
}
