namespace ProjectBunny.Core.Services.ConverterV4.Ast;

/// <summary>
/// Deterministic minimal-parenthesis printer for <see cref="IniExprNode"/> trees.
/// Precedence and associativity match <see cref="IniExprParser"/> exactly.
/// </summary>
internal static class IniExprPrinter
{
    private const int PrecPrimary = 12;
    private const int PrecUnary = 11;

    public static string Print(IniExprNode expr) => expr switch
    {
        IniNumberLiteralExpr n => n.RawText,
        IniIdentifierExpr id => id.Identifier,
        IniResourcePropExpr p => $"{p.Target}->{p.Property}",
        IniUnaryExpr u => PrintUnary(u),
        IniBinaryExpr b => PrintBinary(b),
        _ => string.Empty
    };

    private static string PrintUnary(IniUnaryExpr u)
    {
        var inner = Print(u.Operand);
        if (u.Operator == "@")
        {
            return u.Operand is IniBinaryExpr ? $"@({inner})" : $"@{inner}";
        }

        if (u.Operand is IniBinaryExpr)
        {
            return $"{u.Operator}({inner})";
        }

        // Guard against `--x` / `++x` token collapse when nested.
        if (u.Operand is IniUnaryExpr nested
            && string.Equals(nested.Operator, u.Operator, StringComparison.Ordinal)
            && u.Operator is "-" or "+")
        {
            return $"{u.Operator}({inner})";
        }

        return $"{u.Operator}{inner}";
    }

    private static string PrintBinary(IniBinaryExpr b)
    {
        var parentPrec = GetPrecedence(b.Operator);
        var leftText = PrintChild(b.Left, parentPrec, isRight: false);
        var rightText = PrintChild(b.Right, parentPrec, isRight: true);
        return $"{leftText} {b.Operator} {rightText}";
    }

    private static string PrintChild(IniExprNode child, int parentPrec, bool isRight)
    {
        var text = Print(child);
        if (child is not IniBinaryExpr cb)
        {
            return text;
        }

        var childPrec = GetPrecedence(cb.Operator);
        if (childPrec < parentPrec)
        {
            return $"({text})";
        }

        // Preserve exact left-associative AST shape when equal precedence appears on the right.
        if (isRight && childPrec == parentPrec)
        {
            return $"({text})";
        }

        return text;
    }

    internal static int GetPrecedence(string op) => op switch
    {
        "||" => 1,
        "&&" => 2,
        "|" => 3,
        "^" => 4,
        "&" => 5,
        "==" or "!=" or "===" or "!==" => 6,
        "<" or "<=" or ">" or ">=" => 7,
        "<<" or ">>" => 8,
        "+" or "-" => 9,
        "*" or "/" or "//" or "%" => 10,
        _ => PrecPrimary
    };

    internal static int GetNodePrecedence(IniExprNode node) => node switch
    {
        IniBinaryExpr b => GetPrecedence(b.Operator),
        IniUnaryExpr => PrecUnary,
        _ => PrecPrimary
    };
}
