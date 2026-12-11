namespace ProjectBunny.Core.Models;

public sealed record DiagnosticFinding(
    string Code,
    string Severity, // "error" | "warning" | "info"
    string Message,
    string? Section = null,
    string? Suggestion = null);

public sealed record ModDiagnosticReport(
    string ModId,
    string ModName,
    string IncludePath,
    bool Enabled,
    bool IsV3PreSkin,
    SkinMatchResult? MatchedSkin,
    int ErrorCount,
    int WarningCount,
    IReadOnlyList<DiagnosticFinding> Findings);

public sealed record ExplainedDrawCall(
    int IndexCount,
    int StartIndex,
    int BaseVertex,
    string? ConditionContext);

public sealed record ExplainedTextureBinding(
    string Slot,
    string ResourceName,
    string? FilePath,
    bool FileExists);

public sealed record ExplainedSkippedBranch(
    string Condition,
    int SkippedDrawCount,
    string Reason);

public sealed record ExplainedDrawSection(
    string SectionName,
    string? PartId,
    string? TargetHash,
    int? MatchFirstIndex,
    int? MatchIndexCount,
    bool HandlingSkip,
    IReadOnlyList<ExplainedDrawCall> ActiveDraws,
    IReadOnlyList<ExplainedTextureBinding> BoundTextures,
    IReadOnlyList<ExplainedSkippedBranch> SkippedBranches);

public sealed record ModExplainReport(
    string ModId,
    string ModName,
    string Character,
    SkinMatchResult? MatchedSkin,
    IReadOnlyDictionary<string, double> EvaluatedVariables,
    IReadOnlyList<ExplainedDrawSection> DrawSections);
