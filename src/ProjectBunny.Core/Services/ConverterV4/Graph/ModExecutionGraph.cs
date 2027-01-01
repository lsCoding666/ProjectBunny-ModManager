using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Contracts;
using ProjectBunny.Core.Services.ConverterV4.Emit;
using ProjectBunny.Core.Services.ConverterV4.Reflection;

namespace ProjectBunny.Core.Services.ConverterV4.Graph;

internal sealed record ResourceGraphNode(
    string Name,
    string SourceIniPath,
    string BaseDirPosix,
    string? ResolvedVfsPath,
    long VfsByteLength,
    IReadOnlyDictionary<string, string> Properties,
    IniSectionNode Section);

internal sealed record V4PrecompiledShaderArtifact(
    string RelativePackagePath, // e.g. `shaders\v4_cs_CustomShader001.cso`
    byte[] Bytecode,
    bool IsSignedDxil);

internal sealed record V4SalvagedPsEpiloguePlan(
    string EpilogueRelativePath, // e.g. `shaders/pb_epilogue_a1b2c3d4.dxilp`
    IReadOnlyList<string> PreDrawCommonLines,
    IReadOnlyList<string> PostDrawResetLines,
    IReadOnlySet<int> ReferencedIniParamSlots);

internal sealed record V4AlbedoOpticsBinding(
    string EpilogueRelativePath, // e.g. `shaders/pb_albedo_optics_v1.dxilp`
    string GrazeResourceName,
    string FaceResourceName);

internal sealed record V4CopyBackMorphTarget(
    string OutPosResource,
    string BasePosResource,
    string TransformCmdListName,
    string CopyShaderName,
    string MorphShaderName,
    int UavSlot,
    int VertexCount,
    int FloatCount,
    int Dispatch64);

internal sealed record V4PreSkinMorphChain(
    string VbSectionName,
    string VbDx11Hash,
    string BasePositionResource,
    string MorphedOutputResource,
    string BlendResource,
    string? TexcoordResource,
    bool UsesRaw40SkinShader,
    IReadOnlyList<string> MorphCustomShaderNames,
    IReadOnlyList<IniStmtNode> PreSkinDriverStatements,
    IniSectionNode? EmittedMorphedBufferSection,
    IReadOnlyList<IniSectionNode> EmittedMorphShaderSections,
    IReadOnlyList<string> RequiredExtraResources);

internal sealed record V4PostSkinMorphChain(
    string VbSectionName,
    string VbDx11Hash,
    string SoResourceName,
    int VertexCount,
    string MorphCustomShaderName,
    string MorphInputSrvSlot,
    bool InputNeedsVb40ToU32Bridge,
    string MorphOutputUavSlot,
    bool OutputNeedsU32ToVb40Bridge,
    string? GuardConditionExpr,
    IniSectionNode EmittedMorphShaderSection,
    IReadOnlyList<string> RequiredExtraResources,
    bool InputTypedFormatIsFloat = false,
    bool OutputTypedFormatIsFloat = false);

internal sealed record V4BonePaletteRewritePass(
    int StartVertex,
    int VertexCount,
    bool UsesRewrittenPalette,
    string? RewriteShaderSectionName,
    string? CompiledRewriteCsRelPath,
    IniSectionNode? EmittedRewriteShaderSection,
    IReadOnlyList<string> RequiredExtraResources,
    IReadOnlyList<IniStmtNode>? WrappedDriverStatements = null);

internal sealed record V4BonePaletteRewriteChain(
    string VbSectionName,
    string VbDx11Hash,
    int MaxBoneSlots,
    IReadOnlyList<V4BonePaletteRewritePass> Passes,
    bool UsesStructuredBones48 = false);

internal sealed record V4SkeletonCaptureSource(
    string VbSectionName,
    string VbDx11Hash,
    string TargetBoneResource,
    int AssembleInputSlot);

internal sealed record V4MergedLbsTarget(
    string VbSectionName,
    string VbDx11Hash,
    string LbsCallerCommandListName,
    string InputPosResource,
    string InputBlendResource,
    string OutputSkinnedVbResource);

internal sealed record V4MultiPartSkeletonAssemblyChain(
    string ChainId,
    string AssembleShaderSectionName,
    string CompiledAssembleCsRelPath,
    string MergedBoneBufferResource,
    int MergedBoneDispatchX,
    IReadOnlyList<V4SkeletonCaptureSource> CaptureSources,
    IReadOnlyList<V4MergedLbsTarget> LbsTargets,
    IReadOnlyList<string> HoistedSectionNames);

internal sealed record V4OffscreenGraphicsBakePlan(
    string TriggerCommandListName,
    string? GuardConditionExpr,
    IReadOnlyList<IniStmtNode> SanitizedCommandListStatements,
    IReadOnlyList<IniSectionNode> EmittedBakeShaderSections,
    IReadOnlyList<string> RenderTargetResources,
    IReadOnlyList<string> InputSrvResources);

internal sealed record V4HoistedComputeTextureBakePlan(
    string SourceCommandListName,
    string HoistedCommandListName,
    string? CapturedSourceAliasResource,
    IReadOnlyList<IniStmtNode> HoistedCommandListStatements,
    IReadOnlyList<IniSectionNode> EmittedBakeShaderSections,
    string? ShadowedPbSlotResource = null,
    string? ShadowResourceName = null,
    bool AttachToAllSkinPrimaryParts = false);

internal sealed record V4ZzmiMergedSkeletonDonor(
    string VbSectionName,
    string VbDx11Hash,
    int Offset,
    int Count);

internal sealed record V4ZzmsMergedPartSpec(
    string VbDx11Hash,
    int TargetTableIndex,
    string ComponentsResourceName,
    int ComponentCount,
    int TotalSlots);

internal sealed record V4VbStreamPreSkinChain(
    string VbSectionName,
    string VbDx11Hash,
    string SafeStem,
    string BasePositionResource,
    string BasePositionVfsPath,
    string BaseBlendResource,
    string BaseBlendVfsPath,
    string? TexcoordResource,
    int VertexCount,
    string Vb0CurAliasName,
    string Vb2CurAliasName,
    string Vb0U32BaseResourceName,
    string Vb2U32BaseResourceName,
    bool ModifiesVb0,
    bool ModifiesVb2,
    IReadOnlyList<string> ShaderSectionNames,
    IReadOnlyList<IniSectionNode> EmittedWorkBufferSections,
    IReadOnlyList<IniSectionNode> EmittedShaderSections,
    IReadOnlyList<IniSectionNode> EmittedHelperCommandLists,
    IReadOnlyList<IniStmtNode> PreSkinDriverStatements,
    IReadOnlyList<string> RequiredExtraResources,
    bool IsAlreadyCustomSkinned = false,
    bool UsesFloat32WorkBuffer = false);

/// <summary>
/// Unified Mod Execution Graph (MEG) for Converter V4.
/// Owns parsed &amp; namespace-flattened AST documents, resource descriptors, call graph,
/// HLSL bytecode reflection classifications, ShaderRegex intents, and V4 compiler lowering plans.
/// </summary>
internal sealed class ModExecutionGraph
{
    public ModSourceVfs Vfs { get; }
    public string SourcePath { get; }
    public bool HasActiveInis { get; }
    public bool AnyDx12 { get; }
    public List<IniDocumentNode> Documents { get; private set; }
    public NamespaceResolutionResult NamespaceResolution { get; }
    public HlslPackageFlowContext FlowContext { get; private set; }
    public Dictionary<string, ResourceGraphNode> Resources { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ClassifiedCustomShaderInfo> ClassifiedShaders { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<MatchedShaderRegexIntent> ShaderRegexIntents { get; } = [];
    public Dictionary<string, HashSet<string>> CallGraph { get; } = new(StringComparer.OrdinalIgnoreCase);
    public V4DiagnosticCollector Diagnostics { get; } = new();

    // Cross-pass state & lowering plans
    public HashSet<string> PrunedSectionNames { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> LiftedAlbedoRegexNames { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> LiftedInlineRegexNames { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<int> RetainedInlineAuxPsSlots { get; } = new();
    public List<IniSectionNode> EmittedInlinePsShaderSections { get; } = [];
    public Dictionary<string, V4AlbedoOpticsBinding> AlbedoOpticsByBakeResource { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> PrunedDynamicIbResources { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> PrunedRuntimeVbResources { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> RetainedExtraResourceNames { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ExternalSeedResourceNames { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<V4ZzmiMergedSkeletonDonor> ZzmiMergedSkeletonDonors { get; } = [];
    public int ZzmiMergedSkeletonTotalSlots { get; set; }
    public List<V4ZzmsMergedPartSpec> ZzmsMergedPartSpecs { get; } = [];
    public HashSet<string> CustomPreSkinPaletteBypassVbHashes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> PreservedCbPatchAliases { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> MatCapArrayResourceNames { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<V4PrecompiledShaderArtifact> PrecompiledShaders { get; } = [];
    public Dictionary<string, V4PreSkinMorphChain> PreSkinMorphChainsByVbHash { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, V4PostSkinMorphChain> PostSkinMorphChainsByVbHash { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, V4BonePaletteRewriteChain> BonePaletteRewriteChainsByVbHash { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<V4MultiPartSkeletonAssemblyChain> MultiPartSkeletonAssemblyChains { get; } = [];
    public Dictionary<string, V4VbStreamPreSkinChain> VbStreamPreSkinChainsByVbHash { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, V4CopyBackMorphTarget> CopyBackMorphTargetsByOutPos { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<V4OffscreenGraphicsBakePlan> HoistedOffscreenGraphicsBakes { get; } = [];
    public List<V4HoistedComputeTextureBakePlan> HoistedComputeTextureBakes { get; } = [];
    public List<IniSectionNode> EmittedCbvPatchShaderSections { get; } = [];
    public List<IniSectionNode> EmittedStandaloneMorphShaderSections { get; } = [];
    public List<IniSectionNode> EmittedUiOverlayShaderSections { get; } = [];
    public Dictionary<string, (string FileName, byte[] Bytes)> SynthesizedTextureResources { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, V4SalvagedPsEpiloguePlan> SalvagedPsEpilogueByOverrideSection { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool RequiresCharColorFilterIndex1 { get; set; }
    public bool SuppressEmptyGlowMapOnPsT7 { get; set; }
    public int DebouncedLatchCount { get; set; }

    private ModExecutionGraph(
        ModSourceVfs vfs,
        string sourcePath,
        bool hasActiveInis,
        bool anyDx12,
        List<IniDocumentNode> documents,
        NamespaceResolutionResult nsRes,
        HlslPackageFlowContext flowContext)
    {
        Vfs = vfs;
        SourcePath = sourcePath;
        HasActiveInis = hasActiveInis;
        AnyDx12 = anyDx12;
        Documents = documents;
        NamespaceResolution = nsRes;
        FlowContext = flowContext;
    }

    public static ModExecutionGraph Build(ModSourceVfs vfs, string sourcePath)
    {
        var iniKeys = vfs.ListActiveIniPaths();
        if (iniKeys.Count == 0)
        {
            var emptyNs = new NamespaceResolutionResult(
                [],
                new Dictionary<string, IniResolvedSymbol>(StringComparer.OrdinalIgnoreCase),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            var emptyFlow = new HlslPackageFlowContext(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            return new ModExecutionGraph(vfs, sourcePath, hasActiveInis: false, anyDx12: false, [], emptyNs, emptyFlow);
        }

        var anyDx12 = false;
        var rawDocs = new List<IniDocumentNode>(iniKeys.Count);
        foreach (var iniKey in iniKeys)
        {
            if (!vfs.HasBytes(iniKey)) continue;
            var text = D3dxIniParser.DecodeUtf8(vfs.ReadBytes(iniKey));
            if (D3dxIniParser.HasDx12Marker(text))
            {
                anyDx12 = true;
            }
            rawDocs.Add(IniParser.Parse(text, iniKey));
        }

        if (anyDx12)
        {
            var dx12Ns = new NamespaceResolutionResult(
                rawDocs,
                new Dictionary<string, IniResolvedSymbol>(StringComparer.OrdinalIgnoreCase),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            var dx12Flow = HlslPackageFlowContext(rawDocs);
            return new ModExecutionGraph(vfs, sourcePath, hasActiveInis: true, anyDx12: true, rawDocs, dx12Ns, dx12Flow);
        }

        var strippedBundledTtlCount = StripBundledTtlLibraryDocuments(rawDocs);
        var synthesizedKatJigger = SynthesizeMissingSharedLibraries(vfs, rawDocs);

        var nsResolved = NamespaceResolver.ResolveAndFlatten(
            rawDocs,
            unwrapExternalManagerGuards: true,
            isolateMultiIniCollisions: true);
        var flatDocs = nsResolved.FlattenedDocuments.ToList();
        var flowCtx = HlslSemanticClassifier.CollectPackageFlowContext(flatDocs);

        var meg = new ModExecutionGraph(vfs, sourcePath, hasActiveInis: true, anyDx12: false, flatDocs, nsResolved, flowCtx);
        if (strippedBundledTtlCount > 0)
        {
            meg.Diagnostics.AddInfo(
                "V4_BUNDLED_TTLIB_STRIPPED",
                nameof(ModExecutionGraph),
                null,
                $"已自动剥离 Mod 目录内嵌的 {strippedBundledTtlCount} 个 DX11 TTLib 库 INI（保留 Mod 对 CommandList\\TTL\\Draw 的调用，交由 DX12 原生 CommandList\\PB\\TTLDraw 承载）。");
        }
        if (synthesizedKatJigger)
        {
            meg.Diagnostics.AddInfo(
                "V4_SHARED_LIBRARY_SYNTHESIZED",
                nameof(ModExecutionGraph),
                "KatJiggerPhysic",
                "已自动挂载内置共享物理库 KatJiggerPhysic（MPhysics 实时骨骼弹簧物理），无需手动合入外部依赖包。");
        }
        if (nsResolved.UnwrappedExternalManagerGuards)
        {
            meg.Diagnostics.AddInfo(
                "V4_UNWRAPPED_EXTERNAL_MANAGER_GUARDS",
                "NamespaceResolver",
                null,
                "已自动剥离第三方 DX11 管理器槽位条件包装（managed_slot_id / modmanageragl），恢复独立运行与热键响应。");
        }

        var stageCache = new Dictionary<(string VfsPath, HlslStageKind Stage), HlslStageReflection>();
        var sm6Cache = new Dictionary<(string VfsPath, HlslStageKind Stage), DxcSm6CompileResult>();

        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind == IniSectionKind.CustomShader)
                {
                    var classified = HlslSemanticClassifier.TryClassifySection(
                        vfs,
                        doc,
                        sec,
                        stageCache,
                        sm6Cache,
                        flowCtx.TaintedGameResources,
                        verifySm6WithDxc: true,
                        flowContext: flowCtx);
                    if (classified is not null)
                    {
                        meg.ClassifiedShaders[sec.Name] = classified;
                    }
                }
            }
        }

        meg.ShaderRegexIntents.AddRange(ShaderRegexIntentMatcher.AnalyzeDocuments(meg.Documents));
        meg.RebuildIndices();
        return meg;
    }

    private static HlslPackageFlowContext HlslPackageFlowContext(List<IniDocumentNode> rawDocs) =>
        HlslSemanticClassifier.CollectPackageFlowContext(rawDocs);

    private static int StripBundledTtlLibraryDocuments(List<IniDocumentNode> rawDocs)
    {
        if (rawDocs.Count < 2)
        {
            return 0;
        }

        var ttlDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ttlIndices = new HashSet<int>();

        for (var i = 0; i < rawDocs.Count; i++)
        {
            var ns = rawDocs[i].DeclaredNamespace?.Trim();
            if (!string.IsNullOrEmpty(ns)
                && (ns.Equals("TTL", StringComparison.OrdinalIgnoreCase)
                    || ns.Equals("TTLib", StringComparison.OrdinalIgnoreCase)))
            {
                ttlIndices.Add(i);
                if (!string.IsNullOrEmpty(rawDocs[i].BaseDirPosix))
                {
                    ttlDirs.Add(rawDocs[i].BaseDirPosix);
                }
            }
        }

        if (ttlIndices.Count == 0)
        {
            return 0;
        }

        // Also strip include-only wrapper INIs living inside the same bundled TTLib directory (e.g. TTLib/Includes.ini).
        for (var i = 0; i < rawDocs.Count; i++)
        {
            if (ttlIndices.Contains(i)) continue;
            var doc = rawDocs[i];
            if (!string.IsNullOrEmpty(doc.BaseDirPosix)
                && ttlDirs.Contains(doc.BaseDirPosix)
                && doc.Sections.Count > 0
                && doc.Sections.All(s => s.Kind == IniSectionKind.Include))
            {
                ttlIndices.Add(i);
            }
        }

        // Only strip bundled TTLib if there is at least one non-library Mod INI remaining.
        if (ttlIndices.Count >= rawDocs.Count)
        {
            return 0;
        }

        var kept = new List<IniDocumentNode>(rawDocs.Count - ttlIndices.Count);
        for (var i = 0; i < rawDocs.Count; i++)
        {
            if (!ttlIndices.Contains(i))
            {
                kept.Add(rawDocs[i]);
            }
        }

        var removedCount = ttlIndices.Count;
        rawDocs.Clear();
        rawDocs.AddRange(kept);
        return removedCount;
    }

    private static bool SynthesizeMissingSharedLibraries(ModSourceVfs vfs, List<IniDocumentNode> rawDocs)
    {
        if (rawDocs.Count == 0)
        {
            return false;
        }

        var hasKatJiggerNs = rawDocs.Any(d =>
            string.Equals(d.DeclaredNamespace?.Trim(), "KatJiggerPhysic", StringComparison.OrdinalIgnoreCase));
        if (hasKatJiggerNs)
        {
            return false;
        }

        var referencesKatJigger = false;
        foreach (var doc in rawDocs)
        {
            if (!vfs.HasBytes(doc.SourcePath)) continue;
            var rawText = D3dxIniParser.DecodeUtf8(vfs.ReadBytes(doc.SourcePath));
            if (System.Text.RegularExpressions.Regex.IsMatch(
                    rawText,
                    @"(?:CommandList|Resource|\$)\\KatJiggerPhysic\\",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                referencesKatJigger = true;
                break;
            }
        }

        if (!referencesKatJigger)
        {
            return false;
        }

        var asm = typeof(ModExecutionGraph).Assembly;
        using var iniStream = asm.GetManifestResourceStream("ProjectBunny.Core.Resources.SharedLibraries.KatJiggerPhysic.ini");
        using var hlslStream = asm.GetManifestResourceStream("ProjectBunny.Core.Resources.SharedLibraries.KatJiggerPhysic.hlsl");
        if (iniStream is null || hlslStream is null)
        {
            return false;
        }

        byte[] iniBytes;
        byte[] hlslBytes;
        using (var ms = new MemoryStream())
        {
            iniStream.CopyTo(ms);
            iniBytes = ms.ToArray();
        }
        using (var ms = new MemoryStream())
        {
            hlslStream.CopyTo(ms);
            hlslBytes = ms.ToArray();
        }

        const string synthIniPath = "__pb_shared__/KatJiggerPhysic/KatJiggerPhysic.ini";
        const string synthHlslPath = "__pb_shared__/KatJiggerPhysic/KatJiggerPhysic.hlsl";
        vfs.InjectMemoryEntry(synthIniPath, iniBytes);
        vfs.InjectMemoryEntry(synthHlslPath, hlslBytes);
        rawDocs.Add(IniParser.Parse(D3dxIniParser.DecodeUtf8(iniBytes), synthIniPath));
        return true;
    }

    public void UpdateDocuments(List<IniDocumentNode> newDocs)
    {
        Documents = newDocs;
        RebuildIndices();
    }

    public void RebuildIndices()
    {
        Resources.Clear();
        CallGraph.Clear();

        foreach (var doc in Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind == IniSectionKind.Resource)
                {
                    var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var stmt in sec.Statements)
                    {
                        if (stmt is IniAssignmentStmt a)
                        {
                            props[a.LeftTarget.Trim()] = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                        }
                    }

                    string? resolvedVfs = null;
                    long byteLen = 0;
                    if (props.TryGetValue("filename", out var rawFile) && !string.IsNullOrWhiteSpace(rawFile))
                    {
                        resolvedVfs = Vfs.ResolvePath(doc.BaseDirPosix, rawFile);
                        if (resolvedVfs is not null)
                        {
                            byteLen = Vfs.GetEntryLength(resolvedVfs);
                        }
                    }

                    Resources[sec.Name] = new ResourceGraphNode(
                        sec.Name,
                        doc.SourcePath,
                        doc.BaseDirPosix,
                        resolvedVfs,
                        byteLen,
                        props,
                        sec);
                }
                else
                {
                    var callees = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    CollectRunTargets(sec.Statements, callees);
                    CallGraph[sec.Name] = callees;
                }
            }
        }

        FlowContext = HlslSemanticClassifier.CollectPackageFlowContext(Documents);
    }

    public (IniDocumentNode Doc, IniSectionNode Section)? FindSection(string sectionName)
    {
        foreach (var doc in Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Name.Equals(sectionName, StringComparison.OrdinalIgnoreCase))
                {
                    return (doc, sec);
                }
            }
        }
        return null;
    }

    public void ReplaceSectionStatements(IniSectionNode targetSection, IReadOnlyList<IniStmtNode> newStatements)
    {
        var updatedDocs = new List<IniDocumentNode>(Documents.Count);
        foreach (var doc in Documents)
        {
            var changed = false;
            var newSecs = new List<IniSectionNode>(doc.Sections.Count);
            foreach (var sec in doc.Sections)
            {
                if (ReferenceEquals(sec, targetSection))
                {
                    newSecs.Add(sec with { Statements = newStatements });
                    changed = true;
                }
                else
                {
                    newSecs.Add(sec);
                }
            }
            updatedDocs.Add(changed ? doc with { Sections = newSecs } : doc);
        }
        UpdateDocuments(updatedDocs);
    }

    public void ReplaceSectionStatements(string sectionName, IReadOnlyList<IniStmtNode> newStatements)
    {
        var updatedDocs = new List<IniDocumentNode>(Documents.Count);
        foreach (var doc in Documents)
        {
            var changed = false;
            var newSecs = new List<IniSectionNode>(doc.Sections.Count);
            foreach (var sec in doc.Sections)
            {
                if (sec.Name.Equals(sectionName, StringComparison.OrdinalIgnoreCase))
                {
                    newSecs.Add(sec with { Statements = newStatements });
                    changed = true;
                }
                else
                {
                    newSecs.Add(sec);
                }
            }
            updatedDocs.Add(changed ? doc with { Sections = newSecs } : doc);
        }
        UpdateDocuments(updatedDocs);
    }

    public void RemoveSectionsWhere(Func<IniSectionNode, bool> predicate)
    {
        var updatedDocs = new List<IniDocumentNode>(Documents.Count);
        foreach (var doc in Documents)
        {
            var kept = doc.Sections.Where(s => !predicate(s)).ToList();
            updatedDocs.Add(kept.Count == doc.Sections.Count ? doc : doc with { Sections = kept });
        }
        UpdateDocuments(updatedDocs);
    }

    public string? TryPrecompileShaderToSm6Cso(
        string baseDirPosix,
        string rawShaderRef,
        HlslStageKind stage,
        string artifactStem,
        Func<byte[], byte[]>? sourceTransform = null)
    {
        var vfsPath = Vfs.ResolvePath(baseDirPosix, rawShaderRef);
        if (vfsPath is null || !Vfs.HasBytes(vfsPath))
        {
            return null;
        }

        var rawBytes = Vfs.ReadBytes(vfsPath);
        if (DxcCompilerInterop.IsDxilContainer(rawBytes, out var existingSigned))
        {
            var relExisting = $@"shaders\{artifactStem}.cso";
            RegisterPrecompiledArtifact(relExisting, rawBytes, existingSigned);
            return relExisting;
        }

        if (sourceTransform is not null)
        {
            rawBytes = sourceTransform(rawBytes);
        }

        var shaderDir = Dx11IniSyntax.GetPosixParent(vfsPath);
        var res = DxcCompilerInterop.CompileToSm6(
            rawBytes,
            vfsPath,
            stage,
            entryPoint: "main",
            includeResolver: incRel =>
            {
                var resolvedInc = Vfs.ResolvePath(shaderDir, incRel) ?? Vfs.ResolvePath(baseDirPosix, incRel);
                if (resolvedInc is null || !Vfs.HasBytes(resolvedInc))
                {
                    return null;
                }
                var incBytes = Vfs.ReadBytes(resolvedInc);
                return sourceTransform is not null ? sourceTransform(incBytes) : incBytes;
            });

        if (!res.Succeeded || res.DxilBytecode is null)
        {
            return null;
        }

        var relOut = $@"shaders\{artifactStem}.cso";
        RegisterPrecompiledArtifact(relOut, res.DxilBytecode, res.SignedDxil);
        return relOut;
    }

    public void RegisterPrecompiledArtifact(string relPath, byte[] bytes, bool signed)
    {
        if (PrecompiledShaders.Any(x => x.RelativePackagePath.Equals(relPath, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }
        PrecompiledShaders.Add(new V4PrecompiledShaderArtifact(relPath, bytes, signed));
    }

    public static void CollectRunTargets(IReadOnlyList<IniStmtNode> stmts, HashSet<string> targets)
    {
        foreach (var s in stmts)
        {
            if (s is IniRunStmt r)
            {
                targets.Add(r.TargetSection.Trim());
            }
            else if (s is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    CollectRunTargets(br.Body, targets);
                }
            }
        }
    }
}
