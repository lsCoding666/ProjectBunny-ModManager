using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Emit;

namespace ProjectBunny.Core.Services.ConverterV4.Graph;

/// <summary>
/// Single-truth compiled IR contract bridging <see cref="ModExecutionGraph"/>,
/// <see cref="V4SemanticAnalysisResult"/>, and <see cref="Dx11ProfileMatcher"/>
/// to post-match IR passes (Phases 2–3) and modular thin emitters (Phase 4).
/// </summary>
internal sealed class V4CompiledPlan
{
    public required ModExecutionGraph Graph { get; init; }
    public required V4SemanticAnalysisResult Semantics { get; init; }
    public required Dx11MatchedModIr LegacyMatch { get; internal set; }
    public required CharacterProfile SelectedProfile { get; init; }
    public required CharacterSkinProfile SelectedSkin { get; init; }
    public required AutoConvertPreflightReport Report { get; internal set; }

    // 1. Unified per-part PreSkin plans (assembled in Phase 4).
    public List<CompiledPreSkinPlan> PreSkinPlans { get; } = [];

    // 2. Matched Draw plans (populated in Phase 1; lowered in Phases 2–3).
    public List<CompiledDrawPlan> DrawPlans { get; } = [];

    // 3. Matched PureTex / Skip / FlagOnly override plans.
    public List<CompiledPureTexPlan> PureTexPlans { get; } = [];

    // 4. Ordered section instances — NEVER keyed by section name to preserve duplicate [Present]/[Constants]/[Key*].
    public List<IniSectionNode> PresentSections { get; } = [];
    public List<IniStmtNode> DeferredPreSkinComputeStmts { get; } = [];
    public List<IniSectionNode> KeySections { get; } = [];
    public List<IniStmtNode> MergedConstantsStmts { get; } = [];
    public List<IniSectionNode> ReachableHelperSections { get; } = [];

    // 5. Explicit surviving resource dependencies.
    public HashSet<string> LiveResourceNames { get; } = new(StringComparer.OrdinalIgnoreCase);

    // 6. Pre-emission invariant verification findings (populated in Phase 4).
    public List<V4DiagnosticEntry> VerificationDiagnostics { get; } = [];
}

internal sealed record CompiledPreSkinPlan(
    CharacterPartProfile TargetPart,
    VbGroupInfo? VbGroup,
    IniSectionNode? SourceVbSection);

internal sealed class CompiledDrawPlan
{
    public required IReadOnlyList<IniSectionNode> SourceSections { get; init; }
    public required CharacterPartProfile TargetPart { get; init; }
    public required PartDrawRange TargetRange { get; init; }
    public VbGroupInfo? VbGroup { get; init; }
    public required IbDrawInfo SourceDraw { get; init; }

    // Lowered draw IR populated in Phase 3.
    public IReadOnlyList<LoweredDrawOp> Operations { get; init; } = [];

    // Explicit texture-scope bindings populated in Phases 2–3.
    public IReadOnlyList<TextureScopeBinding> TextureScopes { get; init; } = [];

    // Optional multi-IB or cross-part so0 static binary merge plan (Phase 2).
    public GeometryMergePlan? GeometryMerge { get; init; }
}

internal sealed record CompiledPureTexPlan(
    IniSectionNode? SourceSection,
    PureTexOverrideInfo Override,
    CharacterPartProfile TargetPart,
    string? TargetSlot);

// Placeholder base types for Phases 2–4 IR passes.
internal abstract record LoweredDrawOp;

internal sealed record TextureScopeBinding(
    string ScopeId,
    IReadOnlyList<(string Slot, string ResourceRef)> Bindings);

internal sealed record GeometryMergePlan(
    CrossPartSo0MergePlan? So0Merge = null);
