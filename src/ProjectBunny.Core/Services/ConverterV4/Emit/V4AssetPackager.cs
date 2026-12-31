using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Graph;

namespace ProjectBunny.Core.Services.ConverterV4.Emit;

internal sealed record MaterializedSo0Merge(
    string ConsumerPreSkinOutRes,
    IReadOnlyList<MaterializedSo0Step> Steps,
    string FinalOutResName,
    string MergedTexcoordResName,
    string MergedTexcoordFileName,
    int TexcoordStride,
    string MergedBlendResName,
    string MergedBlendFileName,
    int BlendStride,
    string MergedIndexResName,
    string MergedIndexFileName,
    string MergedIndexFormat);

internal sealed record MaterializedSo0Step(
    string ShaderName,
    string ShaderFile,
    string SrcResName,
    string ProdResName,
    string? GatherResName,
    string? GatherFileName,
    string OutResName,
    int OutVertexCount,
    int GroupsX);

internal sealed record MaterializedIbEntry(
    string SourceResName,
    string OutputResName,
    string RelPath,
    string DxgiFormat);

internal sealed record MaterializedDrawAssets(
    int DrawIndex,
    MaterializedSo0Merge? So0Merge,
    MaterializedIbEntry? MergedMultiIb,
    IReadOnlyList<MaterializedIbEntry> IndividualIbs,
    IReadOnlyDictionary<string, string> IbRenameMap,
    IReadOnlyDictionary<(int Count, int Start, int Base), (int Count, int Start, int Base)>? SingleIbDrawRemap,
    IReadOnlyList<MaterializedBorrowedAssets> BorrowedDraws,
    IReadOnlyList<(string OutputResName, int Stride, string RelPath)> AuxVb1Entries,
    IReadOnlyDictionary<string, string> Vb1RenameMap);

internal sealed record MaterializedBorrowedAssets(
    int BorrowIndex,
    BorrowedDrawPlan Borrowed,
    string ProducerSkinnedOutRes,
    string? ProducerTexcoordBlock,
    string? ProducerBlendBlock,
    IReadOnlyList<MaterializedIbEntry> IbEntries,
    IReadOnlyDictionary<string, string> IbRenameMap,
    IReadOnlyDictionary<(int Count, int Start, int Base), (int Count, int Start, int Base)>? DrawRemap);

internal sealed record MaterializedResourceEntry(
    string ResourceName,
    string? RelFilePath,
    bool IsBuffer,
    IReadOnlyDictionary<string, string> Properties,
    string? RawPayloadBody,
    bool IsRwTexture2D,
    string? RwTexType);

internal sealed class V4AssetManifest
{
    public required string ModId { get; init; }
    public required string ModDisplayName { get; init; }
    public required string EngineTag { get; init; }
    public Dictionary<string, string> PreSkinPosPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> PreSkinBlendPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> PreSkinTexcoordPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> LiveMorphResPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> ShapeKeyResPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> VbStreamPosFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> VbStreamBlendFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> AllKnownVb1RenameMap { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> AllKnownVb2RenameMap { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> EmittedAuxVb1Resources { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> EmittedAuxIbResources { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<MaterializedDrawAssets> DrawAssets { get; } = [];
    public Dictionary<string, List<(string OutputResName, int Stride, string RelPath)>> HelperAuxVb1ByCmd { get; }
        = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, Dictionary<string, string>> HelperVb1RenameByCmd { get; }
        = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<(string OutputResName, string DxgiFormat, string RelPath)>> HelperAuxIbByCmd { get; }
        = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, Dictionary<string, string>> HelperIbRenameByCmd { get; }
        = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, (string VsRel, string PsRel)> UiShaderRelPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> TexComputeShaderFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<MaterializedResourceEntry> LiveResources { get; } = [];
    public bool EmitFlatNormalMap { get; set; }
    public bool EmitEmptyGlowMap { get; set; }
    public TextureOptimizationSummary? TextureOptimization { get; set; }
}

/// <summary>
/// Phase 4 asset materializer &amp; packager.
/// Owns ALL disk I/O, binary buffer upgrades (<see cref="Dx11AssetUpgrader"/>), asset deduplication,
/// precompiled SM6 <c>.cso</c> materialization, HLSL normalization, preview image copy,
/// <c>dx12-mod.json</c>, and <c>.conversion-report.json</c>.
/// </summary>
internal static class V4AssetPackager
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly JsonSerializerOptions ReportJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static V4AssetManifest MaterializeAssets(
        V4CompiledPlan plan,
        string pkgRoot,
        string shadersDir,
        AutoConvertOptions options)
    {
        var meg = plan.Graph;
        var vfs = meg.Vfs;
        var profile = plan.SelectedProfile;
        var skin = plan.SelectedSkin;

        var meshesDir = Path.Combine(pkgRoot, "PortMeshes");
        var texDir = Path.Combine(pkgRoot, "PortTextures");
        var outShadersDir = Path.Combine(pkgRoot, "shaders");
        Directory.CreateDirectory(meshesDir);
        Directory.CreateDirectory(texDir);
        Directory.CreateDirectory(outShadersDir);

        var modDisplayName = !string.IsNullOrWhiteSpace(options.ModName)
            ? options.ModName.Trim()
            : Path.GetFileNameWithoutExtension(plan.Report.SourcePath);
        var engineTag = options.EngineVersion == ConverterEngineVersion.V4 ? "v4" : "v3";
        var modId = !string.IsNullOrWhiteSpace(options.ModId)
            ? CharacterProfileService.NormalizeAsciiModId(options.ModId)
            : CharacterProfileService.NormalizeAsciiModId(
                $"{profile.Id}-{modDisplayName}",
                hashSeed: $"{profile.Id}:{modDisplayName}",
                suffix: engineTag);

        var manifest = new V4AssetManifest
        {
            ModId = modId,
            ModDisplayName = modDisplayName,
            EngineTag = engineTag
        };

        var copiedAssets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var copiedContentHashes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        string WriteAssetBytes(string dedupKey, string desiredFileName, string subFolder, string outDir, byte[] bytes)
        {
            if (copiedAssets.TryGetValue(dedupKey, out var existing))
            {
                return existing;
            }

            var safeName = Dx11IniSyntax.SanitizeFileName(desiredFileName);
            var candidate = Path.Combine(outDir, safeName);
            var contentHash = SHA256.HashData(bytes);
            if (File.Exists(candidate))
            {
                var existingHash = copiedContentHashes.TryGetValue(candidate, out var cachedHash)
                    ? cachedHash
                    : SHA256.HashData(File.ReadAllBytes(candidate));
                copiedContentHashes[candidate] = existingHash;
                if (!existingHash.AsSpan().SequenceEqual(contentHash))
                {
                    var stem = Path.GetFileNameWithoutExtension(safeName);
                    var ext = Path.GetExtension(safeName);
                    var shortHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dedupKey)))[..6].ToLowerInvariant();
                    safeName = $"{stem}_{shortHash}{ext}";
                    candidate = Path.Combine(outDir, safeName);
                    File.WriteAllBytes(candidate, bytes);
                    copiedContentHashes[candidate] = contentHash;
                }
            }
            else
            {
                File.WriteAllBytes(candidate, bytes);
                copiedContentHashes[candidate] = contentHash;
            }

            var rel = $@"{subFolder}\{safeName}";
            copiedAssets[dedupKey] = rel;
            return rel;
        }

        string CopyAsset(string vfsPath, string subFolder, string outDir)
        {
            if (copiedAssets.TryGetValue(vfsPath, out var existing))
            {
                return existing;
            }

            var fileName = Path.GetFileName(vfsPath.Replace('/', Path.DirectorySeparatorChar));
            var bytes = vfs.ReadBytes(vfsPath);
            return WriteAssetBytes(vfsPath, fileName, subFolder, outDir, bytes);
        }

        (string RelPath, int EffectiveStride) CopyOrUpgradeTexcoord(string tcVfsPath, int rawTcStride, string partId)
        {
            if (partId.Equals("Face", StringComparison.OrdinalIgnoreCase) && rawTcStride == 36)
            {
                var cacheKey = $"face48:{tcVfsPath}";
                if (copiedAssets.TryGetValue(cacheKey, out var existing))
                {
                    return (existing, 48);
                }
                var rawTcBytes = vfs.ReadBytes(tcVfsPath);
                if (rawTcBytes.Length > 0 && rawTcBytes.Length % 36 == 0)
                {
                    var upgraded = Dx11AssetUpgrader.UpgradeLegacyFaceTexcoord36To48(rawTcBytes);
                    var safeStem = Dx11IniSyntax.SanitizeFileName(Path.GetFileNameWithoutExtension(tcVfsPath.Replace('/', Path.DirectorySeparatorChar)));
                    var fileName = safeStem + "_v34_48.buf";
                    var candidate = Path.Combine(meshesDir, fileName);
                    if (File.Exists(candidate))
                    {
                        var shortHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tcVfsPath)))[..6].ToLowerInvariant();
                        fileName = $"{safeStem}_{shortHash}_v34_48.buf";
                        candidate = Path.Combine(meshesDir, fileName);
                    }
                    File.WriteAllBytes(candidate, upgraded);
                    var rel = $@"PortMeshes\{fileName}";
                    copiedAssets[cacheKey] = rel;
                    return (rel, 48);
                }
            }
            return (CopyAsset(tcVfsPath, "PortMeshes", meshesDir), rawTcStride);
        }

        // 1. Materialize all V4 DXC-precompiled retail-signed SM6 `.cso` artifacts.
        foreach (var art in meg.PrecompiledShaders)
        {
            var dst = Path.Combine(pkgRoot, art.RelativePackagePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.WriteAllBytes(dst, art.Bytecode);
        }

        // 2. Materialize PreSkin buffers & VbStream/LiveMorph/ShapeKey assets.
        var preSkinByKey = new Dictionary<string, AssembledPreSkinPlan>(StringComparer.OrdinalIgnoreCase);
        foreach (var psPlan in plan.PreSkinPlans)
        {
            var asm = psPlan.Assembly;
            if (asm is null) continue;
            preSkinByKey[asm.PreSkinKey] = asm;

            foreach (var v in asm.Variants)
            {
                manifest.PreSkinPosPaths[v.BasePosResName] = CopyAsset(v.PosVfsPath, "PortMeshes", meshesDir);
                manifest.AllKnownVb2RenameMap[v.Pair.BlendResource] = v.BlendResName;

                string blendRel;
                if (v.BlendUpgradeKind == PreSkinBlendUpgradeKind.CompactTo32)
                {
                    var upgradedBlend = Dx11AssetUpgrader.UpgradeCompactBlendTo32(vfs.ReadBytes(v.BlendVfsPath), v.RawBlendStride, v.EffectiveBoneLimit);
                    var stem = Path.GetFileNameWithoutExtension(Dx11IniSyntax.SanitizeFileName(Path.GetFileName(v.BlendVfsPath.Replace('/', Path.DirectorySeparatorChar))));
                    var fileName = $"{stem}_32b.buf";
                    var outPath = Path.Combine(meshesDir, fileName);
                    if (File.Exists(outPath))
                    {
                        var shortHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(v.BlendVfsPath)))[..6].ToLowerInvariant();
                        fileName = $"{stem}_{shortHash}_32b.buf";
                        outPath = Path.Combine(meshesDir, fileName);
                    }
                    File.WriteAllBytes(outPath, upgradedBlend);
                    blendRel = $@"PortMeshes\{fileName}";
                }
                else if (v.BlendUpgradeKind == PreSkinBlendUpgradeKind.Sanitize32Bounds && v.EffectiveBoneLimit is int liveBones)
                {
                    var (sanitizedBlend, sanitizedVerts) = Dx11AssetUpgrader.SanitizeBlend32OutOfBounds(vfs.ReadBytes(v.BlendVfsPath), liveBones);
                    if (sanitizedVerts > 0)
                    {
                        var stem = Path.GetFileNameWithoutExtension(Dx11IniSyntax.SanitizeFileName(Path.GetFileName(v.BlendVfsPath.Replace('/', Path.DirectorySeparatorChar))));
                        var fileName = $"{stem}_sanitized.buf";
                        var outPath = Path.Combine(meshesDir, fileName);
                        if (File.Exists(outPath))
                        {
                            var shortHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(v.BlendVfsPath)))[..6].ToLowerInvariant();
                            fileName = $"{stem}_{shortHash}_sanitized.buf";
                            outPath = Path.Combine(meshesDir, fileName);
                        }
                        File.WriteAllBytes(outPath, sanitizedBlend);
                        blendRel = $@"PortMeshes\{fileName}";
                    }
                    else
                    {
                        blendRel = CopyAsset(v.BlendVfsPath, "PortMeshes", meshesDir);
                    }
                }
                else
                {
                    blendRel = CopyAsset(v.BlendVfsPath, "PortMeshes", meshesDir);
                }
                manifest.PreSkinBlendPaths[v.BlendResName] = blendRel;

                if (v.LiveMorph is { } lm)
                {
                    foreach (var s in lm.RecoverExtraSrvs)
                    {
                        manifest.LiveMorphResPaths[s.OutResName] = CopyAsset(s.VfsPath, "PortMeshes", meshesDir);
                    }
                    foreach (var s in lm.ApplyExtraSrvs)
                    {
                        manifest.LiveMorphResPaths[s.OutResName] = CopyAsset(s.VfsPath, "PortMeshes", meshesDir);
                    }
                    var rawRecover = D3dxIniParser.DecodeUtf8(vfs.ReadBytes(lm.Pipeline.RecoverHlslVfsPath));
                    var rewrittenRecover = HlslDx12Shim.RewriteRecoverHlslForNativeCsT0(rawRecover, lm.Pipeline.RecoverTargetSlot, lm.SlotDims);
                    File.WriteAllText(Path.Combine(outShadersDir, lm.RecoverHlslFile), rewrittenRecover, new UTF8Encoding(false));
                    File.WriteAllBytes(Path.Combine(outShadersDir, lm.ApplyHlslFile), vfs.ReadBytes(lm.Pipeline.ApplyHlslVfsPath));
                }

                if (v.ShapeKey is { } sk)
                {
                    var copiedShapeVfs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var step in sk.Steps)
                    {
                        if (!manifest.ShapeKeyResPaths.ContainsKey(step.ShapeOutResName))
                        {
                            manifest.ShapeKeyResPaths[step.ShapeOutResName] = CopyAsset(step.ShapeVfsPath, "PortMeshes", meshesDir);
                            copiedShapeVfs.Add(step.ShapeVfsPath);
                        }
                    }
                }
            }

            foreach (var tc in asm.TexcoordVariants)
            {
                var (tcRel, _) = CopyOrUpgradeTexcoord(tc.VfsPath, tc.RawStride, asm.PartId);
                manifest.PreSkinTexcoordPaths[tc.OutputResName] = tcRel;
                manifest.AllKnownVb1RenameMap[tc.SourceResName] = tc.OutputResName;
            }

            if (asm.VbStream is { } vs)
            {
                File.WriteAllBytes(Path.Combine(meshesDir, vs.PosOutFileName), vfs.ReadBytes(vs.Chain.BasePositionVfsPath));
                File.WriteAllBytes(Path.Combine(meshesDir, vs.BlendOutFileName), vfs.ReadBytes(vs.Chain.BaseBlendVfsPath));
                manifest.VbStreamPosFiles[asm.PartId] = $@"PortMeshes\{vs.PosOutFileName}";
                manifest.VbStreamBlendFiles[asm.PartId] = $@"PortMeshes\{vs.BlendOutFileName}";
            }
        }

        // 3. Materialize per-draw assets (so0 merge, sequential multi-IB, individual IB, borrowed IBs, AuxVb1).
        var callableBodies = BuildCallableBodiesForIbConvert(plan);
        for (var i = 0; i < plan.DrawPlans.Count; i++)
        {
            var dp = plan.DrawPlans[i];
            var drawIdx = i + 1;
            var part = dp.TargetPart;
            var range = dp.TargetRange;
            var gm = dp.GeometryMerge;

            if (gm?.DrawKind is CompiledDrawKind.NullIbSkip or CompiledDrawKind.SkipOnlyPreSkinProducer)
            {
                manifest.DrawAssets.Add(new MaterializedDrawAssets(
                    drawIdx, null, null, [], new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    null, [], [], new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)));
                continue;
            }

            MaterializedSo0Merge? so0Merge = null;
            if (gm?.So0StaticPlan is { } so0Static
                && part.PreSkin is not null
                && preSkinByKey.TryGetValue(part.PreSkin.T0PositionHash.ToLowerInvariant(), out var consumerAsm))
            {
                so0Merge = MaterializeSo0Merge(
                    vfs,
                    dp,
                    drawIdx,
                    consumerAsm,
                    so0Static,
                    preSkinByKey,
                    meg.Resources,
                    meshesDir,
                    plan.RequiredGenericShaders);
            }

            MaterializedIbEntry? mergedMultiIb = null;
            var individualIbs = new List<MaterializedIbEntry>();
            var ibRenameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Dictionary<(int Count, int Start, int Base), (int Count, int Start, int Base)>? singleIbDrawRemap = null;

            if (so0Merge is null && gm?.MultiIbStaticPlan is { } multiPlan)
            {
                mergedMultiIb = MaterializeSequentialMultiIb(
                    vfs,
                    part.PartId,
                    range.SubpartName,
                    drawIdx,
                    multiPlan,
                    meg.Resources,
                    meshesDir);
                if (mergedMultiIb is not null)
                {
                    foreach (var srcIb in multiPlan.SubIbResources)
                    {
                        ibRenameMap[srcIb] = mergedMultiIb.OutputResName;
                    }
                }
            }
            else if (so0Merge is null)
            {
                var distinctIbs = gm?.DistinctIbResources ?? [];
                var sectionDraws = distinctIbs.Count == 1
                    ? Dx11IniSyntax.CollectDrawCalls(dp.SourceDraw.Body, callableBodies)
                    : [];

                for (var ibi = 0; ibi < distinctIbs.Count; ibi++)
                {
                    var srcIbRes = distinctIbs[ibi];
                    if (!meg.Resources.TryGetValue(srcIbRes, out var ibNode)
                        || string.IsNullOrEmpty(ibNode.ResolvedVfsPath))
                    {
                        continue;
                    }
                    var srcFmt = (ibNode.Properties.TryGetValue("format", out var fmt) ? fmt : "dxgi_format_r32_uint")
                        .ToLowerInvariant()
                        .Replace("dxgi_format_", string.Empty);
                    var rawIbBytes = vfs.ReadBytes(ibNode.ResolvedVfsPath);
                    var (outIbBytes, outFmt, remap) = Dx11AssetUpgrader.ConvertIndexBuffer(rawIbBytes, srcFmt, sectionDraws);
                    if (distinctIbs.Count == 1 && remap is not null)
                    {
                        singleIbDrawRemap = remap;
                    }

                    var suffix = distinctIbs.Count == 1 ? string.Empty : $"_v{ibi + 1}";
                    var ibFileName = $"{part.PartId}_{range.SubpartName}_{drawIdx}{suffix}.ib";
                    File.WriteAllBytes(Path.Combine(meshesDir, ibFileName), outIbBytes);
                    var ibOutResName = $"Resource_{part.PartId}_{range.SubpartName}_{drawIdx}{suffix}_Index";
                    ibRenameMap[srcIbRes] = ibOutResName;
                    individualIbs.Add(new MaterializedIbEntry(
                        srcIbRes,
                        ibOutResName,
                        $@"PortMeshes\{ibFileName}",
                        $"DXGI_FORMAT_{outFmt.ToUpperInvariant()}"));
                }
            }

            // Materialize borrowed `copy so0` IBs.
            var borrowedList = new List<MaterializedBorrowedAssets>();
            for (var bi = 0; bi < dp.BorrowedSo0Draws.Count; bi++)
            {
                var bp = dp.BorrowedSo0Draws[bi];
                if (bp.ProducerPart.PreSkin is null
                    || !preSkinByKey.TryGetValue(bp.ProducerPart.PreSkin.T0PositionHash.ToLowerInvariant(), out var prodAsm))
                {
                    continue;
                }

                var bIbEntries = new List<MaterializedIbEntry>();
                var bIbRename = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                Dictionary<(int Count, int Start, int Base), (int Count, int Start, int Base)>? bDrawRemap = null;
                var bDistinctIbs = Regex.Matches(bp.Draw.Body, @"^[ \t]*ib[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                    .Select(m => m.Groups[1].Value.Trim())
                    .Where(r => !r.Equals("null", StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (bDistinctIbs.Count == 0 && !string.IsNullOrEmpty(bp.Draw.IndexResource))
                {
                    bDistinctIbs.Add(bp.Draw.IndexResource);
                }

                var bSectionDraws = bDistinctIbs.Count == 1
                    ? Dx11IniSyntax.CollectDrawCalls(bp.Draw.Body, callableBodies)
                    : [];

                for (var ibi = 0; ibi < bDistinctIbs.Count; ibi++)
                {
                    var srcIbRes = bDistinctIbs[ibi];
                    if (!meg.Resources.TryGetValue(srcIbRes, out var ibNode)
                        || string.IsNullOrEmpty(ibNode.ResolvedVfsPath))
                    {
                        continue;
                    }
                    var srcFmt = (ibNode.Properties.TryGetValue("format", out var fmt) ? fmt : "dxgi_format_r32_uint")
                        .ToLowerInvariant()
                        .Replace("dxgi_format_", string.Empty);
                    var (outIbBytes, outFmt, remap) = Dx11AssetUpgrader.ConvertIndexBuffer(vfs.ReadBytes(ibNode.ResolvedVfsPath), srcFmt, bSectionDraws);
                    if (bDistinctIbs.Count == 1 && remap is not null) bDrawRemap = remap;

                    var bSuffix = bDistinctIbs.Count == 1 ? string.Empty : $"_v{ibi + 1}";
                    var ibFileName = $"{bp.ProducerPart.PartId}_{bp.ProducerRange.SubpartName}_{drawIdx}_borrowed{bi + 1}{bSuffix}.ib";
                    File.WriteAllBytes(Path.Combine(meshesDir, ibFileName), outIbBytes);
                    var ibOutResName = $"Resource_{bp.ProducerPart.PartId}_{bp.ProducerRange.SubpartName}_{drawIdx}_Borrowed{bi + 1}{bSuffix}_Index";
                    bIbRename[srcIbRes] = ibOutResName;
                    bIbEntries.Add(new MaterializedIbEntry(
                        srcIbRes,
                        ibOutResName,
                        $@"PortMeshes\{ibFileName}",
                        $"DXGI_FORMAT_{outFmt.ToUpperInvariant()}"));
                }

                borrowedList.Add(new MaterializedBorrowedAssets(
                    bi,
                    bp,
                    prodAsm.SkinnedOutResName,
                    prodAsm.TexcoordBlock,
                    prodAsm.BlendBlock,
                    bIbEntries,
                    bIbRename,
                    bDrawRemap));
            }

            // Materialize AuxVb1 buffers for this draw.
            var auxVb1Entries = new List<(string OutputResName, int Stride, string RelPath)>();
            var drawVb1Rename = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (so0Merge is null && gm?.AuxVb1Buffers is { Count: > 0 } auxList)
            {
                if (part.PreSkin is not null && preSkinByKey.TryGetValue(part.PreSkin.T0PositionHash.ToLowerInvariant(), out var drawAsm))
                {
                    foreach (var kv in drawAsm.TexcoordRenameMap) drawVb1Rename[kv.Key] = kv.Value;
                }

                foreach (var aux in auxList)
                {
                    if (drawVb1Rename.ContainsKey(aux.SourceResourceName)) continue;
                    if (manifest.AllKnownVb1RenameMap.TryGetValue(aux.SourceResourceName, out var knownVb1))
                    {
                        drawVb1Rename[aux.SourceResourceName] = knownVb1;
                        drawVb1Rename[aux.OutputResourceName] = knownVb1;
                        continue;
                    }
                    if (manifest.EmittedAuxVb1Resources.TryGetValue(aux.SourceResourceName, out var existingAux))
                    {
                        drawVb1Rename[aux.SourceResourceName] = existingAux;
                        drawVb1Rename[aux.OutputResourceName] = existingAux;
                        continue;
                    }
                    var (auxRel, effStride) = CopyOrUpgradeTexcoord(aux.SourceVfsPath, aux.RawStride, part.PartId);
                    auxVb1Entries.Add((aux.OutputResourceName, effStride, auxRel));
                    manifest.EmittedAuxVb1Resources[aux.SourceResourceName] = aux.OutputResourceName;
                    manifest.AllKnownVb1RenameMap[aux.SourceResourceName] = aux.OutputResourceName;
                    drawVb1Rename[aux.SourceResourceName] = aux.OutputResourceName;
                }
            }

            manifest.DrawAssets.Add(new MaterializedDrawAssets(
                drawIdx,
                so0Merge,
                mergedMultiIb,
                individualIbs,
                ibRenameMap,
                singleIbDrawRemap,
                borrowedList,
                auxVb1Entries,
                drawVb1Rename));
        }

        // 4. Materialize helper CommandList local vb1/ib buffers.
        foreach (var helperSec in plan.ReachableHelperSections)
        {
            var helperAuxVb1 = new List<(string OutputResName, int Stride, string RelPath)>();
            var helperVb1Rename = new Dictionary<string, string>(manifest.AllKnownVb1RenameMap, StringComparer.OrdinalIgnoreCase);
            var helperAuxIb = new List<(string OutputResName, string DxgiFormat, string RelPath)>();
            var helperIbRename = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var st in DrawLoweringPass.EnumerateAllStmts(helperSec.Statements))
            {
                if (st is not IniAssignmentStmt a) continue;
                var target = a.LeftTarget.Trim();
                var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                if (rhs.Equals("null", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(rhs)) continue;

                if (target.Equals("vb1", StringComparison.OrdinalIgnoreCase))
                {
                    if (helperVb1Rename.ContainsKey(rhs)) continue;
                    if (!meg.Resources.TryGetValue(rhs, out var auxRes) || string.IsNullOrEmpty(auxRes.ResolvedVfsPath)) continue;
                    var isBuf = (auxRes.Properties.TryGetValue("type", out var t)
                                 && (t.Equals("Buffer", StringComparison.OrdinalIgnoreCase)
                                     || t.Equals("StructuredBuffer", StringComparison.OrdinalIgnoreCase)))
                                || auxRes.ResolvedVfsPath.EndsWith(".buf", StringComparison.OrdinalIgnoreCase);
                    if (!isBuf) continue;
                    var rawStride = auxRes.Properties.TryGetValue("stride", out var stStr) && int.TryParse(stStr, out var s) && s > 0 ? s : 20;
                    var (auxRel, effStride) = CopyOrUpgradeTexcoord(auxRes.ResolvedVfsPath, rawStride, string.Empty);
                    helperAuxVb1.Add((auxRes.Name, effStride, auxRel));
                    manifest.EmittedAuxVb1Resources[rhs] = auxRes.Name;
                    manifest.AllKnownVb1RenameMap[rhs] = auxRes.Name;
                    helperVb1Rename[rhs] = auxRes.Name;
                }
                else if (target.Equals("ib", StringComparison.OrdinalIgnoreCase))
                {
                    if (manifest.EmittedAuxIbResources.TryGetValue(rhs, out var existingIb))
                    {
                        helperIbRename[rhs] = existingIb;
                        continue;
                    }
                    if (!meg.Resources.TryGetValue(rhs, out var auxIbRes) || string.IsNullOrEmpty(auxIbRes.ResolvedVfsPath)) continue;
                    var auxFmt = auxIbRes.Properties.TryGetValue("format", out var rawFmt) ? rawFmt.Trim() : string.Empty;
                    var isIb = auxFmt.Contains("R32_UINT", StringComparison.OrdinalIgnoreCase)
                               || auxFmt.Contains("R16_UINT", StringComparison.OrdinalIgnoreCase)
                               || auxIbRes.ResolvedVfsPath.EndsWith(".ib", StringComparison.OrdinalIgnoreCase)
                               || (auxIbRes.Properties.TryGetValue("type", out var ibType)
                                   && ibType.Equals("Buffer", StringComparison.OrdinalIgnoreCase)
                                   && auxIbRes.ResolvedVfsPath.EndsWith(".buf", StringComparison.OrdinalIgnoreCase));
                    if (!isIb) continue;
                    var auxRel = CopyAsset(auxIbRes.ResolvedVfsPath, "PortMeshes", meshesDir);
                    var normFmt = auxFmt.Contains("R16_UINT", StringComparison.OrdinalIgnoreCase)
                        ? "DXGI_FORMAT_R16_UINT"
                        : "DXGI_FORMAT_R32_UINT";
                    helperAuxIb.Add((auxIbRes.Name, normFmt, auxRel));
                    manifest.EmittedAuxIbResources[rhs] = auxIbRes.Name;
                    helperIbRename[rhs] = auxIbRes.Name;
                }
            }

            if (helperAuxVb1.Count > 0) manifest.HelperAuxVb1ByCmd[helperSec.Name] = helperAuxVb1;
            if (helperVb1Rename.Count > manifest.AllKnownVb1RenameMap.Count - helperAuxVb1.Count)
                manifest.HelperVb1RenameByCmd[helperSec.Name] = helperVb1Rename;
            if (helperAuxIb.Count > 0) manifest.HelperAuxIbByCmd[helperSec.Name] = helperAuxIb;
            if (helperIbRename.Count > 0) manifest.HelperIbRenameByCmd[helperSec.Name] = helperIbRename;
        }

        // 5. Materialize normalized 2D UI overlay & 2D compute HLSL shaders.
        var emittedCustomHlsl = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string EmitNormalizedHlsl(string vfsPath, string prefix, bool isComputeShader)
        {
            var cacheKey = $"{prefix}:{vfsPath}";
            if (emittedCustomHlsl.TryGetValue(cacheKey, out var existing))
            {
                return existing;
            }
            var rawHlsl = D3dxIniParser.DecodeUtf8(vfs.ReadBytes(vfsPath));
            var normalized = HlslDx12Shim.NormalizeHlslForDx12Dxc(rawHlsl, isComputeShader);
            var baseFile = Dx11IniSyntax.SanitizeFileName(Path.GetFileName(vfsPath.Replace('/', Path.DirectorySeparatorChar)));
            var outFile = $"{prefix}_{emittedCustomHlsl.Count + 1}_{baseFile}";
            File.WriteAllText(Path.Combine(outShadersDir, outFile), normalized, new UTF8Encoding(false));
            emittedCustomHlsl[cacheKey] = outFile;
            return outFile;
        }

        string ResolveUiStageShader(string? rawStagePath, string baseDir, bool isVertexStage, bool distinctStageFiles)
        {
            var resolvedVfs = !string.IsNullOrEmpty(rawStagePath) ? vfs.ResolvePath(baseDir, rawStagePath) : null;
            if (resolvedVfs is not null && vfs.HasBytes(resolvedVfs))
            {
                var uiHlsl = D3dxIniParser.DecodeUtf8(vfs.ReadBytes(resolvedVfs));
                var uiFileName = Path.GetFileName(resolvedVfs);
                var hasStageMarker = distinctStageFiles
                    ? (isVertexStage
                        ? (uiHlsl.Contains("VERTEX_SHADER", StringComparison.Ordinal) || uiHlsl.Contains("main(", StringComparison.Ordinal))
                        : (uiHlsl.Contains("PIXEL_SHADER", StringComparison.Ordinal) || uiHlsl.Contains("main(", StringComparison.Ordinal)))
                    : (uiHlsl.Contains("VERTEX_SHADER", StringComparison.Ordinal)
                        && uiHlsl.Contains("PIXEL_SHADER", StringComparison.Ordinal));
                if (hasStageMarker
                    && (!uiFileName.Equals("draw_2d.hlsl", StringComparison.OrdinalIgnoreCase)
                        || Regex.IsMatch(uiHlsl, @"IniParams\s*\[\s*(?:88|89|90|91)\s*\]")
                        || !Regex.IsMatch(uiHlsl, @"register\s*\(\s*t100\s*\)", RegexOptions.IgnoreCase)
                        || Regex.IsMatch(uiHlsl, @"register\s*\(\s*t(?!100\b|120\b)\d+\s*\)", RegexOptions.IgnoreCase)))
                {
                    var emittedUiFile = EmitNormalizedHlsl(resolvedVfs, "pb_ui", isComputeShader: false);
                    return $@"shaders\{emittedUiFile}";
                }
            }
            plan.RequiredGenericShaders.Add("generic_draw_2d_dx12.hlsl");
            return "shaders\\generic_draw_2d_dx12.hlsl";
        }

        foreach (var uiSec in plan.UiOverlayShaderSections)
        {
            var uiBody = IniParser.FormatSectionBody(uiSec);
            var baseDir = plan.Semantics.SectionToDocument.TryGetValue(uiSec, out var uiDoc) ? uiDoc.BaseDirPosix : string.Empty;
            var vsM = Regex.Match(uiBody, @"^[ \t]*vs[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            var psM = Regex.Match(uiBody, @"^[ \t]*ps[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            var csM = Regex.Match(uiBody, @"^[ \t]*cs[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            if (!vsM.Success && !psM.Success && csM.Success)
            {
                var csVfs = vfs.ResolvePath(baseDir, csM.Groups[1].Value.Trim());
                if (csVfs is not null && vfs.HasBytes(csVfs))
                {
                    var emittedCsFile = EmitNormalizedHlsl(csVfs, "pb_ui", isComputeShader: false);
                    manifest.UiShaderRelPaths[uiSec.Name] = ($@"cs:shaders\{emittedCsFile}", string.Empty);
                    continue;
                }
            }

            var vsRaw = vsM.Success ? vsM.Groups[1].Value.Trim() : (psM.Success ? psM.Groups[1].Value.Trim() : null);
            var psRaw = psM.Success ? psM.Groups[1].Value.Trim() : (vsM.Success ? vsM.Groups[1].Value.Trim() : null);
            var distinctStages = !string.IsNullOrEmpty(vsRaw)
                && !string.IsNullOrEmpty(psRaw)
                && !vsRaw.Equals(psRaw, StringComparison.OrdinalIgnoreCase);

            var vsRel = ResolveUiStageShader(vsRaw, baseDir, isVertexStage: true, distinctStageFiles: distinctStages);
            var psRel = distinctStages
                ? ResolveUiStageShader(psRaw, baseDir, isVertexStage: false, distinctStageFiles: true)
                : vsRel;
            manifest.UiShaderRelPaths[uiSec.Name] = (vsRel, psRel);
        }

        foreach (var texCs in plan.TextureComputeShaders)
        {
            var safeStem = Regex.Replace(texCs.Name, @"[^A-Za-z0-9_]", "_");
            var csoRel = meg.TryPrecompileShaderToSm6Cso(
                string.Empty,
                texCs.HlslVfsPath,
                Reflection.HlslStageKind.Compute,
                $"pb_texcs_{safeStem}");
            var compiledArtifact = csoRel is not null
                ? meg.PrecompiledShaders.FirstOrDefault(x => x.RelativePackagePath.Equals(csoRel, StringComparison.OrdinalIgnoreCase))
                : null;
            if (compiledArtifact is not null)
            {
                var csoFileName = Path.GetFileName(compiledArtifact.RelativePackagePath.Replace('\\', '/'));
                File.WriteAllBytes(Path.Combine(outShadersDir, csoFileName), compiledArtifact.Bytecode);
                manifest.TexComputeShaderFiles[texCs.Name] = csoFileName;
            }
            else
            {
                manifest.TexComputeShaderFiles[texCs.Name] = EmitNormalizedHlsl(texCs.HlslVfsPath, "pb_texcs", isComputeShader: true);
            }
        }

        // 6. Materialize all live texture / auxiliary / RWTexture2D / buffer resources.
        // Exclude every synthesized/work buffer already emitted by V4PreSkinEmitter / OffscreenBakeBuilder
        // (e.g. VbStream EmittedWorkBufferSections RWBuffers) so raw DX11 file-backed declarations never
        // emit duplicate [Resource*] sections that clobber UAV-capable RWBuffer definitions.
        var alreadyEmittedRes = new HashSet<string>(
            manifest.EmittedAuxVb1Resources.Values.Concat(manifest.EmittedAuxIbResources.Values),
            StringComparer.OrdinalIgnoreCase);
        foreach (var preSkinPlan in plan.PreSkinPlans)
        {
            if (preSkinPlan.Assembly is not { } asm) continue;
            alreadyEmittedRes.Add(asm.SkinnedOutResName);
            alreadyEmittedRes.Add(asm.LivePaletteResName);
            if (asm.PreSkinMorph?.Chain.EmittedMorphedBufferSection is { } mb) alreadyEmittedRes.Add(mb.Name);
            if (asm.PostSkinMorph is not null)
            {
                alreadyEmittedRes.Add(asm.PostSkinMorph.SkinnedRawResName);
                if (asm.PostSkinMorph.SkinnedU32ResName is not null) alreadyEmittedRes.Add(asm.PostSkinMorph.SkinnedU32ResName);
                if (asm.PostSkinMorph.PostMorphU32ResName is not null) alreadyEmittedRes.Add(asm.PostSkinMorph.PostMorphU32ResName);
            }
            if (asm.BoneRewrite is not null)
            {
                alreadyEmittedRes.Add(asm.BoneRewrite.Dx11OrigResName);
                alreadyEmittedRes.Add(asm.BoneRewrite.Dx11OutResName);
                alreadyEmittedRes.Add(asm.BoneRewrite.ModPaletteResName);
            }
            if (asm.VbStream is not null)
            {
                alreadyEmittedRes.Add(asm.VbStream.Chain.Vb0U32BaseResourceName);
                alreadyEmittedRes.Add(asm.VbStream.Chain.Vb2U32BaseResourceName);
                alreadyEmittedRes.Add(asm.VbStream.Chain.Vb0CurAliasName);
                alreadyEmittedRes.Add(asm.VbStream.Chain.Vb2CurAliasName);
                if (asm.VbStream.BlendStructResName is not null) alreadyEmittedRes.Add(asm.VbStream.BlendStructResName);
                foreach (var wb in asm.VbStream.Chain.EmittedWorkBufferSections) alreadyEmittedRes.Add(wb.Name);
            }
        }
        foreach (var sk in plan.MultiPartSkeletonPlans)
        {
            alreadyEmittedRes.Add(sk.MergedDx11ResName);
            alreadyEmittedRes.Add(sk.MergedDx12ResName);
            foreach (var s in sk.Sources)
            {
                alreadyEmittedRes.Add(s.Dx11BonesResName);
                alreadyEmittedRes.Add(s.ScratchResName);
            }
        }
        if (plan.ZzmiMergedSkeletonPlan is { } msPlan)
        {
            alreadyEmittedRes.Add(msPlan.PrevResourceName);
            foreach (var d in msPlan.Donors)
            {
                alreadyEmittedRes.Add(d.DonorRingResourceName);
                if (d.DonorOnlyStubSkinnedOutName is not null)
                {
                    alreadyEmittedRes.Add(d.DonorOnlyStubSkinnedOutName);
                }
            }
        }
        foreach (var cb in plan.ComputeBakePlans)
        {
            if (!string.IsNullOrWhiteSpace(cb.Source.ShadowResourceName)) alreadyEmittedRes.Add(cb.Source.ShadowResourceName);
            if (!string.IsNullOrWhiteSpace(cb.Source.CapturedSourceAliasResource)) alreadyEmittedRes.Add(cb.Source.CapturedSourceAliasResource);
        }

        // 6a. Always materialize synthesized textures (e.g. PrintTextOverlayPass DDS panels) BEFORE LiveResourceNames
        // so alreadyEmittedRes doesn't short-circuit them if meg.Resources was rebuilt after PrintTextOverlayPass.
        foreach (var (synthName, synthTex) in meg.SynthesizedTextureResources.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!alreadyEmittedRes.Add(synthName)) continue;
            var outPath = Path.Combine(texDir, synthTex.FileName);
            File.WriteAllBytes(outPath, synthTex.Bytes);
            var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["filename"] = synthTex.FileName
            };
            manifest.LiveResources.Add(new MaterializedResourceEntry(
                synthName, $@"PortTextures\{synthTex.FileName}", false, props, null, false, null));
        }

        // Pre-run Converter V4 two-tier automatic texture optimizer on all live non-buffer texture resources.
        Dictionary<string, TextureOptimizationItemResult>? optimizedTextures = null;
        if (options.TextureCompression != TextureCompressionMode.Off)
        {
            var policies = TextureSemanticAnalyzer.Analyze(plan, options.TextureCompression);
            var optRequests = new List<TextureOptimizationRequest>();
            foreach (var resName in plan.LiveResourceNames.OrderBy(r => r, StringComparer.OrdinalIgnoreCase))
            {
                if (resName.StartsWith(@"Resource\", StringComparison.OrdinalIgnoreCase)
                    || alreadyEmittedRes.Contains(resName)
                    || !meg.Resources.TryGetValue(resName, out var rNode)
                    || rNode.Section.RawPayloadBody is not null
                    || !rNode.Properties.ContainsKey("filename")
                    || string.IsNullOrEmpty(rNode.ResolvedVfsPath)
                    || !policies.TryGetValue(resName, out var policy))
                {
                    continue;
                }

                optRequests.Add(new TextureOptimizationRequest(
                    ResourceName: resName,
                    VfsPath: rNode.ResolvedVfsPath,
                    RawBytes: vfs.ReadBytes(rNode.ResolvedVfsPath),
                    Policy: policy));
            }

            var (optResults, optSummary) = V4TextureOptimizer.OptimizeBatch(
                optRequests,
                options.TextureCompression,
                meg.Diagnostics);
            optimizedTextures = optResults;
            manifest.TextureOptimization = optSummary;
        }

        foreach (var resName in plan.LiveResourceNames.OrderBy(r => r, StringComparer.OrdinalIgnoreCase))
        {
            if (resName.StartsWith(@"Resource\", StringComparison.OrdinalIgnoreCase)
                || !alreadyEmittedRes.Add(resName)
                || !meg.Resources.TryGetValue(resName, out var rNode))
            {
                continue;
            }

            if (rNode.Section.RawPayloadBody is not null)
            {
                manifest.LiveResources.Add(new MaterializedResourceEntry(
                    rNode.Name, null, false, rNode.Properties, rNode.Section.RawPayloadBody, false, null));
                continue;
            }

            if (rNode.Properties.ContainsKey("filename"))
            {
                if (string.IsNullOrEmpty(rNode.ResolvedVfsPath))
                {
                    continue; // Omit missing-file author refs so PortIniValidator doesn't fail.
                }
                var isBuffer = (rNode.Properties.TryGetValue("type", out var tVal)
                                && tVal.Contains("Buffer", StringComparison.OrdinalIgnoreCase))
                               || rNode.ResolvedVfsPath.EndsWith(".buf", StringComparison.OrdinalIgnoreCase)
                               || rNode.ResolvedVfsPath.EndsWith(".ib", StringComparison.OrdinalIgnoreCase);
                var subFolder = isBuffer ? "PortMeshes" : "PortTextures";
                var outDir = isBuffer ? meshesDir : texDir;
                string relPath;
                IReadOnlyDictionary<string, string> finalProps = rNode.Properties;

                if (!isBuffer
                    && optimizedTextures is not null
                    && optimizedTextures.TryGetValue(resName, out var optTex)
                    && optTex.WasModified)
                {
                    var origFileName = Path.GetFileName(rNode.ResolvedVfsPath.Replace('/', Path.DirectorySeparatorChar));
                    var desiredFileName = optTex.ConvertedToDds
                        ? Path.GetFileNameWithoutExtension(origFileName) + ".dds"
                        : origFileName;
                    var dedupKey = $"texopt:{rNode.ResolvedVfsPath}:{optTex.OutputExtension}:{optTex.Note}";
                    relPath = WriteAssetBytes(dedupKey, desiredFileName, subFolder, outDir, optTex.OutputBytes);
                    if (optTex.ConvertedToDds && rNode.Properties.ContainsKey("format"))
                    {
                        var cleaned = new Dictionary<string, string>(rNode.Properties, StringComparer.OrdinalIgnoreCase);
                        cleaned.Remove("format");
                        finalProps = cleaned;
                    }
                }
                else
                {
                    relPath = CopyAsset(rNode.ResolvedVfsPath, subFolder, outDir);
                }

                manifest.LiveResources.Add(new MaterializedResourceEntry(
                    rNode.Name, relPath, isBuffer, finalProps, null, false, null));
            }
            else
            {
                var isRwTex = (rNode.Properties.TryGetValue("mode", out var modeVal) && modeVal.Equals("uav", StringComparison.OrdinalIgnoreCase))
                              || (rNode.Properties.TryGetValue("type", out var typeVal) && typeVal.StartsWith("RWTexture2D", StringComparison.OrdinalIgnoreCase));
                string? rwType = null;
                if (isRwTex)
                {
                    rwType = rNode.Properties.TryGetValue("type", out var origType) && origType.Equals("RWTexture2DArray", StringComparison.OrdinalIgnoreCase)
                        ? "RWTexture2DArray"
                        : "RWTexture2D";
                }
                manifest.LiveResources.Add(new MaterializedResourceEntry(
                    rNode.Name, null, false, rNode.Properties, null, isRwTex, rwType));
            }
        }

        // 7. Standalone fallback DDS maps when not using pb_core.ini.
        if (!options.UseSharedCoreFallbackResources)
        {
            if (plan.NeedsFlatNormalMap && alreadyEmittedRes.Add("Resource_PB_FlatNormalMap"))
            {
                File.WriteAllBytes(Path.Combine(texDir, "FlatNormalMap.dds"), V3ScheduleEmitter.BuildFlatNormalMapDdsBytes());
                manifest.EmitFlatNormalMap = true;
            }
            if (plan.NeedsEmptyGlowMap && alreadyEmittedRes.Add("Resource_PB_EmptyGlowMap"))
            {
                File.WriteAllBytes(Path.Combine(texDir, "EmptyGlowMap.dds"), V3ScheduleEmitter.BuildEmptyGlowMapDdsBytes());
                manifest.EmitEmptyGlowMap = true;
            }
        }

        // 8. Copy all required generic DX12 shaders (.cso / .hlsl).
        foreach (var shaderFile in plan.RequiredGenericShaders)
        {
            var src = Path.Combine(shadersDir, shaderFile);
            if (!File.Exists(src))
            {
                throw new InvalidOperationException($"找不到内置通用蒙皮着色器：{src}");
            }
            File.Copy(src, Path.Combine(outShadersDir, shaderFile), overwrite: true);
        }

        // 9. Copy preview image if provided or present in source archive.
        if (!string.IsNullOrWhiteSpace(options.PreviewImagePath) && File.Exists(options.PreviewImagePath))
        {
            var ext = Path.GetExtension(options.PreviewImagePath).ToLowerInvariant();
            if (ext is not (".jpg" or ".jpeg" or ".png")) ext = ".jpg";
            File.Copy(options.PreviewImagePath, Path.Combine(pkgRoot, "preview" + ext), overwrite: true);
        }
        else
        {
            var embeddedPreview = vfs.FindPreviewImageEntry();
            if (embeddedPreview is not null)
            {
                var ext = Path.GetExtension(embeddedPreview).ToLowerInvariant();
                if (ext is not (".jpg" or ".jpeg" or ".png")) ext = ".jpg";
                File.WriteAllBytes(Path.Combine(pkgRoot, "preview" + ext), vfs.ReadBytes(embeddedPreview));
            }
        }

        return manifest;
    }

    public static (BuiltPackageInfo Built, V4ConversionReport Report) WritePackageAndReport(
        V4CompiledPlan plan,
        V4AssetManifest manifest,
        string pkgRoot,
        string iniText,
        AutoConvertOptions options)
    {
        var meg = plan.Graph;
        var entryIniPath = Path.Combine(pkgRoot, "port_v2.ini");
        File.WriteAllText(entryIniPath, iniText, new UTF8Encoding(false));

        var dx12Manifest = new
        {
            format = Dx12ModService.FormatId,
            id = manifest.ModId,
            name = $"{manifest.ModDisplayName} (DX12 {manifest.EngineTag})",
            entry = "port_v2.ini",
            character = plan.SelectedProfile.DisplayName,
            sourceUrl = options.SourceUrl,
            notes = options.Notes ?? $"免 AI 自动转换（命中 {plan.SelectedProfile.DisplayName} / {plan.SelectedSkin.DisplayName}）"
        };
        File.WriteAllText(
            Path.Combine(pkgRoot, Dx12ModService.PackageManifestName),
            JsonSerializer.Serialize(dx12Manifest, ManifestJsonOptions),
            new UTF8Encoding(false));

        var allDiagnostics = meg.Diagnostics.Entries.Concat(plan.VerificationDiagnostics).ToList();
        var v4Report = new V4ConversionReport(
            CompilerVersion: "4.0.0-native2.0",
            SourcePackage: Path.GetFileName(meg.SourcePath),
            MatchedCharacterId: plan.SelectedProfile.Id,
            MatchedSkinId: plan.SelectedSkin.SkinId,
            MatchedMeshCount: plan.Report.MatchedMeshCount,
            UnmatchedMeshCount: plan.Report.UnmatchedMeshCount,
            PrecompiledSm6ShaderCount: meg.PrecompiledShaders.Count,
            HoistedOffscreenBakeCount: meg.HoistedOffscreenGraphicsBakes.Count,
            PreSkinMorphChainCount: meg.PreSkinMorphChainsByVbHash.Count,
            DebouncedLatchCount: meg.DebouncedLatchCount,
            Shaders: meg.Diagnostics.ShaderDecisions,
            ShaderRegexes: meg.Diagnostics.RegexDecisions,
            Diagnostics: allDiagnostics,
            PostSkinMorphChainCount: meg.PostSkinMorphChainsByVbHash.Count,
            TextureOptimization: manifest.TextureOptimization);

        File.WriteAllText(
            Path.Combine(pkgRoot, ".conversion-report.json"),
            JsonSerializer.Serialize(v4Report, ReportJsonOptions),
            new UTF8Encoding(false));

        return (new BuiltPackageInfo(manifest.ModId, entryIniPath), v4Report);
    }

    private static MaterializedSo0Merge? MaterializeSo0Merge(
        ModSourceVfs vfs,
        CompiledDrawPlan dp,
        int drawIdx,
        AssembledPreSkinPlan consumerAsm,
        CrossPartSo0StaticPlan so0Plan,
        IReadOnlyDictionary<string, AssembledPreSkinPlan> preSkinByKey,
        IReadOnlyDictionary<string, ResourceGraphNode> resources,
        string meshesDir,
        HashSet<string> requiredShaders)
    {
        if (consumerAsm.TexcoordVariants.Count == 0 || consumerAsm.Variants.Count == 0)
        {
            return null;
        }

        var consumerTcVfs = consumerAsm.TexcoordVariants[0].VfsPath;
        var consumerBlVfs = consumerAsm.Variants[0].BlendVfsPath;
        var consumerVertCount = consumerAsm.MaxVertexCount;
        var tcStride = so0Plan.TexcoordStride;
        var blStride = so0Plan.BlendStride;

        var aliasPlanByName = new Dictionary<string, (CrossPartSo0AliasStep Step, AssembledPreSkinPlan Prod, Dictionary<uint, int>? Map)>(StringComparer.OrdinalIgnoreCase);
        var orderedSteps = new List<(CrossPartSo0AliasStep Step, AssembledPreSkinPlan Prod)>();
        foreach (var step in so0Plan.AliasSteps)
        {
            if (!preSkinByKey.TryGetValue(step.ProducerPreSkinKey, out var prodAsm)
                || prodAsm.TexcoordVariants.Count == 0
                || prodAsm.Variants.Count == 0)
            {
                return null;
            }
            Dictionary<uint, int>? map = null;
            if (step.GatherIndices is not null)
            {
                map = new Dictionary<uint, int>(step.GatherIndices.Length);
                for (var gi = 0; gi < step.GatherIndices.Length; gi++) map[step.GatherIndices[gi]] = gi;
            }
            aliasPlanByName[step.Alias] = (step, prodAsm, map);
            orderedSteps.Add((step, prodAsm));
        }

        if (orderedSteps.Count == 0) return null;

        // Walk effective AST statements in exact order matching GeometryMergePass.TryPlanCrossPartSo0Merge.
        var loadedIbs = new Dictionary<string, uint[]>(StringComparer.OrdinalIgnoreCase);
        uint[]? LoadIb(string resName)
        {
            if (loadedIbs.TryGetValue(resName, out var cached)) return cached;
            if (!resources.TryGetValue(resName, out var ibNode) || string.IsNullOrEmpty(ibNode.ResolvedVfsPath)) return null;
            var fmt = (ibNode.Properties.TryGetValue("format", out var f) ? f : "dxgi_format_r32_uint")
                .ToLowerInvariant().Replace("dxgi_format_", string.Empty);
            var arr = Dx11AssetUpgrader.ReadIndices(vfs.ReadBytes(ibNode.ResolvedVfsPath), fmt);
            loadedIbs[resName] = arr;
            return arr;
        }

        var mergedIndices = new List<uint>();
        var currentIb = dp.SourceDraw.IndexResource;
        string? currentAlias = null;

        void Walk(IReadOnlyList<IniStmtNode> list)
        {
            foreach (var s in list)
            {
                switch (s)
                {
                    case IniAssignmentStmt a when a.LeftTarget.Equals("ib", StringComparison.OrdinalIgnoreCase):
                        currentIb = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                        break;
                    case IniAssignmentStmt a when a.LeftTarget.Equals("vb0", StringComparison.OrdinalIgnoreCase):
                        var tgt = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                        currentAlias = aliasPlanByName.ContainsKey(tgt) ? tgt : null;
                        break;
                    case IniDrawStmt d when d.ParsedIndexedArgs is { } args:
                        if (string.IsNullOrEmpty(currentIb)) return;
                        var srcIndices = LoadIb(currentIb);
                        if (srcIndices is null) return;
                        if (!int.TryParse(args.Count, out var count)
                            || !int.TryParse(args.Start, out var start)
                            || !int.TryParse(args.Base ?? "0", out var baseV)) return;

                        if (currentAlias is not null && aliasPlanByName.TryGetValue(currentAlias, out var aPlan))
                        {
                            for (var i = 0; i < count && start + i < srcIndices.Length; i++)
                            {
                                var rawV = (uint)((long)srcIndices[start + i] + baseV);
                                var mappedV = aPlan.Map is not null && aPlan.Map.TryGetValue(rawV, out var compactIdx)
                                    ? (uint)(aPlan.Step.BaseVertexOffset + compactIdx)
                                    : (uint)(aPlan.Step.BaseVertexOffset + rawV);
                                mergedIndices.Add(mappedV);
                            }
                        }
                        else
                        {
                            for (var i = 0; i < count && start + i < srcIndices.Length; i++)
                            {
                                mergedIndices.Add((uint)((long)srcIndices[start + i] + baseV));
                            }
                        }
                        break;
                    case IniIfChainStmt ic:
                        foreach (var br in ic.Branches) Walk(br.Body);
                        break;
                }
            }
        }

        Walk(CrossPartBorrowPass.GetEffectiveStatements(dp));
        if (mergedIndices.Count == 0) return null;

        // Concatenate Texcoord and Blend buffers in exact vertex-offset order.
        using var mergedTcMs = new MemoryStream(so0Plan.TotalVertexCount * tcStride);
        using var mergedBlMs = new MemoryStream(so0Plan.TotalVertexCount * blStride);
        mergedTcMs.Write(Dx11AssetUpgrader.PadOrTrimBuffer(vfs.ReadBytes(consumerTcVfs), consumerVertCount * tcStride));
        mergedBlMs.Write(Dx11AssetUpgrader.PadOrTrimBuffer(vfs.ReadBytes(consumerBlVfs), consumerVertCount * blStride));

        foreach (var (step, prodAsm) in orderedSteps)
        {
            var prodTc = Dx11AssetUpgrader.PadOrTrimBuffer(vfs.ReadBytes(prodAsm.TexcoordVariants[0].VfsPath), prodAsm.MaxVertexCount * tcStride);
            var prodBl = Dx11AssetUpgrader.PadOrTrimBuffer(vfs.ReadBytes(prodAsm.Variants[0].BlendVfsPath), prodAsm.MaxVertexCount * blStride);
            if (step.GatherIndices is not null)
            {
                foreach (var v in step.GatherIndices)
                {
                    var vi = (int)v;
                    mergedTcMs.Write(prodTc, vi * tcStride, tcStride);
                    mergedBlMs.Write(prodBl, vi * blStride, blStride);
                }
            }
            else
            {
                mergedTcMs.Write(prodTc);
                mergedBlMs.Write(prodBl);
            }
        }

        var partId = dp.TargetPart.PartId;
        var subName = dp.TargetRange.SubpartName;
        var mergedTcFile = $"{partId}_{subName}_{drawIdx}_MergedTexcoord.buf";
        var mergedBlFile = $"{partId}_{subName}_{drawIdx}_MergedBlend.buf";
        File.WriteAllBytes(Path.Combine(meshesDir, mergedTcFile), mergedTcMs.ToArray());
        File.WriteAllBytes(Path.Combine(meshesDir, mergedBlFile), mergedBlMs.ToArray());

        var mergedIdxArr = mergedIndices.ToArray();
        var outFmt = mergedIdxArr.Max() > 65535 ? "r32_uint" : "r16_uint";
        var mergedIbFile = $"{partId}_{subName}_{drawIdx}_Merged.ib";
        File.WriteAllBytes(Path.Combine(meshesDir, mergedIbFile), Dx11AssetUpgrader.WriteIndices(mergedIdxArr, outFmt));

        var steps = new List<MaterializedSo0Step>();
        var curSrcRes = consumerAsm.SkinnedOutResName;
        var curCount = consumerVertCount;
        var finalOutRes = string.Empty;

        for (var bi = 0; bi < orderedSteps.Count; bi++)
        {
            var (step, prodAsm) = orderedSteps[bi];
            curCount += step.EffectiveVertexCount;
            var stepSuffix = orderedSteps.Count == 1 ? string.Empty : $"_{bi + 1}";
            var outRes = $"Resource_{partId}_{subName}_{drawIdx}_MergedOut{stepSuffix}";
            var csName = $"CustomShader_{partId}_{subName}_{drawIdx}_Merge_{prodAsm.PartId}{stepSuffix}";

            string? gatherRes = null;
            string? gatherFile = null;
            if (step.GatherIndices is not null)
            {
                var gatherBytes = new byte[step.GatherIndices.Length * 4];
                for (var gi = 0; gi < step.GatherIndices.Length; gi++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(gatherBytes.AsSpan(gi * 4, 4), step.GatherIndices[gi]);
                }
                gatherFile = $"{partId}_{subName}_{drawIdx}_Gather_{prodAsm.PartId}{stepSuffix}.buf";
                File.WriteAllBytes(Path.Combine(meshesDir, gatherFile), gatherBytes);
                gatherRes = $"Resource_{partId}_{subName}_{drawIdx}_Gather_{prodAsm.PartId}{stepSuffix}";
            }

            requiredShaders.Add(step.ShaderFileName);
            steps.Add(new MaterializedSo0Step(
                csName,
                step.ShaderFileName,
                curSrcRes,
                prodAsm.SkinnedOutResName,
                gatherRes,
                gatherFile,
                outRes,
                curCount,
                (curCount + 63) / 64));
            curSrcRes = outRes;
            finalOutRes = outRes;
        }

        return new MaterializedSo0Merge(
            consumerAsm.SkinnedOutResName,
            steps,
            finalOutRes,
            $"Resource_{partId}_{subName}_{drawIdx}_MergedTexcoord",
            mergedTcFile,
            tcStride,
            $"Resource_{partId}_{subName}_{drawIdx}_MergedBlend",
            mergedBlFile,
            blStride,
            $"Resource_{partId}_{subName}_{drawIdx}_MergedIndex",
            mergedIbFile,
            $"DXGI_FORMAT_{outFmt.ToUpperInvariant()}");
    }

    private static MaterializedIbEntry? MaterializeSequentialMultiIb(
        ModSourceVfs vfs,
        string partId,
        string subpartName,
        int drawIdx,
        SequentialMultiIbStaticPlan multiPlan,
        IReadOnlyDictionary<string, ResourceGraphNode> resources,
        string meshesDir)
    {
        var merged = new List<uint>(multiPlan.TotalIndexCount);
        uint maxIdx = 0;
        foreach (var srcIbRes in multiPlan.SubIbResources)
        {
            if (!resources.TryGetValue(srcIbRes, out var ibNode) || string.IsNullOrEmpty(ibNode.ResolvedVfsPath))
            {
                continue;
            }
            var srcFmt = (ibNode.Properties.TryGetValue("format", out var fmt) ? fmt : "dxgi_format_r32_uint")
                .ToLowerInvariant().Replace("dxgi_format_", string.Empty);
            var indices = Dx11AssetUpgrader.ReadIndices(vfs.ReadBytes(ibNode.ResolvedVfsPath), srcFmt);
            merged.AddRange(indices);
            for (var k = 0; k < indices.Length; k++)
            {
                if (indices[k] > maxIdx) maxIdx = indices[k];
            }
        }

        if (merged.Count == 0) return null;
        var outFmt = maxIdx > 65535 ? "r32_uint" : "r16_uint";
        var ibFileName = $"{partId}_{subpartName}_{drawIdx}.ib";
        File.WriteAllBytes(Path.Combine(meshesDir, ibFileName), Dx11AssetUpgrader.WriteIndices(merged.ToArray(), outFmt));
        return new MaterializedIbEntry(
            multiPlan.SubIbResources[0],
            $"Resource_{partId}_{subpartName}_{drawIdx}_Index",
            $@"PortMeshes\{ibFileName}",
            $"DXGI_FORMAT_{outFmt.ToUpperInvariant()}");
    }

    private static Dictionary<string, string> BuildCallableBodiesForIbConvert(V4CompiledPlan plan)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in plan.Graph.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind is IniSectionKind.CommandList or IniSectionKind.CustomShader)
                {
                    dict.TryAdd(sec.Name, IniParser.FormatSectionBody(sec));
                }
            }
        }
        return dict;
    }
}
