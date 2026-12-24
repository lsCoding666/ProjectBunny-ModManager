namespace ProjectBunny.Core.Services.ConverterV4.Ast;

public enum IniSectionKind
{
    Unknown = 0,
    Constants,
    Present,
    Key,
    Preset,
    TextureOverride,
    ShaderOverride,
    ShaderRegex,
    ShaderRegexPattern,
    ShaderRegexInsertDeclarations,
    ShaderRegexReplace,
    CustomShader,
    CommandList,
    Resource,
    Include,
    Logging,
    System,
    Device,
    Rendering,
    Hunting,
    Loader
}

public enum IniDiagnosticSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2
}

public sealed record IniParseDiagnostic(
    string SourceIni,
    int LineNumber,
    IniDiagnosticSeverity Severity,
    string Code,
    string Message,
    string RawLine);

public enum IniStmtPhase
{
    Normal = 0,
    Pre = 1,
    Post = 2
}

public enum IniBindModifier
{
    Direct = 0,
    Ref = 1,
    Copy = 2,
    CopyDesc = 3,
    SetViewport = 4
}

public abstract record IniStmtNode(int LineNumber);

public sealed record IniVarDeclStmt(
    int LineNumber,
    bool IsGlobal,
    bool IsPersist,
    bool IsLocal,
    string VariableName,
    string? InitialValueExpr) : IniStmtNode(LineNumber);

public sealed record IniAssignmentStmt(
    int LineNumber,
    IniStmtPhase Phase,
    string LeftTarget,
    string RightRawValue,
    IniBindModifier Modifier = IniBindModifier.Direct,
    bool NoViewCache = false,
    bool UnlessNull = false,
    string? CleanTargetExpr = null) : IniStmtNode(LineNumber);

public sealed record IniRunStmt(
    int LineNumber,
    IniStmtPhase Phase,
    string TargetSection) : IniStmtNode(LineNumber);

public sealed record IniDrawStmt(
    int LineNumber,
    IniStmtPhase Phase,
    string DrawCommand,
    string ArgumentsRaw,
    bool IsAuto,
    (string Count, string Start, string? Base)? ParsedIndexedArgs = null) : IniStmtNode(LineNumber);

public sealed record IniClearStmt(
    int LineNumber,
    IniStmtPhase Phase,
    string ArgumentsRaw) : IniStmtNode(LineNumber);

public sealed record IniIfBranch(
    int LineNumber,
    string? ConditionRaw,
    IniExprNode? ConditionAst,
    IReadOnlyList<IniStmtNode> Body);

public sealed record IniIfChainStmt(
    int LineNumber,
    IReadOnlyList<IniIfBranch> Branches,
    bool WasPromotedFromOrphanElif = false,
    bool WasAutoClosedAtEof = false) : IniStmtNode(LineNumber);

public sealed record IniRawPayloadStmt(
    int LineNumber,
    string RawText) : IniStmtNode(LineNumber);

public sealed record IniUnknownStmt(
    int LineNumber,
    string RawText) : IniStmtNode(LineNumber);

public abstract record IniExprNode;

public sealed record IniNumberLiteralExpr(double Value, string RawText) : IniExprNode;

public sealed record IniIdentifierExpr(string Identifier) : IniExprNode;

public sealed record IniResourcePropExpr(string Target, string Property) : IniExprNode;

public sealed record IniUnaryExpr(string Operator, IniExprNode Operand) : IniExprNode;

public sealed record IniBinaryExpr(string Operator, IniExprNode Left, IniExprNode Right) : IniExprNode;

public sealed record IniSectionNode(
    string Name,
    IniSectionKind Kind,
    int StartLine,
    int EndLine,
    IReadOnlyList<IniStmtNode> Statements,
    string? RawPayloadBody = null,
    IReadOnlyList<string>? CommentLines = null);

public sealed record IniDocumentNode(
    string SourcePath,
    string BaseDirPosix,
    string? DeclaredNamespace,
    IReadOnlyList<IniStmtNode> HeaderStatements,
    IReadOnlyList<IniSectionNode> Sections,
    IReadOnlyList<IniParseDiagnostic> Diagnostics);
