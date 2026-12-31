namespace ProjectBunny.Core.Models;

public enum AutoConvertReadiness
{
    AlreadyDx12,
    Ready,
    ReadyWithWarnings,
    NeedsManualOrAi
}

public enum ConverterEngineVersion
{
    V3 = 3,
    V4 = 4
}

public enum TextureCompressionMode
{
    Off = 0,
    Balanced = 1,
    Compact = 2
}

public sealed record TextureOptimizationSummary(
    string Mode,
    int TotalTextures,
    int Tier1MipStrippedCount,
    int Tier2Bc7EncodedCount,
    int SkippedCount,
    long OriginalBytes,
    long OptimizedBytes,
    long ElapsedMs,
    bool TexconvAvailable)
{
    public long SavedBytes => Math.Max(0, OriginalBytes - OptimizedBytes);
    public double SavedPercent => OriginalBytes > 0 ? SavedBytes * 100.0 / OriginalBytes : 0.0;
}

public sealed record MatchedMeshPlan(
    string SourceIni,
    string SourceSection,
    string Dx11Hash,
    string PartId,
    string SubpartName,
    string Dx12IbHash,
    int MatchFirstIndex,
    int MatchIndexCount,
    bool HasPreSkin,
    int BlendStride,
    string? PositionResource,
    string? BlendResource,
    string? TexcoordResource,
    string? IndexResource);

public sealed record AutoConvertPreflightReport(
    AutoConvertReadiness Readiness,
    string SourcePath,
    SkinMatchResult? MatchedSkin,
    int MatchedMeshCount,
    int UnmatchedMeshCount,
    int PureTextureOverrideCount,
    bool HasCustomHlslShader,
    IReadOnlyList<string> BlockingReasons,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<MatchedMeshPlan> MeshPlans,
    bool IsUiTexturePack = false,
    int DynamicUiOverrideCount = 0,
    int RemappedCharacterProbeCount = 0);

public sealed record ResolvedAutoConvertPreflight(
    AutoConvertPreflightReport Report,
    ConverterEngineVersion SelectedEngine,
    bool EscalatedFromV3 = false);

public sealed record AutoConvertOptions(
    string? ModId = null,
    string? ModName = null,
    string? CharacterOverride = null,
    string? SkinOverride = null,
    string? SourceUrl = null,
    string? PreviewImagePath = null,
    string? Notes = null,
    bool AllowPartialUnmatchedMeshes = true,
    bool UseSharedCoreFallbackResources = true,
    ConverterEngineVersion EngineVersion = ConverterEngineVersion.V3,
    bool EnableProfileAutoLearn = true,
    TextureCompressionMode TextureCompression = TextureCompressionMode.Off);

public sealed record AutoConvertResult(
    bool Success,
    string Message,
    string? OutputDx12ZipPath,
    SkinMatchResult? MatchedSkin,
    AutoConvertPreflightReport? Preflight,
    ModDiagnosticReport? Diagnostics,
    IReadOnlyList<string>? Warnings = null,
    TextureOptimizationSummary? TextureOptimization = null);

public sealed record LocalPackageStagingInspection(
    string SourcePath,
    string FileName,
    long FileSize,
    string SuggestedName,
    string? SuggestedCharacterId,
    string? SuggestedCharacterNameZh,
    string? SuggestedCharacterNameEn,
    string? SuggestedAuthor,
    string? SuggestedSourceUrl,
    string? SuggestedNotes,
    byte[]? EmbeddedPreviewBytes,
    string? EmbeddedPreviewExtension,
    AutoConvertPreflightReport Preflight,
    ConverterEngineVersion SuggestedEngine = ConverterEngineVersion.V3);
