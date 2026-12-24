namespace ProjectBunny.Core.Services.ConverterV4.Reflection;

public enum HlslStageKind
{
    Vertex = 0,
    Pixel = 1,
    Compute = 2,
    Geometry = 3,
    Hull = 4,
    Domain = 5
}

public enum HlslResourceKind
{
    ConstantBuffer = 0, // D3D_SIT_CBUFFER
    TBuffer = 1,        // D3D_SIT_TBUFFER
    Texture = 2,        // D3D_SIT_TEXTURE (includes Typed Buffer<T> and Texture2D*)
    Sampler = 3,        // D3D_SIT_SAMPLER
    UavRwTyped = 4,     // D3D_SIT_UAV_RWTYPED (includes RWBuffer<T> and RWTexture2D*)
    Structured = 5,     // D3D_SIT_STRUCTURED
    UavRwStructured = 6,// D3D_SIT_UAV_RWSTRUCTURED
    ByteAddress = 7,    // D3D_SIT_BYTEADDRESS
    UavRwByteAddress = 8,// D3D_SIT_UAV_RWBYTEADDRESS
    UavAppendStructured = 9,
    UavConsumeStructured = 10,
    UavRwStructuredWithCounter = 11,
    Other = 99
}

public enum HlslSrvDimension
{
    Unknown = 0,
    Buffer = 1,
    Texture1D = 2,
    Texture1DArray = 3,
    Texture2D = 4,
    Texture2DArray = 5,
    Texture2DMS = 6,
    Texture2DMSArray = 7,
    Texture3D = 8,
    TextureCube = 9,
    TextureCubeArray = 10,
    BufferEx = 11
}

public sealed record HlslBoundResourceDesc(
    string Name,
    HlslResourceKind Kind,
    uint BindPoint,
    uint BindCount,
    HlslSrvDimension Dimension,
    uint NumSamplesOrStride,
    uint ReturnType);

public sealed record HlslCBufferVarDesc(
    string Name,
    uint StartOffset,
    uint SizeBytes);

public sealed record HlslCBufferDesc(
    string Name,
    uint SizeBytes,
    IReadOnlyList<HlslCBufferVarDesc> Variables);

public sealed record HlslStageReflection(
    HlslStageKind Stage,
    string EntryPoint,
    string SourceVfsPath,
    bool CompileSucceeded,
    string? CompileError,
    (uint X, uint Y, uint Z) ThreadGroupSize,
    uint InputParameterCount,
    uint OutputParameterCount,
    IReadOnlyList<string> OutputSemantics,
    IReadOnlyList<HlslBoundResourceDesc> BoundResources,
    IReadOnlyList<HlslCBufferDesc> ConstantBuffers);

public enum HlslSemanticCategory
{
    CompileFailed = 0,
    UiOverlay2D,
    SelfContainedOffscreenBake,
    VertexMorphCompute,
    BonePaletteRewriteCompute,
    BonePaletteAssembleCompute,
    MergedSkeletonLbsCompute,
    CbvPatchCompute,
    CustomLbsSkinning,
    DynamicIbOrTopologyCompute,
    SelfContainedAuxiliaryShader,
    GameCbCoupledEffect,
    GeometryStageEffect
}

public sealed record ClassifiedCustomShaderInfo(
    string SectionName,
    string SourceIniPath,
    HlslSemanticCategory Category,
    string Reason,
    IReadOnlyList<HlslStageReflection> StageReflections,
    bool ReadsIniParamsSlot120,
    IReadOnlyList<uint> ReadCBufferSlots,
    IReadOnlyList<uint> ReadSrvSlots,
    IReadOnlyList<uint> WrittenUavSlots,
    bool TargetsBackbufferViewport,
    bool Sm6Checked = false,
    bool Sm6CompileSucceeded = false,
    bool Sm6SignedDxil = false,
    bool Sm6UsedNormalization = false,
    string? Sm6CompileError = null)
{
    public static bool IsPortableSelfContainedCategory(HlslSemanticCategory category) =>
        category is HlslSemanticCategory.UiOverlay2D
            or HlslSemanticCategory.SelfContainedOffscreenBake
            or HlslSemanticCategory.VertexMorphCompute
            or HlslSemanticCategory.BonePaletteRewriteCompute
            or HlslSemanticCategory.BonePaletteAssembleCompute
            or HlslSemanticCategory.MergedSkeletonLbsCompute
            or HlslSemanticCategory.CbvPatchCompute
            or HlslSemanticCategory.DynamicIbOrTopologyCompute
            or HlslSemanticCategory.SelfContainedAuxiliaryShader;
}
