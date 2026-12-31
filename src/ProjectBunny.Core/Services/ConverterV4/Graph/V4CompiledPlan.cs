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

    // 4b. Phase 3 lowered helper CommandLists / caller-blend CustomShaders & gating flags.
    public Dictionary<string, IReadOnlyList<LoweredDrawOp>> LoweredHelperCommandLists { get; }
        = new(StringComparer.OrdinalIgnoreCase);
    public bool PureTexSkinActiveGuarded { get; internal set; }
    public bool PbActiveSynthesized { get; internal set; }
    public string? PrimaryActiveVarName { get; internal set; }

    // 5. Phase 2 cross-part borrow & geometry merge state.
    public Dictionary<string, (string PreSkinKey, string PartId)> So0ProducerKeyByAlias { get; }
        = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> PersistentSkinnedOutPreSkinKeys { get; }
        = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> InPlaceVsCb1Aliases { get; }
        = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> StrippedUnmergedSo0Conditions { get; }
        = new(StringComparer.OrdinalIgnoreCase);
    public List<UncoveredSubpartPlan> UncoveredSubpartPlans { get; } = [];
    public Dictionary<string, AuxVb1Plan> SharedAuxVb1Plans { get; }
        = new(StringComparer.OrdinalIgnoreCase);

    // 5b. Phase 4 assembled PreSkin, skeleton, bake, and helper closure state.
    public List<AssembledMultiPartSkeletonPlan> MultiPartSkeletonPlans { get; } = [];
    public AssembledZzmiMergedSkeletonPlan? ZzmiMergedSkeletonPlan { get; internal set; }
    public List<AssembledOffscreenBakePlan> OffscreenBakePlans { get; } = [];
    public List<AssembledComputeBakePlan> ComputeBakePlans { get; } = [];
    public List<IniSectionNode> StandaloneCbvPatchSections { get; } = [];
    public List<IniSectionNode> StandaloneMorphSections { get; } = [];
    public List<IniSectionNode> UiOverlayShaderSections { get; } = [];
    public List<TextureComputeShaderInfo> TextureComputeShaders { get; } = [];
    public Dictionary<string, IniSectionNode> BlendCustomShaderSections { get; }
        = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ReferencedBlendCustomShaders { get; }
        = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> RfxCalledBlendCustomShaders { get; }
        = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> MergedBoneCeilingsByDx12IbHash { get; }
        = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> CbPatchAlignedUavResources { get; }
        = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> RequiredGenericShaders { get; }
        = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> UiSavedSlotResources { get; }
        = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> PreSkinKeyToSkinnedOutRes { get; }
        = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> PreSkinKeyToPartId { get; }
        = new(StringComparer.OrdinalIgnoreCase);
    public bool NeedsOriginalT7 { get; internal set; }
    public bool NeedsCurrentIbTracker { get; internal set; }
    public bool NeedsCurrentVb1Tracker { get; internal set; }
    public bool NeedsFlatNormalMap { get; internal set; }
    public bool NeedsEmptyGlowMap { get; internal set; }
    public bool DeferredComputeAttached { get; internal set; }

    // 6. Explicit surviving resource dependencies.
    public HashSet<string> LiveResourceNames { get; } = new(StringComparer.OrdinalIgnoreCase);

    // 7. Pre-emission invariant verification findings (populated in Phase 4).
    public List<V4DiagnosticEntry> VerificationDiagnostics { get; } = [];
}

internal sealed record CompiledPreSkinPlan(
    CharacterPartProfile TargetPart,
    VbGroupInfo? VbGroup,
    IniSectionNode? SourceVbSection,
    AssembledPreSkinPlan? Assembly = null);

internal enum PreSkinBlendUpgradeKind
{
    DirectCopy = 0,
    CompactTo32 = 1,
    Sanitize32Bounds = 2
}

internal sealed record AssembledLiveMorphSpec(
    LiveMorphRetargetPipeline Pipeline,
    IReadOnlyList<(int Slot, string OrigResName, string OutResName, string VfsPath, int Stride, int ElemCount)> RecoverExtraSrvs,
    IReadOnlyList<(int Slot, string OrigResName, string OutResName, string VfsPath, int Stride)> ApplyExtraSrvs,
    Dictionary<(string Kind, int Slot), (int Elements, int Stride)> SlotDims,
    string WeightsOutResName,
    int WeightsStride,
    int WeightsCount,
    string MorphedOutResName,
    string RecoverCsSection,
    string RecoverHlslFile,
    string ApplyCsSection,
    string ApplyHlslFile);

internal sealed record AssembledShapeKeyStepSpec(
    ShapeKeyStep Step,
    int StepIndex,
    string ShapeOutResName,
    string ShapeVfsPath,
    string ShaderSectionName,
    string ShaderFile,
    string? PrevVarName);

internal sealed record AssembledShapeKeySpec(
    string MorphPosResName,
    string InitShaderName,
    string InitVarName,
    IReadOnlyList<AssembledShapeKeyStepSpec> Steps,
    IReadOnlyList<string> DirtyClauses,
    IReadOnlyList<string> UpdatePrevLines);

internal sealed record AssembledPreSkinVariant(
    VbVariantPair Pair,
    int VariantIndex,
    string Suffix,
    string BasePosResName,
    string SkinInputPosResName,
    string BlendResName,
    string PosVfsPath,
    string BlendVfsPath,
    int PosStride,
    int RawBlendStride,
    int EffectiveBlendStride,
    int? EffectiveBoneLimit,
    PreSkinBlendUpgradeKind BlendUpgradeKind,
    int VertexCount,
    int GroupsX,
    string RestShaderFile,
    string SkinShaderSectionName,
    AssembledLiveMorphSpec? LiveMorph = null,
    AssembledShapeKeySpec? ShapeKey = null);

internal sealed record AssembledTexcoordVariant(
    string SourceResName,
    string OutputResName,
    string VfsPath,
    int RawStride,
    int EffectiveStride,
    bool UpgradeFace36To48);

internal sealed record AssembledPreSkinMorphSpec(
    V4PreSkinMorphChain Chain,
    string RestSectionName,
    string MorphedSectionName,
    string MorphedShaderFile,
    IReadOnlyList<IniStmtNode> ResolvedDriverStatements);

internal sealed record AssembledPostSkinMorphSpec(
    V4PostSkinMorphChain Chain,
    string SkinnedRawResName,
    string? SkinnedU32ResName,
    string? Vb40ToU32SectionName,
    string? PostMorphU32ResName,
    string? U32ToVb40SectionName,
    string PostMorphInResName,
    string PostMorphOutResName,
    string? ConditionalSkinRawSectionName,
    int Dispatch64,
    string ResolvedMorphShaderSectionText,
    IReadOnlyList<string> PostStepRunLines,
    string InputBridgeFormat = "R32_UINT",
    string OutputBridgeFormat = "R32_UINT",
    string InputBridgeShaderFile = "generic_vb40_to_u32_dx12.cso",
    string OutputBridgeShaderFile = "generic_u32_to_vb40_dx12.cso");

internal sealed record AssembledBoneRewritePassSpec(
    V4BonePaletteRewritePass Pass,
    int PassIndex,
    int RangeDispatch,
    string RangeShaderSectionName,
    string ActivePaletteResName,
    string? ResolvedRewriteShaderText);

internal sealed record AssembledBoneRewriteSpec(
    V4BonePaletteRewriteChain Chain,
    int MaxBoneSlots,
    int Float4Count,
    int BoneDispatch,
    string Dx11OrigResName,
    string Dx11OutResName,
    string ModPaletteResName,
    string ToDx11SectionName,
    string ToDx12SectionName,
    IReadOnlyList<AssembledBoneRewritePassSpec> Passes);

internal sealed record AssembledVbStreamSpec(
    V4VbStreamPreSkinChain Chain,
    string StreamSkinSectionName,
    string StreamShaderFile,
    string PosOutFileName,
    string BlendOutFileName,
    string StreamBlendInputResName,
    string? BlendStructResName,
    string? U32ToBlendCsName,
    int Dispatch64,
    IReadOnlyList<string> ExpandedDriverLines);

internal sealed record AssembledPreSkinPlan(
    string PreSkinKey,
    string PartId,
    string SkinnedOutResName,
    string LivePaletteResName,
    string CommandListSectionName,
    string TextureOverrideSectionName,
    int MaxVertexCount,
    int SharedPosStride,
    bool UseCommandListScope,
    bool IsPrimaryPart,
    IReadOnlyList<AssembledPreSkinVariant> Variants,
    IReadOnlyList<AssembledTexcoordVariant> TexcoordVariants,
    string? TexcoordBlock,
    string? BlendBlock,
    IReadOnlyDictionary<string, string> TexcoordRenameMap,
    IReadOnlyDictionary<string, string> BlendRenameMap,
    IReadOnlyList<string> ActiveFlagAssignments,
    AssembledPreSkinMorphSpec? PreSkinMorph = null,
    AssembledPostSkinMorphSpec? PostSkinMorph = null,
    AssembledBoneRewriteSpec? BoneRewrite = null,
    AssembledVbStreamSpec? VbStream = null,
    string? PaletteResourceOverride = null,
    List<string>? SkeletonCaptureInjections = null,
    string? SkeletonSkinGuardExpr = null,
    bool SuppressDirectSkinRun = false,
    List<string>? ExtraPreSkinRunLines = null,
    string? MergedSkeletonAssembleSectionName = null);

internal sealed record AssembledSkeletonSourceSpec(
    V4SkeletonCaptureSource Source,
    int Index,
    string PartId,
    string PaletteResName,
    int LiveBoneCount,
    int Float4Count,
    int Dx12ToDx11Dispatch,
    string Dx11BonesResName,
    string ScratchResName,
    string Dx12ToDx11SectionName);

internal sealed record AssembledMultiPartSkeletonPlan(
    V4MultiPartSkeletonAssemblyChain Chain,
    string MergedDx11ResName,
    string MergedDx12ResName,
    string AssembleSectionName,
    string ToDx12SectionName,
    string BarrierCommandListName,
    int TotalMergedBones,
    int MergedFloat4Count,
    int AssembleDispatchX,
    int ToDx12DispatchX,
    IReadOnlyList<AssembledSkeletonSourceSpec> Sources,
    IReadOnlyList<string> TargetSkinRunNames);

internal sealed record AssembledZzmiMergedSkeletonDonorSpec(
    V4ZzmiMergedSkeletonDonor Donor,
    int Index,
    CharacterPartProfile TargetPart,
    string LivePaletteResName,
    string DonorRingResourceName,
    int DonorRingArraySize,
    string GatherSectionName,
    int GatherDispatchX,
    string LatchVarName,
    bool IsDonorOnlyWithoutMeshReplace,
    string? DonorOnlyCommandListName,
    string? DonorOnlyTextureOverrideName,
    string? DonorOnlyStubSkinnedOutName);

internal sealed record AssembledZzmsPaletteTargetSpec(
    string PartId,
    int TargetTableIndex,
    string ComponentsResourceName,
    int ComponentCount,
    int TotalSlots,
    string OutPaletteResourceName,
    string AssembleSectionName);

internal sealed record AssembledZzmiMergedSkeletonPlan(
    string StoreResourceName,
    string PrevResourceName,
    int PrevArraySize,
    string AssembleSectionName,
    int TotalSlots,
    IReadOnlyList<AssembledZzmiMergedSkeletonDonorSpec> Donors,
    string AllReadyConditionExpr,
    IReadOnlyList<AssembledZzmsPaletteTargetSpec>? ZzmsTargets = null,
    bool EmitMergedStoreAssemble = true);

internal sealed record AssembledOffscreenBakePlan(
    V4OffscreenGraphicsBakePlan Source,
    string? PresentGuardExpr);

internal sealed record AssembledComputeBakePlan(
    V4HoistedComputeTextureBakePlan Source);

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
    public bool HasInPlaceVsCb1Borrow { get; set; }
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
    string? TargetSlot,
    IReadOnlyList<LoweredDrawOp>? Operations = null,
    bool NeedsSkinActiveGuard = false,
    bool AllowDuplicateHash = false);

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

// Phase 3 lowered draw IR discriminated union.
internal enum LoweredDrawPhase
{
    Normal = 0,
    Pre = 1,
    Post = 2
}

internal abstract record LoweredDrawOp;

internal sealed record AssignOp(
    LoweredDrawPhase Phase,
    string Target,
    string ValueExpr) : LoweredDrawOp;

internal sealed record PbTextureSlotOp(
    string PbSlotResource,
    string? TargetResourceRef) : LoweredDrawOp;

internal sealed record LegacyTextureSlotOp(
    LoweredDrawPhase Phase,
    int PsSlotNumber,
    string TargetResourceRef,
    bool GuardNonOutline = false,
    bool GuardWidthPositive = false) : LoweredDrawOp;

internal sealed record SetTexturesFlushOp(
    LoweredDrawPhase Phase = LoweredDrawPhase.Normal,
    int? CensorHint = null) : LoweredDrawOp;

internal sealed record ResourceBindOp(
    string TargetSlot,
    string ResourceRef,
    IReadOnlyList<LoweredDrawOp>? PrependedOps = null,
    bool TrackAsCurrent = false) : LoweredDrawOp;

internal sealed record DrawIndexedOp(
    int? Count,
    int Start = 0,
    int BaseVertex = 0) : LoweredDrawOp;

internal sealed record TtlParamOp(
    string PbVarOrResource,
    string ValueExpr) : LoweredDrawOp;

internal sealed record TtlDrawOp(
    int? Count,
    int? Start,
    int? BaseVertex,
    bool IsAuto) : LoweredDrawOp;

internal sealed record RfxParamOp(
    string PbVarOrResource,
    string ValueExpr) : LoweredDrawOp;

internal sealed record RfxRunOp : LoweredDrawOp;

internal sealed record RfxDrawOp(
    int? Count,
    int Start = 0,
    int BaseVertex = 0) : LoweredDrawOp;

internal sealed record RfxResetOp : LoweredDrawOp;

internal sealed record KmcParamOp(
    string PbVarOrResource,
    string ValueExpr) : LoweredDrawOp;

internal sealed record KmcClearOp : LoweredDrawOp;

internal sealed record KmcSetParamsOp : LoweredDrawOp;

internal sealed record KmcDrawOp(
    int? Count,
    int Start = 0,
    int BaseVertex = 0) : LoweredDrawOp;

internal sealed record KmcResetOp : LoweredDrawOp;

internal sealed record RunOp(
    LoweredDrawPhase Phase,
    string TargetSection) : LoweredDrawOp;

internal sealed record LoweredIfBranch(
    string? ConditionRaw,
    IniExprNode? ConditionAst,
    IReadOnlyList<LoweredDrawOp> Body);

internal sealed record IfChainOp(
    IReadOnlyList<LoweredIfBranch> Branches) : LoweredDrawOp;

internal sealed record VarDeclOp(
    bool IsLocal,
    string VariableName,
    string? InitialValueExpr) : LoweredDrawOp;

internal sealed record RawPassthroughOp(string Text) : LoweredDrawOp;

internal sealed record BorrowedSo0ScopeOp(
    int BorrowIndex,
    IReadOnlyList<LoweredDrawOp> Body) : LoweredDrawOp;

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
