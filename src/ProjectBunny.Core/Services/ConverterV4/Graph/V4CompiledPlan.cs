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

    // 5. Phase 2 cross-part borrow & geometry merge state.
    public Dictionary<string, (string PreSkinKey, string PartId)> So0ProducerKeyByAlias { get; }
        = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> PersistentSkinnedOutPreSkinKeys { get; }
        = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> StrippedUnmergedSo0Conditions { get; }
        = new(StringComparer.OrdinalIgnoreCase);
    public List<UncoveredSubpartPlan> UncoveredSubpartPlans { get; } = [];
    public Dictionary<string, AuxVb1Plan> SharedAuxVb1Plans { get; }
        = new(StringComparer.OrdinalIgnoreCase);

    // 6. Explicit surviving resource dependencies.
    public HashSet<string> LiveResourceNames { get; } = new(StringComparer.OrdinalIgnoreCase);

    // 7. Pre-emission invariant verification findings (populated in Phase 4).
    public List<V4DiagnosticEntry> VerificationDiagnostics { get; } = [];
}

internal sealed record CompiledPreSkinPlan(
    CharacterPartProfile TargetPart,
    VbGroupInfo? VbGroup,
    IniSectionNode? SourceVbSection);

internal sealed class CompiledDrawPlan
{
    public required IReadOnlyList<IniSectionNode> SourceSections { get; set; }
    public required CharacterPartProfile TargetPart { get; init; }
    public required PartDrawRange TargetRange { get; init; }
    public VbGroupInfo? VbGroup { get; init; }
    public required IbDrawInfo SourceDraw { get; set; }

    // Phase 2 cross-part borrow provenance & AST modification flag.
    public IReadOnlyList<RelocatedVsCb1Block> RelocatedBlocks { get; set; } = [];
    public IReadOnlyList<BorrowedDrawPlan> BorrowedSo0Draws { get; set; } = [];
    public bool WasModifiedByPass { get; set; }

    // Lowered draw IR populated in Phase 3.
    public IReadOnlyList<LoweredDrawOp> Operations { get; set; } = [];

    // Explicit texture-scope bindings populated in Phases 2–3.
    public IReadOnlyList<TextureScopeBinding> TextureScopes { get; set; } = [];

    // Optional multi-IB or cross-part so0 static binary merge plan (Phase 2).
    public GeometryMergePlan? GeometryMerge { get; set; }
}

internal sealed record CompiledPureTexPlan(
    IniSectionNode? SourceSection,
    PureTexOverrideInfo Override,
    CharacterPartProfile TargetPart,
    string? TargetSlot);

internal sealed record BorrowedDrawPlan(
    IbDrawInfo Draw,
    CharacterPartProfile ProducerPart,
    PartDrawRange ProducerRange);

internal sealed record RelocatedVsCb1Block(
    string ConsumerPartId,
    string ProducerPartId,
    IReadOnlyList<IniStmtNode> Statements,
    TextureScopeBinding? ConsumerTextureScope,
    bool ProducerLacksIb);

// Placeholder base types for Phases 2–4 IR passes.
internal abstract record LoweredDrawOp;

internal sealed record TextureScopeBinding(
    string ScopeId,
    IReadOnlyList<(string Slot, string ResourceRef)> Bindings,
    IReadOnlyList<IniStmtNode>? ConditionalRawStmts = null,
    string? SourcePartId = null,
    bool RestoreAfterBlock = false);

internal enum CompiledDrawKind
{
    StandardGeometry = 0,
    NullIbSkip,
    SkipOnlyPreSkinProducer,
    ReplacedPreSkinEmptySubpartSkip,
    SkipOnlyRangeDraw,
    PureTextureRangeDraw,
    ConditionalGeometryDraw
}

internal sealed record CrossPartSo0AliasStep(
    string Alias,
    string ProducerPreSkinKey,
    string ProducerPartId,
    int BaseVertexOffset,
    int EffectiveVertexCount,
    uint[]? GatherIndices,
    string ShaderFileName);

internal sealed record CrossPartSo0StaticPlan(
    string ConsumerPreSkinKey,
    int TexcoordStride,
    int BlendStride,
    int TotalVertexCount,
    IReadOnlyList<CrossPartSo0AliasStep> AliasSteps,
    IReadOnlyDictionary<int, (int Count, int Start, int Base)> LineDrawRemap);

internal sealed record SequentialMultiIbStaticPlan(
    IReadOnlyList<string> SubIbResources,
    int TotalIndexCount,
    string OutputFormat,
    IReadOnlyDictionary<int, (int Count, int Start, int Base)> LineDrawRemap);

internal sealed record AuxVb1Plan(
    string SourceResourceName,
    string OutputResourceName,
    string SourceVfsPath,
    int RawStride);

internal sealed record UncoveredSubpartPlan(
    CharacterPartProfile Part,
    PartDrawRange Range,
    bool PreserveVanillaSubpart,
    string PreSkinKey);

internal sealed record GeometryMergePlan(
    CompiledDrawKind DrawKind = CompiledDrawKind.StandardGeometry,
    CrossPartSo0MergePlan? So0Merge = null,
    CrossPartSo0StaticPlan? So0StaticPlan = null,
    SequentialMultiIbStaticPlan? MultiIbStaticPlan = null,
    bool HasCrossPartDynamicVb0Borrow = false,
    IReadOnlyDictionary<string, string>? Vb0AliasProducerPreSkinKeys = null,
    IReadOnlyList<AuxVb1Plan>? AuxVb1Buffers = null,
    IReadOnlyList<string>? DistinctIbResources = null,
    bool KeepInPlaceMultiIbLayout = false);
