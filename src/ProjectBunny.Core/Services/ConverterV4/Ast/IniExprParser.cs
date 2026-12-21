using System.Globalization;

namespace ProjectBunny.Core.Services.ConverterV4.Ast;

internal static class IniExprParser
{
    private enum TokKind
    {
        Eof,
        Number,
        Ident,
        LParen,
        RParen,
        Arrow,
        Op
    }

    private readonly record struct Tok(TokKind Kind, string Text);

    public static IniExprNode? TryParse(string raw, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Empty expression";
            return null;
        }

        var tokens = Tokenize(raw, out var lexErr);
        if (lexErr is not null)
        {
            error = lexErr;
            return null;
        }

        var pos = 0;
        var expr = ParseLogicalOr(tokens, ref pos, out var parseErr);
        if (parseErr is not null)
        {
            error = parseErr;
            return null;
        }

        if (tokens[pos].Kind != TokKind.Eof)
        {
            error = $"Unexpected trailing token '{tokens[pos].Text}'";
            return null;
        }

        return expr;
    }

    private static List<Tok> Tokenize(string s, out string? err)
    {
        err = null;
        var list = new List<Tok>();
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == ';')
            {
                break;
            }

            if (c == '(')
            {
                list.Add(new Tok(TokKind.LParen, "("));
                i++;
                continue;
            }

            if (c == ')')
            {
                list.Add(new Tok(TokKind.RParen, ")"));
                i++;
                continue;
            }

            if (c == '-' && i + 1 < s.Length && s[i + 1] == '>')
            {
                list.Add(new Tok(TokKind.Arrow, "->"));
                i += 2;
                continue;
            }

            // Multi-char operators: &&, ||, ==, !=, <=, >=, ===, !==, //
            if (i + 2 < s.Length)
            {
                var tri = s.Substring(i, 3);
                if (tri is "===" or "!==")
                {
                    list.Add(new Tok(TokKind.Op, tri));
                    i += 3;
                    continue;
                }
            }

            if (i + 1 < s.Length)
            {
                var bi = s.Substring(i, 2);
                if (bi is "&&" or "||" or "==" or "!=" or "<=" or ">=" or "//" or "<<" or ">>")
                {
                    list.Add(new Tok(TokKind.Op, bi));
                    i += 2;
                    continue;
                }
            }

            if (c is '+' or '-' or '*' or '/' or '%' or '<' or '>' or '!' or '~' or '&' or '|' or '^' or '@')
            {
                list.Add(new Tok(TokKind.Op, c.ToString()));
                i++;
                continue;
            }

            // Number literal (hex 0x... or decimal float/int including leading dot .5)
            if (char.IsAsciiDigit(c) || (c == '.' && i + 1 < s.Length && char.IsAsciiDigit(s[i + 1])))
            {
                var start = i;
                if (c == '0' && i + 1 < s.Length && (s[i + 1] is 'x' or 'X'))
                {
                    i += 2;
                    while (i < s.Length && Uri.IsHexDigit(s[i])) i++;
                }
                else
                {
                    while (i < s.Length && (char.IsAsciiDigit(s[i]) || s[i] == '.')) i++;
                    if (i < s.Length && (s[i] is 'e' or 'E'))
                    {
                        i++;
                        if (i < s.Length && (s[i] is '+' or '-')) i++;
                        while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
                    }
                    if (i < s.Length && (s[i] is 'f' or 'F' or 'u' or 'U')) i++;
                }
                list.Add(new Tok(TokKind.Number, s[start..i]));
                continue;
            }

            // Identifier: $var, $\Ns\Sub\var, Resource\PB\Diffuse, ps-t3, vs-cb0, o0, ps, time, etc.
            if (c == '$' || char.IsLetter(c) || c == '_')
            {
                var start = i;
                i++;
                while (i < s.Length)
                {
                    var ch = s[i];
                    if (char.IsLetterOrDigit(ch) || ch is '_' or '\\' or '.')
                    {
                        i++;
                        continue;
                    }

                    // Hyphen inside slot identifiers like `ps-t3`, `vs-cb1`, `cs-u0`, or namespace segments,
                    // EXCEPT when followed by `>` (`->` property operator) or whitespace.
                    if (ch == '-' && i + 1 < s.Length && s[i + 1] != '>' && (char.IsLetterOrDigit(s[i + 1]) || s[i + 1] == '_'))
                    {
                        var prefix = s[start..i];
                        var looksLikeSlotOrNs = prefix.Contains('\\')
                            || prefix.Equals("ps", StringComparison.OrdinalIgnoreCase)
                            || prefix.Equals("vs", StringComparison.OrdinalIgnoreCase)
                            || prefix.Equals("cs", StringComparison.OrdinalIgnoreCase)
                            || prefix.Equals("gs", StringComparison.OrdinalIgnoreCase)
                            || prefix.Equals("hs", StringComparison.OrdinalIgnoreCase)
                            || prefix.Equals("ds", StringComparison.OrdinalIgnoreCase)
                            || prefix.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                            || prefix.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase)
                            || prefix.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase);
                        if (looksLikeSlotOrNs)
                        {
                            i++;
                            continue;
                        }
                    }

                    break;
                }
                var ident = s[start..i];
                if (ident.Equals("and", StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(new Tok(TokKind.Op, "&&"));
                }
                else if (ident.Equals("or", StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(new Tok(TokKind.Op, "||"));
                }
                else if (ident.Equals("not", StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(new Tok(TokKind.Op, "!"));
                }
                else
                {
                    list.Add(new Tok(TokKind.Ident, ident));
                }
                continue;
            }

            err = $"Unrecognized character '{c}' in expression";
            return list;
        }

        list.Add(new Tok(TokKind.Eof, string.Empty));
        return list;
    }

    private static IniExprNode? ParseLogicalOr(List<Tok> t, ref int pos, out string? err) =>
        ParseBinaryLeft(t, ref pos, ["||"], ParseLogicalAnd, out err);

    private static IniExprNode? ParseLogicalAnd(List<Tok> t, ref int pos, out string? err) =>
        ParseBinaryLeft(t, ref pos, ["&&"], ParseBitwiseOr, out err);

    private static IniExprNode? ParseBitwiseOr(List<Tok> t, ref int pos, out string? err) =>
        ParseBinaryLeft(t, ref pos, ["|"], ParseBitwiseXor, out err);

    private static IniExprNode? ParseBitwiseXor(List<Tok> t, ref int pos, out string? err) =>
        ParseBinaryLeft(t, ref pos, ["^"], ParseBitwiseAnd, out err);

    private static IniExprNode? ParseBitwiseAnd(List<Tok> t, ref int pos, out string? err) =>
        ParseBinaryLeft(t, ref pos, ["&"], ParseEquality, out err);

    private static IniExprNode? ParseEquality(List<Tok> t, ref int pos, out string? err) =>
        ParseBinaryLeft(t, ref pos, ["==", "!=", "===", "!=="], ParseRelational, out err);

    private static IniExprNode? ParseRelational(List<Tok> t, ref int pos, out string? err) =>
        ParseBinaryLeft(t, ref pos, ["<", "<=", ">", ">="], ParseShift, out err);

    private static IniExprNode? ParseShift(List<Tok> t, ref int pos, out string? err) =>
        ParseBinaryLeft(t, ref pos, ["<<", ">>"], ParseAdditive, out err);

    private static IniExprNode? ParseAdditive(List<Tok> t, ref int pos, out string? err) =>
        ParseBinaryLeft(t, ref pos, ["+", "-"], ParseMultiplicative, out err);

    private static IniExprNode? ParseMultiplicative(List<Tok> t, ref int pos, out string? err) =>
        ParseBinaryLeft(t, ref pos, ["*", "/", "//", "%"], ParseUnary, out err);

    private delegate IniExprNode? SubParser(List<Tok> t, ref int pos, out string? err);

    private static IniExprNode? ParseBinaryLeft(
        List<Tok> t,
        ref int pos,
        string[] ops,
        SubParser next,
        out string? err)
    {
        var left = next(t, ref pos, out err);
        if (left is null) return null;

        while (t[pos].Kind == TokKind.Op && ops.Contains(t[pos].Text, StringComparer.Ordinal))
        {
            var op = t[pos].Text;
            pos++;
            var right = next(t, ref pos, out err);
            if (right is null) return null;
            left = new IniBinaryExpr(op, left, right);
        }

        return left;
    }

    private static IniExprNode? ParseUnary(List<Tok> t, ref int pos, out string? err)
    {
        err = null;
        if (t[pos].Kind == TokKind.Op && t[pos].Text is "!" or "-" or "+" or "~" or "@")
        {
            var op = t[pos].Text;
            pos++;
            var operand = ParseUnary(t, ref pos, out err);
            return operand is null ? null : new IniUnaryExpr(op, operand);
        }

        return ParsePostfix(t, ref pos, out err);
    }

    private static IniExprNode? ParsePostfix(List<Tok> t, ref int pos, out string? err)
    {
        var primary = ParsePrimary(t, ref pos, out err);
        if (primary is null) return null;

        if (t[pos].Kind == TokKind.Arrow && primary is IniIdentifierExpr idExpr)
        {
            pos++;
            if (t[pos].Kind != TokKind.Ident)
            {
                err = "Expected property name after '->'";
                return null;
            }
            var prop = t[pos].Text;
            pos++;
            return new IniResourcePropExpr(idExpr.Identifier, prop);
        }

        return primary;
    }

    private static IniExprNode? ParsePrimary(List<Tok> t, ref int pos, out string? err)
    {
        err = null;
        var cur = t[pos];
        if (cur.Kind == TokKind.Number)
        {
            pos++;
            var clean = cur.Text.TrimEnd('f', 'F', 'u', 'U');
            double val = 0;
            if (clean.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                if (ulong.TryParse(clean[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
                {
                    val = hex;
                }
            }
            else
            {
                double.TryParse(clean, NumberStyles.Float, CultureInfo.InvariantCulture, out val);
            }
            return new IniNumberLiteralExpr(val, cur.Text);
        }

        if (cur.Kind == TokKind.Ident)
        {
            pos++;
            // Support 3DMigoto intrinsic calls like `sin($x)` or `ps_srv_format(3)`
            if (t[pos].Kind == TokKind.LParen)
            {
                pos++;
                var args = new List<string>();
                if (t[pos].Kind != TokKind.RParen)
                {
                    while (true)
                    {
                        var argExpr = ParseLogicalOr(t, ref pos, out err);
                        if (argExpr is null) return null;
                        args.Add(FormatExpr(argExpr));
                        if (t[pos].Text == ",")
                        {
                            pos++;
                            continue;
                        }
                        break;
                    }
                }
                if (t[pos].Kind != TokKind.RParen)
                {
                    err = $"Expected ')' after call to '{cur.Text}'";
                    return null;
                }
                pos++;
                return new IniIdentifierExpr($"{cur.Text}({string.Join(", ", args)})");
            }

            return new IniIdentifierExpr(cur.Text);
        }

        if (cur.Kind == TokKind.LParen)
        {
            pos++;
            var inner = ParseLogicalOr(t, ref pos, out err);
            if (inner is null) return null;
            if (t[pos].Kind != TokKind.RParen)
            {
                err = "Expected closing ')'";
                return null;
            }
            pos++;
            return inner;
        }

        err = $"Unexpected token '{cur.Text}'";
        return null;
    }

    public static string FormatExpr(IniExprNode expr) => expr switch
    {
        IniNumberLiteralExpr n => n.RawText,
        IniIdentifierExpr id => id.Identifier,
        IniResourcePropExpr p => $"{p.Target}->{p.Property}",
        IniUnaryExpr u => u.Operator == "@" ? $"@{FormatExpr(u.Operand)}" : $"{u.Operator}({FormatExpr(u.Operand)})",
        IniBinaryExpr b => $"({FormatExpr(b.Left)} {b.Operator} {FormatExpr(b.Right)})",
        _ => string.Empty
    };
}
