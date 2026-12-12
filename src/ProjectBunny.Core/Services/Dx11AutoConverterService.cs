using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;
using SharpCompress.Archives;

namespace ProjectBunny.Core.Services;

public sealed class Dx11AutoConverterService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly Regex SectionRegex = new(
        @"^\[[ \t]*([^\]\r\n]+)[ \t]*\][ \t]*\r?\n(.*?)(?=^\[|\z)",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex AssignmentRegex = new(
        @"^[ \t]*([\w.\\-]+)[ \t]*=[ \t]*([^;\r\n]+)",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex DrawIndexedRegex = new(
        @"drawindexed[ \t]*=[ \t]*(\d+)[ \t]*,[ \t]*(\d+)[ \t]*,[ \t]*(-?\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LodNamedRangeRegex = new(
        @"^TextureOverride_LOD\d+\.[0-9a-f]{8}_(\d+)_(\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HlslShaderBindRegex = new(
        @"^[ \t]*(?:cs|ps|vs|gs|hs|ds)[ \t]*=[ \t]*([^;\r\n]+\.(?:hlsl|cso|dxil|dxbc|asm|txt))\b",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ZzmiSlotRegex = new(
        @"^([ \t]*)Resource\\ZZMI\\(Diffuse|NormalMap|LightMap|MaterialMap)[ \t]*=[ \t]*(?:ref[ \t]+|copy[ \t]+)?([^\s;]+)(.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GlobalDeclRegex = new(
        @"^[ \t]*global(?:[ \t]+persist)?[ \t]+(\$[A-Za-z0-9_]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ActiveSetRegex = new(
        @"^[ \t]*(\$active[A-Za-z0-9_]*)[ \t]*=[ \t]*1\b",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TopLevelFlagSetRegex = new(
        @"^[ \t]*(\$[A-Za-z0-9_]+)[ \t]*=[ \t]*([0-9]+)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DynamicVbIfRegex = new(
        @"^[ \t]*if[ \t]+.*\r?\n(?:[ \t]*vb[02][ \t]*=)",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly CharacterProfileService _profileService;
    private readonly string? _shadersDirectoryOverride;

    public Dx11AutoConverterService(
        CharacterProfileService? profileService = null,
        string? shadersDirectoryOverride = null)
    {
        _profileService = profileService ?? new CharacterProfileService();
        _shadersDirectoryOverride = shadersDirectoryOverride;
    }

    public AutoConvertPreflightReport AnalyzePreflight(
        string sourcePath,
        string? characterOverride = null,
        string? skinOverride = null)
    {
        using var vfs = ModSourceVfs.Open(sourcePath, iniOnly: true);
        return AnalyzeVfs(vfs, sourcePath, characterOverride, skinOverride).Report;
    }

    public AutoConvertResult ConvertToDx12Zip(
        string sourcePath,
        string outputZipPath,
        AutoConvertOptions? options = null)
    {
        options ??= new AutoConvertOptions();
        using var vfs = ModSourceVfs.Open(sourcePath, iniOnly: false);
        var analysis = AnalyzeVfs(vfs, sourcePath, options.CharacterOverride, options.SkinOverride);
        var report = analysis.Report;

        if (report.Readiness == AutoConvertReadiness.AlreadyDx12)
        {
            return new AutoConvertResult(false, "该压缩包已经是 DX12 Mod，无需转换，可直接安装。", null, report.MatchedSkin, report, null);
        }

        if (report.Readiness == AutoConvertReadiness.NeedsManualOrAi)
        {
            return new AutoConvertResult(
                false,
                "无法自动转换（需抓帧或 AI 介入）：" + string.Join("；", report.BlockingReasons),
                null,
                report.MatchedSkin,
                report,
                null,
                report.Warnings);
        }

        if (report.UnmatchedMeshCount > 0 && !options.AllowPartialUnmatchedMeshes)
        {
            return new AutoConvertResult(
                false,
                $"存在 {report.UnmatchedMeshCount} 个未命中皮肤指纹的网格，已中止严格模式转换。",
                null,
                report.MatchedSkin,
                report,
                null,
                report.Warnings);
        }

        var skin = analysis.SelectedSkin!;
        var profile = analysis.SelectedProfile!;
        var shadersDir = ResolveBundledShadersDirectory();

        var outZipFull = Path.GetFullPath(outputZipPath);
        Directory.CreateDirectory(Path.GetDirectoryName(outZipFull)!);

        var tempWork = Path.Combine(Path.GetTempPath(), "pbmm-autoconvert-" + Guid.NewGuid().ToString("N"));
        var pkgRoot = Path.Combine(tempWork, "pkg");
        Directory.CreateDirectory(pkgRoot);

        try
        {
            var generatedIni = BuildDx12V3Package(vfs, analysis, pkgRoot, shadersDir, options);

            // Self-validate with ModDiagnosticService + strict PortIniValidator in an isolated stub game dir before zipping.
            var diag = RunOfflineDiagnostics(tempWork, pkgRoot, generatedIni.ModId, profile.DisplayName);
            var strictVarErrors = PortIniValidator.Validate(generatedIni.EntryIniPath, strictVariables: true)
                .Where(f => f.Code == "v3-undeclared-variable" && f.Severity == "error")
                .ToList();
            if (diag.ErrorCount > 0 || strictVarErrors.Count > 0)
            {
                var allErrors = diag.Findings.Where(f => f.Severity == "error").Concat(strictVarErrors);
                var errText = string.Join("；", allErrors.Select(f => f.Message).Distinct());
                return new AutoConvertResult(
                    false,
                    $"自动转换产物未通过 v3 诊断校验：{errText}",
                    null,
                    report.MatchedSkin,
                    report,
                    diag,
                    report.Warnings);
            }

            // Pack standard DX12 v3 ZIP.
            var tmpZip = outZipFull + ".tmp";
            if (File.Exists(tmpZip)) File.Delete(tmpZip);
            using (var zip = ZipFile.Open(tmpZip, ZipArchiveMode.Create))
            {
                foreach (var file in Directory.EnumerateFiles(pkgRoot, "*", SearchOption.AllDirectories)
                             .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    var rel = Path.GetRelativePath(pkgRoot, file).Replace('\\', '/');
                    zip.CreateEntryFromFile(file, rel, CompressionLevel.Optimal);
                }
            }
            File.Move(tmpZip, outZipFull, overwrite: true);

            // Auto-learn verified DX11 IB/VB hashes back into the local character profile so future mods (even obfuscated ones) hit Tier-1 hash match directly.
            var learnedCount = 0;
            try
            {
                var learnedMappings = CollectLearnedMappings(analysis);
                if (learnedMappings.Count > 0)
                {
                    learnedCount = _profileService.LearnDx11Mappings(profile.Id, skin.SkinId, learnedMappings);
                }
            }
            catch
            {
                // Best-effort profile enrichment; never fail a completed conversion.
            }

            var warnings = report.Warnings.ToList();
            foreach (var w in diag.Findings.Where(f => f.Severity == "warning"))
            {
                warnings.Add(w.Message);
            }

            var learnedHint = learnedCount > 0
                ? $" 已自动学习 {learnedCount} 个 DX11→DX12 哈希映射写入本地指纹库。"
                : string.Empty;

            return new AutoConvertResult(
                true,
                $"已自动转换为 DX12 v3 安装包（命中 {profile.DisplayName} / {skin.DisplayName}，共转换 {report.MatchedMeshCount} 个网格，通过 v3 零错误自检）。{learnedHint}",
                outZipFull,
                report.MatchedSkin,
                report,
                diag,
                warnings.Count > 0 ? warnings : null);
        }
        finally
        {
            try { Directory.Delete(tempWork, recursive: true); } catch { }
        }
    }

    public (bool Success, int NewHashCount, SkinMatchResult? MatchedSkin, string Message) LearnDx11HashesFromSource(
        string sourcePath,
        string? characterOverride = null,
        string? skinOverride = null,
        string? outputProfilesDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || (!File.Exists(sourcePath) && !Directory.Exists(sourcePath)))
        {
            return (false, 0, null, $"找不到源 Mod 路径：{sourcePath}");
        }

        using var vfs = ModSourceVfs.Open(sourcePath, iniOnly: true);
        var analysis = AnalyzeVfs(vfs, sourcePath, characterOverride, skinOverride);
        if (analysis.SelectedProfile is null || analysis.SelectedSkin is null || (analysis.MatchedDraws.Count == 0 && analysis.MatchedPureTextures.Count == 0))
        {
            return (false, 0, null, $"未命中角色指纹库（{Path.GetFileName(sourcePath)}）");
        }

        var learnedMappings = CollectLearnedMappings(analysis);
        var added = _profileService.LearnDx11Mappings(
            analysis.SelectedProfile.Id,
            analysis.SelectedSkin.SkinId,
            learnedMappings,
            outputProfilesDirectory);

        var msg = added > 0
            ? $"命中 {analysis.SelectedProfile.DisplayName}/{analysis.SelectedSkin.DisplayName}，新学习 {added} 个 DX11 哈希映射。"
            : $"命中 {analysis.SelectedProfile.DisplayName}/{analysis.SelectedSkin.DisplayName}（所有 DX11 哈希已收录）。";
        return (true, added, analysis.Report.MatchedSkin, msg);
    }

    private static List<LearnedPartDx11Mapping> CollectLearnedMappings(InternalAnalysis analysis)
    {
        var list = new List<LearnedPartDx11Mapping>();
        foreach (var (draw, part, _, vg) in analysis.MatchedDraws)
        {
            var vbHashes = new List<string>();
            if (vg is not null)
            {
                if (!string.IsNullOrWhiteSpace(vg.Dx11Hash)) vbHashes.Add(vg.Dx11Hash);
                if (!string.IsNullOrWhiteSpace(vg.TexcoordDx11Hash)) vbHashes.Add(vg.TexcoordDx11Hash);
                if (!string.IsNullOrWhiteSpace(vg.VlrDx11Hash)) vbHashes.Add(vg.VlrDx11Hash);
            }

            Dictionary<string, List<string>>? texHashes = null;
            if (draw.SiblingTextures is { Count: > 0 })
            {
                foreach (var (slotKind, _, dx11TexHash) in draw.SiblingTextures)
                {
                    if (string.IsNullOrWhiteSpace(dx11TexHash)) continue;
                    var slot = ResolveTextureSlot(slotKind, part.TextureSlotMap);
                    texHashes ??= new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                    if (!texHashes.TryGetValue(slot, out var slotList))
                    {
                        slotList = [];
                        texHashes[slot] = slotList;
                    }
                    if (!slotList.Contains(dx11TexHash, StringComparer.OrdinalIgnoreCase))
                    {
                        slotList.Add(dx11TexHash);
                    }
                }
            }

            list.Add(new LearnedPartDx11Mapping(part.Dx12IbHash, [draw.Dx11Hash], vbHashes, texHashes));
        }

        foreach (var (pt, part, matchedSlot) in analysis.MatchedPureTextures)
        {
            if (pt.IsSkipOnly || !Regex.IsMatch(pt.Body, @"^[ \t]*this[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                list.Add(new LearnedPartDx11Mapping(part.Dx12IbHash, [pt.Dx11Hash]));
            }
            else if (!string.IsNullOrWhiteSpace(matchedSlot))
            {
                list.Add(new LearnedPartDx11Mapping(
                    part.Dx12IbHash,
                    [],
                    Dx11TextureHashes: new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
                    {
                        [matchedSlot] = [pt.Dx11Hash]
                    }));
            }
        }

        return list;
    }

    private sealed record ParsedIniDoc(
        string RelativePosixPath,
        string BaseDirPosix,
        string RawText,
        List<(string Name, string Body)> Sections);

    private sealed record VbVariantPair(
        string? Condition,
        string PositionResource,
        string BlendResource);

    private sealed record VbGroupInfo(
        string SourceIni,
        string SectionName,
        string Body,
        string Dx11Hash,
        string? PositionResource,
        string? BlendResource,
        string? TexcoordResource,
        string? TexcoordSectionBody,
        List<string> ActiveFlags,
        List<VbVariantPair> Variants,
        string? TexcoordDx11Hash = null,
        List<(int Slot, string ResourceName)>? ExtraTextureBindings = null,
        List<string>? So0AliasResources = null,
        string? VlrDx11Hash = null);

    private sealed record IbDrawInfo(
        string SourceIni,
        string SectionName,
        string Body,
        string Dx11Hash,
        int FirstIndex,
        int? IndexCount,
        string? IndexResource,
        string? InlineVb1Texcoord,
        bool IsNullIb = false,
        List<(string SlotKind, string RawBody, string? Dx11TexHash)>? SiblingTextures = null);

    private sealed record PureTexOverrideInfo(
        string SourceIni,
        string SectionName,
        string Body,
        string Dx11Hash,
        bool IsSkipOnly = false);

    private sealed record EmittedPreSkinInfo(
        string PartId,
        string SkinnedOutRes,
        string? TexcoordBlock,
        string? BlendBlock,
        int VertexCount,
        int PosStride,
        int BlendStride,
        string? PrimaryTexcoordVfs,
        int PrimaryTexcoordStride,
        string? PrimaryBlendVfs);

    private sealed record CrossPartSo0MergePlan(
        List<string> MergeShaderNames,
        string MergedOutResName,
        string MergedTexcoordResName,
        string MergedBlendResName,
        string MergedIndexResName,
        Dictionary<int, (int Count, int Start, int Base)> LineDrawRemap);

    private sealed record ShapeKeyStep(
        bool IsAnim,
        string ParamExpr,
        string ShapeResource,
        string? Condition,
        List<string> PreStatements);

    private sealed record ShapeKeyPipeline(
        string TargetPosResource,
        string BasePosResource,
        List<ShapeKeyStep> Steps,
        HashSet<string> SourceShaderNames);

    private sealed record LiveMorphRetargetPipeline(
        string OutputMorphedResource,
        string BasisPosResource,
        string TargetCurrentResource,
        string WeightsResource,
        string RecoverSectionName,
        string RecoverHlslVfsPath,
        int RecoverTargetSlot,
        List<(int Slot, string ResourceName)> RecoverExtraSrvs,
        int RecoverWeightsUavSlot,
        (int X, int Y, int Z) RecoverDispatch,
        string ApplySectionName,
        string ApplyHlslVfsPath,
        int ApplyBasisSlot,
        List<(int Slot, string ResourceName)> ApplyExtraSrvs,
        int ApplyWeightsSrvSlot,
        int ApplyResultUavSlot,
        (int X, int Y, int Z) ApplyDispatch);

    private sealed record TextureComputeShaderInfo(
        string IniPath,
        string BaseDir,
        string Name,
        string Body,
        string CsRelPath,
        string HlslVfsPath);

    private sealed record InternalAnalysis(
        AutoConvertPreflightReport Report,
        List<ParsedIniDoc> Inis,
        CharacterProfile? SelectedProfile,
        CharacterSkinProfile? SelectedSkin,
        List<(IbDrawInfo Draw, CharacterPartProfile Part, PartDrawRange Range, VbGroupInfo? VbGroup)> MatchedDraws,
        List<(PureTexOverrideInfo Override, CharacterPartProfile Part, string? TargetSlot)> MatchedPureTextures,
        List<string> ActiveFlagsToInject,
        Dictionary<string, ShapeKeyPipeline> ShapeKeyPipelines,
        HashSet<string> StrippedSectionNames,
        Dictionary<string, LiveMorphRetargetPipeline>? LiveMorphPipelines = null,
        Dictionary<string, TextureComputeShaderInfo>? TextureComputeShaders = null,
        HashSet<string>? IbWrapperHasDrawAutoHashes = null,
        HashSet<string>? IbWrapperHasUnconditionalSkipHashes = null);

    private InternalAnalysis AnalyzeVfs(
        ModSourceVfs vfs,
        string sourcePath,
        string? characterOverride,
        string? skinOverride)
    {
        var iniPaths = vfs.ListActiveIniPaths();
        var blockers = new List<string>();
        var warnings = new List<string>();

        if (iniPaths.Count == 0)
        {
            blockers.Add("压缩包或目录中未找到有效的 .ini 配置文件。");
            return new InternalAnalysis(
                new AutoConvertPreflightReport(AutoConvertReadiness.NeedsManualOrAi, sourcePath, null, 0, 0, 0, false, blockers, warnings, []),
                [], null, null, [], [], [], new Dictionary<string, ShapeKeyPipeline>(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }

        var docs = new List<ParsedIniDoc>();
        var anyDx12 = false;
        var hasCustomHlsl = false;
        var hlslNames = new List<string>();
        var uiOverlayShaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var gsShaderVfsPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var gsStrippedShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var shapeShaderSections = new Dictionary<string, (string IniPath, string BaseDir, string Name, string Body, bool IsAnim)>(StringComparer.OrdinalIgnoreCase);
        var customComputeShaders = new Dictionary<string, (string IniPath, string BaseDir, string Name, string Body)>(StringComparer.OrdinalIgnoreCase);
        var textureComputeShaders = new Dictionary<string, TextureComputeShaderInfo>(StringComparer.OrdinalIgnoreCase);

        var vbGroups = new List<VbGroupInfo>();
        var texcoordByHash = new Dictionary<string, (string Ini, string Res, string Body)>(StringComparer.OrdinalIgnoreCase);
        var texcoordByStem = new Dictionary<string, (string Ini, string Res, string Body, string Hash)>(StringComparer.OrdinalIgnoreCase);
        var vlrByStem = new Dictionary<(string Ini, string Stem), string>();
        var ibDraws = new List<IbDrawInfo>();
        var pureTexOverrides = new List<PureTexOverrideInfo>();
        var skipOnlyOverrides = new List<PureTexOverrideInfo>();
        var ibWrapperHasDrawAutoHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ibWrapperHasUnconditionalSkipHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var callableSectionBodies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var resourcesByKey = new Dictionary<(string Ini, string Name), Dictionary<string, string>>();
        var allActiveFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var rawIniList = new List<(string IniPath, string BaseDir, string Text)>(iniPaths.Count);
        foreach (var iniPath in iniPaths)
        {
            var rawBytes = vfs.ReadBytes(iniPath);
            var text = D3dxIniParser.DecodeUtf8(rawBytes);
            if (D3dxIniParser.HasDx12Marker(text))
            {
                anyDx12 = true;
            }
            rawIniList.Add((iniPath, GetPosixParent(iniPath), text));
        }

        if (!anyDx12)
        {
            rawIniList = FlattenModNamespaces(rawIniList);
        }

        foreach (var (iniPath, baseDir, text) in rawIniList)
        {
            var sections = ParseSections(text);
            docs.Add(new ParsedIniDoc(iniPath, baseDir, text, sections));

            foreach (var (name, body) in sections)
            {
                var kv = ParseAssignments(body);
                if (name.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase))
                {
                    callableSectionBodies[name] = body;
                }
                else if (name.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                {
                    resourcesByKey[(iniPath, name.ToLowerInvariant())] = kv;
                }
                else if (name.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase))
                {
                    callableSectionBodies[name] = body;
                    if (HlslShaderBindRegex.IsMatch(body))
                    {
                        var gsMatch = Regex.Match(body, @"^[ \t]*gs[ \t]*=[ \t]*(?!null\b)([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                        if (gsMatch.Success)
                        {
                            gsStrippedShaders.Add(name);
                            var gsVfs = vfs.ResolvePath(baseDir, gsMatch.Groups[1].Value.Trim());
                            if (gsVfs is not null) gsShaderVfsPaths.Add(gsVfs);
                        }
                        else if (Is2dUiOverlayShader(name, body))
                        {
                            uiOverlayShaders[name] = body;
                        }
                        else if (TryClassifyShapeKeyShader(vfs, baseDir, name, body, out var isAnim))
                        {
                            shapeShaderSections[name] = (iniPath, baseDir, name, body, isAnim);
                        }
                        else
                        {
                            customComputeShaders[name] = (iniPath, baseDir, name, body);
                        }
                    }
                }
            }

            foreach (var (name, body) in sections)
            {
                if (!name.StartsWith("TextureOverride", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var kv = ParseAssignments(body);
                if (!kv.TryGetValue("hash", out var rawHash)) continue;
                var hash = rawHash.Trim().ToLowerInvariant();

                // Collect active flags set in VB/IB override blocks.
                var localActives = ActiveSetRegex.Matches(body).Select(m => m.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                foreach (var a in localActives) allActiveFlags.Add(a);

                kv.TryGetValue("vb0", out var vb0);
                kv.TryGetValue("vb1", out var vb1);
                kv.TryGetValue("vb2", out var vb2);
                kv.TryGetValue("ib", out var ibRes);

                vb0 = CleanRef(vb0);
                vb1 = CleanRef(vb1);
                vb2 = CleanRef(vb2);
                ibRes = CleanRef(ibRes);
                var isNullIb = string.Equals(ibRes, "null", StringComparison.OrdinalIgnoreCase);
                if (isNullIb) ibRes = null;

                var hasVb02 = !string.IsNullOrEmpty(vb0) || !string.IsNullOrEmpty(vb2);
                var hasOnlyVb1 = !hasVb02 && !string.IsNullOrEmpty(vb1) && string.IsNullOrEmpty(ibRes) && !isNullIb;

                if (hasOnlyVb1)
                {
                    texcoordByHash[hash] = (iniPath, vb1!, body);
                    var stem = ExtractMeshStem(name);
                    if (!string.IsNullOrEmpty(stem))
                    {
                        texcoordByStem[stem] = (iniPath, vb1!, body, hash);
                    }
                    continue;
                }

                if (hasVb02 && string.IsNullOrEmpty(ibRes) && !isNullIb)
                {
                    var variants = ExtractVbVariants(body);
                    var vbFlags = ExtractTopLevelFlagAssignments(body);
                    var vbExtraTextures = ExtractTopLevelPsTextureBindings(body);
                    var so0Aliases = ExtractSo0AliasResources(body);
                    vbGroups.Add(new VbGroupInfo(iniPath, name, body, hash, vb0, vb2, vb1, null, vbFlags, variants, null, vbExtraTextures, so0Aliases));
                    continue;
                }

                if (name.Contains("VertexLimitRaise", StringComparison.OrdinalIgnoreCase))
                {
                    var vlrStem = ExtractMeshStem(name);
                    if (!string.IsNullOrEmpty(vlrStem))
                    {
                        vlrByStem[(iniPath, vlrStem.ToLowerInvariant())] = hash;
                    }
                    continue;
                }

                var lodMatch = LodNamedRangeRegex.Match(name);
                int? count = kv.TryGetValue("match_index_count", out var cStr) && int.TryParse(cStr, out var cVal)
                    ? cVal
                    : (lodMatch.Success ? int.Parse(lodMatch.Groups[1].Value) : null);
                int fVal = 0;
                var hasFirst = kv.TryGetValue("match_first_index", out var fStr) && int.TryParse(fStr, out fVal);
                var first = hasFirst ? fVal : (lodMatch.Success ? int.Parse(lodMatch.Groups[2].Value) : 0);

                if (!string.IsNullOrEmpty(ibRes) || isNullIb || count.HasValue || hasFirst)
                {
                    ibDraws.Add(new IbDrawInfo(iniPath, name, body, hash, first, count, ibRes, vb1, isNullIb, []));
                }
                else if (ContainsTextureBinding(body))
                {
                    pureTexOverrides.Add(new PureTexOverrideInfo(iniPath, name, body, hash));
                }
                else if (Regex.IsMatch(body, @"^[ \t]*handling[ \t]*=[ \t]*skip\b", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                {
                    skipOnlyOverrides.Add(new PureTexOverrideInfo(iniPath, name, body, hash, IsSkipOnly: true));
                    if (HasTopLevelHandlingSkip(body))
                    {
                        ibWrapperHasUnconditionalSkipHashes.Add(hash);
                    }
                    if (Regex.IsMatch(body, @"^[ \t]*drawindexed[ \t]*=[ \t]*auto\b", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    {
                        ibWrapperHasDrawAutoHashes.Add(hash);
                    }
                }
            }
        }

        // Convert IB draw sections whose outer IB wrapper skipped drawing (without `drawindexed = auto`) and whose body has no active draw calls
        // (e.g. commented-out `; drawindexed = ...` in Bag.ini to hide an accessory) into clean IsNullIb skip overrides.
        for (var i = 0; i < ibDraws.Count; i++)
        {
            var d = ibDraws[i];
            if (d.IsNullIb) continue;

            // Convert 0-byte empty .ib files exported by Blender XXMI for hidden subparts (e.g. VelinaBodyB.ib = 0 bytes) into clean IsNullIb skip overrides.
            if (!string.IsNullOrEmpty(d.IndexResource)
                && resourcesByKey.TryGetValue((d.SourceIni, d.IndexResource.ToLowerInvariant()), out var ibKvCheck)
                && ibKvCheck.TryGetValue("filename", out var ibRawCheck))
            {
                var ibVfsCheck = vfs.ResolvePath(GetPosixParent(d.SourceIni), ibRawCheck);
                if (ibVfsCheck is not null && vfs.GetEntryLength(ibVfsCheck) == 0)
                {
                    ibDraws[i] = d with { IndexResource = null, IsNullIb = true };
                    continue;
                }
            }

            var hasIbAssignment = !string.IsNullOrEmpty(d.IndexResource)
                || Regex.IsMatch(d.Body, @"^[ \t]*ib[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            if (!hasIbAssignment) continue;

            if (!HasTransitiveDrawCall(d.Body, callableSectionBodies)
                && !ibWrapperHasDrawAutoHashes.Contains(d.Dx11Hash)
                && (ibWrapperHasUnconditionalSkipHashes.Contains(d.Dx11Hash) || HasTopLevelHandlingSkip(d.Body)))
            {
                ibDraws[i] = d with { IndexResource = null, IsNullIb = true };
            }
        }

        // Keep genuine standalone skip-only overrides (e.g. FaceShadow / HairShadow) while ignoring DX11 IB wrapper stubs (e.g. HairIB) that share an IB hash with an ibDraw.
        var ibDrawHashes = ibDraws.Select(d => d.Dx11Hash).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var skipOv in skipOnlyOverrides)
        {
            if (!ibDrawHashes.Contains(skipOv.Dx11Hash))
            {
                pureTexOverrides.Add(skipOv);
            }
        }

        if (anyDx12)
        {
            return new InternalAnalysis(
                new AutoConvertPreflightReport(AutoConvertReadiness.AlreadyDx12, sourcePath, null, 0, 0, 0, false, ["已是 DX12 Mod"], [], []),
                docs, null, null, [], [], [], new Dictionary<string, ShapeKeyPipeline>(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }

        // Also strip sibling compute shaders that share the exact same .hlsl file as a Geometry-Shader text pipeline (e.g. CustomShaderFormatText -> Text.hlsl).
        if (gsShaderVfsPaths.Count > 0)
        {
            foreach (var (csKey, csEntry) in customComputeShaders.ToList())
            {
                var csM = Regex.Match(csEntry.Body, @"^[ \t]*cs[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                if (!csM.Success) continue;
                var csVfs = vfs.ResolvePath(csEntry.BaseDir, csM.Groups[1].Value.Trim());
                if (csVfs is not null && gsShaderVfsPaths.Contains(csVfs))
                {
                    gsStrippedShaders.Add(csKey);
                    customComputeShaders.Remove(csKey);
                }
            }
        }

        // Parse recognized DX11 ShapeKey/Anim CustomShader sections, 2-stage Live Morph Retargeting, and 2D RWTexture2D baking/HSL compute shaders.
        var shapeKeyPipelines = BuildShapeKeyPipelines(docs, shapeShaderSections, out var parsedShapeShaderNames);
        var liveMorphPipelines = BuildLiveMorphRetargetPipelines(vfs, docs, customComputeShaders, resourcesByKey, out var parsedLiveMorphNames);
        var parsedTextureComputeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (csKey, csEntry) in customComputeShaders)
        {
            if (parsedLiveMorphNames.Contains(csKey)) continue;
            if (TryClassifyTextureComputeShader(vfs, csEntry.IniPath, csEntry.BaseDir, csEntry.Name, csEntry.Body, out var texCsInfo))
            {
                textureComputeShaders[csKey] = texCsInfo!;
                parsedTextureComputeNames.Add(csKey);
            }
        }

        var unconsumedShapeShaders = shapeShaderSections.Keys
            .Where(k => !parsedShapeShaderNames.Contains(k))
            .Concat(customComputeShaders.Keys.Where(k => !parsedLiveMorphNames.Contains(k) && !parsedTextureComputeNames.Contains(k)))
            .ToList();
        if (unconsumedShapeShaders.Count > 0)
        {
            hasCustomHlsl = true;
            hlslNames.AddRange(unconsumedShapeShaders);
        }
        if (shapeKeyPipelines.Count > 0)
        {
            var skShaderLabels = parsedShapeShaderNames.Where(n => n.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase));
            warnings.Add($"已自动转换 DX11 形态键/循环动画着色器（{string.Join(", ", skShaderLabels)}）为 DX12 脏标记按需计算管线。");
        }
        if (liveMorphPipelines.Count > 0)
        {
            warnings.Add($"已自动转换 DX11 实时表情/形态重映射管线（{string.Join(", ", parsedLiveMorphNames)}）为 DX12 PreSkin 零拷贝原生计算管线。");
        }
        if (textureComputeShaders.Count > 0)
        {
            warnings.Add($"已自动转换 DX11 实时贴图烘焙/HSL 调色着色器（{string.Join(", ", textureComputeShaders.Keys)}）为 DX12 持久 RWTexture2D 按需计算管线。");
        }
        if (uiOverlayShaders.Count > 0)
        {
            warnings.Add($"已自动转换 DX11 2D 交互菜单（{string.Join(", ", uiOverlayShaders.Keys)}）为 DX12 原生 Present 叠加菜单。");
        }
        if (gsStrippedShaders.Count > 0)
        {
            warnings.Add($"已自动降级跳过 DX11 几何着色器动态文本管线（{string.Join(", ", gsStrippedShaders)}），保留完整 2D 图标/滑块/数字面板交互。");
        }

        // Strip translated DX11 ShapeKey / LiveMorph / GS-Text CustomShaders and any CommandLists referencing missing external DX11 ShaderFixes\help.ini helpers.
        var strippedSections = new HashSet<string>(parsedShapeShaderNames, StringComparer.OrdinalIgnoreCase);
        foreach (var lmName in parsedLiveMorphNames) strippedSections.Add(lmName);
        foreach (var gsName in gsStrippedShaders) strippedSections.Add(gsName);
        CollectUnsupportedPresentCommandLists(docs, strippedSections);

        if (hasCustomHlsl)
        {
            blockers.Add($"包含自定义 HLSL 着色器（{string.Join(", ", hlslNames)}），需要人工/AI 适配 DX12 管线。");
        }

        // Fill missing texcoord resources and VertexLimitRaise hashes on VB groups via stem match.
        for (var i = 0; i < vbGroups.Count; i++)
        {
            var vg = vbGroups[i];
            var stem = ExtractMeshStem(vg.SectionName);
            if (!string.IsNullOrEmpty(stem))
            {
                if (texcoordByStem.TryGetValue(stem, out var tc) && tc.Ini == vg.SourceIni)
                {
                    vg = vg with
                    {
                        TexcoordResource = string.IsNullOrEmpty(vg.TexcoordResource) ? tc.Res : vg.TexcoordResource,
                        TexcoordSectionBody = string.IsNullOrEmpty(vg.TexcoordSectionBody) ? tc.Body : vg.TexcoordSectionBody,
                        TexcoordDx11Hash = tc.Hash
                    };
                }

                if (vlrByStem.TryGetValue((vg.SourceIni, stem.ToLowerInvariant()), out var vlrHash))
                {
                    vg = vg with { VlrDx11Hash = vlrHash };
                }

                vbGroups[i] = vg;
            }
        }

        // Snapshot all `this =` texture-hash sections BEFORE AttachClassicXxmiSiblingTextures consumes named siblings,
        // so shared DX11 texture hashes (e.g. Body & Legs sharing `be85f061`) can be distributed via KnownDx11TextureHashes!
        var allClassicTexByHash = pureTexOverrides
            .Where(p => !p.IsSkipOnly && Regex.IsMatch(p.Body, @"^[ \t]*this[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            .GroupBy(p => p.Dx11Hash, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Body, StringComparer.OrdinalIgnoreCase);

        // Attach classic XXMI sibling texture-hash sections (e.g. [TextureOverrideYZHairADiffuse] `this = Resource...`)
        // directly to their parent IB draw (and inherit across subparts sharing the same DX11 IB hash, e.g. HairA -> HairB).
        var attachedClassicXxmiCount = AttachClassicXxmiSiblingTextures(ibDraws, pureTexOverrides);
        var hasAnyZzmiTextureSlot = docs.Any(d => d.Sections.Any(s => ZzmiSlotRegex.IsMatch(s.Body)));

        // Pre-link INI sibling VbGroupInfo per draw so MatchDrawToSkin can use Blend/Texcoord/VLR DX11 hashes even on brand-new profiles!
        var iniSiblingVbByDraw = new Dictionary<IbDrawInfo, HashSet<string>>();
        foreach (var d in ibDraws)
        {
            var iniVg = TryFindIniSiblingVbGroup(d, vbGroups);
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (iniVg is not null)
            {
                if (!string.IsNullOrWhiteSpace(iniVg.Dx11Hash)) set.Add(iniVg.Dx11Hash);
                if (!string.IsNullOrWhiteSpace(iniVg.TexcoordDx11Hash)) set.Add(iniVg.TexcoordDx11Hash);
                if (!string.IsNullOrWhiteSpace(iniVg.VlrDx11Hash)) set.Add(iniVg.VlrDx11Hash);
            }
            var drawStem = ExtractMeshStem(d.SectionName);
            if (!string.IsNullOrEmpty(drawStem) && vlrByStem.TryGetValue((d.SourceIni, drawStem.ToLowerInvariant()), out var directVlr))
            {
                set.Add(directVlr);
            }
            if (set.Count > 0)
            {
                iniSiblingVbByDraw[d] = set;
            }
        }

        // Precompute sibling first_index sets per DX11 IB hash so geometric subpart fingerprints can both
        // uniquely identify auto-labeled parts (e.g. Part3 with {0, 17364}) and prevent mis-mapping onto 1-subpart parts.
        var siblingFirstIndicesByHash = ibDraws
            .GroupBy(d => d.Dx11Hash, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.Select(d => d.FirstIndex).Distinct().ToHashSet(),
                StringComparer.OrdinalIgnoreCase);

        // Score all candidate (Character, Skin) profiles.
        var candidateProfiles = string.IsNullOrWhiteSpace(characterOverride)
            ? _profileService.LoadAllProfiles()
            : (_profileService.GetProfile(characterOverride) is { } single ? [single] : []);

        var hintedCharIds = DetectCharacterHints(sourcePath, docs, ibDraws, candidateProfiles, characterOverride);
        var hintedSkinTokens = ExtractHintTokens(sourcePath, docs);

        CharacterProfile? bestProfile = null;
        CharacterSkinProfile? bestSkin = null;
        List<(IbDrawInfo Draw, CharacterPartProfile Part, PartDrawRange Range, VbGroupInfo? VbGroup)> bestMatches = [];
        List<(PureTexOverrideInfo Override, CharacterPartProfile Part, string? TargetSlot)> bestPureTex = [];
        var bestScore = 0;

        foreach (var prof in candidateProfiles)
        {
            var isCharHinted = hintedCharIds.Contains(prof.Id);
            foreach (var skin in prof.Skins)
            {
                if (!string.IsNullOrWhiteSpace(skinOverride)
                    && !skin.SkinId.Equals(skinOverride, StringComparison.OrdinalIgnoreCase)
                    && !skin.DisplayName.Equals(skinOverride, StringComparison.OrdinalIgnoreCase)
                    && !skin.Aliases.Any(a => a.Equals(skinOverride, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var score = 0;
                var curMatches = new List<(IbDrawInfo Draw, CharacterPartProfile Part, PartDrawRange Range, VbGroupInfo? VbGroup)>();
                var curPureTex = new List<(PureTexOverrideInfo Override, CharacterPartProfile Part, string? TargetSlot)>();

                foreach (var draw in ibDraws)
                {
                    siblingFirstIndicesByHash.TryGetValue(draw.Dx11Hash, out var siblingFirsts);
                    iniSiblingVbByDraw.TryGetValue(draw, out var candidateVbHashes);
                    var match = MatchDrawToSkin(draw, skin, isCharHinted, siblingFirsts, candidateVbHashes);
                    if (match is null) continue;
                    score += match.Value.Score;
                    var vg = ResolveVbGroup(draw, match.Value.Part, vbGroups, texcoordByHash);
                    curMatches.Add((draw, match.Value.Part, match.Value.Range, vg));
                }

                var replacedPartIbs = curMatches
                    .Where(m => !m.Draw.IsNullIb && !string.IsNullOrEmpty(m.Draw.IndexResource))
                    .Select(m => m.Part.Dx12IbHash)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                foreach (var pt in pureTexOverrides)
                {
                    string? targetSlot = null;
                    var part = skin.Parts.FirstOrDefault(p =>
                        p.KnownDx11Hashes is not null
                        && p.KnownDx11Hashes.Any(h => h.Equals(pt.Dx11Hash, StringComparison.OrdinalIgnoreCase)));

                    if (part is null && !pt.IsSkipOnly)
                    {
                        foreach (var candidatePart in skin.Parts)
                        {
                            if (replacedPartIbs.Contains(candidatePart.Dx12IbHash)) continue;
                            if (candidatePart.KnownDx11TextureHashes is null) continue;
                            foreach (var (slotKey, hashes) in candidatePart.KnownDx11TextureHashes)
                            {
                                if (hashes.Any(h => h.Equals(pt.Dx11Hash, StringComparison.OrdinalIgnoreCase)))
                                {
                                    part = candidatePart;
                                    targetSlot = slotKey;
                                    break;
                                }
                            }
                            if (part is not null) break;
                        }
                    }

                    if (part is null && isCharHinted)
                    {
                        var sem = ExtractSemanticPartFromSection(pt.SectionName);
                        if (sem is not null)
                        {
                            part = skin.Parts.FirstOrDefault(p =>
                                p.PartId.Equals(sem.Value.CanonicalPart, StringComparison.OrdinalIgnoreCase));
                            targetSlot ??= InferTextureSlotFromSectionName(pt.SectionName, part?.TextureSlotMap);
                        }
                    }
                    else if (part is not null && targetSlot is null)
                    {
                        targetSlot = InferTextureSlotFromSectionName(pt.SectionName, part.TextureSlotMap);
                    }
                    if (part is not null)
                    {
                        score += 3;
                        curPureTex.Add((pt, part, targetSlot));
                    }
                }

                if (curMatches.Count > 0 || curPureTex.Count > 0)
                {
                    if (isCharHinted) score += 2;
                    var explicitSkinMentioned = !skin.SkinId.Equals("default", StringComparison.OrdinalIgnoreCase)
                        && (hintedSkinTokens.Contains(skin.SkinId) || hintedSkinTokens.Contains(skin.DisplayName));
                    if (explicitSkinMentioned)
                    {
                        score += 4;
                    }
                    else if (skin.SkinId.Equals("default", StringComparison.OrdinalIgnoreCase))
                    {
                        score += 1;
                    }
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    bestProfile = prof;
                    bestSkin = skin;
                    bestMatches = curMatches;
                    bestPureTex = curPureTex;
                }
            }
        }

        if (bestProfile is null || bestSkin is null || (bestMatches.Count == 0 && bestPureTex.Count == 0))
        {
            var isPureRabbitFx = ibDraws.Count == 0
                && pureTexOverrides.Count == 0
                && docs.Any(d => Regex.IsMatch(d.RawText, @"\bRabbitFX\b", RegexOptions.IgnoreCase));
            if (isPureRabbitFx)
            {
                blockers.Add("该 Mod 为纯 RabbitFX 外部发光着色器特效包（不包含模型或原生贴图槽替换），当前 DX12 环境暂未内置 RabbitFX 插件。");
            }
            else if (bestMatches.Count == 0)
            {
                blockers.Add("未命中内置角色皮肤指纹库（可能是尚未收录的新角色或新官方皮肤），需抓帧或使用 AI 移植。");
            }
            if (bestProfile is null || bestSkin is null || bestMatches.Count == 0)
            {
                if (blockers.Count == 0)
                {
                    blockers.Add("未命中内置角色皮肤指纹库（可能是尚未收录的新角色或新官方皮肤），需抓帧或使用 AI 移植。");
                }
                return new InternalAnalysis(
                    new AutoConvertPreflightReport(AutoConvertReadiness.NeedsManualOrAi, sourcePath, null, 0, ibDraws.Count, pureTexOverrides.Count, hasCustomHlsl, blockers, warnings, []),
                    docs, null, null, [], [], [], shapeKeyPipelines, strippedSections, liveMorphPipelines, textureComputeShaders, ibWrapperHasDrawAutoHashes, ibWrapperHasUnconditionalSkipHashes);
            }
        }

        // Auto-distribute shared DX11 texture-hash overrides (`this = Resource...`) onto every matched 3D mesh part
        // whose live-probed `KnownDx11TextureHashes` uses that exact DX11 texture hash (e.g. Legs sharing Body's `be85f061`!).
        if (allClassicTexByHash.Count > 0)
        {
            foreach (var (draw, part, _, vg) in bestMatches)
            {
                if (draw.IsNullIb || part.KnownDx11TextureHashes is not { Count: > 0 }) continue;
                var alreadyBound = CollectBoundPsSlots(draw.Body, part.TextureSlotMap);
                if (draw.SiblingTextures is not null)
                {
                    foreach (var (sk, _, _) in draw.SiblingTextures)
                    {
                        alreadyBound.Add(ResolveTextureSlot(sk, part.TextureSlotMap));
                    }
                }
                if (vg?.ExtraTextureBindings is not null)
                {
                    foreach (var (sn, _) in vg.ExtraTextureBindings)
                    {
                        alreadyBound.Add($"ps-t{sn}");
                    }
                }

                foreach (var (slotName, texHashes) in part.KnownDx11TextureHashes)
                {
                    var normSlot = ResolveTextureSlot(slotName, part.TextureSlotMap);
                    if (alreadyBound.Contains(normSlot)) continue;
                    var hitHash = texHashes.FirstOrDefault(h => allClassicTexByHash.ContainsKey(h));
                    if (hitHash is null) continue;
                    draw.SiblingTextures?.Add((normSlot, allClassicTexByHash[hitHash], hitHash));
                    alreadyBound.Add(normSlot);
                    attachedClassicXxmiCount++;
                }
            }
        }

        var plans = new List<MatchedMeshPlan>();
        var checkedBoneParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (draw, part, range, vg) in bestMatches)
        {
            if (part.PreSkin is not null && !draw.IsNullIb && !string.IsNullOrEmpty(draw.IndexResource) && (vg is null || (vg.Variants.Count == 0 && (string.IsNullOrEmpty(vg.PositionResource) || string.IsNullOrEmpty(vg.BlendResource)))))
            {
                warnings.Add($"部位 {part.PartId} ({draw.SectionName}) 未关联到新的 Position/Blend 顶点流，将按静态/跳过方式处理。");
            }

            var blendStride = part.PreSkin?.BlendStride ?? 32;
            Dictionary<string, string>? blendKv = null;
            if (vg?.BlendResource is not null
                && resourcesByKey.TryGetValue((vg.SourceIni, vg.BlendResource.ToLowerInvariant()), out blendKv)
                && blendKv.TryGetValue("stride", out var strideStr)
                && int.TryParse(strideStr, out var parsedStride))
            {
                blendStride = parsedStride;
            }

            // Early/outdated DX11 mod skeleton compatibility check (compares Blend.buf bone indices against live game BoneCount).
            if (part.PreSkin?.BoneCount is int liveBoneCount
                && liveBoneCount > 0
                && !draw.IsNullIb
                && vg?.BlendResource is not null
                && blendKv is not null
                && blendKv.TryGetValue("filename", out var blendRawFile)
                && checkedBoneParts.Add(part.Dx12IbHash))
            {
                var blendVfs = vfs.ResolvePath(GetPosixParent(vg.SourceIni), blendRawFile);
                if (blendVfs is not null && vfs.HasBytes(blendVfs))
                {
                    var (maxBone, distinctBones) = InspectBlendBoneRange(vfs.ReadBytes(blendVfs), blendStride);
                    if (maxBone >= liveBoneCount)
                    {
                        warnings.Add($"【早期/旧版 Mod 骨骼预警】部位 {part.PartId} ({draw.SectionName}) 含有越界骨骼索引（最大 {maxBone} >= 当前游戏 {liveBoneCount} 根），进游戏极易爆模；建议寻找适配当前版本的修复版 Mod。");
                    }
                    else if (liveBoneCount >= 16
                        && maxBone >= 8
                        && distinctBones >= (int)Math.Ceiling((maxBone + 1) * 0.90)
                        && (maxBone + 1) <= (int)(liveBoneCount * 0.75))
                    {
                        warnings.Add($"【早期/旧版 Mod 骨骼预警】部位 {part.PartId} ({draw.SectionName}) 仅连续覆盖 0..{maxBone} 共 {maxBone + 1} 根骨骼，而当前游戏该部位为 {liveBoneCount} 根骨骼，疑似早期版本 Mod（游戏更新后骨骼表已变化），进游戏可能爆模或错位；建议寻找评论区修复版，或在 port_v2.ini 中移除该部位替换以保留原版模型。");
                    }
                }
            }

            plans.Add(new MatchedMeshPlan(
                draw.SourceIni,
                draw.SectionName,
                draw.Dx11Hash,
                part.PartId,
                range.SubpartName,
                part.Dx12IbHash,
                range.FirstIndex,
                range.IndexCount,
                HasPreSkin: part.PreSkin is not null && vg is not null && !string.IsNullOrEmpty(vg.PositionResource) && !string.IsNullOrEmpty(vg.BlendResource),
                BlendStride: blendStride,
                PositionResource: vg?.PositionResource,
                BlendResource: vg?.BlendResource,
                TexcoordResource: vg?.TexcoordResource ?? draw.InlineVb1Texcoord,
                IndexResource: draw.IndexResource));
        }

        // Early/legacy XXMI texture-hash warning: old mods using `this =` without `Resource\ZZMI\*` often omit
        // explicit Diffuse overrides on secondary meshes that previously piggybacked on a shared DX11 texture hash.
        if (attachedClassicXxmiCount > 0 && !hasAnyZzmiTextureSlot)
        {
            var partsWithDiffuse = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var partsMissingDiffuse = new List<string>();
            var seenParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (draw, part, _, vg) in bestMatches)
            {
                if (draw.IsNullIb || part.PreSkin is null || string.IsNullOrEmpty(draw.IndexResource)) continue;
                var boundSlots = CollectBoundPsSlots(draw.Body, part.TextureSlotMap);
                var hasDiffuse = boundSlots.Contains("ps-t3")
                    || (draw.SiblingTextures?.Any(t => ResolveTextureSlot(t.SlotKind, part.TextureSlotMap).Equals("ps-t3", StringComparison.OrdinalIgnoreCase)) == true)
                    || (vg?.ExtraTextureBindings?.Any(t => t.Slot == 3) == true);
                if (hasDiffuse)
                {
                    partsWithDiffuse.Add(part.PartId);
                }
                else if (seenParts.Add(part.PartId))
                {
                    partsMissingDiffuse.Add(part.PartId);
                }
            }

            partsMissingDiffuse.RemoveAll(partsWithDiffuse.Contains);
            if (partsWithDiffuse.Count > 0 && partsMissingDiffuse.Count > 0)
            {
                warnings.Add($"【早期/旧版 Mod 贴图预警】该 Mod 使用早期 XXMI 贴图哈希写法（this =，未声明 Resource\\ZZMI\\*），部位 {string.Join(", ", partsMissingDiffuse)} 未单独绑定主贴图（旧版 DX11 常依赖与其他部位共享贴图哈希生效）；若进游戏出现发黑或混入原版衣服贴图，建议先使用评论区修复版 INI。");
            }
        }

        var unmatchedCount = ibDraws.Count - bestMatches.Count;
        if (unmatchedCount > 0)
        {
            var unmatchedNames = ibDraws
                .Where(d => !bestMatches.Any(m => ReferenceEquals(m.Draw, d)))
                .Select(d => $"{d.SectionName}({d.Dx11Hash})")
                .Take(6);
            warnings.Add($"有 {unmatchedCount} 个附加网格未在当前皮肤指纹中登记，转换时将跳过：{string.Join(", ", unmatchedNames)}（如该部位已抓帧为 Part3/Part4，可在「抓帧建档」用「隐藏看部位」确认并改名为对应部位名如 Tail/Wings 后覆盖入库）");
        }

        var skinMatch = new SkinMatchResult(
            bestProfile.Id,
            bestProfile.DisplayName,
            bestSkin.SkinId,
            bestSkin.DisplayName,
            bestSkin.GameVersion,
            bestMatches.Select(m => m.Part.PartId)
                .Concat(bestPureTex.Select(p => p.Part.PartId))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            bestScore,
            IsExactSkinMatch: true);

        var readiness = blockers.Count > 0
            ? AutoConvertReadiness.NeedsManualOrAi
            : (warnings.Count > 0 ? AutoConvertReadiness.ReadyWithWarnings : AutoConvertReadiness.Ready);

        var report = new AutoConvertPreflightReport(
            readiness,
            sourcePath,
            skinMatch,
            bestMatches.Count,
            unmatchedCount,
            bestPureTex.Count,
            hasCustomHlsl,
            blockers,
            warnings,
            plans);

        return new InternalAnalysis(
            report,
            docs,
            bestProfile,
            bestSkin,
            bestMatches,
            bestPureTex,
            allActiveFlags.ToList(),
            shapeKeyPipelines,
            strippedSections,
            liveMorphPipelines,
            textureComputeShaders,
            ibWrapperHasDrawAutoHashes,
            ibWrapperHasUnconditionalSkipHashes);
    }

    private sealed record BuiltPackageInfo(string ModId, string EntryIniPath);

    private BuiltPackageInfo BuildDx12V3Package(
        ModSourceVfs vfs,
        InternalAnalysis analysis,
        string pkgRoot,
        string shadersDir,
        AutoConvertOptions options)
    {
        var profile = analysis.SelectedProfile!;
        var skin = analysis.SelectedSkin!;
        var meshesDir = Path.Combine(pkgRoot, "PortMeshes");
        var texDir = Path.Combine(pkgRoot, "PortTextures");
        var outShadersDir = Path.Combine(pkgRoot, "shaders");
        Directory.CreateDirectory(meshesDir);
        Directory.CreateDirectory(texDir);
        Directory.CreateDirectory(outShadersDir);

        var modDisplayName = !string.IsNullOrWhiteSpace(options.ModName)
            ? options.ModName.Trim()
            : Path.GetFileNameWithoutExtension(analysis.Report.SourcePath);
        var modId = !string.IsNullOrWhiteSpace(options.ModId)
            ? CharacterProfileService.NormalizeId(options.ModId)
            : CharacterProfileService.NormalizeId($"{profile.Id}-{modDisplayName}-v3");
        if (modId.Length > 60) modId = modId[..60].TrimEnd('-', '_');

        // Index all resources & non-HLSL CustomShaders & CommandLists across INIs.
        var allResources = new Dictionary<string, (string IniPath, string BaseDir, string OrigName, Dictionary<string, string> Kv)>(StringComparer.OrdinalIgnoreCase);
        var allCommandLists = new List<(string IniPath, string Name, string Body)>();
        var allBlendCustomShaders = new List<(string IniPath, string Name, string Body)>();
        var allUiOverlayShaders = new List<(string BaseDir, string Name, string Body)>();
        var allKeySections = new List<(string Name, string Body)>();
        var mergedConstantsLines = new List<string>();
        var seenGlobals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rawPresentBodies = new List<string>();

        foreach (var doc in analysis.Inis)
        {
            foreach (var (sName, sBody) in doc.Sections)
            {
                if (sName.Equals("Constants", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var rawLine in sBody.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        var trimmed = rawLine.Trim();
                        if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';')) continue;
                        var gm = GlobalDeclRegex.Match(trimmed);
                        if (gm.Success)
                        {
                            if (seenGlobals.Add(gm.Groups[1].Value))
                            {
                                mergedConstantsLines.Add(trimmed);
                            }
                        }
                        else
                        {
                            mergedConstantsLines.Add(trimmed);
                        }
                    }
                }
                else if (sName.Equals("Present", StringComparison.OrdinalIgnoreCase))
                {
                    rawPresentBodies.Add(sBody);
                }
                else if (sName.StartsWith("Key", StringComparison.OrdinalIgnoreCase))
                {
                    if (!ReferencesStrippedSection(sBody, analysis.StrippedSectionNames))
                    {
                        allKeySections.Add((sName, sBody));
                    }
                }
                else if (sName.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase))
                {
                    if (!analysis.StrippedSectionNames.Contains(sName))
                    {
                        allCommandLists.Add((doc.RelativePosixPath, sName, sBody));
                    }
                }
                else if (sName.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase)
                         && !analysis.StrippedSectionNames.Contains(sName)
                         && Is2dUiOverlayShader(sName, sBody))
                {
                    allUiOverlayShaders.Add((doc.BaseDirPosix, sName, sBody));
                }
                else if (sName.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase)
                         && !analysis.StrippedSectionNames.Contains(sName)
                         && !HlslShaderBindRegex.IsMatch(sBody))
                {
                    allBlendCustomShaders.Add((doc.RelativePosixPath, sName, sBody));
                }
                else if (sName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                {
                    allResources[sName] = (doc.RelativePosixPath, doc.BaseDirPosix, sName, ParseAssignments(sBody));
                }
            }
        }

        // Identify non-file scratch/UAV resources so illegal DX11 `ScratchOrRwTex = copy CompressedDds` assignments are stripped cleanly.
        var nonFileCopyBlockedResources = new HashSet<string>(
            allResources.Values.Where(r => !r.Kv.ContainsKey("filename")).Select(r => r.OrigName),
            StringComparer.OrdinalIgnoreCase);

        // Identify CommandLists that dispatch custom 2D texture-baking CS (`cs-u*` / `TextureComputeShaders`) so dirty-flagged `[Present]` blocks
        // move onto the Direct command list inside the primary `[CommandList_PreSkin_*]` (keeping `[Present]` 100% pure 2D UI!).
        var computeCommandLists = CollectComputeCommandLists(allCommandLists, analysis.TextureComputeShaders);
        var (mergedPresentLines, deferredPreSkinComputeLines) = PartitionPresentBodies(
            rawPresentBodies,
            analysis.StrippedSectionNames,
            analysis.ShapeKeyPipelines,
            computeCommandLists);

        // Copy helper for VFS asset -> PortMeshes or PortTextures with deduplicated destination filename.
        var copiedAssets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string CopyAsset(string vfsPath, string subFolder, string outDir)
        {
            if (copiedAssets.TryGetValue(vfsPath, out var existingRel))
            {
                return existingRel;
            }

            var fileName = Path.GetFileName(vfsPath.Replace('/', Path.DirectorySeparatorChar));
            var safeName = SanitizeFileName(fileName);
            var candidate = Path.Combine(outDir, safeName);
            if (File.Exists(candidate))
            {
                var stem = Path.GetFileNameWithoutExtension(safeName);
                var ext = Path.GetExtension(safeName);
                var shortHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(vfsPath)))[..6].ToLowerInvariant();
                safeName = $"{stem}_{shortHash}{ext}";
                candidate = Path.Combine(outDir, safeName);
            }

            File.WriteAllBytes(candidate, vfs.ReadBytes(vfsPath));
            var relWin = $@"{subFolder}\{safeName}";
            copiedAssets[vfsPath] = relWin;
            return relWin;
        }

        var extraConstantsLines = new List<string>();
        var sb = new StringBuilder();
        sb.AppendLine($"; Auto-converted to Project Bunny DX12 v3 Single-PreSkin");
        sb.AppendLine($"; Mod: {modDisplayName} | Character: {profile.DisplayName} | Skin: {skin.DisplayName} (v{skin.GameVersion})");
        sb.AppendLine();

        sb.AppendLine(";;__PB_CONSTANTS_PLACEHOLDER__");

        if (mergedPresentLines.Count > 0)
        {
            sb.AppendLine("[Present]");
            foreach (var l in mergedPresentLines) sb.AppendLine(l);
            sb.AppendLine();
        }

        foreach (var (kName, kBody) in allKeySections)
        {
            sb.AppendLine($"[{kName}]");
            sb.AppendLine(kBody.TrimEnd());
            sb.AppendLine();
        }

        // Arm DX12 IB TextureOverride chain (required by Project Bunny DX12 runtime).
        sb.AppendLine("[ShaderRegex_ArmDrawChain]");
        sb.AppendLine("shader_model = ps_6_0");
        sb.AppendLine("CheckTextureOverride = ib");
        sb.AppendLine();

        // Always filter Character Outline PS (6ca74992200d35ca -> filter_index = 2) so 3D draws skip ps-t3..6 on Outline Pass
        // and never fall back from fast ModDrawSrvDirect to slow ModDrawSrvLegacy!
        var emittedFilterHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        sb.AppendLine("[ShaderOverride_PS_CharOutline]");
        sb.AppendLine("hash = 6ca74992200d35ca");
        sb.AppendLine("filter_index = 2");
        sb.AppendLine();
        emittedFilterHashes.Add("6ca74992200d35ca");

        // Emit Face ShaderOverrides if needed by pure texture overrides or Face IB draws.
        var hasFaceMatchedDraw = analysis.MatchedDraws.Any(m => !m.Draw.IsNullIb && m.Part.PartId.Equals("Face", StringComparison.OrdinalIgnoreCase));
        if ((analysis.MatchedPureTextures.Count > 0 || hasFaceMatchedDraw) && skin.ShaderFilters is { Count: > 0 })
        {
            foreach (var sf in skin.ShaderFilters)
            {
                if (!emittedFilterHashes.Add(sf.ShaderHash)) continue;
                sb.AppendLine($"[{sf.Name}]");
                sb.AppendLine($"hash = {sf.ShaderHash}");
                sb.AppendLine($"filter_index = {sf.FilterIndex}");
                sb.AppendLine();
            }
        }

        // Detect cross-part `ResourceX = ref so0` borrows (e.g. Legs draw borrowing Body's skinned VB0 to draw bare-skin torso with Legs' material).
        var so0ProducerKeyByAlias = new Dictionary<string, (string PreSkinKey, string PartId)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, part, _, vg) in analysis.MatchedDraws)
        {
            if (part.PreSkin is null || vg?.So0AliasResources is not { Count: > 0 }) continue;
            var key = part.PreSkin.T0PositionHash.ToLowerInvariant();
            foreach (var alias in vg.So0AliasResources)
            {
                so0ProducerKeyByAlias.TryAdd(alias, (key, part.PartId));
            }
        }

        var persistentSkinnedOutKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (so0ProducerKeyByAlias.Count > 0)
        {
            foreach (var (draw, part, _, _) in analysis.MatchedDraws)
            {
                if (part.PreSkin is null || draw.IsNullIb) continue;
                var consumerKey = part.PreSkin.T0PositionHash.ToLowerInvariant();
                foreach (Match vm in Regex.Matches(draw.Body, @"^[ \t]*vb0[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                {
                    var vb0Target = vm.Groups[1].Value.Trim();
                    if (so0ProducerKeyByAlias.TryGetValue(vb0Target, out var prod)
                        && !prod.PreSkinKey.Equals(consumerKey, StringComparison.OrdinalIgnoreCase))
                    {
                        persistentSkinnedOutKeys.Add(prod.PreSkinKey);
                        persistentSkinnedOutKeys.Add(consumerKey);
                    }
                }
            }
        }

        // Deduplicated PreSkin emission keyed by Part.PreSkin.T0PositionHash (supports single & multi-variant VB switching!).
        var emittedPreSkins = new Dictionary<string, EmittedPreSkinInfo>(StringComparer.OrdinalIgnoreCase);
        var neededShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var referencedTextureResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var needsOriginalT7 = false;
        var deferredComputeAttached = false;

        // Order PreSkin emission so primary unconditional Body/Legs/Hair PreSkin receives any deferred `[Present]` texture-bake dispatches.
        var orderedPreSkinCandidates = analysis.MatchedDraws
            .OrderBy(m => m.Part.PartId.Equals("Body", StringComparison.OrdinalIgnoreCase) ? 0
                : m.Part.PartId.Equals("Legs", StringComparison.OrdinalIgnoreCase) ? 1
                : m.Part.PartId.Equals("Hair", StringComparison.OrdinalIgnoreCase) ? 2 : 3)
            .ToList();

        foreach (var (draw, part, range, vg) in orderedPreSkinCandidates)
        {
            if (part.PreSkin is null || vg is null || draw.IsNullIb)
            {
                continue;
            }
            var drawHasIb = !string.IsNullOrEmpty(draw.IndexResource)
                || Regex.IsMatch(draw.Body, @"^[ \t]*ib[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            if (!drawHasIb)
            {
                continue;
            }

            var variants = vg.Variants.Count > 0
                ? vg.Variants
                : (!string.IsNullOrEmpty(vg.PositionResource) && !string.IsNullOrEmpty(vg.BlendResource)
                    ? [new VbVariantPair(null, vg.PositionResource, vg.BlendResource)]
                    : new List<VbVariantPair>());
            if (variants.Count == 0) continue;

            var preSkinKey = part.PreSkin.T0PositionHash.ToLowerInvariant();
            if (emittedPreSkins.ContainsKey(preSkinKey))
            {
                continue;
            }

            // Validate & collect all variant Position/Blend buffers (supporting ShapeKey/Anim morphed positions!).
            var resolvedVariants = new List<(VbVariantPair Pair, string PosOutName, string BlendOutName, int PosStride, int BlendStride, int VertexCount, int GroupsX, string ShaderFile, List<string> PreSkinMorphRunLines, string BlendVfsPath)>();
            var maxVertexCount = 0;
            var sharedPosStride = 40;

            for (var vi = 0; vi < variants.Count; vi++)
            {
                var vpair = variants[vi];
                var hasShapePipe = analysis.ShapeKeyPipelines.TryGetValue(vpair.PositionResource, out var shapePipe);
                LiveMorphRetargetPipeline? liveMorph = null;
                var hasLiveMorph = analysis.LiveMorphPipelines is not null
                    && analysis.LiveMorphPipelines.TryGetValue(vpair.PositionResource, out liveMorph);
                var actualPosKey = hasLiveMorph
                    ? liveMorph!.BasisPosResource
                    : (hasShapePipe ? shapePipe!.BasePosResource : vpair.PositionResource);

                if (!allResources.TryGetValue(actualPosKey, out var posResInfo)
                    || !allResources.TryGetValue(vpair.BlendResource, out var blendResInfo)
                    || !posResInfo.Kv.TryGetValue("filename", out var posRawFile)
                    || !blendResInfo.Kv.TryGetValue("filename", out var blendRawFile))
                {
                    continue;
                }

                var posVfs = vfs.ResolvePath(posResInfo.BaseDir, posRawFile);
                var blendVfs = vfs.ResolvePath(blendResInfo.BaseDir, blendRawFile);
                if (posVfs is null || blendVfs is null) continue;

                var posStride = posResInfo.Kv.TryGetValue("stride", out var psStr) && int.TryParse(psStr, out var ps) ? ps : 40;
                var blendStride = blendResInfo.Kv.TryGetValue("stride", out var bsStr) && int.TryParse(bsStr, out var bs) ? bs : part.PreSkin.BlendStride;
                var posBytes = vfs.ReadBytes(posVfs);
                var vCount = Math.Max(1, posBytes.Length / Math.Max(1, posStride));
                var gX = (vCount + Math.Max(1, part.PreSkin.ThreadsX) - 1) / Math.Max(1, part.PreSkin.ThreadsX);
                var sFile = blendStride == 4 ? "generic_1bone_skin_dx12.cso" : "generic_lbs_skin_dx12.cso";
                neededShaders.Add(sFile);

                var posRel = CopyAsset(posVfs, "PortMeshes", meshesDir);
                var blendRel = CopyAsset(blendVfs, "PortMeshes", meshesDir);
                var suffix = variants.Count == 1 ? string.Empty : $"_v{vi + 1}";
                var basePosOutName = $"Resource_{part.PartId}{suffix}_Position";
                var blendOutName = $"Resource_{part.PartId}{suffix}_Blend";

                sb.AppendLine($"[{basePosOutName}]");
                sb.AppendLine("type = StructuredBuffer");
                sb.AppendLine($"stride = {posStride}");
                sb.AppendLine($"filename = {posRel}");
                sb.AppendLine();

                sb.AppendLine($"[{blendOutName}]");
                sb.AppendLine("type = StructuredBuffer");
                sb.AppendLine($"stride = {blendStride}");
                sb.AppendLine($"filename = {blendRel}");
                sb.AppendLine();

                var skinInputPosName = basePosOutName;
                var morphRunLines = new List<string>();

                if (liveMorph is not null)
                {
                    var slotDims = new Dictionary<(string Kind, int Slot), (int Elements, int Stride)>();
                    var recoverSrvBindings = new List<(int Slot, string ResName)>();
                    var applySrvBindings = new List<(int Slot, string ResName)>();
                    var restVertexCount = 0;

                    foreach (var (slot, origResName) in liveMorph.RecoverExtraSrvs)
                    {
                        if (!allResources.TryGetValue(origResName, out var extraInfo)
                            || !extraInfo.Kv.TryGetValue("filename", out var extraRawFile))
                        {
                            continue;
                        }
                        var extraVfs = vfs.ResolvePath(extraInfo.BaseDir, extraRawFile);
                        if (extraVfs is null) continue;
                        var extraStride = extraInfo.Kv.TryGetValue("stride", out var esStr) && int.TryParse(esStr, out var es) ? es : 40;
                        var extraBytes = vfs.ReadBytes(extraVfs);
                        var extraElems = Math.Max(1, extraBytes.Length / Math.Max(1, extraStride));
                        if (extraStride == posStride && restVertexCount == 0)
                        {
                            restVertexCount = extraElems;
                        }
                        var extraRel = CopyAsset(extraVfs, "PortMeshes", meshesDir);
                        var outResName = $"Resource_{part.PartId}{suffix}_MorphRecT{slot}";
                        sb.AppendLine($"[{outResName}]");
                        sb.AppendLine("type = StructuredBuffer");
                        sb.AppendLine($"stride = {extraStride}");
                        sb.AppendLine($"filename = {extraRel}");
                        sb.AppendLine();
                        recoverSrvBindings.Add((slot, outResName));
                        slotDims[("t", slot)] = (extraElems, extraStride);
                    }

                    if (restVertexCount <= 0)
                    {
                        restVertexCount = part.PreSkin.OriginalVertexCount is > 0 ? part.PreSkin.OriginalVertexCount.Value : vCount;
                    }
                    slotDims[("t", 0)] = (restVertexCount, posStride);

                    var weightsStride = 4;
                    var weightsCount = Math.Max(1, liveMorph.RecoverDispatch.X);
                    if (allResources.TryGetValue(liveMorph.WeightsResource, out var wInfo))
                    {
                        if (wInfo.Kv.TryGetValue("stride", out var wsStr) && int.TryParse(wsStr, out var ws) && ws > 0)
                        {
                            weightsStride = ws;
                        }
                        if (wInfo.Kv.TryGetValue("filename", out var wRawFile))
                        {
                            var wVfs = vfs.ResolvePath(wInfo.BaseDir, wRawFile);
                            if (wVfs is not null)
                            {
                                var wBytes = vfs.ReadBytes(wVfs);
                                if (wBytes.Length >= weightsStride)
                                {
                                    weightsCount = wBytes.Length / weightsStride;
                                }
                            }
                        }
                    }
                    slotDims[("u", liveMorph.RecoverWeightsUavSlot)] = (weightsCount, weightsStride);

                    foreach (var (slot, origResName) in liveMorph.ApplyExtraSrvs)
                    {
                        if (!allResources.TryGetValue(origResName, out var appInfo)
                            || !appInfo.Kv.TryGetValue("filename", out var appRawFile))
                        {
                            continue;
                        }
                        var appVfs = vfs.ResolvePath(appInfo.BaseDir, appRawFile);
                        if (appVfs is null) continue;
                        var appStride = appInfo.Kv.TryGetValue("stride", out var asStr) && int.TryParse(asStr, out var ast) ? ast : posStride;
                        var appRel = CopyAsset(appVfs, "PortMeshes", meshesDir);
                        var outResName = $"Resource_{part.PartId}{suffix}_MorphAppT{slot}";
                        sb.AppendLine($"[{outResName}]");
                        sb.AppendLine("type = StructuredBuffer");
                        sb.AppendLine($"stride = {appStride}");
                        sb.AppendLine($"filename = {appRel}");
                        sb.AppendLine();
                        applySrvBindings.Add((slot, outResName));
                    }

                    var weightsOutName = $"Resource_{part.PartId}{suffix}_MorphWeights";
                    sb.AppendLine($"[{weightsOutName}]");
                    sb.AppendLine("type = RWStructuredBuffer");
                    sb.AppendLine($"stride = {weightsStride}");
                    sb.AppendLine($"array = {weightsCount}");
                    sb.AppendLine("compute_scope = command_list");
                    sb.AppendLine("compute_full_write = 1");
                    sb.AppendLine();

                    var morphedOutName = $"Resource_{part.PartId}{suffix}_LiveMorphed";
                    sb.AppendLine($"[{morphedOutName}]");
                    sb.AppendLine("type = RWStructuredBuffer");
                    sb.AppendLine($"stride = {posStride}");
                    sb.AppendLine($"array = {vCount}");
                    sb.AppendLine("compute_scope = command_list");
                    sb.AppendLine("compute_full_write = 1");
                    sb.AppendLine();

                    var recoverHlslFile = $"pb_{part.PartId.ToLowerInvariant()}{suffix}_morph_recover_dx12.hlsl";
                    var applyHlslFile = $"pb_{part.PartId.ToLowerInvariant()}{suffix}_morph_apply_dx12.hlsl";
                    var rawRecoverHlsl = D3dxIniParser.DecodeUtf8(vfs.ReadBytes(liveMorph.RecoverHlslVfsPath));
                    var rewrittenRecoverHlsl = RewriteRecoverHlslForNativeCsT0(rawRecoverHlsl, liveMorph.RecoverTargetSlot, slotDims);
                    File.WriteAllText(Path.Combine(outShadersDir, recoverHlslFile), rewrittenRecoverHlsl, new UTF8Encoding(false));
                    File.WriteAllBytes(Path.Combine(outShadersDir, applyHlslFile), vfs.ReadBytes(liveMorph.ApplyHlslVfsPath));

                    var recoverCsSection = $"CustomShader_{part.PartId}{suffix}_MorphRecover";
                    sb.AppendLine($"[{recoverCsSection}]");
                    sb.AppendLine($@"cs = shaders\{recoverHlslFile}");
                    sb.AppendLine("compute_native_inputs = cs-t0");
                    foreach (var (slot, rName) in recoverSrvBindings)
                    {
                        sb.AppendLine($"cs-t{slot} = {rName}");
                    }
                    sb.AppendLine($"cs-u{liveMorph.RecoverWeightsUavSlot} = {weightsOutName}");
                    sb.AppendLine($"dispatch = {liveMorph.RecoverDispatch.X}, {liveMorph.RecoverDispatch.Y}, {liveMorph.RecoverDispatch.Z}");
                    sb.AppendLine();

                    var applyCsSection = $"CustomShader_{part.PartId}{suffix}_MorphApply";
                    sb.AppendLine($"[{applyCsSection}]");
                    sb.AppendLine($@"cs = shaders\{applyHlslFile}");
                    sb.AppendLine($"cs-t{liveMorph.ApplyBasisSlot} = {basePosOutName}");
                    foreach (var (slot, rName) in applySrvBindings)
                    {
                        sb.AppendLine($"cs-t{slot} = {rName}");
                    }
                    sb.AppendLine($"cs-t{liveMorph.ApplyWeightsSrvSlot} = {weightsOutName}");
                    sb.AppendLine($"cs-u{liveMorph.ApplyResultUavSlot} = {morphedOutName}");
                    sb.AppendLine($"dispatch = {liveMorph.ApplyDispatch.X}, {liveMorph.ApplyDispatch.Y}, {liveMorph.ApplyDispatch.Z}");
                    sb.AppendLine();

                    skinInputPosName = morphedOutName;
                    morphRunLines.Add($"run = {recoverCsSection}");
                    morphRunLines.Add($"run = {applyCsSection}");
                }
                else if (hasShapePipe && shapePipe!.Steps.Count > 0)
                {
                    // Persistent single GPU buffer (do NOT use compute_scope = command_list here: avoids multiplying 12MB+ morph buffers across DX12 command allocators).
                    var morphPosName = $"Resource_{part.PartId}{suffix}_MorphPos";
                    sb.AppendLine($"[{morphPosName}]");
                    sb.AppendLine("type = RWStructuredBuffer");
                    sb.AppendLine($"stride = {posStride}");
                    sb.AppendLine($"array = {vCount}");
                    sb.AppendLine();

                    neededShaders.Add("generic_shapekey_init_dx12.cso");
                    var initShaderName = $"CustomShader_{part.PartId}{suffix}_ShapeInit";
                    sb.AppendLine($"[{initShaderName}]");
                    sb.AppendLine("cs = shaders\\generic_shapekey_init_dx12.cso");
                    sb.AppendLine($"cs-t0 = {basePosOutName}");
                    sb.AppendLine($"cs-u0 = {morphPosName}");
                    sb.AppendLine($"dispatch = {gX}, 1, 1");
                    sb.AppendLine();

                    var emittedShapeResources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    var innerMorphLines = new List<string> { $"    run = {initShaderName}" };
                    var initVar = $"$pb_{part.PartId}{suffix}_morph_init";
                    extraConstantsLines.Add($"global {initVar} = 0");
                    var dirtyClauses = new List<string> { $"{initVar} == 0" };
                    var updatePrevLines = new List<string> { $"    {initVar} = 1" };

                    var stepIdx = 0;
                    foreach (var step in shapePipe.Steps)
                    {
                        if (!allResources.TryGetValue(step.ShapeResource, out var skResInfo)
                            || !skResInfo.Kv.TryGetValue("filename", out var skRawFile))
                        {
                            continue;
                        }
                        var skVfs = vfs.ResolvePath(skResInfo.BaseDir, skRawFile);
                        if (skVfs is null) continue;

                        stepIdx++;
                        if (!emittedShapeResources.TryGetValue(step.ShapeResource, out var skOutName))
                        {
                            skOutName = $"Resource_{part.PartId}{suffix}_Shape_{stepIdx}";
                            emittedShapeResources[step.ShapeResource] = skOutName;
                            var skRel = CopyAsset(skVfs, "PortMeshes", meshesDir);
                            sb.AppendLine($"[{skOutName}]");
                            sb.AppendLine("type = StructuredBuffer");
                            sb.AppendLine($"stride = {posStride}");
                            sb.AppendLine($"filename = {skRel}");
                            sb.AppendLine();
                        }

                        var csFile = step.IsAnim ? "generic_shapekey_anim_dx12.cso" : "generic_shapekey_add_dx12.cso";
                        neededShaders.Add(csFile);
                        var skShaderName = $"CustomShader_{part.PartId}{suffix}_{(step.IsAnim ? "Anim" : "Shape")}_{stepIdx}";
                        sb.AppendLine($"[{skShaderName}]");
                        foreach (var preStmt in step.PreStatements)
                        {
                            sb.AppendLine(preStmt);
                        }
                        sb.AppendLine($"x88 = {step.ParamExpr}");
                        sb.AppendLine($"cs = shaders\\{csFile}");
                        sb.AppendLine($"cs-t0 = {basePosOutName}");
                        sb.AppendLine($"cs-t1 = {skOutName}");
                        sb.AppendLine($"cs-u0 = {morphPosName}");
                        sb.AppendLine($"dispatch = {gX}, 1, 1");
                        sb.AppendLine();

                        if (step.IsAnim)
                        {
                            if (!string.IsNullOrWhiteSpace(step.Condition))
                            {
                                dirtyClauses.Add($"({step.Condition})");
                                innerMorphLines.Add($"    if {step.Condition}");
                                innerMorphLines.Add($"        run = {skShaderName}");
                                innerMorphLines.Add("    endif");
                            }
                            else
                            {
                                dirtyClauses.Add("1 == 1");
                                innerMorphLines.Add($"    run = {skShaderName}");
                            }
                        }
                        else
                        {
                            var prevVar = $"$pb_{part.PartId}{suffix}_prev_{stepIdx}";
                            extraConstantsLines.Add($"global {prevVar} = -99999");
                            dirtyClauses.Add($"{step.ParamExpr} != {prevVar}");
                            updatePrevLines.Add($"    {prevVar} = {step.ParamExpr}");

                            if (!string.IsNullOrWhiteSpace(step.Condition))
                            {
                                innerMorphLines.Add($"    if {step.Condition}");
                                innerMorphLines.Add($"        run = {skShaderName}");
                                innerMorphLines.Add("    endif");
                            }
                            else
                            {
                                innerMorphLines.Add($"    if {step.ParamExpr} != 0");
                                innerMorphLines.Add($"        run = {skShaderName}");
                                innerMorphLines.Add("    endif");
                            }
                        }
                    }

                    if (stepIdx > 0)
                    {
                        skinInputPosName = morphPosName;
                        morphRunLines.Add($"if {string.Join(" || ", dirtyClauses)}");
                        morphRunLines.AddRange(innerMorphLines);
                        morphRunLines.AddRange(updatePrevLines);
                        morphRunLines.Add("endif");
                    }
                    else
                    {
                        morphRunLines.Clear();
                    }
                }

                maxVertexCount = Math.Max(maxVertexCount, vCount);
                sharedPosStride = posStride;
                resolvedVariants.Add((vpair, skinInputPosName, blendOutName, posStride, blendStride, vCount, gX, sFile, morphRunLines, blendVfs));
            }

            if (resolvedVariants.Count == 0) continue;

            // Local helper: copy Texcoord buffer to PortMeshes\, auto-upgrading legacy ZZZ 1.x/2.x 36-byte Face Texcoord.buf
            // (`COLOR0`[4] + `TEXCOORD0..3`[32]) into ZZZ 3.x 48-byte Face Texcoord.buf (`COLOR0`[4] + `float3(128/255,64/255,0)`[12] + `TEXCOORD0..3`[32]).
            (string RelPath, int EffectiveStride) CopyOrUpgradeTexcoord(string tcVfsPath, int rawTcStride)
            {
                if (part.PartId.Equals("Face", StringComparison.OrdinalIgnoreCase) && rawTcStride == 36)
                {
                    var rawTcBytes = vfs.ReadBytes(tcVfsPath);
                    if (rawTcBytes.Length > 0 && rawTcBytes.Length % 36 == 0)
                    {
                        var upgraded = UpgradeLegacyFaceTexcoord36To48(rawTcBytes);
                        var fileName = SanitizeFileName(Path.GetFileNameWithoutExtension(tcVfsPath.Replace('/', Path.DirectorySeparatorChar))) + "_v34_48.buf";
                        File.WriteAllBytes(Path.Combine(meshesDir, fileName), upgraded);
                        return ($@"PortMeshes\{fileName}", 48);
                    }
                }
                return (CopyAsset(tcVfsPath, "PortMeshes", meshesDir), rawTcStride);
            }

            // Emit Texcoord resource(s) (supporting both single vb1 and conditional multi-variant vb1 like Belle).
            string? texcoordEmitBlock = null;
            string? primaryTexcoordVfs = null;
            var primaryTexcoordStride = 20;
            if (!string.IsNullOrWhiteSpace(vg.TexcoordSectionBody))
            {
                var tcMatches = Regex.Matches(vg.TexcoordSectionBody, @"\bvb1\s*=\s*(?:ref\s+)?([^\s;]+)", RegexOptions.IgnoreCase);
                var distinctTcs = tcMatches.Select(m => m.Groups[1].Value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (distinctTcs.Count > 1)
                {
                    var tcRename = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (var ti = 0; ti < distinctTcs.Count; ti++)
                    {
                        var origTc = distinctTcs[ti];
                        if (allResources.TryGetValue(origTc, out var tcInfo) && tcInfo.Kv.TryGetValue("filename", out var tcRawFile))
                        {
                            var tcVfs = vfs.ResolvePath(tcInfo.BaseDir, tcRawFile);
                            if (tcVfs is not null)
                            {
                                var rawTcStride = tcInfo.Kv.TryGetValue("stride", out var tsStr) && int.TryParse(tsStr, out var ts) ? ts : 20;
                                var (tcRel, tcStride) = CopyOrUpgradeTexcoord(tcVfs, rawTcStride);
                                var newTcName = $"Resource_{part.PartId}_v{ti + 1}_Texcoord";
                                tcRename[origTc] = newTcName;
                                sb.AppendLine($"[{newTcName}]");
                                sb.AppendLine("type = Buffer");
                                sb.AppendLine($"stride = {tcStride}");
                                sb.AppendLine($"filename = {tcRel}");
                                sb.AppendLine();
                            }
                        }
                    }

                    if (tcRename.Count > 0)
                    {
                        var tcBlockSb = new StringBuilder();
                        foreach (var line in vg.TexcoordSectionBody.Split(['\r', '\n']))
                        {
                            var t = line.Trim();
                            if (string.IsNullOrEmpty(t) || t.StartsWith(';') || t.StartsWith("hash", StringComparison.OrdinalIgnoreCase)) continue;
                            var rewrittenLine = line;
                            foreach (var (oldTc, newTc) in tcRename)
                            {
                                rewrittenLine = Regex.Replace(rewrittenLine, $@"\b{Regex.Escape(oldTc)}\b", newTc, RegexOptions.IgnoreCase);
                            }
                            tcBlockSb.AppendLine(rewrittenLine.TrimEnd());
                        }
                        texcoordEmitBlock = SanitizeUnbalancedControlFlow(tcBlockSb.ToString());
                    }
                }
            }

            if (string.IsNullOrEmpty(texcoordEmitBlock))
            {
                var tcResName = vg.TexcoordResource ?? draw.InlineVb1Texcoord;
                if (!string.IsNullOrEmpty(tcResName)
                    && allResources.TryGetValue(tcResName, out var tcInfo)
                    && tcInfo.Kv.TryGetValue("filename", out var tcRawFile))
                {
                    var tcVfs = vfs.ResolvePath(tcInfo.BaseDir, tcRawFile);
                    if (tcVfs is not null)
                    {
                        var rawTcStride = tcInfo.Kv.TryGetValue("stride", out var tsStr) && int.TryParse(tsStr, out var ts) ? ts : 20;
                        var (tcRel, tcStride) = CopyOrUpgradeTexcoord(tcVfs, rawTcStride);
                        var texcoordOutName = $"Resource_{part.PartId}_Texcoord";
                        sb.AppendLine($"[{texcoordOutName}]");
                        sb.AppendLine("type = Buffer");
                        sb.AppendLine($"stride = {tcStride}");
                        sb.AppendLine($"filename = {tcRel}");
                        sb.AppendLine();
                        texcoordEmitBlock = $"vb1 = {texcoordOutName}";
                        primaryTexcoordVfs = tcVfs;
                        primaryTexcoordStride = tcStride;
                    }
                }
            }

            var skinnedOutName = $"Resource_{part.PartId}_SkinnedOut";
            var paletteOutName = $"Resource_{part.PartId}_LivePalette";
            var cmdSection = $"CommandList_PreSkin_{part.PartId}";

            sb.AppendLine($"[{skinnedOutName}]");
            sb.AppendLine("type = RWStructuredBuffer");
            sb.AppendLine($"stride = {sharedPosStride}");
            sb.AppendLine($"array = {maxVertexCount}");
            // Keep transient command_list pooling for meshes <= 4 MB (RecordedStreamBuffers::MaximumBytes) unless
            // cross-part `ref so0` borrows require persistent UAV visibility across command lists.
            if (!persistentSkinnedOutKeys.Contains(preSkinKey) && (long)maxVertexCount * sharedPosStride <= 4L * 1024 * 1024)
            {
                sb.AppendLine("compute_scope = command_list");
                sb.AppendLine("compute_full_write = 1");
            }
            sb.AppendLine();

            for (var vi = 0; vi < resolvedVariants.Count; vi++)
            {
                var rv = resolvedVariants[vi];
                var csName = resolvedVariants.Count == 1
                    ? $"CustomShader_{part.PartId}_Skin"
                    : $"CustomShader_{part.PartId}_Skin_v{vi + 1}";
                sb.AppendLine($"[{csName}]");
                sb.AppendLine($"cs = shaders\\{rv.ShaderFile}");
                sb.AppendLine($"cs-t0 = {rv.PosOutName}");
                sb.AppendLine($"cs-t1 = {rv.BlendOutName}");
                sb.AppendLine($"cs-t2 = {paletteOutName}");
                sb.AppendLine($"cs-u0 = {skinnedOutName}");
                sb.AppendLine($"dispatch = {rv.GroupsX}, 1, 1");
                sb.AppendLine();
            }

            sb.AppendLine($"[{cmdSection}]");
            foreach (var assignment in vg.ActiveFlags)
            {
                sb.AppendLine(assignment);
            }
            if (!deferredComputeAttached && deferredPreSkinComputeLines.Count > 0)
            {
                foreach (var dl in deferredPreSkinComputeLines)
                {
                    sb.AppendLine(dl);
                }
                deferredComputeAttached = true;
            }
            string blendEmitBlock;
            if (resolvedVariants.Count == 1)
            {
                var singleCond = resolvedVariants[0].Pair.Condition;
                if (!string.IsNullOrWhiteSpace(singleCond))
                {
                    sb.AppendLine($"if {singleCond}");
                    foreach (var ml in resolvedVariants[0].PreSkinMorphRunLines)
                    {
                        sb.AppendLine($"    {ml}");
                    }
                    sb.AppendLine($"    run = CustomShader_{part.PartId}_Skin");
                    sb.AppendLine("endif");
                }
                else
                {
                    foreach (var ml in resolvedVariants[0].PreSkinMorphRunLines)
                    {
                        sb.AppendLine(ml);
                    }
                    sb.AppendLine($"run = CustomShader_{part.PartId}_Skin");
                }
                blendEmitBlock = $"vb2 = {resolvedVariants[0].BlendOutName}";
            }
            else
            {
                var blendSb = new StringBuilder();
                for (var vi = 0; vi < resolvedVariants.Count; vi++)
                {
                    var rv = resolvedVariants[vi];
                    var kw = vi == 0 ? "if" : "elif";
                    var cond = string.IsNullOrWhiteSpace(rv.Pair.Condition) ? "1 == 1" : rv.Pair.Condition;
                    sb.AppendLine($"{kw} {cond}");
                    foreach (var ml in rv.PreSkinMorphRunLines)
                    {
                        sb.AppendLine($"    {ml}");
                    }
                    sb.AppendLine($"    run = CustomShader_{part.PartId}_Skin_v{vi + 1}");
                    blendSb.AppendLine($"{kw} {cond}");
                    blendSb.AppendLine($"    vb2 = {rv.BlendOutName}");
                }
                sb.AppendLine("endif");
                blendSb.Append("endif");
                blendEmitBlock = blendSb.ToString();
            }
            sb.AppendLine();

            sb.AppendLine($"[TextureOverride_PreSkin_{part.PartId}]");
            sb.AppendLine($"hash = {part.PreSkin.T0PositionHash}");
            sb.AppendLine($"cs_hash = {part.PreSkin.CsHash}");
            sb.AppendLine($"match_cs_t0_hash = {part.PreSkin.T0PositionHash}");
            if (!string.IsNullOrWhiteSpace(part.PreSkin.T1BlendHash))
            {
                sb.AppendLine($"match_cs_t1_hash = {part.PreSkin.T1BlendHash}");
            }
            sb.AppendLine($"cs_palette_srv_slot = {part.PreSkin.PaletteSrvSlot}");
            sb.AppendLine($"cs_preskin_palette_resource = {paletteOutName}");
            sb.AppendLine($"cs_preskin_output_resource = {skinnedOutName}");
            sb.AppendLine($"cs_preskin_command_list = {cmdSection}");
            sb.AppendLine();

            emittedPreSkins[preSkinKey] = new EmittedPreSkinInfo(
                part.PartId,
                skinnedOutName,
                texcoordEmitBlock,
                blendEmitBlock,
                maxVertexCount,
                sharedPosStride,
                resolvedVariants[0].BlendStride,
                primaryTexcoordVfs,
                primaryTexcoordStride,
                resolvedVariants[0].BlendVfsPath);
        }

        // Identify resources whose backing file actually exists in VFS (or are valid non-file RWTexture2D/scratch resources),
        // so dangling references to files omitted by the mod author (e.g. missing Tattoo2.dds on cs-t3) rewrite cleanly to `cs-t3 = null` instead of aborting DX12 CS dispatch!
        var validResNames = new HashSet<string>(
            allResources.Values
                .Where(r => !r.Kv.TryGetValue("filename", out var fn) || vfs.ResolvePath(r.BaseDir, fn) is not null)
                .Select(r => r.OrigName),
            StringComparer.OrdinalIgnoreCase);

        // Emit Draw sections for each matched IB draw (supporting single IB, conditional multi-IB, conditional geometry, pure-texture range draws, `ib = null` skip, classic XXMI textures, and cross-part `ref so0` merging!).
        var drawIdx = 0;
        var customShaderBodiesByName = allBlendCustomShaders.ToDictionary(x => x.Name, x => x.Body, StringComparer.OrdinalIgnoreCase);
        var callableBodiesForDraws = allCommandLists.ToDictionary(x => x.Name, x => x.Body, StringComparer.OrdinalIgnoreCase);
        foreach (var (csn, csb) in customShaderBodiesByName) callableBodiesForDraws[csn] = csb;
        var knownResNames = validResNames;
        var referencedBlendCustomShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasFaceOutlineFilter = skin.ShaderFilters?.Any(f => f.FilterIndex == 4) == true;

        // Detect CommandLists called exclusively by Face draws (e.g. CommandList_ns_Yuzuha_Face) so their Diffuse bindings route ps == 3 -> ps-t3 and ps == 4 -> ps-t2!
        var faceCalledCmdLists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nonFaceCalledCmdLists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (d, p, _, _) in analysis.MatchedDraws)
        {
            if (d.IsNullIb) continue;
            var targetSet = p.PartId.Equals("Face", StringComparison.OrdinalIgnoreCase) ? faceCalledCmdLists : nonFaceCalledCmdLists;
            foreach (Match rm in Regex.Matches(d.Body, @"^[ \t]*run[ \t]*=[ \t]*(CommandList[^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                targetSet.Add(rm.Groups[1].Value.Trim());
            }
        }
        faceCalledCmdLists.ExceptWith(nonFaceCalledCmdLists);

        foreach (var (draw, part, range, vg) in analysis.MatchedDraws)
        {
            drawIdx++;

            // Cleanly hide subparts declared as `ib = null` (e.g. [TextureOverrideYZbodyB] match_first_index = 17364 / ib = null).
            if (draw.IsNullIb)
            {
                sb.AppendLine($"[TextureOverride_{part.PartId}_{range.SubpartName}_{drawIdx}Draw]");
                sb.AppendLine($"hash = {part.Dx12IbHash}");
                sb.AppendLine("match_indexed_draw = 1");
                sb.AppendLine($"match_first_index = {range.FirstIndex}");
                if (range.IndexCount > 0)
                {
                    sb.AppendLine($"match_index_count = {range.IndexCount}");
                }
                sb.AppendLine($"match_instance_count = {Math.Max(1, range.Instances)}");
                sb.AppendLine("handling = skip");
                sb.AppendLine();
                continue;
            }

            CrossPartSo0MergePlan? so0MergePlan = null;
            if (so0ProducerKeyByAlias.Count > 0
                && part.PreSkin is not null
                && emittedPreSkins.TryGetValue(part.PreSkin.T0PositionHash.ToLowerInvariant(), out var consumerPreSkin))
            {
                so0MergePlan = TryBuildCrossPartSo0MergedDraw(
                    vfs,
                    draw,
                    part,
                    range,
                    drawIdx,
                    consumerPreSkin,
                    so0ProducerKeyByAlias,
                    emittedPreSkins,
                    allResources,
                    meshesDir,
                    neededShaders,
                    sb);
            }

            var ibRenameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var distinctIbResources = Regex.Matches(draw.Body, @"^[ \t]*ib[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                .Select(m => m.Groups[1].Value.Trim())
                .Where(r => !r.Equals("null", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (distinctIbResources.Count == 0 && !string.IsNullOrEmpty(draw.IndexResource))
            {
                distinctIbResources.Add(draw.IndexResource);
            }

            Dictionary<(int Count, int Start, int Base), (int Count, int Start, int Base)>? drawRemap = null;
            if (so0MergePlan is null)
            {
                var sectionDraws = CollectDrawCalls(draw.Body, callableBodiesForDraws);

                for (var ibi = 0; ibi < distinctIbResources.Count; ibi++)
                {
                    var srcIbRes = distinctIbResources[ibi];
                    if (!allResources.TryGetValue(srcIbRes, out var ibResInfo)
                        || !ibResInfo.Kv.TryGetValue("filename", out var ibRawFile))
                    {
                        continue;
                    }

                    var ibVfs = vfs.ResolvePath(ibResInfo.BaseDir, ibRawFile);
                    if (ibVfs is null) continue;

                    var srcFmt = (ibResInfo.Kv.TryGetValue("format", out var fmt) ? fmt : "dxgi_format_r32_uint")
                        .ToLowerInvariant()
                        .Replace("dxgi_format_", string.Empty);
                    var rawIbBytes = vfs.ReadBytes(ibVfs);

                    // For multi-IB sections, keep exact in-place index layout to preserve all conditional branch offsets.
                    var drawsForConvert = distinctIbResources.Count > 1 ? new List<(int, int, int)>() : sectionDraws;
                    var (outIbBytes, outFmt, remap) = ConvertIndexBuffer(rawIbBytes, srcFmt, drawsForConvert);
                    if (distinctIbResources.Count == 1) drawRemap = remap;

                    var suffix = distinctIbResources.Count == 1 ? string.Empty : $"_v{ibi + 1}";
                    var ibFileName = $"{part.PartId}_{range.SubpartName}_{drawIdx}{suffix}.ib";
                    File.WriteAllBytes(Path.Combine(meshesDir, ibFileName), outIbBytes);
                    var ibOutResName = $"Resource_{part.PartId}_{range.SubpartName}_{drawIdx}{suffix}_Index";
                    ibRenameMap[srcIbRes] = ibOutResName;

                    sb.AppendLine($"[{ibOutResName}]");
                    sb.AppendLine("type = Buffer");
                    sb.AppendLine($"format = DXGI_FORMAT_{outFmt.ToUpperInvariant()}");
                    sb.AppendLine($"filename = PortMeshes\\{ibFileName}");
                    sb.AppendLine();
                }
            }

            var hasT7InDraw = Regex.IsMatch(draw.Body, @"^[ \t]*ps-t7[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            if (hasT7InDraw) needsOriginalT7 = true;

            var isPureTextureRangeDraw = so0MergePlan is null
                && distinctIbResources.Count == 0
                && !HasTransitiveDrawCall(draw.Body, callableBodiesForDraws);

            var isConditionalGeometryDraw = !isPureTextureRangeDraw
                && so0MergePlan is null
                && distinctIbResources.Count > 0
                && !HasTopLevelAssignment(draw.Body, "ib")
                && !HasTopLevelHandlingSkip(draw.Body)
                && (analysis.IbWrapperHasUnconditionalSkipHashes is null || !analysis.IbWrapperHasUnconditionalSkipHashes.Contains(draw.Dx11Hash));

            sb.AppendLine($"[TextureOverride_{part.PartId}_{range.SubpartName}_{drawIdx}Draw]");
            sb.AppendLine($"hash = {part.Dx12IbHash}");
            sb.AppendLine("match_indexed_draw = 1");
            sb.AppendLine($"match_first_index = {range.FirstIndex}");
            if (range.IndexCount > 0)
            {
                sb.AppendLine($"match_index_count = {range.IndexCount}");
            }
            sb.AppendLine($"match_instance_count = {Math.Max(1, range.Instances)}");
            if ((!isPureTextureRangeDraw || range.IndexCount > 0) && !isConditionalGeometryDraw)
            {
                sb.AppendLine("handling = skip");
            }

            // Propagate both part-local VB flags (e.g. $face_on = 1, $hair_on = 1) and global $active flags!
            var emittedFlagVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (vg is not null)
            {
                foreach (var assignment in vg.ActiveFlags)
                {
                    var varName = assignment.Split('=')[0].Trim();
                    if (emittedFlagVars.Add(varName))
                    {
                        sb.AppendLine(assignment);
                    }
                }
            }
            foreach (var flag in analysis.ActiveFlagsToInject)
            {
                if (emittedFlagVars.Add(flag))
                {
                    sb.AppendLine($"{flag} = 1");
                }
            }

            List<string>? conditionalGeomInjectLines = null;
            if (so0MergePlan is not null)
            {
                foreach (var mergeCs in so0MergePlan.MergeShaderNames)
                {
                    sb.AppendLine($"run = {mergeCs}");
                }
                sb.AppendLine($"vb0 = {so0MergePlan.MergedOutResName}");
                sb.AppendLine($"vb1 = {so0MergePlan.MergedTexcoordResName}");
                sb.AppendLine($"vb2 = {so0MergePlan.MergedBlendResName}");
                sb.AppendLine($"vb3 = {so0MergePlan.MergedOutResName}");
                sb.AppendLine($"ib = {so0MergePlan.MergedIndexResName}");
            }
            else if (!isPureTextureRangeDraw
                     && part.PreSkin is not null
                     && emittedPreSkins.TryGetValue(part.PreSkin.T0PositionHash.ToLowerInvariant(), out var psOut))
            {
                if (isConditionalGeometryDraw)
                {
                    conditionalGeomInjectLines = ["handling = skip"];
                    if (!string.IsNullOrEmpty(psOut.TexcoordBlock)) conditionalGeomInjectLines.Add(psOut.TexcoordBlock);
                    if (!string.IsNullOrEmpty(psOut.BlendBlock)) conditionalGeomInjectLines.Add(psOut.BlendBlock);
                }
                else
                {
                    // Project Bunny v3 automatically redirects vb0 to cs_preskin_output_resource across command lists;
                    // do NOT emit explicit `vb0 = ref *_SkinnedOut` here (breaks multi-command-list overworld rendering).
                    if (!string.IsNullOrEmpty(psOut.TexcoordBlock))
                    {
                        sb.AppendLine(psOut.TexcoordBlock);
                    }
                    if (!string.IsNullOrEmpty(psOut.BlendBlock))
                    {
                        sb.AppendLine(psOut.BlendBlock);
                    }
                }
            }
            else if (isConditionalGeometryDraw)
            {
                conditionalGeomInjectLines = ["handling = skip"];
            }

            if (so0MergePlan is null && !isConditionalGeometryDraw && ibRenameMap.Count == 1 && !Regex.IsMatch(draw.Body, @"^[ \t]*ib[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                sb.AppendLine($"ib = {ibRenameMap.Values.First()}");
            }

            // Emit classic XXMI sibling texture overrides + Blend-section ps-t* overrides BEFORE drawindexed (skipping Outline Pass ps == 2).
            var boundPsSlots = CollectBoundPsSlots(draw.Body, part.TextureSlotMap);
            var extraTexLines = new List<string>();
            if (draw.SiblingTextures is { Count: > 0 })
            {
                foreach (var (slotKind, rawTexBody, _) in draw.SiblingTextures)
                {
                    var slotName = ResolveTextureSlot(slotKind, part.TextureSlotMap);
                    if (boundPsSlots.Contains(slotName)) continue;
                    var translatedTex = TranslateSiblingTextureBody(rawTexBody, slotKind, part.TextureSlotMap, referencedTextureResources, knownResNames);
                    if (!string.IsNullOrWhiteSpace(translatedTex))
                    {
                        boundPsSlots.Add(slotName);
                        extraTexLines.AddRange(translatedTex.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
                    }
                }
            }

            if (vg?.ExtraTextureBindings is { Count: > 0 })
            {
                foreach (var (slotNum, resName) in vg.ExtraTextureBindings)
                {
                    var slotName = $"ps-t{slotNum}";
                    if (boundPsSlots.Contains(slotName)) continue;
                    if (resName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase) && !knownResNames.Contains(resName)) continue;
                    referencedTextureResources.Add(resName);
                    boundPsSlots.Add(slotName);
                    extraTexLines.Add($"{slotName} = {resName}");
                }
            }

            if (extraTexLines.Count > 0)
            {
                sb.AppendLine("if ps != 2");
                foreach (var tl in extraTexLines)
                {
                    sb.AppendLine($"    {tl}");
                }
                sb.AppendLine("endif");
            }

            var isFaceDrawWithOutline = hasFaceOutlineFilter && part.PartId.Equals("Face", StringComparison.OrdinalIgnoreCase);
            var translatedBody = TranslateDrawBody(
                draw.Body,
                part.TextureSlotMap,
                so0MergePlan is null ? drawRemap : null,
                referencedTextureResources,
                so0MergePlan is null ? ibRenameMap : null,
                knownResNames,
                is3dDrawSection: true,
                lineDrawRemap: so0MergePlan?.LineDrawRemap,
                strippedSections: analysis.StrippedSectionNames,
                copyBlockedResources: nonFileCopyBlockedResources,
                conditionalIbPrependLines: conditionalGeomInjectLines,
                useFaceOutlineRouting: isFaceDrawWithOutline,
                referencedCustomShaders: referencedBlendCustomShaders);
            translatedBody = SanitizeUnbalancedControlFlow(translatedBody);
            if (!string.IsNullOrWhiteSpace(translatedBody))
            {
                sb.AppendLine(translatedBody);
            }
            // If DX11 relied on an outer [TextureOverride*IB] `drawindexed = auto` wrapper (no drawindexed in this section or its called CommandLists/CustomShaders),
            // emit `drawindexed = auto` so `handling = skip` draws the replacement IB instead of making the mesh invisible!
            var hasExplicitDraw = HasTransitiveDrawCall(translatedBody, callableBodiesForDraws);
            if (!hasExplicitDraw && isPureTextureRangeDraw && range.IndexCount > 0)
            {
                sb.AppendLine($"drawindexed = {range.IndexCount}, {range.FirstIndex}, 0");
            }
            else if (!hasExplicitDraw && !isPureTextureRangeDraw && !isConditionalGeometryDraw && (distinctIbResources.Count > 0 || so0MergePlan is not null))
            {
                sb.AppendLine("drawindexed = auto");
            }
            sb.AppendLine();
        }

        // Emit matched pure texture overrides (e.g., Face / EyeBrows makeup or pure-texture Body/Hair/Legs recolor mods) and standalone skip-only overrides.
        var emittedDrawRangeKeys = analysis.MatchedDraws
            .Select(m => $"{m.Part.Dx12IbHash.ToLowerInvariant()}:{m.Range.FirstIndex}:{m.Range.IndexCount}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var knownPureResNames = validResNames;
        var ptIdx = 0;
        foreach (var (pt, part, targetSlot) in analysis.MatchedPureTextures)
        {
            ptIdx++;
            if (pt.IsSkipOnly)
            {
                sb.AppendLine($"[TextureOverride_{part.PartId}_Skip_{ptIdx}]");
                sb.AppendLine($"hash = {part.Dx12IbHash}");
                sb.AppendLine("match_indexed_draw = 1");
                sb.AppendLine(BuildCleanSkipBody(pt.Body));
                sb.AppendLine();
                continue;
            }

            var translated = TranslatePureTextureBody(pt.Body, part.TextureSlotMap, referencedTextureResources, knownPureResNames, targetSlot);
            var isFacePart = part.PartId.Equals("Face", StringComparison.OrdinalIgnoreCase);

            void EmitPureTextureLines(StringBuilder dst)
            {
                if (isFacePart && skin.ShaderFilters is { Count: > 0 })
                {
                    dst.AppendLine("if ps == 3");
                    foreach (var line in translated.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        dst.AppendLine("    " + line);
                    }
                    if (hasFaceOutlineFilter)
                    {
                        var outlineTranslated = Regex.Replace(translated, @"\bps-t3\b", "ps-t2", RegexOptions.IgnoreCase);
                        dst.AppendLine("elif ps == 4");
                        foreach (var line in outlineTranslated.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                        {
                            dst.AppendLine("    " + line);
                        }
                    }
                    dst.AppendLine("endif");
                }
                else if (skin.ShaderFilters is { Count: > 0 })
                {
                    dst.AppendLine("if ps != 2");
                    foreach (var line in translated.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        dst.AppendLine("    " + line);
                    }
                    dst.AppendLine("endif");
                }
                else
                {
                    dst.AppendLine(translated);
                }
            }

            var availableRanges = part.Ranges
                .Where(r => r.IndexCount > 0 && !emittedDrawRangeKeys.Contains($"{part.Dx12IbHash.ToLowerInvariant()}:{r.FirstIndex}:{r.IndexCount}"))
                .ToList();

            if (availableRanges.Count > 0)
            {
                foreach (var rng in availableRanges)
                {
                    emittedDrawRangeKeys.Add($"{part.Dx12IbHash.ToLowerInvariant()}:{rng.FirstIndex}:{rng.IndexCount}");
                    sb.AppendLine($"[TextureOverride_{part.PartId}_{rng.SubpartName}_{ptIdx}PureTex]");
                    sb.AppendLine($"hash = {part.Dx12IbHash}");
                    sb.AppendLine("match_indexed_draw = 1");
                    sb.AppendLine($"match_first_index = {rng.FirstIndex}");
                    sb.AppendLine($"match_index_count = {rng.IndexCount}");
                    sb.AppendLine($"match_instance_count = {Math.Max(1, rng.Instances)}");
                    sb.AppendLine("handling = skip");
                    foreach (var flag in analysis.ActiveFlagsToInject)
                    {
                        sb.AppendLine($"{flag} = 1");
                    }
                    EmitPureTextureLines(sb);
                    sb.AppendLine($"drawindexed = {rng.IndexCount}, {rng.FirstIndex}, 0");
                    sb.AppendLine();
                }
            }
            else
            {
                sb.AppendLine($"[TextureOverride_{part.PartId}_{ptIdx}]");
                sb.AppendLine($"hash = {part.Dx12IbHash}");
                EmitPureTextureLines(sb);
                sb.AppendLine();
            }
        }

        // Emit preserved CommandLists, 2D UI Overlay CustomShaderElements, 2D RWTexture2D Compute CustomShaders, and referenced non-HLSL blend CustomShaders.
        foreach (var (_, cmdName, cmdBody) in allCommandLists)
        {
            if (cmdName.Contains("ZZMI", StringComparison.OrdinalIgnoreCase)) continue;
            var useFaceRoutingInCmd = hasFaceOutlineFilter && faceCalledCmdLists.Contains(cmdName);
            var rewritten = TranslateDrawBody(
                cmdBody,
                null,
                null,
                referencedTextureResources,
                knownResourceNames: knownResNames,
                is3dDrawSection: useFaceRoutingInCmd,
                strippedSections: analysis.StrippedSectionNames,
                copyBlockedResources: nonFileCopyBlockedResources,
                useFaceOutlineRouting: useFaceRoutingInCmd,
                referencedCustomShaders: referencedBlendCustomShaders);
            sb.AppendLine($"[{cmdName}]");
            sb.AppendLine(rewritten);
            sb.AppendLine();
        }

        var emittedCustomHlslByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string EmitNormalizedHlsl(string vfsPath, string prefix, bool isComputeShader)
        {
            var cacheKey = $"{prefix}:{vfsPath}";
            if (emittedCustomHlslByKey.TryGetValue(cacheKey, out var existing))
            {
                return existing;
            }
            var rawHlsl = D3dxIniParser.DecodeUtf8(vfs.ReadBytes(vfsPath));
            var normalizedHlsl = NormalizeHlslForDx12Dxc(rawHlsl, isComputeShader);
            var baseFile = SanitizeFileName(Path.GetFileName(vfsPath.Replace('/', Path.DirectorySeparatorChar)));
            var outFile = $"{prefix}_{emittedCustomHlslByKey.Count + 1}_{baseFile}";
            File.WriteAllText(Path.Combine(outShadersDir, outFile), normalizedHlsl, new UTF8Encoding(false));
            emittedCustomHlslByKey[cacheKey] = outFile;
            return outFile;
        }

        foreach (var (uiBaseDir, uiName, uiBody) in allUiOverlayShaders)
        {
            var uiShaderRel = "shaders\\generic_draw_2d_dx12.hlsl";
            var vsM = Regex.Match(uiBody, @"^[ \t]*vs[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            var psM = Regex.Match(uiBody, @"^[ \t]*ps[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            var stagePathRaw = vsM.Success ? vsM.Groups[1].Value.Trim() : (psM.Success ? psM.Groups[1].Value.Trim() : null);
            var resolvedUiVfs = !string.IsNullOrEmpty(stagePathRaw) ? vfs.ResolvePath(uiBaseDir, stagePathRaw) : null;
            var useCustomUiHlsl = false;
            if (resolvedUiVfs is not null && vfs.HasBytes(resolvedUiVfs))
            {
                var uiHlslText = D3dxIniParser.DecodeUtf8(vfs.ReadBytes(resolvedUiVfs));
                var uiFileName = Path.GetFileName(resolvedUiVfs);
                if (uiHlslText.Contains("VERTEX_SHADER", StringComparison.Ordinal)
                    && uiHlslText.Contains("PIXEL_SHADER", StringComparison.Ordinal)
                    && (!uiFileName.Equals("draw_2d.hlsl", StringComparison.OrdinalIgnoreCase)
                        || Regex.IsMatch(uiHlslText, @"IniParams\s*\[\s*(?:88|89|90|91)\s*\]")))
                {
                    var emittedUiFile = EmitNormalizedHlsl(resolvedUiVfs, "pb_ui", isComputeShader: false);
                    uiShaderRel = $@"shaders\{emittedUiFile}";
                    useCustomUiHlsl = true;
                }
            }
            if (!useCustomUiHlsl)
            {
                neededShaders.Add("generic_draw_2d_dx12.hlsl");
            }

            sb.AppendLine($"[{uiName}]");
            sb.AppendLine($"vs = {uiShaderRel}");
            sb.AppendLine($"ps = {uiShaderRel}");
            foreach (var rawLine in uiBody.Split(['\r', '\n']))
            {
                var t = rawLine.Trim();
                if (string.IsNullOrEmpty(t) || t.StartsWith(';')) continue;
                if (Regex.IsMatch(t, @"^(?:vs|ps|cs|hs|ds|gs)\s*=", RegexOptions.IgnoreCase)) continue;
                if (Regex.IsMatch(t, @"^run\s*=\s*BuiltInCommandList", RegexOptions.IgnoreCase)) continue;
                foreach (Match rm in Regex.Matches(t, @"\b(Resource[A-Za-z0-9_.-]+)\b"))
                {
                    referencedTextureResources.Add(rm.Groups[1].Value);
                }
                sb.AppendLine(t);
            }
            sb.AppendLine();
        }

        if (analysis.TextureComputeShaders is { Count: > 0 })
        {
            foreach (var texCs in analysis.TextureComputeShaders.Values)
            {
                var outCsFile = EmitNormalizedHlsl(texCs.HlslVfsPath, "pb_texcs", isComputeShader: true);
                sb.AppendLine($"[{texCs.Name}]");
                sb.AppendLine($@"cs = shaders\{outCsFile}");
                foreach (var rawLine in texCs.Body.Split(['\r', '\n']))
                {
                    var t = rawLine.Trim();
                    if (string.IsNullOrEmpty(t) || t.StartsWith(';')) continue;
                    if (Regex.IsMatch(t, @"^cs\s*=", RegexOptions.IgnoreCase)) continue;
                    foreach (Match rm in Regex.Matches(t, @"\b(Resource[A-Za-z0-9_.-]+)\b"))
                    {
                        referencedTextureResources.Add(rm.Groups[1].Value);
                    }
                    sb.AppendLine(t);
                }
                sb.AppendLine();
            }
        }

        foreach (var (_, csName, csBody) in allBlendCustomShaders)
        {
            if (!referencedBlendCustomShaders.Contains(csName)) continue;
            var rewritten = TranslateDrawBody(
                csBody,
                null,
                null,
                referencedTextureResources,
                knownResourceNames: knownResNames,
                is3dDrawSection: true,
                strippedSections: analysis.StrippedSectionNames,
                copyBlockedResources: nonFileCopyBlockedResources);
            sb.AppendLine($"[{csName}]");
            sb.AppendLine(rewritten);
            sb.AppendLine();
        }

        if (needsOriginalT7)
        {
            sb.AppendLine("[Resource_OriginalT7]");
            sb.AppendLine();
        }

        // Emit all referenced texture / auxiliary / persistent RWTexture2D resources and copy their files into PortTextures\.
        var emittedResourceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var resName in referencedTextureResources.OrderBy(r => r, StringComparer.OrdinalIgnoreCase))
        {
            if (!emittedResourceNames.Add(resName)) continue;
            if (!allResources.TryGetValue(resName, out var rInfo)) continue;
            if (!rInfo.Kv.TryGetValue("filename", out var rawFile))
            {
                sb.AppendLine($"[{rInfo.OrigName}]");
                var isRwTex = rInfo.Kv.TryGetValue("mode", out var modeVal) && modeVal.Equals("uav", StringComparison.OrdinalIgnoreCase)
                    || (rInfo.Kv.TryGetValue("type", out var typeVal) && typeVal.StartsWith("RWTexture2D", StringComparison.OrdinalIgnoreCase));
                if (isRwTex)
                {
                    var outType = rInfo.Kv.TryGetValue("type", out var origType) && origType.Equals("RWTexture2DArray", StringComparison.OrdinalIgnoreCase)
                        ? "RWTexture2DArray"
                        : "RWTexture2D";
                    sb.AppendLine($"type = {outType}");
                    foreach (var (k, v) in rInfo.Kv)
                    {
                        if (k.Equals("type", StringComparison.OrdinalIgnoreCase)) continue;
                        sb.AppendLine($"{k} = {v}");
                    }
                }
                else
                {
                    foreach (var (k, v) in rInfo.Kv) sb.AppendLine($"{k} = {v}");
                }
                sb.AppendLine();
                continue;
            }

            var assetVfs = vfs.ResolvePath(rInfo.BaseDir, rawFile);
            if (assetVfs is null) continue;
            var relWin = CopyAsset(assetVfs, "PortTextures", texDir);

            sb.AppendLine($"[{rInfo.OrigName}]");
            foreach (var (k, v) in rInfo.Kv)
            {
                if (k.Equals("filename", StringComparison.OrdinalIgnoreCase)) continue;
                sb.AppendLine($"{k} = {v}");
            }
            sb.AppendLine($"filename = {relWin}");
            sb.AppendLine();
        }

        // Copy required generic skinning shaders (.cso).
        foreach (var shaderFile in neededShaders)
        {
            var srcShader = Path.Combine(shadersDir, shaderFile);
            if (!File.Exists(srcShader))
            {
                throw new InvalidOperationException($"找不到内置通用蒙皮着色器：{srcShader}");
            }
            File.Copy(srcShader, Path.Combine(outShadersDir, shaderFile), overwrite: true);
        }

        // Splice [Constants] (original + ShapeKey dirty-tracking globals) into placeholder and write port_v2.ini.
        var constantsSb = new StringBuilder();
        if (mergedConstantsLines.Count > 0 || extraConstantsLines.Count > 0)
        {
            constantsSb.AppendLine("[Constants]");
            foreach (var l in mergedConstantsLines) constantsSb.AppendLine(l);
            foreach (var l in extraConstantsLines) constantsSb.AppendLine(l);
        }
        var finalIniText = sb.ToString().Replace(";;__PB_CONSTANTS_PLACEHOLDER__", constantsSb.ToString().TrimEnd());
        var entryIniPath = Path.Combine(pkgRoot, "port_v2.ini");
        File.WriteAllText(entryIniPath, finalIniText, new UTF8Encoding(false));

        // Copy preview image if provided or present in source archive.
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

        // Write standard dx12-mod.json manifest.
        var manifest = new
        {
            format = Dx12ModService.FormatId,
            id = modId,
            name = modDisplayName + " (DX12 v3)",
            entry = "port_v2.ini",
            character = profile.DisplayName,
            sourceUrl = options.SourceUrl,
            notes = options.Notes ?? $"免 AI 自动转换（命中 {profile.DisplayName} / {skin.DisplayName}）"
        };
        File.WriteAllText(
            Path.Combine(pkgRoot, Dx12ModService.PackageManifestName),
            JsonSerializer.Serialize(manifest, JsonOptions),
            new UTF8Encoding(false));

        return new BuiltPackageInfo(modId, entryIniPath);
    }

    private ModDiagnosticReport RunOfflineDiagnostics(string tempWork, string pkgRoot, string modId, string characterName)
    {
        var stubGame = Path.Combine(tempWork, "stub-game");
        var stubModDir = Path.Combine(stubGame, Dx12ModService.StoreFolder, "mods", modId);
        Directory.CreateDirectory(stubGame);
        File.WriteAllText(Path.Combine(stubGame, GameLauncherService.GameExeName), "stub");
        File.WriteAllText(Path.Combine(stubGame, "d3d12.dll"), "stub");
        File.WriteAllText(Path.Combine(stubGame, "d3dx.ini"), "[System]\nreserve_direct_draw_slots = 1\n[DX12Gates]\ndescriptor_native_palette_views = 1\n[Include]\n");

        Directory.CreateDirectory(stubModDir);
        foreach (var file in Directory.EnumerateFiles(pkgRoot, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(pkgRoot, file);
            var dest = Path.Combine(stubModDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
        }

        File.WriteAllText(
            Path.Combine(stubModDir, Dx12ModService.InstallRecordName),
            JsonSerializer.Serialize(new { name = modId, entry = "port_v2.ini", character = characterName }, JsonOptions),
            new UTF8Encoding(false));

        var modSvc = new Dx12ModService(characterCatalogPath: Path.Combine(tempWork, "no-cat.json"), profileService: _profileService);
        var diagSvc = new ModDiagnosticService(modSvc, _profileService);
        return diagSvc.Diagnose(stubGame, modId);
    }

    private string ResolveBundledShadersDirectory()
    {
        if (!string.IsNullOrWhiteSpace(_shadersDirectoryOverride) && Directory.Exists(_shadersDirectoryOverride))
        {
            return _shadersDirectoryOverride;
        }

        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "bundled-skills", "port-dx12-mods", "shaders")
        };

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            candidates.Add(Path.Combine(home, ".agents", "skills", "port-dx12-mods", "shaders"));
        }

        var probe = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 6 && probe is not null; depth++)
        {
            candidates.Add(Path.Combine(probe.FullName, "bundled-skills", "port-dx12-mods", "shaders"));
            probe = probe.Parent;
        }

        foreach (var dir in candidates)
        {
            if (Directory.Exists(dir) && File.Exists(Path.Combine(dir, "generic_lbs_skin_dx12.cso")))
            {
                return dir;
            }
        }

        throw new InvalidOperationException("找不到内置的 DX12 v3 通用蒙皮着色器目录（shaders/generic_lbs_skin_dx12.cso）。");
    }

    private static HashSet<string> DetectCharacterHints(
        string sourcePath,
        List<ParsedIniDoc> docs,
        List<IbDrawInfo> ibDraws,
        IReadOnlyList<CharacterProfile> candidates,
        string? characterOverride)
    {
        var hints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(characterOverride))
        {
            var resolved = ZzzCharacterRegistry.Resolve(characterOverride);
            if (resolved is not null) hints.Add(resolved.Id);
            hints.Add(CharacterProfileService.NormalizeId(characterOverride));
            return hints;
        }

        // Build normalized haystack from INI filenames, IB section names, and archive path.
        var corpusSb = new StringBuilder();
        corpusSb.Append(' ').Append(sourcePath);
        foreach (var d in docs)
        {
            corpusSb.Append(' ').Append(d.RelativePosixPath);
        }
        foreach (var draw in ibDraws)
        {
            corpusSb.Append(' ').Append(draw.SectionName);
        }
        var rawCorpus = corpusSb.ToString();
        var compactCorpus = Regex.Replace(rawCorpus.ToLowerInvariant(), @"[\s·・•\-_'\""\.\\/]+", string.Empty);

        foreach (var prof in candidates)
        {
            var tokens = new List<string> { prof.Id, prof.DisplayName };
            if (!string.IsNullOrWhiteSpace(prof.DisplayNameEn)) tokens.Add(prof.DisplayNameEn!);
            if (prof.Aliases is not null) tokens.AddRange(prof.Aliases);

            foreach (var tok in tokens)
            {
                if (string.IsNullOrWhiteSpace(tok)) continue;
                var compactTok = Regex.Replace(tok.Trim().ToLowerInvariant(), @"[\s·・•\-_'\""\.\\/]+", string.Empty);
                // Avoid short 1-2 char ASCII false positives like "yi", "an", etc.
                var hasCjk = compactTok.Any(c => c >= 0x4E00 && c <= 0x9FFF);
                if (!hasCjk && compactTok.Length < 4) continue;
                if (hasCjk && compactTok.Length < 2) continue;

                if (compactCorpus.Contains(compactTok, StringComparison.Ordinal))
                {
                    hints.Add(prof.Id);
                    break;
                }
            }
        }

        return hints;
    }

    private static string ExtractHintTokens(string sourcePath, List<ParsedIniDoc> docs)
    {
        var sb = new StringBuilder();
        sb.Append(sourcePath);
        foreach (var d in docs) sb.Append(' ').Append(d.RelativePosixPath);
        return sb.ToString();
    }

    private static (string CanonicalPart, int SubpartIndex)? ExtractSemanticPartFromSection(string sectionName)
    {
        var cleaned = Regex.Replace(sectionName, @"^TextureOverride", string.Empty, RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"(?:IB|Draw|Blend|Position|Texcoord|VertexLimitRaise|Diffuse|NormalMap|LightMap|MaterialMap)$", string.Empty, RegexOptions.IgnoreCase);

        var subpartIdx = 0;
        var subM = Regex.Match(cleaned, @"([A-D])$");
        if (subM.Success && cleaned.Length >= 4)
        {
            var before = cleaned[..^1];
            // Only treat trailing A-D as subpart letter if preceded by a known part word (also handles WeaponAA -> WeaponA + subpart A).
            if (Regex.IsMatch(before, @"(?:Body|Hair|Head|Face|Legs?|Wings?|Tail|Cloak|Cape|Horns?|Weapon[A-D]?|Umbrella|Jacket|Coat|Dress|Skirt|EyeBrows?|Hat|Shoes?|Accessory|Tanuki|Kama|Lans|Backpack|Bag)\d*$", RegexOptions.IgnoreCase))
            {
                subpartIdx = subM.Groups[1].Value[0] - 'A';
                cleaned = before;
            }
        }

        var patterns = new (string Pattern, string Canonical)[]
        {
            (@"(?:FaceShadow|HairShadow|BangsShadow)\d*$", "FaceShadow"),
            (@"(?:EyeBrows?|Brows?)\d*$", "EyeBrows"),
            (@"(?:Face|Head)\d*$", "Face"),
            (@"(?:Hair)\d*$", "Hair"),
            (@"(?:Body)\d*$", "Body"),
            (@"(?:Legs?|Lower)\d*$", "Legs"),
            (@"(?:Wings?)\d*$", "Wings"),
            (@"(?:Tail)\d*$", "Tail"),
            (@"(?:Cloak|Cape)\d*$", "Cloak"),
            (@"(?:Horns?)\d*$", "Horns"),
            (@"(?:Weapon|Umbrella|Sword|Staff|Gun|Wheel)[A-D]?\d*$", "Weapon"),
            (@"(?:Accessory|Tanuki|Kama|Lans|Pet|Mascot|Backpack|Bag)\d*$", "Accessory"),
            (@"(?:Jacket|Coat)\d*$", "Jacket"),
            (@"(?:Dress)\d*$", "Dress"),
            (@"(?:Skirt)\d*$", "Skirt"),
            (@"(?:Hat)\d*$", "Hat")
        };

        foreach (var (pat, canon) in patterns)
        {
            if (Regex.IsMatch(cleaned, pat, RegexOptions.IgnoreCase))
            {
                return (canon, subpartIdx);
            }
        }
        return null;
    }

    private static HashSet<string> GetEffectiveDx11VbHashes(CharacterPartProfile part)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (part.KnownDx11VbHashes is not null)
        {
            foreach (var h in part.KnownDx11VbHashes)
            {
                if (!string.IsNullOrWhiteSpace(h)) set.Add(h.Trim());
            }
        }
        if (part.PreSkin?.OriginalVertexCount is int ov && ov > 0)
        {
            foreach (var vlr in Dx11HashCalculator.ComputeVertexLimitRaiseHashes(ov, 40))
            {
                set.Add(vlr);
            }
        }
        return set;
    }

    private static VbGroupInfo? TryFindIniSiblingVbGroup(IbDrawInfo draw, List<VbGroupInfo> vbGroups)
    {
        var drawStem = ExtractMeshStem(draw.SectionName);
        if (!string.IsNullOrEmpty(drawStem))
        {
            var byStem = vbGroups.FirstOrDefault(v =>
                v.SourceIni == draw.SourceIni
                && ExtractMeshStem(v.SectionName).Equals(drawStem, StringComparison.OrdinalIgnoreCase));
            if (byStem is not null) return byStem;
        }

        if (!string.IsNullOrEmpty(draw.InlineVb1Texcoord))
        {
            var byTc = vbGroups.FirstOrDefault(v =>
                v.SourceIni == draw.SourceIni
                && string.Equals(v.TexcoordResource, draw.InlineVb1Texcoord, StringComparison.OrdinalIgnoreCase));
            if (byTc is not null) return byTc;
        }

        if (!string.IsNullOrEmpty(draw.Dx11Hash))
        {
            var byIbInName = vbGroups.FirstOrDefault(v =>
                v.SourceIni == draw.SourceIni
                && v.SectionName.Contains(draw.Dx11Hash, StringComparison.OrdinalIgnoreCase));
            if (byIbInName is not null) return byIbInName;
        }

        return null;
    }

    private static (CharacterPartProfile Part, PartDrawRange Range, int Score)? MatchDrawToSkin(
        IbDrawInfo draw,
        CharacterSkinProfile skin,
        bool isCharacterHinted = false,
        HashSet<int>? siblingFirstIndices = null,
        HashSet<string>? candidateVbHashes = null)
    {
        (CharacterPartProfile Part, PartDrawRange Range, int Score)? best = null;
        var semantic = isCharacterHinted ? ExtractSemanticPartFromSection(draw.SectionName) : null;
        var nonZeroSiblings = siblingFirstIndices is null
            ? []
            : siblingFirstIndices.Where(fi => fi > 0).ToList();

        foreach (var part in skin.Parts)
        {
            var hashHit = part.KnownDx11Hashes is not null
                && part.KnownDx11Hashes.Any(h => h.Equals(draw.Dx11Hash, StringComparison.OrdinalIgnoreCase));
            var effectiveVbs = GetEffectiveDx11VbHashes(part);
            var vbHashHit = candidateVbHashes is { Count: > 0 } && effectiveVbs.Overlaps(candidateVbHashes);
            var anyExactHashHit = hashHit || vbHashHit;

            var allNonZeroSiblingsMatch = nonZeroSiblings.Count > 0
                && nonZeroSiblings.All(fi => part.Ranges.Any(r => r.FirstIndex == fi));
            var hasNonZeroSiblingConflict = nonZeroSiblings.Count > 0 && !allNonZeroSiblingsMatch;

            // Never allow a multi-subpart DX11 IB (e.g. {0, 17364}) to fuzzy-match a profile part missing those subparts!
            var semanticPartHit = semantic is not null
                && !draw.IndexCount.HasValue
                && !hasNonZeroSiblingConflict
                && part.PartId.Equals(semantic.Value.CanonicalPart, StringComparison.OrdinalIgnoreCase);

            for (var rIdx = 0; rIdx < part.Ranges.Count; rIdx++)
            {
                var rng = part.Ranges[rIdx];
                var rangeHit = draw.IndexCount.HasValue
                    && rng.FirstIndex == draw.FirstIndex
                    && rng.IndexCount == draw.IndexCount.Value;
                var firstOnlyHit = !draw.IndexCount.HasValue && anyExactHashHit && rng.FirstIndex == draw.FirstIndex;
                var semanticRangeHit = semanticPartHit
                    && (rng.FirstIndex == draw.FirstIndex || (draw.FirstIndex == 0 && rIdx == semantic!.Value.SubpartIndex));
                // Geometric proof: when a character is hinted and the DX11 IB declares non-zero subpart first_index
                // values that ALL match this profile part's ranges, match it even if auto-labeled Part3/Part4!
                var geometricSiblingHit = isCharacterHinted
                    && allNonZeroSiblingsMatch
                    && rng.FirstIndex == draw.FirstIndex;

                var score = (hashHit ? 10 : 0)
                    + (vbHashHit ? 10 : 0)
                    + (rangeHit ? 6 : 0)
                    + (firstOnlyHit ? 3 : 0)
                    + (geometricSiblingHit ? 12 : 0)
                    + (semanticRangeHit ? 4 : 0);
                if (score <= 0) continue;
                // Require exact range match, explicit known DX11 IB/VB/VLR hash match, geometric sibling match, or character-hinted semantic part match.
                if (!anyExactHashHit && !rangeHit && !geometricSiblingHit && !semanticRangeHit) continue;
                if (anyExactHashHit && !draw.IndexCount.HasValue && !firstOnlyHit && part.Ranges.Any(r => r.FirstIndex == draw.FirstIndex))
                {
                    continue;
                }
                if (anyExactHashHit && draw.IndexCount.HasValue && !rangeHit && part.Ranges.Any(r => r.FirstIndex == draw.FirstIndex && r.IndexCount == draw.IndexCount.Value))
                {
                    continue;
                }

                if (best is null || score > best.Value.Score)
                {
                    best = (part, rng, score);
                }
            }
        }
        return best;
    }

    private static VbGroupInfo? ResolveVbGroup(
        IbDrawInfo draw,
        CharacterPartProfile part,
        List<VbGroupInfo> vbGroups,
        Dictionary<string, (string Ini, string Res, string Body)> texcoordByHash)
    {
        // 1. Exact profile KnownDx11VbHashes + analytical VLR hash match (works even for obfuscated mods!).
        var knownSet = GetEffectiveDx11VbHashes(part);
        if (knownSet.Count > 0)
        {
            bool MatchesVbGroup(VbGroupInfo v) =>
                knownSet.Contains(v.Dx11Hash)
                || (!string.IsNullOrEmpty(v.TexcoordDx11Hash) && knownSet.Contains(v.TexcoordDx11Hash))
                || (!string.IsNullOrEmpty(v.VlrDx11Hash) && knownSet.Contains(v.VlrDx11Hash));

            var byHash = vbGroups.FirstOrDefault(v => v.SourceIni == draw.SourceIni && MatchesVbGroup(v))
                ?? vbGroups.FirstOrDefault(MatchesVbGroup);
            if (byHash is not null)
            {
                var tcHash = knownSet.FirstOrDefault(h => texcoordByHash.ContainsKey(h));
                if (tcHash is not null)
                {
                    var tc = texcoordByHash[tcHash];
                    byHash = byHash with
                    {
                        TexcoordResource = string.IsNullOrEmpty(byHash.TexcoordResource) ? tc.Res : byHash.TexcoordResource,
                        TexcoordSectionBody = tc.Body
                    };
                }
                return byHash;
            }
        }

        // 2. Naming stem match (e.g. TextureOverrideMiyabiHairA -> TextureOverrideMiyabiHairBlend).
        var drawStem = ExtractMeshStem(draw.SectionName);
        if (!string.IsNullOrEmpty(drawStem))
        {
            var byStem = vbGroups.FirstOrDefault(v =>
                v.SourceIni == draw.SourceIni
                && ExtractMeshStem(v.SectionName).Equals(drawStem, StringComparison.OrdinalIgnoreCase));
            if (byStem is not null) return byStem;
        }

        // 2b. Inline vb1 Texcoord resource match (e.g. SSMT/XXMI draws with vb1 = Resourcee7d37ae7Texcoord).
        if (!string.IsNullOrEmpty(draw.InlineVb1Texcoord))
        {
            var byTexcoord = vbGroups.FirstOrDefault(v =>
                v.SourceIni == draw.SourceIni
                && string.Equals(v.TexcoordResource, draw.InlineVb1Texcoord, StringComparison.OrdinalIgnoreCase));
            if (byTexcoord is not null) return byTexcoord;
        }

        // 2c. SSMT/XXMI convention where VB section name embeds the DX11 IB hash (e.g. TextureOverride_VB_e7d37ae7_e7d37ae7_Position).
        if (!string.IsNullOrEmpty(draw.Dx11Hash))
        {
            var byIbInName = vbGroups.FirstOrDefault(v =>
                v.SourceIni == draw.SourceIni
                && v.SectionName.Contains(draw.Dx11Hash, StringComparison.OrdinalIgnoreCase));
            if (byIbInName is not null) return byIbInName;
        }

        // 3. PartId keyword fallback within same INI (e.g. "Hair", "Body", "Legs", "Wings").
        var byPart = vbGroups.FirstOrDefault(v =>
            v.SourceIni == draw.SourceIni
            && v.SectionName.Contains(part.PartId, StringComparison.OrdinalIgnoreCase));
        if (byPart is not null) return byPart;

        // 4. Single VB group in same INI fallback.
        var sameIniVbs = vbGroups.Where(v => v.SourceIni == draw.SourceIni).ToList();
        return sameIniVbs.Count == 1 ? sameIniVbs[0] : null;
    }

    private static List<(int Count, int Start, int Base)> CollectDrawCalls(
        string body,
        Dictionary<string, string> callableSections)
    {
        var draws = new List<(int, int, int)>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Visit(string text)
        {
            foreach (var rawLine in text.Split(['\r', '\n']))
            {
                var line = rawLine.Split(';')[0].Trim();
                if (string.IsNullOrEmpty(line)) continue;

                var dm = DrawIndexedRegex.Match(line);
                if (dm.Success)
                {
                    draws.Add((int.Parse(dm.Groups[1].Value), int.Parse(dm.Groups[2].Value), int.Parse(dm.Groups[3].Value)));
                    continue;
                }

                var rm = Regex.Match(line, @"^(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*((?:CustomShader|CommandList)[^\s;]+)", RegexOptions.IgnoreCase);
                if (rm.Success)
                {
                    var target = rm.Groups[1].Value.Trim();
                    if (visited.Add(target) && callableSections.TryGetValue(target, out var childBody))
                    {
                        Visit(childBody);
                    }
                }
            }
        }

        Visit(body);
        return draws;
    }

    private static bool HasTransitiveDrawCall(
        string body,
        Dictionary<string, string> callableSections)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        bool Visit(string text)
        {
            foreach (var rawLine in text.Split(['\r', '\n']))
            {
                var line = rawLine.Split(';')[0].Trim();
                if (string.IsNullOrEmpty(line)) continue;

                if (Regex.IsMatch(line, @"^(?:drawindexed|draw)\s*=", RegexOptions.IgnoreCase))
                {
                    return true;
                }

                var rm = Regex.Match(line, @"^(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.IgnoreCase);
                if (rm.Success)
                {
                    var target = rm.Groups[1].Value.Trim();
                    if (target.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!callableSections.TryGetValue(target, out var csBody) || Visit(csBody))
                        {
                            return true;
                        }
                    }
                    else if (target.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)
                             && visited.Add(target)
                             && callableSections.TryGetValue(target, out var cmdBody)
                             && Visit(cmdBody))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        return Visit(body);
    }

    private static (byte[] OutBytes, string OutFormat, Dictionary<(int Count, int Start, int Base), (int Count, int Start, int Base)>? Remap)
        ConvertIndexBuffer(byte[] rawBytes, string srcFormat, List<(int Count, int Start, int Base)> draws)
    {
        var indices = ReadIndices(rawBytes, srcFormat);
        var hasNonZeroBase = draws.Any(d => d.Base != 0);

        if (!hasNonZeroBase || draws.Count == 0)
        {
            var maxIdx = indices.Length > 0 ? indices.Max() : 0u;
            var outFmt = maxIdx > 65535 ? "r32_uint" : "r16_uint";
            return (WriteIndices(indices, outFmt), outFmt, null);
        }

        var packed = new List<uint>();
        var remap = new Dictionary<(int, int, int), (int, int, int)>();
        foreach (var (count, start, baseV) in draws)
        {
            if (count <= 0) continue;
            var key = (count, start, baseV);
            if (remap.ContainsKey(key)) continue;
            var newStart = packed.Count;
            for (var i = 0; i < count && start + i < indices.Length; i++)
            {
                packed.Add((uint)(indices[start + i] + baseV));
            }
            remap[key] = (count, newStart, 0);
        }

        var arr = packed.ToArray();
        var packedMax = arr.Length > 0 ? arr.Max() : 0u;
        var packedFmt = packedMax > 65535 ? "r32_uint" : "r16_uint";
        return (WriteIndices(arr, packedFmt), packedFmt, remap);
    }

    private static uint[] ReadIndices(byte[] bytes, string format)
    {
        if (format.Contains("r16", StringComparison.OrdinalIgnoreCase))
        {
            var count = bytes.Length / 2;
            var arr = new uint[count];
            for (var i = 0; i < count; i++)
            {
                arr[i] = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(i * 2, 2));
            }
            return arr;
        }
        else
        {
            var count = bytes.Length / 4;
            var arr = new uint[count];
            for (var i = 0; i < count; i++)
            {
                arr[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i * 4, 4));
            }
            return arr;
        }
    }

    private static byte[] WriteIndices(uint[] indices, string format)
    {
        if (format.Contains("r16", StringComparison.OrdinalIgnoreCase))
        {
            var bytes = new byte[indices.Length * 2];
            for (var i = 0; i < indices.Length; i++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2, 2), (ushort)indices[i]);
            }
            return bytes;
        }
        else
        {
            var bytes = new byte[indices.Length * 4];
            for (var i = 0; i < indices.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4, 4), indices[i]);
            }
            return bytes;
        }
    }

    private static string TranslateDrawBody(
        string body,
        Dictionary<string, string>? slotMap,
        Dictionary<(int Count, int Start, int Base), (int Count, int Start, int Base)>? drawRemap,
        HashSet<string> referencedResources,
        Dictionary<string, string>? ibRenameMap = null,
        HashSet<string>? knownResourceNames = null,
        bool is3dDrawSection = true,
        Dictionary<int, (int Count, int Start, int Base)>? lineDrawRemap = null,
        HashSet<string>? strippedSections = null,
        HashSet<string>? copyBlockedResources = null,
        List<string>? conditionalIbPrependLines = null,
        bool useFaceOutlineRouting = false,
        HashSet<string>? referencedCustomShaders = null)
    {
        var sb = new StringBuilder();
        var lines = body.Split(['\r', '\n']);
        for (var lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            var rawLine = lines[lineIdx];
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';')) continue;

            // Rewrite `ib = Resource...` in-place when ibRenameMap is supplied (handles single, multi-IB, and conditional geometry sections!).
            var ibMatch = Regex.Match(rawLine, @"^([ \t]*)ib[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (ibMatch.Success)
            {
                var srcIb = ibMatch.Groups[2].Value.Trim();
                if (ibRenameMap is not null && ibRenameMap.TryGetValue(srcIb, out var dstIb))
                {
                    var ibIndent = ibMatch.Groups[1].Value;
                    if (conditionalIbPrependLines is { Count: > 0 })
                    {
                        foreach (var prep in conditionalIbPrependLines)
                        {
                            foreach (var prepSub in prep.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                            {
                                sb.AppendLine($"{ibIndent}{prepSub}");
                            }
                        }
                    }
                    sb.AppendLine($"{ibIndent}ib = {dstIb}");
                }
                continue;
            }

            // Drop DX11 header/routing directives and uninstalled DX11 RabbitFX calls.
            if (Regex.IsMatch(trimmed, @"^(?:hash|match_first_index|match_index_count|match_priority|handling|vb[0-3]|checktextureoverride)\s*=", RegexOptions.IgnoreCase))
            {
                continue;
            }
            if (Regex.IsMatch(trimmed, @"^(?:run\s*=\s*(?:CommandList\\ZZMI\\SetTextures|CommandList\\RabbitFX\\|CommandListSkinTexture\b|BuiltInCommandList)|Resource\\RabbitFX\\|\$\\RabbitFX\\)", RegexOptions.IgnoreCase))
            {
                continue;
            }

            // Strip calls to stripped sections (e.g. translated ShapeKey/LiveMorph CS, GS text shaders, or missing external helpers),
            // and record referenced non-HLSL CustomShaders.
            var runMatch = Regex.Match(trimmed, @"^(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.IgnoreCase);
            if (runMatch.Success)
            {
                var runTarget = runMatch.Groups[1].Value.Trim();
                if (strippedSections is not null && strippedSections.Contains(runTarget))
                {
                    continue;
                }
                if (referencedCustomShaders is not null && runTarget.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase))
                {
                    referencedCustomShaders.Add(runTarget);
                }
            }

            // Strip illegal DX11 `DestScratchOrRwTexture = copy SourceResource` assignments (e.g. BC7 -> R8G8B8A8 UAV or stripped GS text buffer copies).
            var copyResMatch = Regex.Match(trimmed, @"^(Resource[^\s=]+)[ \t]*=[ \t]*copy\b", RegexOptions.IgnoreCase);
            if (copyResMatch.Success && copyBlockedResources is not null && copyBlockedResources.Contains(copyResMatch.Groups[1].Value.Trim()))
            {
                continue;
            }

            // Translate Resource\ZZMI\Diffuse|NormalMap|LightMap|MaterialMap = ref/copy X -> ps-t3/4/5/6 = X (skipping Outline Pass ps == 2!).
            var zzmi = ZzmiSlotRegex.Match(rawLine);
            if (zzmi.Success)
            {
                var indent = zzmi.Groups[1].Value;
                var kind = zzmi.Groups[2].Value;
                var resName = zzmi.Groups[3].Value.Trim();
                if (knownResourceNames is not null
                    && resName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                    && !knownResourceNames.Contains(resName))
                {
                    continue;
                }
                var slot = ResolveTextureSlot(kind, slotMap);
                referencedResources.Add(resName);
                if (useFaceOutlineRouting && slot.Equals("ps-t3", StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine($"{indent}if ps == 3");
                    sb.AppendLine($"{indent}    ps-t3 = {resName}");
                    sb.AppendLine($"{indent}elif ps == 4");
                    sb.AppendLine($"{indent}    ps-t2 = {resName}");
                    sb.AppendLine($"{indent}endif");
                }
                else if (is3dDrawSection)
                {
                    sb.AppendLine($"{indent}if ps != 2");
                    sb.AppendLine($"{indent}    {slot} = {resName}");
                    sb.AppendLine($"{indent}endif");
                }
                else
                {
                    sb.AppendLine($"{indent}{slot} = {resName}");
                }
                continue;
            }

            // Drop non-standard DX11 Resource\ZZMI\* helper slots (e.g. StockingMap, faguang) not supported in DX12.
            if (Regex.IsMatch(trimmed, @"^Resource\\ZZMI\\", RegexOptions.IgnoreCase))
            {
                continue;
            }

            // Capture direct ps-tN / this resource bindings.
            var psMatch = Regex.Match(trimmed, @"^ps-t(\d+)\s*=\s*(?:ref\s+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (psMatch.Success)
            {
                var slotNum = int.Parse(psMatch.Groups[1].Value);
                if (is3dDrawSection && slotNum >= 8 && slotNum < 50)
                {
                    // Drop undeclared DX11 RabbitFX high texture slots (ps-t8..ps-t19) on 3D character draws so fast ModDrawSrvDirect batching never falls back to slow ModDrawSrvLegacy.
                    continue;
                }

                var resName = psMatch.Groups[2].Value.Trim();
                if (resName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                {
                    if (knownResourceNames is not null && !knownResourceNames.Contains(resName))
                    {
                        continue;
                    }
                    referencedResources.Add(resName);
                }

                if (is3dDrawSection && slotNum is >= 3 and <= 7)
                {
                    var indent = rawLine[..rawLine.IndexOf("ps-t", StringComparison.OrdinalIgnoreCase)];
                    sb.AppendLine($"{indent}if ps != 2");
                    sb.AppendLine($"{indent}    {trimmed}");
                    sb.AppendLine($"{indent}endif");
                }
                else
                {
                    sb.AppendLine(rawLine.TrimEnd());
                }
                continue;
            }

            // Remap drawindexed if packed (per-line remap takes priority for cross-part merged IBs).
            var dm = DrawIndexedRegex.Match(rawLine);
            if (dm.Success)
            {
                if (lineDrawRemap is not null && lineDrawRemap.TryGetValue(lineIdx, out var lineMapped))
                {
                    var indent = rawLine[..rawLine.IndexOf("drawindexed", StringComparison.OrdinalIgnoreCase)];
                    sb.AppendLine($"{indent}drawindexed = {lineMapped.Count}, {lineMapped.Start}, {lineMapped.Base}");
                    continue;
                }
                if (drawRemap is not null)
                {
                    var key = (int.Parse(dm.Groups[1].Value), int.Parse(dm.Groups[2].Value), int.Parse(dm.Groups[3].Value));
                    if (drawRemap.TryGetValue(key, out var mapped))
                    {
                        var indent = rawLine[..rawLine.IndexOf("drawindexed", StringComparison.OrdinalIgnoreCase)];
                        sb.AppendLine($"{indent}drawindexed = {mapped.Count}, {mapped.Start}, {mapped.Base}");
                        continue;
                    }
                }
            }

            // If a compute SRV binding `cs-tN = ResourceFoo` references a resource whose file was omitted from the archive, bind `cs-tN = null` so D3D12 binds a safe NullView SRV instead of aborting the dispatch.
            var csSrvMatch = Regex.Match(rawLine, @"^([ \t]*cs-t\d+[ \t]*=[ \t]*)(?:ref[ \t]+|copy[ \t]+)?(Resource[^\s;]+)", RegexOptions.IgnoreCase);
            if (csSrvMatch.Success)
            {
                var csResName = csSrvMatch.Groups[2].Value.Trim();
                if (knownResourceNames is not null && !knownResourceNames.Contains(csResName))
                {
                    sb.AppendLine($"{csSrvMatch.Groups[1].Value}null");
                    continue;
                }
            }

            // Track any Resource* reference in arbitrary lines (e.g., ps-t0 / cs-t0 / x = ref Resource...).
            foreach (Match rm in Regex.Matches(trimmed, @"\b(Resource[A-Za-z0-9_.-]+)\b"))
            {
                referencedResources.Add(rm.Groups[1].Value);
            }

            sb.AppendLine(rawLine.TrimEnd());
        }
        return sb.ToString().TrimEnd();
    }

    private static int AttachClassicXxmiSiblingTextures(
        List<IbDrawInfo> ibDraws,
        List<PureTexOverrideInfo> pureTexOverrides)
    {
        if (ibDraws.Count == 0 || pureTexOverrides.Count == 0) return 0;

        var siblingRegex = new Regex(
            @"^(TextureOverride.+?)(Diffuse|NormalMap|LightMap|MaterialMap)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        var consumed = new HashSet<PureTexOverrideInfo>();
        foreach (var pt in pureTexOverrides)
        {
            if (pt.IsSkipOnly) continue;
            var m = siblingRegex.Match(pt.SectionName);
            if (!m.Success) continue;

            var parentName = m.Groups[1].Value;
            var slotKind = m.Groups[2].Value;

            var target = ibDraws.FirstOrDefault(d =>
                d.SourceIni == pt.SourceIni
                && !d.IsNullIb
                && d.SectionName.Equals(parentName, StringComparison.OrdinalIgnoreCase));

            if (target is null)
            {
                var stem = ExtractMeshStem(parentName);
                if (!string.IsNullOrEmpty(stem))
                {
                    target = ibDraws.FirstOrDefault(d =>
                        d.SourceIni == pt.SourceIni
                        && !d.IsNullIb
                        && ExtractMeshStem(d.SectionName).Equals(stem, StringComparison.OrdinalIgnoreCase));
                }
            }

            if (target is null) continue;

            target.SiblingTextures?.Add((slotKind, pt.Body, pt.Dx11Hash));
            consumed.Add(pt);
        }

        if (consumed.Count == 0) return 0;
        pureTexOverrides.RemoveAll(consumed.Contains);

        // Propagate sibling textures across non-null subparts sharing the same DX11 IB hash (e.g. HairA -> HairB),
        // because DX11 texture-hash overrides apply to every subpart of that mesh using the shared material.
        foreach (var grp in ibDraws.Where(d => !d.IsNullIb).GroupBy(d => (d.SourceIni, Hash: d.Dx11Hash.ToLowerInvariant())))
        {
            var draws = grp.ToList();
            if (draws.Count < 2) continue;
            var sourceDraw = draws.FirstOrDefault(d => d.SiblingTextures is { Count: > 0 });
            if (sourceDraw?.SiblingTextures is not { Count: > 0 }) continue;

            foreach (var other in draws)
            {
                if (ReferenceEquals(other, sourceDraw) || other.SiblingTextures is null) continue;
                foreach (var (slotKind, rawBody, dx11TexHash) in sourceDraw.SiblingTextures)
                {
                    if (other.SiblingTextures.Any(t => t.SlotKind.Equals(slotKind, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }
                    other.SiblingTextures.Add((slotKind, rawBody, dx11TexHash));
                }
            }
        }
        return consumed.Count;
    }

    private static (int MaxBoneIndex, int DistinctBoneCount) InspectBlendBoneRange(byte[] bytes, int blendStride)
    {
        var maxBone = -1;
        var bones = new HashSet<uint>();
        if (blendStride == 4)
        {
            var count = bytes.Length / 4;
            for (var i = 0; i < count; i++)
            {
                var b = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i * 4, 4));
                bones.Add(b);
                if (b <= int.MaxValue && (int)b > maxBone) maxBone = (int)b;
            }
            return (maxBone, bones.Count);
        }

        var stride = Math.Max(32, blendStride);
        var verts = bytes.Length / stride;
        for (var i = 0; i < verts; i++)
        {
            var off = i * stride;
            for (var j = 0; j < 4; j++)
            {
                var w = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(off + j * 4, 4));
                if (w > 0f)
                {
                    var bi = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(off + 16 + j * 4, 4));
                    bones.Add(bi);
                    if (bi <= int.MaxValue && (int)bi > maxBone) maxBone = (int)bi;
                }
            }
        }
        return (maxBone, bones.Count);
    }

    private static List<(int Slot, string ResourceName)> ExtractTopLevelPsTextureBindings(string body)
    {
        var result = new List<(int, string)>();
        var seenSlots = new HashSet<int>();
        var depth = 0;
        foreach (var raw in body.Split(['\r', '\n']))
        {
            var trimmed = raw.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';')) continue;
            if (Regex.IsMatch(trimmed, @"^if\b", RegexOptions.IgnoreCase)) { depth++; continue; }
            if (Regex.IsMatch(trimmed, @"^endif\b", RegexOptions.IgnoreCase)) { if (depth > 0) depth--; continue; }
            if (depth > 0) continue;

            var zm = ZzmiSlotRegex.Match(raw);
            if (zm.Success)
            {
                var kind = zm.Groups[2].Value.ToLowerInvariant();
                var slot = kind switch
                {
                    "diffuse" => 3,
                    "normalmap" => 4,
                    "lightmap" => 5,
                    "materialmap" => 6,
                    _ => -1
                };
                var resName = zm.Groups[3].Value.Trim();
                if (slot >= 3 && !string.IsNullOrWhiteSpace(resName) && seenSlots.Add(slot))
                {
                    result.Add((slot, resName));
                }
                continue;
            }

            var m = Regex.Match(trimmed, @"^ps-t(\d+)\s*=\s*(?:ref\s+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (!m.Success) continue;
            var psSlot = int.Parse(m.Groups[1].Value);
            var psResName = m.Groups[2].Value.Trim();
            if (psSlot is >= 3 and <= 7 && !string.IsNullOrWhiteSpace(psResName) && seenSlots.Add(psSlot))
            {
                result.Add((psSlot, psResName));
            }
        }
        return result;
    }

    private static List<string> ExtractSo0AliasResources(string body)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Regex.Matches(body, @"^[ \t]*(Resource[^\s=]+)[ \t]*=[ \t]*(?:ref|copy)[ \t]+so0\b", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        {
            var name = m.Groups[1].Value.Trim();
            if (seen.Add(name))
            {
                list.Add(name);
            }
        }
        return list;
    }

    private static HashSet<string> CollectBoundPsSlots(string body, Dictionary<string, string>? slotMap)
    {
        var slots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Regex.Matches(body, @"^[ \t]*(ps-t\d+)[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        {
            slots.Add(m.Groups[1].Value.Trim());
        }
        foreach (Match m in Regex.Matches(body, @"^[ \t]*Resource\\ZZMI\\(Diffuse|NormalMap|LightMap|MaterialMap)[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        {
            slots.Add(ResolveTextureSlot(m.Groups[1].Value.Trim(), slotMap));
        }
        return slots;
    }

    private static string TranslateSiblingTextureBody(
        string body,
        string slotKind,
        Dictionary<string, string>? slotMap,
        HashSet<string> referencedResources,
        HashSet<string>? knownResourceNames = null)
    {
        var slot = ResolveTextureSlot(slotKind, slotMap);
        var sb = new StringBuilder();
        foreach (var rawLine in body.Split(['\r', '\n']))
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';')) continue;
            if (Regex.IsMatch(trimmed, @"^(?:hash|match_priority|filter_index|handling)\s*=", RegexOptions.IgnoreCase)) continue;

            var thisMatch = Regex.Match(rawLine, @"^([ \t]*)this[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (thisMatch.Success)
            {
                var resName = thisMatch.Groups[2].Value.Trim();
                if (knownResourceNames is not null
                    && resName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                    && !knownResourceNames.Contains(resName))
                {
                    continue;
                }
                referencedResources.Add(resName);
                sb.AppendLine($"{thisMatch.Groups[1].Value}{slot} = {resName}");
                continue;
            }

            var psMatch = Regex.Match(trimmed, @"^ps-t\d+\s*=\s*(?:ref\s+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (psMatch.Success)
            {
                var resName = psMatch.Groups[1].Value.Trim();
                if (resName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                {
                    if (knownResourceNames is not null && !knownResourceNames.Contains(resName)) continue;
                    referencedResources.Add(resName);
                }
                sb.AppendLine(rawLine.TrimEnd());
                continue;
            }

            if (Regex.IsMatch(trimmed, @"^(?:if|elif|else|endif)\b", RegexOptions.IgnoreCase))
            {
                sb.AppendLine(rawLine.TrimEnd());
            }
        }
        return SanitizeUnbalancedControlFlow(sb.ToString());
    }

    private static CrossPartSo0MergePlan? TryBuildCrossPartSo0MergedDraw(
        ModSourceVfs vfs,
        IbDrawInfo draw,
        CharacterPartProfile consumerPart,
        PartDrawRange range,
        int drawIdx,
        EmittedPreSkinInfo consumerPreSkin,
        Dictionary<string, (string PreSkinKey, string PartId)> so0ProducerKeyByAlias,
        Dictionary<string, EmittedPreSkinInfo> emittedPreSkins,
        Dictionary<string, (string IniPath, string BaseDir, string OrigName, Dictionary<string, string> Kv)> allResources,
        string meshesDir,
        HashSet<string> neededShaders,
        StringBuilder sb)
    {
        if (consumerPreSkin.PosStride != 40
            || string.IsNullOrEmpty(consumerPreSkin.PrimaryTexcoordVfs)
            || string.IsNullOrEmpty(consumerPreSkin.PrimaryBlendVfs))
        {
            return null;
        }

        // Discover borrowed producer aliases referenced via `vb0 = <alias>` in draw.Body.
        var consumerKey = consumerPart.PreSkin!.T0PositionHash.ToLowerInvariant();
        var borrowedAliases = new List<(string Alias, EmittedPreSkinInfo Producer)>();
        var seenAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match vm in Regex.Matches(draw.Body, @"^[ \t]*vb0[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        {
            var alias = vm.Groups[1].Value.Trim();
            if (!seenAliases.Add(alias)) continue;
            if (!so0ProducerKeyByAlias.TryGetValue(alias, out var prodRef)) continue;
            if (prodRef.PreSkinKey.Equals(consumerKey, StringComparison.OrdinalIgnoreCase)) continue;
            if (!emittedPreSkins.TryGetValue(prodRef.PreSkinKey, out var prodInfo)) continue;
            if (prodInfo.PosStride != 40
                || prodInfo.PrimaryTexcoordStride != consumerPreSkin.PrimaryTexcoordStride
                || prodInfo.BlendStride != consumerPreSkin.BlendStride
                || string.IsNullOrEmpty(prodInfo.PrimaryTexcoordVfs)
                || string.IsNullOrEmpty(prodInfo.PrimaryBlendVfs))
            {
                return null;
            }
            borrowedAliases.Add((alias, prodInfo));
        }

        if (borrowedAliases.Count == 0) return null;

        // Pass 1: load referenced IBs and collect all drawindexed calls + unique borrowed vertex indices per producer.
        var loadedIbs = new Dictionary<string, uint[]>(StringComparer.OrdinalIgnoreCase);
        uint[]? LoadIb(string resName)
        {
            if (loadedIbs.TryGetValue(resName, out var cached)) return cached;
            if (!allResources.TryGetValue(resName, out var ibInfo) || !ibInfo.Kv.TryGetValue("filename", out var ibRaw))
            {
                return null;
            }
            var ibVfs = vfs.ResolvePath(ibInfo.BaseDir, ibRaw);
            if (ibVfs is null) return null;
            var srcFmt = (ibInfo.Kv.TryGetValue("format", out var fmt) ? fmt : "dxgi_format_r32_uint")
                .ToLowerInvariant()
                .Replace("dxgi_format_", string.Empty);
            var arr = ReadIndices(vfs.ReadBytes(ibVfs), srcFmt);
            loadedIbs[resName] = arr;
            return arr;
        }

        var borrowedSet = borrowedAliases.ToDictionary(x => x.Alias, x => x.Producer, StringComparer.OrdinalIgnoreCase);
        var usedVertsByAlias = borrowedAliases.ToDictionary(x => x.Alias, _ => new HashSet<uint>(), StringComparer.OrdinalIgnoreCase);
        var drawOps = new List<(int LineIdx, uint[] SrcIndices, string? Alias, int Count, int Start, int BaseV)>();

        var currentIb = draw.IndexResource;
        string? currentAlias = null;
        var lines = draw.Body.Split(['\r', '\n']);

        for (var lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            var rawLine = lines[lineIdx];
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';')) continue;

            var ibM = Regex.Match(trimmed, @"^ib[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (ibM.Success)
            {
                currentIb = ibM.Groups[1].Value.Trim();
                continue;
            }

            var vb0M = Regex.Match(trimmed, @"^vb0[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (vb0M.Success)
            {
                var target = vb0M.Groups[1].Value.Trim();
                currentAlias = borrowedSet.ContainsKey(target) ? target : null;
                continue;
            }

            var dm = DrawIndexedRegex.Match(rawLine);
            if (!dm.Success) continue;
            if (string.IsNullOrEmpty(currentIb)) return null;
            var srcIndices = LoadIb(currentIb);
            if (srcIndices is null) return null;

            var count = int.Parse(dm.Groups[1].Value);
            var start = int.Parse(dm.Groups[2].Value);
            var baseV = int.Parse(dm.Groups[3].Value);
            drawOps.Add((lineIdx, srcIndices, currentAlias, count, start, baseV));

            if (currentAlias is not null)
            {
                var prodVerts = borrowedSet[currentAlias].VertexCount;
                var usedSet = usedVertsByAlias[currentAlias];
                for (var i = 0; i < count && start + i < srcIndices.Length; i++)
                {
                    var v = (long)srcIndices[start + i] + baseV;
                    if (v >= 0 && v < prodVerts)
                    {
                        usedSet.Add((uint)v);
                    }
                }
            }
        }

        if (drawOps.Count == 0) return null;

        // Decide per borrowed producer whether to compact via indexed gather (keeps mega-meshes like 107k-vert Body
        // well under the 4 MB command_list transient pool and often inside R16_UINT!).
        var uncompactedTotalBytes = ((long)consumerPreSkin.VertexCount + borrowedAliases.Sum(b => (long)b.Producer.VertexCount)) * 40L;
        var aliasPlans = new List<(string Alias, EmittedPreSkinInfo Producer, int BaseOffset, int EffectiveCount, uint[]? GatherIndices, Dictionary<uint, int>? OrigToCompact)>();
        var aliasPlanByName = new Dictionary<string, (int BaseOffset, Dictionary<uint, int>? OrigToCompact)>(StringComparer.OrdinalIgnoreCase);
        var totalVertices = consumerPreSkin.VertexCount;

        foreach (var (alias, prod) in borrowedAliases)
        {
            var uniqueVerts = usedVertsByAlias[alias].OrderBy(v => v).ToArray();
            if (uniqueVerts.Length == 0) continue;

            var shouldCompact = uniqueVerts.Length < prod.VertexCount
                && (uncompactedTotalBytes > 4L * 1024 * 1024 || (prod.VertexCount - uniqueVerts.Length) >= 1024);

            if (shouldCompact)
            {
                var map = new Dictionary<uint, int>(uniqueVerts.Length);
                for (var i = 0; i < uniqueVerts.Length; i++) map[uniqueVerts[i]] = i;
                aliasPlans.Add((alias, prod, totalVertices, uniqueVerts.Length, uniqueVerts, map));
                aliasPlanByName[alias] = (totalVertices, map);
                totalVertices += uniqueVerts.Length;
            }
            else
            {
                aliasPlans.Add((alias, prod, totalVertices, prod.VertexCount, null, null));
                aliasPlanByName[alias] = (totalVertices, null);
                totalVertices += prod.VertexCount;
            }
        }

        if (aliasPlans.Count == 0) return null;

        // Pass 2: pack all drawindexed calls into a single unified index buffer.
        var mergedIndices = new List<uint>();
        var lineDrawRemap = new Dictionary<int, (int Count, int Start, int Base)>();
        foreach (var op in drawOps)
        {
            var newStart = mergedIndices.Count;
            if (op.Alias is not null && aliasPlanByName.TryGetValue(op.Alias, out var aPlan))
            {
                for (var i = 0; i < op.Count && op.Start + i < op.SrcIndices.Length; i++)
                {
                    var rawV = (uint)((long)op.SrcIndices[op.Start + i] + op.BaseV);
                    var mappedV = aPlan.OrigToCompact is not null && aPlan.OrigToCompact.TryGetValue(rawV, out var compactIdx)
                        ? (uint)(aPlan.BaseOffset + compactIdx)
                        : (uint)(aPlan.BaseOffset + rawV);
                    mergedIndices.Add(mappedV);
                }
            }
            else
            {
                for (var i = 0; i < op.Count && op.Start + i < op.SrcIndices.Length; i++)
                {
                    mergedIndices.Add((uint)((long)op.SrcIndices[op.Start + i] + op.BaseV));
                }
            }
            lineDrawRemap[op.LineIdx] = (op.Count, newStart, 0);
        }

        if (mergedIndices.Count == 0) return null;

        // Concatenate Texcoord and Blend buffers in exact vertex-offset order (gathering compacted rows when enabled).
        var tcStride = consumerPreSkin.PrimaryTexcoordStride;
        var blStride = consumerPreSkin.BlendStride;
        using var mergedTcMs = new MemoryStream(totalVertices * tcStride);
        using var mergedBlMs = new MemoryStream(totalVertices * blStride);

        var consumerTc = PadOrTrimBuffer(vfs.ReadBytes(consumerPreSkin.PrimaryTexcoordVfs!), consumerPreSkin.VertexCount * tcStride);
        var consumerBl = PadOrTrimBuffer(vfs.ReadBytes(consumerPreSkin.PrimaryBlendVfs!), consumerPreSkin.VertexCount * blStride);
        mergedTcMs.Write(consumerTc);
        mergedBlMs.Write(consumerBl);

        foreach (var (_, prod, _, _, gatherIndices, _) in aliasPlans)
        {
            var prodTc = PadOrTrimBuffer(vfs.ReadBytes(prod.PrimaryTexcoordVfs!), prod.VertexCount * tcStride);
            var prodBl = PadOrTrimBuffer(vfs.ReadBytes(prod.PrimaryBlendVfs!), prod.VertexCount * blStride);
            if (gatherIndices is not null)
            {
                foreach (var v in gatherIndices)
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

        var mergedTcFile = $"{consumerPart.PartId}_{range.SubpartName}_{drawIdx}_MergedTexcoord.buf";
        var mergedBlFile = $"{consumerPart.PartId}_{range.SubpartName}_{drawIdx}_MergedBlend.buf";
        File.WriteAllBytes(Path.Combine(meshesDir, mergedTcFile), mergedTcMs.ToArray());
        File.WriteAllBytes(Path.Combine(meshesDir, mergedBlFile), mergedBlMs.ToArray());

        var mergedTcRes = $"Resource_{consumerPart.PartId}_{range.SubpartName}_{drawIdx}_MergedTexcoord";
        var mergedBlRes = $"Resource_{consumerPart.PartId}_{range.SubpartName}_{drawIdx}_MergedBlend";

        sb.AppendLine($"[{mergedTcRes}]");
        sb.AppendLine("type = Buffer");
        sb.AppendLine($"stride = {tcStride}");
        sb.AppendLine($"filename = PortMeshes\\{mergedTcFile}");
        sb.AppendLine();

        sb.AppendLine($"[{mergedBlRes}]");
        sb.AppendLine("type = Buffer");
        sb.AppendLine($"stride = {blStride}");
        sb.AppendLine($"filename = PortMeshes\\{mergedBlFile}");
        sb.AppendLine();

        var mergedIdxArr = mergedIndices.ToArray();
        var maxIdx = mergedIdxArr.Max();
        var outFmt = maxIdx > 65535 ? "r32_uint" : "r16_uint";
        var mergedIbFile = $"{consumerPart.PartId}_{range.SubpartName}_{drawIdx}_Merged.ib";
        File.WriteAllBytes(Path.Combine(meshesDir, mergedIbFile), WriteIndices(mergedIdxArr, outFmt));
        var mergedIbRes = $"Resource_{consumerPart.PartId}_{range.SubpartName}_{drawIdx}_MergedIndex";

        sb.AppendLine($"[{mergedIbRes}]");
        sb.AppendLine("type = Buffer");
        sb.AppendLine($"format = DXGI_FORMAT_{outFmt.ToUpperInvariant()}");
        sb.AppendLine($"filename = PortMeshes\\{mergedIbFile}");
        sb.AppendLine();

        // Emit runtime vertex concat CS chain (`generic_concat_vb40_dx12.cso` or compacted `generic_concat_gather_vb40_dx12.cso`)
        // so cross-part draws read both consumer and producer freshly skinned vertices on the exact same frame with zero lag!
        var mergeShaders = new List<string>();
        var curSrcRes = consumerPreSkin.SkinnedOutRes;
        var curCount = consumerPreSkin.VertexCount;
        var finalOutRes = string.Empty;

        for (var bi = 0; bi < aliasPlans.Count; bi++)
        {
            var (_, prod, _, effCount, gatherIndices, _) = aliasPlans[bi];
            curCount += effCount;
            var stepSuffix = aliasPlans.Count == 1 ? string.Empty : $"_{bi + 1}";
            var outRes = $"Resource_{consumerPart.PartId}_{range.SubpartName}_{drawIdx}_MergedOut{stepSuffix}";
            var csName = $"CustomShader_{consumerPart.PartId}_{range.SubpartName}_{drawIdx}_Merge_{prod.PartId}{stepSuffix}";

            string? gatherRes = null;
            if (gatherIndices is not null)
            {
                var gatherBytes = new byte[gatherIndices.Length * 4];
                for (var gi = 0; gi < gatherIndices.Length; gi++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(gatherBytes.AsSpan(gi * 4, 4), gatherIndices[gi]);
                }
                var gatherFile = $"{consumerPart.PartId}_{range.SubpartName}_{drawIdx}_Gather_{prod.PartId}{stepSuffix}.buf";
                File.WriteAllBytes(Path.Combine(meshesDir, gatherFile), gatherBytes);
                gatherRes = $"Resource_{consumerPart.PartId}_{range.SubpartName}_{drawIdx}_Gather_{prod.PartId}{stepSuffix}";
                sb.AppendLine($"[{gatherRes}]");
                sb.AppendLine("type = StructuredBuffer");
                sb.AppendLine("stride = 4");
                sb.AppendLine($"filename = PortMeshes\\{gatherFile}");
                sb.AppendLine();
            }

            // Always declare compute_scope = command_list + compute_full_write = 1 so PublishComputeWrites publishes
            // the freshly merged UAV to `vb0 = <outRes>` on the same draw command list!
            sb.AppendLine($"[{outRes}]");
            sb.AppendLine("type = RWStructuredBuffer");
            sb.AppendLine("stride = 40");
            sb.AppendLine($"array = {curCount}");
            sb.AppendLine("compute_scope = command_list");
            sb.AppendLine("compute_full_write = 1");
            sb.AppendLine();

            var gX = (curCount + 63) / 64;
            var shaderFile = gatherRes is not null ? "generic_concat_gather_vb40_dx12.cso" : "generic_concat_vb40_dx12.cso";
            neededShaders.Add(shaderFile);
            sb.AppendLine($"[{csName}]");
            sb.AppendLine($"cs = shaders\\{shaderFile}");
            sb.AppendLine($"cs-t0 = {curSrcRes}");
            sb.AppendLine($"cs-t1 = {prod.SkinnedOutRes}");
            if (gatherRes is not null)
            {
                sb.AppendLine($"cs-t2 = {gatherRes}");
            }
            sb.AppendLine($"cs-u0 = {outRes}");
            sb.AppendLine($"dispatch = {gX}, 1, 1");
            sb.AppendLine();

            mergeShaders.Add(csName);
            curSrcRes = outRes;
            finalOutRes = outRes;
        }

        return new CrossPartSo0MergePlan(mergeShaders, finalOutRes, mergedTcRes, mergedBlRes, mergedIbRes, lineDrawRemap);
    }

    private static byte[] PadOrTrimBuffer(byte[] src, int targetBytes)
    {
        if (src.Length == targetBytes) return src;
        var dst = new byte[targetBytes];
        Buffer.BlockCopy(src, 0, dst, 0, Math.Min(src.Length, targetBytes));
        return dst;
    }

    private static string? InferTextureSlotFromSectionName(string sectionName, Dictionary<string, string>? slotMap)
    {
        if (sectionName.EndsWith("NormalMap", StringComparison.OrdinalIgnoreCase))
            return ResolveTextureSlot("NormalMap", slotMap);
        if (sectionName.EndsWith("LightMap", StringComparison.OrdinalIgnoreCase))
            return ResolveTextureSlot("LightMap", slotMap);
        if (sectionName.EndsWith("MaterialMap", StringComparison.OrdinalIgnoreCase))
            return ResolveTextureSlot("MaterialMap", slotMap);
        if (sectionName.EndsWith("Diffuse", StringComparison.OrdinalIgnoreCase))
            return ResolveTextureSlot("Diffuse", slotMap);
        return null;
    }

    private static string TranslatePureTextureBody(
        string body,
        Dictionary<string, string>? slotMap,
        HashSet<string> referencedResources,
        HashSet<string>? knownResourceNames = null,
        string? targetSlotOverride = null)
    {
        var sb = new StringBuilder();
        foreach (var rawLine in body.Split(['\r', '\n']))
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';')) continue;
            if (Regex.IsMatch(trimmed, @"^(?:hash|match_priority|filter_index)\s*=", RegexOptions.IgnoreCase)) continue;

            var thisMatch = Regex.Match(rawLine, @"^([ \t]*)this[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (thisMatch.Success)
            {
                var resName = thisMatch.Groups[2].Value.Trim();
                referencedResources.Add(resName);
                var slot = ResolveTextureSlot(string.IsNullOrWhiteSpace(targetSlotOverride) ? "Diffuse" : targetSlotOverride, slotMap);
                sb.AppendLine($"{thisMatch.Groups[1].Value}{slot} = {resName}");
                continue;
            }

            var zzmi = ZzmiSlotRegex.Match(rawLine);
            if (zzmi.Success)
            {
                var resName = zzmi.Groups[3].Value.Trim();
                if (knownResourceNames is not null
                    && resName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                    && !knownResourceNames.Contains(resName))
                {
                    continue;
                }
                referencedResources.Add(resName);
                sb.AppendLine($"{zzmi.Groups[1].Value}{ResolveTextureSlot(zzmi.Groups[2].Value, slotMap)} = {resName}");
                continue;
            }

            var psMatch = Regex.Match(trimmed, @"^ps-t\d+\s*=\s*(?:ref\s+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (psMatch.Success && psMatch.Groups[1].Value.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
            {
                referencedResources.Add(psMatch.Groups[1].Value.Trim());
            }

            sb.AppendLine(rawLine.TrimEnd());
        }
        return sb.ToString().TrimEnd();
    }

    private static string ResolveTextureSlot(string kind, Dictionary<string, string>? slotMap)
    {
        if (slotMap is not null && slotMap.TryGetValue(kind, out var custom))
        {
            return custom;
        }

        if (kind.StartsWith("ps-t", StringComparison.OrdinalIgnoreCase))
        {
            return kind.ToLowerInvariant();
        }

        return kind.ToLowerInvariant() switch
        {
            "diffuse" => "ps-t3",
            "normalmap" => "ps-t4",
            "lightmap" => "ps-t5",
            "materialmap" => "ps-t6",
            _ => "ps-t3"
        };
    }

    private static bool Is2dUiOverlayShader(string sectionName, string body)
    {
        if (sectionName.Equals("CustomShaderElement", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (Regex.IsMatch(body, @"draw_2d\.hlsl", RegexOptions.IgnoreCase))
        {
            return true;
        }
        return Regex.IsMatch(body, @"o0\s*=\s*set_viewport\s+bb", RegexOptions.IgnoreCase)
            && Regex.IsMatch(body, @"topology\s*=\s*triangle_strip", RegexOptions.IgnoreCase);
    }

    private static bool TryClassifyShapeKeyShader(ModSourceVfs vfs, string baseDir, string sectionName, string body, out bool isAnim)
    {
        isAnim = false;
        var csMatch = Regex.Match(body, @"^[ \t]*cs[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        if (!csMatch.Success) return false;
        var csRel = csMatch.Groups[1].Value.Trim();
        var fileName = Path.GetFileName(csRel.Replace('\\', '/'));

        var hlslPath = vfs.ResolvePath(baseDir, csRel);
        string? hlslText = null;
        if (hlslPath is not null)
        {
            try { hlslText = D3dxIniParser.DecodeUtf8(vfs.ReadBytes(hlslPath)); } catch { }
        }

        var looksLikeAnimFile = fileName.Equals("anim.hlsl", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("animation.hlsl", StringComparison.OrdinalIgnoreCase);
        var looksLikeShapeFile = fileName.Equals("Shapes.hlsl", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("ShapeKeys.hlsl", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("ShapeKey.hlsl", StringComparison.OrdinalIgnoreCase);

        if (hlslText is not null)
        {
            var hasShapeFormula = hlslText.Contains("rw_buffer", StringComparison.OrdinalIgnoreCase)
                && hlslText.Contains("shapekey", StringComparison.OrdinalIgnoreCase)
                && hlslText.Contains("IniParams", StringComparison.OrdinalIgnoreCase);
            if (hasShapeFormula)
            {
                isAnim = hlslText.Contains("sin(", StringComparison.OrdinalIgnoreCase);
                return true;
            }
        }

        if (looksLikeAnimFile)
        {
            isAnim = true;
            return true;
        }
        if (looksLikeShapeFile)
        {
            isAnim = false;
            return true;
        }

        return false;
    }

    private static bool TryClassifyTextureComputeShader(
        ModSourceVfs vfs,
        string iniPath,
        string baseDir,
        string sectionName,
        string body,
        out TextureComputeShaderInfo? info)
    {
        info = null;
        var csMatch = Regex.Match(body, @"^[ \t]*cs[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        if (!csMatch.Success) return false;
        var csRel = csMatch.Groups[1].Value.Trim();
        var hlslPath = vfs.ResolvePath(baseDir, csRel);
        if (hlslPath is null || !vfs.HasBytes(hlslPath)) return false;

        string hlslText;
        try
        {
            hlslText = D3dxIniParser.DecodeUtf8(vfs.ReadBytes(hlslPath));
        }
        catch
        {
            return false;
        }

        if (!Regex.IsMatch(hlslText, @"\bRWTexture2D(?:Array)?\b"))
        {
            return false;
        }

        info = new TextureComputeShaderInfo(iniPath, baseDir, sectionName, body, csRel, hlslPath);
        return true;
    }

    private static byte[] UpgradeLegacyFaceTexcoord36To48(byte[] src36)
    {
        var vertexCount = src36.Length / 36;
        var dst48 = new byte[vertexCount * 48];
        for (var i = 0; i < vertexCount; i++)
        {
            var srcOff = i * 36;
            var dstOff = i * 48;
            // ZZZ 2.5+/3.x widened Face stream-1 COLOR0 from R8G8B8A8_UNORM (4 bytes) to R32G32B32A32_FLOAT (16 bytes),
            // shifting TEXCOORD0..3 (32 bytes) from offset 4..35 to offset 16..47.
            for (var c = 0; c < 4; c++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(dst48.AsSpan(dstOff + c * 4, 4), src36[srcOff + c] / 255.0f);
            }
            // In legacy 36-byte Face buffers byte[3] is 0 on all vertices, whereas ZZZ 3.x 48-byte FaceB/FaceC
            // (where TEXCOORD3 != (0.5, 0.5)) expects COLOR0.a = 1.0f.
            if (src36[srcOff + 3] == 0)
            {
                var uv3X = BinaryPrimitives.ReadSingleLittleEndian(src36.AsSpan(srcOff + 28, 4));
                var uv3Y = BinaryPrimitives.ReadSingleLittleEndian(src36.AsSpan(srcOff + 32, 4));
                if (MathF.Abs(uv3X - 0.5f) > 0.01f || MathF.Abs(uv3Y - 0.5f) > 0.01f)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(dst48.AsSpan(dstOff + 12, 4), 1.0f);
                }
            }
            Buffer.BlockCopy(src36, srcOff + 4, dst48, dstOff + 16, 32);
        }
        return dst48;
    }

    private static string NormalizeHlslForDx12Dxc(string hlslText, bool isComputeShader = false)
    {
        if (isComputeShader)
        {
            // Eliminate SamplerState bindings in 2D compute shaders completely (Unity's compute root signature declares an unbound sampler table,
            // which would otherwise fail inherited sampler resolution) by replacing SampleLevel/Sample with an exact Load-based bilinear clamp helper.
            var samplerNames = new HashSet<string>(StringComparer.Ordinal);
            var withoutSamplers = Regex.Replace(
                hlslText,
                @"\bSampler(?:Comparison)?State\s+([A-Za-z_][A-Za-z0-9_]*)\s*(?::\s*register\s*\([^)]*\))?\s*(?:\{[^}]*\})?\s*;",
                m =>
                {
                    samplerNames.Add(m.Groups[1].Value);
                    return string.Empty;
                },
                RegexOptions.Singleline);

            if (samplerNames.Count > 0 || Regex.IsMatch(withoutSamplers, @"\.\s*Sample(?:Level)?\s*\("))
            {
                withoutSamplers = Regex.Replace(
                    withoutSamplers,
                    @"\b([A-Za-z_][A-Za-z0-9_]*)\s*\.\s*SampleLevel\s*\(\s*[A-Za-z_][A-Za-z0-9_]*\s*,\s*([^,]+?)\s*,\s*[^)]+?\)",
                    "PB_SampleLinearClamp($1, $2)");
                withoutSamplers = Regex.Replace(
                    withoutSamplers,
                    @"\b([A-Za-z_][A-Za-z0-9_]*)\s*\.\s*Sample\s*\(\s*[A-Za-z_][A-Za-z0-9_]*\s*,\s*([^)]+?)\)",
                    "PB_SampleLinearClamp($1, $2)");

                const string helper = """
                float4 PB_SampleLinearClamp(Texture2D<float4> tex, float2 uv)
                {
                    uint w = 0, h = 0;
                    tex.GetDimensions(w, h);
                    if (w == 0 || h == 0) return float4(0, 0, 0, 0);
                    float2 coord = saturate(uv) * float2(w, h) - 0.5f;
                    float2 baseC = floor(coord);
                    float2 f = coord - baseC;
                    int2 maxP = int2(int(w) - 1, int(h) - 1);
                    int2 p0 = clamp(int2(baseC), int2(0, 0), maxP);
                    int2 p1 = clamp(p0 + int2(1, 1), int2(0, 0), maxP);
                    float4 c00 = tex.Load(int3(p0.x, p0.y, 0));
                    float4 c10 = tex.Load(int3(p1.x, p0.y, 0));
                    float4 c01 = tex.Load(int3(p0.x, p1.y, 0));
                    float4 c11 = tex.Load(int3(p1.x, p1.y, 0));
                    return lerp(lerp(c00, c10, f.x), lerp(c01, c11, f.x), f.y);
                }

                """;
                return helper + withoutSamplers;
            }
            return withoutSamplers;
        }

        var nextSamplerReg = 0;
        return Regex.Replace(
            hlslText,
            @"\b(Sampler(?:Comparison)?State\s+[A-Za-z_][A-Za-z0-9_]*)\s*(?::\s*register\s*\(\s*s(\d+)\s*\))?\s*\{[^}]*\}\s*;",
            m =>
            {
                var reg = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : nextSamplerReg++;
                if (m.Groups[2].Success && reg >= nextSamplerReg) nextSamplerReg = reg + 1;
                return $"{m.Groups[1].Value} : register(s{reg});";
            },
            RegexOptions.Singleline);
    }

    private static Dictionary<string, ShapeKeyPipeline> BuildShapeKeyPipelines(
        List<ParsedIniDoc> docs,
        Dictionary<string, (string IniPath, string BaseDir, string Name, string Body, bool IsAnim)> shapeShaders,
        out HashSet<string> consumedShaders)
    {
        var pipelines = new Dictionary<string, ShapeKeyPipeline>(StringComparer.OrdinalIgnoreCase);
        consumedShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (shapeShaders.Count == 0) return pipelines;

        // Collect IniParams (x100/y100/z100/w100, x88, etc.) assigned in caller CommandLists right before `run = <ShapeShader>`.
        var callerParamsByShader = new Dictionary<string, List<(string Comp, int Reg, string Expr)>>(StringComparer.OrdinalIgnoreCase);
        var callerCmdsByShader = new Dictionary<string, List<(string CmdName, List<string> AllRunTargets)>>(StringComparer.OrdinalIgnoreCase);

        foreach (var doc in docs)
        {
            foreach (var (sName, sBody) in doc.Sections)
            {
                if (!sName.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)) continue;
                var pendingParams = new List<(string Comp, int Reg, string Expr)>();
                var allRuns = new List<string>();
                var matchedShadersInCmd = new List<string>();

                foreach (var rawLine in sBody.Split(['\r', '\n']))
                {
                    var line = rawLine.Split(';')[0].Trim();
                    if (string.IsNullOrEmpty(line)) continue;

                    var pM = Regex.Match(line, @"^([xyzw])(\d+)\s*=\s*(.+)$", RegexOptions.IgnoreCase);
                    if (pM.Success)
                    {
                        pendingParams.Add((pM.Groups[1].Value.ToLowerInvariant(), int.Parse(pM.Groups[2].Value), pM.Groups[3].Value.Trim()));
                        continue;
                    }

                    var rM = Regex.Match(line, @"^(?:pre[ \t]+|post[ \t]+)?run\s*=\s*([^\s;]+)", RegexOptions.IgnoreCase);
                    if (rM.Success)
                    {
                        var target = rM.Groups[1].Value.Trim();
                        allRuns.Add(target);
                        if (shapeShaders.ContainsKey(target))
                        {
                            matchedShadersInCmd.Add(target);
                            if (pendingParams.Count > 0)
                            {
                                callerParamsByShader[target] = pendingParams.ToList();
                            }
                        }
                    }
                }

                foreach (var sh in matchedShadersInCmd)
                {
                    if (!callerCmdsByShader.TryGetValue(sh, out var list))
                    {
                        list = [];
                        callerCmdsByShader[sh] = list;
                    }
                    list.Add((sName, allRuns));
                }
            }
        }

        foreach (var (_, _, name, body, _) in shapeShaders.Values.Where(s => !s.IsAnim))
        {
            string? targetPos = null;
            string? basePos = null;
            string? curParam = null;
            string? curShape = null;
            var inlineParams = new List<(string Comp, int Reg, string Expr)>();
            var multiShapeSlots = new SortedDictionary<int, string>();
            var steps = new List<ShapeKeyStep>();
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name };
            var condStack = new Stack<string>();

            foreach (var rawLine in body.Split(['\r', '\n']))
            {
                var line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith(';')) continue;

                var ifM = Regex.Match(line, @"^if\s+(.+)$", RegexOptions.IgnoreCase);
                if (ifM.Success)
                {
                    condStack.Push(ifM.Groups[1].Value.Trim());
                    continue;
                }
                if (Regex.IsMatch(line, @"^endif\b", RegexOptions.IgnoreCase))
                {
                    if (condStack.Count > 0) condStack.Pop();
                    continue;
                }

                var pM = Regex.Match(line, @"^([xyzw])(\d+)\s*=\s*(.+)$", RegexOptions.IgnoreCase);
                if (pM.Success)
                {
                    var comp = pM.Groups[1].Value.ToLowerInvariant();
                    var reg = int.Parse(pM.Groups[2].Value);
                    var expr = pM.Groups[3].Value.Trim();
                    inlineParams.Add((comp, reg, expr));
                    if (comp == "x") curParam = expr;
                    continue;
                }

                var t50M = Regex.Match(line, @"^cs-t50\s*=\s*(?:copy\s+|ref\s+)?(Resource[^\s;]+)", RegexOptions.IgnoreCase);
                if (t50M.Success)
                {
                    basePos ??= t50M.Groups[1].Value.Trim();
                    continue;
                }

                var tShapeM = Regex.Match(line, @"^cs-t(5[1-9])\s*=\s*(?:copy\s+|ref\s+)?(Resource[^\s;]+)", RegexOptions.IgnoreCase);
                if (tShapeM.Success)
                {
                    var slot = int.Parse(tShapeM.Groups[1].Value);
                    var res = tShapeM.Groups[2].Value.Trim();
                    multiShapeSlots[slot] = res;
                    if (slot == 51) curShape = res;
                    continue;
                }

                var u5M = Regex.Match(line, @"^cs-u5\s*=\s*(?:copy\s+|ref\s+)?(Resource[^\s;]+)", RegexOptions.IgnoreCase);
                if (u5M.Success)
                {
                    basePos ??= u5M.Groups[1].Value.Trim();
                    continue;
                }

                var refTargetM = Regex.Match(line, @"^(Resource[^\s=]+)\s*=\s*ref\s+cs-u\d+", RegexOptions.IgnoreCase);
                if (refTargetM.Success)
                {
                    targetPos ??= refTargetM.Groups[1].Value.Trim();
                    continue;
                }

                if (Regex.IsMatch(line, @"^Dispatch\s*=", RegexOptions.IgnoreCase))
                {
                    var cond = condStack.Count > 0 ? string.Join(" && ", condStack.Reverse()) : null;
                    if (multiShapeSlots.Count > 1)
                    {
                        var effectiveParams = new List<(string Comp, int Reg, string Expr)>();
                        if (callerParamsByShader.TryGetValue(name, out var cParams)) effectiveParams.AddRange(cParams);
                        effectiveParams.AddRange(inlineParams);

                        var compOrder = new[] { "x", "y", "z", "w" };
                        var slotIdx = 0;
                        foreach (var (slot, sRes) in multiShapeSlots)
                        {
                            var expectedComp = (slot - 51) is >= 0 and < 4 ? compOrder[slot - 51] : null;
                            var matched = expectedComp is not null
                                ? effectiveParams.LastOrDefault(p => p.Comp == expectedComp)
                                : default;
                            var paramExpr = !string.IsNullOrWhiteSpace(matched.Expr)
                                ? matched.Expr
                                : (slotIdx < effectiveParams.Count ? effectiveParams[slotIdx].Expr : null);
                            if (!string.IsNullOrWhiteSpace(paramExpr))
                            {
                                steps.Add(new ShapeKeyStep(false, paramExpr, sRes, cond, []));
                            }
                            slotIdx++;
                        }
                        multiShapeSlots.Clear();
                    }
                    else
                    {
                        var effParam = curParam;
                        if (string.IsNullOrWhiteSpace(effParam) && callerParamsByShader.TryGetValue(name, out var cParams) && cParams.Count > 0)
                        {
                            effParam = cParams[^1].Expr;
                        }
                        if (!string.IsNullOrWhiteSpace(effParam) && !string.IsNullOrWhiteSpace(curShape))
                        {
                            steps.Add(new ShapeKeyStep(false, effParam, curShape, cond, []));
                        }
                        multiShapeSlots.Clear();
                    }
                    continue;
                }

                var runM = Regex.Match(line, @"^run\s*=\s*([^\s;]+)", RegexOptions.IgnoreCase);
                if (runM.Success && shapeShaders.TryGetValue(runM.Groups[1].Value.Trim(), out var child))
                {
                    usedNames.Add(child.Name);
                    string? childParam = null;
                    string? childShape = null;
                    var childPreStmts = new List<string>();
                    foreach (var cRaw in child.Body.Split(['\r', '\n']))
                    {
                        var cl = cRaw.Trim();
                        if (string.IsNullOrEmpty(cl) || cl.StartsWith(';')) continue;
                        var cxM = Regex.Match(cl, @"^x\d+\s*=\s*(.+)$", RegexOptions.IgnoreCase);
                        if (cxM.Success) { childParam = cxM.Groups[1].Value.Trim(); continue; }
                        var ct51M = Regex.Match(cl, @"^cs-t51\s*=\s*(?:copy\s+|ref\s+)?(Resource[^\s;]+)", RegexOptions.IgnoreCase);
                        if (ct51M.Success) { childShape = ct51M.Groups[1].Value.Trim(); continue; }
                        var ct50M = Regex.Match(cl, @"^cs-t50\s*=\s*(?:copy\s+|ref\s+)?(Resource[^\s;]+)", RegexOptions.IgnoreCase);
                        if (ct50M.Success) { basePos ??= ct50M.Groups[1].Value.Trim(); continue; }
                        if (cl.StartsWith('$') && cl.Contains('='))
                        {
                            childPreStmts.Add(cl);
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(childParam) && !string.IsNullOrWhiteSpace(childShape))
                    {
                        var cond = condStack.Count > 0 ? string.Join(" && ", condStack.Reverse()) : null;
                        steps.Add(new ShapeKeyStep(child.IsAnim, childParam, childShape, cond, childPreStmts));
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(targetPos) && !string.IsNullOrWhiteSpace(basePos) && steps.Count > 0)
            {
                pipelines[targetPos] = new ShapeKeyPipeline(targetPos, basePos, steps, usedNames);
                foreach (var u in usedNames) consumedShaders.Add(u);
                if (callerCmdsByShader.TryGetValue(name, out var callers))
                {
                    foreach (var (cmdName, allRuns) in callers)
                    {
                        if (allRuns.Count > 0 && allRuns.All(r => usedNames.Contains(r)))
                        {
                            consumedShaders.Add(cmdName);
                        }
                    }
                }
            }
        }

        return pipelines;
    }

    private static Dictionary<string, LiveMorphRetargetPipeline> BuildLiveMorphRetargetPipelines(
        ModSourceVfs vfs,
        List<ParsedIniDoc> docs,
        Dictionary<string, (string IniPath, string BaseDir, string Name, string Body)> customComputeShaders,
        Dictionary<(string Ini, string Name), Dictionary<string, string>> resourcesByKey,
        out HashSet<string> consumedShaders)
    {
        var pipelines = new Dictionary<string, LiveMorphRetargetPipeline>(StringComparer.OrdinalIgnoreCase);
        consumedShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (customComputeShaders.Count < 2) return pipelines;

        static (string? CsRel, List<(int Slot, string Res)> Srvs, List<(int Slot, string Res)> Uavs, (int X, int Y, int Z)? Dispatch) ParseComputeSectionBeforeDispatch(string body)
        {
            string? csRel = null;
            var srvs = new List<(int Slot, string Res)>();
            var uavs = new List<(int Slot, string Res)>();
            (int X, int Y, int Z)? disp = null;

            foreach (var rawLine in body.Split(['\r', '\n']))
            {
                var line = rawLine.Split(';')[0].Trim();
                if (string.IsNullOrEmpty(line)) continue;

                var csM = Regex.Match(line, @"^cs\s*=\s*([^\s;]+)$", RegexOptions.IgnoreCase);
                if (csM.Success)
                {
                    csRel = csM.Groups[1].Value.Trim();
                    continue;
                }

                var dispM = Regex.Match(line, @"^dispatch\s*=\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)", RegexOptions.IgnoreCase);
                if (dispM.Success)
                {
                    disp = (int.Parse(dispM.Groups[1].Value), int.Parse(dispM.Groups[2].Value), int.Parse(dispM.Groups[3].Value));
                    break;
                }

                var srvM = Regex.Match(line, @"^cs-t(\d+)\s*=\s*(?:ref\s+|copy\s+)?(Resource[^\s;]+)$", RegexOptions.IgnoreCase);
                if (srvM.Success)
                {
                    srvs.Add((int.Parse(srvM.Groups[1].Value), srvM.Groups[2].Value.Trim()));
                    continue;
                }

                var uavM = Regex.Match(line, @"^cs-u(\d+)\s*=\s*(?:ref\s+|copy\s+)?(Resource[^\s;]+)$", RegexOptions.IgnoreCase);
                if (uavM.Success)
                {
                    uavs.Add((int.Parse(uavM.Groups[1].Value), uavM.Groups[2].Value.Trim()));
                }
            }

            return (csRel, srvs, uavs, disp);
        }

        foreach (var doc in docs)
        {
            foreach (var (sName, sBody) in doc.Sections)
            {
                if (!sName.StartsWith("TextureOverride", StringComparison.OrdinalIgnoreCase)) continue;
                var copyM = Regex.Match(sBody, @"^[ \t]*(Resource[^\s=;]+)[ \t]*=[ \t]*copy[ \t]+vb0\b", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                if (!copyM.Success) continue;

                var targetCurrentRes = copyM.Groups[1].Value.Trim();
                var afterCopy = sBody[copyM.Index..];
                var runMatches = Regex.Matches(afterCopy, @"^[ \t]*run[ \t]*=[ \t]*(CustomShader[^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                if (runMatches.Count < 2) continue;

                var recoverSecName = runMatches[0].Groups[1].Value.Trim();
                var applySecName = runMatches[1].Groups[1].Value.Trim();
                if (!customComputeShaders.TryGetValue(recoverSecName, out var recoverSec)
                    || !customComputeShaders.TryGetValue(applySecName, out var applySec))
                {
                    continue;
                }

                var rec = ParseComputeSectionBeforeDispatch(recoverSec.Body);
                var app = ParseComputeSectionBeforeDispatch(applySec.Body);
                if (string.IsNullOrEmpty(rec.CsRel) || rec.Dispatch is null || rec.Uavs.Count != 1
                    || string.IsNullOrEmpty(app.CsRel) || app.Dispatch is null || app.Uavs.Count != 1)
                {
                    continue;
                }

                var recHlslVfs = vfs.ResolvePath(recoverSec.BaseDir, rec.CsRel);
                var appHlslVfs = vfs.ResolvePath(applySec.BaseDir, app.CsRel);
                if (recHlslVfs is null || appHlslVfs is null) continue;

                var targetSrvIdx = rec.Srvs.FindIndex(x => x.Res.Equals(targetCurrentRes, StringComparison.OrdinalIgnoreCase));
                if (targetSrvIdx < 0) continue;
                var targetSlot = rec.Srvs[targetSrvIdx].Slot;
                var recExtraSrvs = rec.Srvs.Where((_, idx) => idx != targetSrvIdx).ToList();
                if (recExtraSrvs.Count == 0 || recExtraSrvs.Any(x => x.Slot == 0)) continue;

                var weightsRes = rec.Uavs[0].Res;
                var weightsUavSlot = rec.Uavs[0].Slot;

                var appWeightsIdx = app.Srvs.FindIndex(x => x.Res.Equals(weightsRes, StringComparison.OrdinalIgnoreCase));
                if (appWeightsIdx < 0) continue;
                var appWeightsSlot = app.Srvs[appWeightsIdx].Slot;
                var morphedOutRes = app.Uavs[0].Res;
                var morphedUavSlot = app.Uavs[0].Slot;

                var appRemainingSrvs = app.Srvs.Where((_, idx) => idx != appWeightsIdx).ToList();
                if (appRemainingSrvs.Count == 0) continue;

                // Identify BasisPosResource among Apply's remaining SRVs (smallest file-backed buffer or matching morphedOutRes initial filename).
                string? morphedInitFile = resourcesByKey.TryGetValue((doc.RelativePosixPath, morphedOutRes.ToLowerInvariant()), out var mKv)
                    && mKv.TryGetValue("filename", out var mf) ? mf : null;

                (int Slot, string Res)? chosenBasis = null;
                var bestBasisBytes = long.MaxValue;
                foreach (var cand in appRemainingSrvs)
                {
                    if (!resourcesByKey.TryGetValue((applySec.IniPath, cand.Res.ToLowerInvariant()), out var cKv)
                        || !cKv.TryGetValue("filename", out var cFile))
                    {
                        continue;
                    }
                    var cVfs = vfs.ResolvePath(applySec.BaseDir, cFile);
                    if (cVfs is null) continue;
                    if (!string.IsNullOrEmpty(morphedInitFile) && cFile.Equals(morphedInitFile, StringComparison.OrdinalIgnoreCase))
                    {
                        chosenBasis = cand;
                        break;
                    }
                    var len = vfs.GetEntryLength(cVfs);
                    if (len > 0 && len < bestBasisBytes)
                    {
                        bestBasisBytes = len;
                        chosenBasis = cand;
                    }
                }

                if (chosenBasis is null) continue;
                var appExtraSrvs = appRemainingSrvs
                    .Where(x => !x.Res.Equals(chosenBasis.Value.Res, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                pipelines[morphedOutRes] = new LiveMorphRetargetPipeline(
                    OutputMorphedResource: morphedOutRes,
                    BasisPosResource: chosenBasis.Value.Res,
                    TargetCurrentResource: targetCurrentRes,
                    WeightsResource: weightsRes,
                    RecoverSectionName: recoverSecName,
                    RecoverHlslVfsPath: recHlslVfs,
                    RecoverTargetSlot: targetSlot,
                    RecoverExtraSrvs: recExtraSrvs,
                    RecoverWeightsUavSlot: weightsUavSlot,
                    RecoverDispatch: rec.Dispatch.Value,
                    ApplySectionName: applySecName,
                    ApplyHlslVfsPath: appHlslVfs,
                    ApplyBasisSlot: chosenBasis.Value.Slot,
                    ApplyExtraSrvs: appExtraSrvs,
                    ApplyWeightsSrvSlot: appWeightsSlot,
                    ApplyResultUavSlot: morphedUavSlot,
                    ApplyDispatch: app.Dispatch.Value);

                consumedShaders.Add(recoverSecName);
                consumedShaders.Add(applySecName);
            }
        }

        return pipelines;
    }

    private static string RewriteRecoverHlslForNativeCsT0(
        string hlslText,
        int oldTargetSlot,
        Dictionary<(string Kind, int Slot), (int Elements, int Stride)> slotDimensions)
    {
        var rewritten = Regex.Replace(
            hlslText,
            $@":\s*register\s*\(\s*t{oldTargetSlot}\s*\)",
            ": register(t0)",
            RegexOptions.IgnoreCase);

        var varDims = new Dictionary<string, (int Elements, int Stride)>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(rewritten, @"\b([A-Za-z_][A-Za-z0-9_]*)\s*:\s*register\s*\(\s*([tuTU])(\d+)\s*\)"))
        {
            var varName = m.Groups[1].Value;
            var kind = m.Groups[2].Value.ToLowerInvariant();
            var slot = int.Parse(m.Groups[3].Value);
            if (slotDimensions.TryGetValue((kind, slot), out var dim))
            {
                varDims[varName] = dim;
            }
        }

        foreach (var (varName, (elems, stride)) in varDims)
        {
            rewritten = Regex.Replace(
                rewritten,
                $@"\b{Regex.Escape(varName)}\s*\.\s*GetDimensions\s*\(\s*([A-Za-z_][A-Za-z0-9_]*)\s*,\s*([A-Za-z_][A-Za-z0-9_]*)\s*\)\s*;",
                m => $"{{ {m.Groups[1].Value} = {elems}u; {m.Groups[2].Value} = {stride}u; }}");
            rewritten = Regex.Replace(
                rewritten,
                $@"\b{Regex.Escape(varName)}\s*\.\s*GetDimensions\s*\(\s*([A-Za-z_][A-Za-z0-9_]*)\s*\)\s*;",
                m => $"{{ {m.Groups[1].Value} = {(long)elems * stride}u; }}");
        }

        return rewritten;
    }

    private static void CollectUnsupportedPresentCommandLists(
        List<ParsedIniDoc> docs,
        HashSet<string> strippedOut)
    {
        var definedLists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in docs)
        {
            foreach (var (sName, _) in doc.Sections)
            {
                if (sName.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)
                    || sName.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase))
                {
                    definedLists.Add(sName);
                }
            }
        }

        // Seed with any CommandList calling external ShaderFixes\help.ini, AND add any undefined run = <target> directly to strippedOut
        // so dangling single lines (e.g. run = CommandListDrawUITitle) are stripped without discarding valid sibling menu commands.
        foreach (var doc in docs)
        {
            foreach (var (sName, sBody) in doc.Sections)
            {
                if (!sName.Equals("Present", StringComparison.OrdinalIgnoreCase)
                    && !sName.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (sName.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)
                    && Regex.IsMatch(sBody, @"ShaderFixes\\help\.ini", RegexOptions.IgnoreCase))
                {
                    strippedOut.Add(sName);
                    continue;
                }

                foreach (Match m in Regex.Matches(sBody, @"^[ \t]*(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                {
                    var target = m.Groups[1].Value.Trim();
                    if (Regex.IsMatch(target, @"^(?:CommandList\\ZZMI\\SetTextures|CommandList\\RabbitFX\\|BuiltInCommandList)", RegexOptions.IgnoreCase))
                    {
                        continue;
                    }
                    if (!definedLists.Contains(target))
                    {
                        strippedOut.Add(target);
                    }
                }
            }
        }

        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var doc in docs)
            {
                foreach (var (sName, sBody) in doc.Sections)
                {
                    if (!sName.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)) continue;
                    if (strippedOut.Contains(sName)) continue;
                    if (Regex.IsMatch(sBody, @"^[ \t]*(?:drawindexed|draw|ps-t\d+|Resource\\ZZMI\\)\s*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    {
                        continue;
                    }
                    var runTargets = Regex.Matches(sBody, @"^[ \t]*(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                        .Select(m => m.Groups[1].Value.Trim())
                        .ToList();
                    if (runTargets.Count > 0 && runTargets.All(strippedOut.Contains))
                    {
                        strippedOut.Add(sName);
                        changed = true;
                    }
                }
            }
        }
    }

    private static HashSet<string> CollectComputeCommandLists(
        List<(string IniPath, string Name, string Body)> commandLists,
        Dictionary<string, TextureComputeShaderInfo>? textureComputeShaders)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var texCsNames = textureComputeShaders?.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (_, name, body) in commandLists)
        {
            if (Regex.IsMatch(body, @"^[ \t]*(?:cs-[tu]\d+|dispatch)[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                set.Add(name);
                continue;
            }
            foreach (Match rm in Regex.Matches(body, @"^[ \t]*(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                if (texCsNames.Contains(rm.Groups[1].Value.Trim()))
                {
                    set.Add(name);
                    break;
                }
            }
        }

        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var (_, name, body) in commandLists)
            {
                if (set.Contains(name)) continue;
                var runs = Regex.Matches(body, @"^[ \t]*(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                    .Select(m => m.Groups[1].Value.Trim())
                    .ToList();
                if (runs.Count > 0 && runs.All(r => set.Contains(r) || texCsNames.Contains(r)))
                {
                    set.Add(name);
                    changed = true;
                }
            }
        }
        return set;
    }

    private static (List<string> PresentLines, List<string> DeferredPreSkinComputeLines) PartitionPresentBodies(
        List<string> rawPresentBodies,
        HashSet<string> strippedSections,
        Dictionary<string, ShapeKeyPipeline> shapePipes,
        HashSet<string> computeCommandLists)
    {
        var presentOut = new List<string>();
        var deferredOut = new List<string>();

        foreach (var body in rawPresentBodies)
        {
            var currentBlock = new List<string>();
            var depth = 0;

            void FlushBlock()
            {
                if (currentBlock.Count == 0) return;
                var callsCompute = currentBlock.Any(l =>
                {
                    var rm = Regex.Match(l, @"^(?:pre[ \t]+|post[ \t]+)?run\s*=\s*([^\s;]+)", RegexOptions.IgnoreCase);
                    return rm.Success && computeCommandLists.Contains(rm.Groups[1].Value.Trim());
                });
                var callsNonCompute = currentBlock.Any(l =>
                {
                    var rm = Regex.Match(l, @"^(?:pre[ \t]+|post[ \t]+)?run\s*=\s*([^\s;]+)", RegexOptions.IgnoreCase);
                    if (!rm.Success) return false;
                    var t = rm.Groups[1].Value.Trim();
                    return !computeCommandLists.Contains(t) && !strippedSections.Contains(t);
                });

                if (callsCompute && !callsNonCompute)
                {
                    foreach (var l in currentBlock)
                    {
                        if (!ShouldStripPresentLine(l.Trim(), strippedSections, shapePipes))
                        {
                            deferredOut.Add(l);
                        }
                    }
                }
                else
                {
                    var filtered = new List<string>();
                    foreach (var l in currentBlock)
                    {
                        if (!ShouldStripPresentLine(l.Trim(), strippedSections, shapePipes))
                        {
                            filtered.Add(l);
                        }
                    }
                    // Drop empty `if ... / endif` shells left behind when a stripped single-call block (e.g. CommandListCreditInfo) was removed.
                    var hasActionableLine = filtered.Any(l => !Regex.IsMatch(l.Trim(), @"^(?:if\b|elif\b|else\b|endif\b)", RegexOptions.IgnoreCase));
                    if (hasActionableLine)
                    {
                        presentOut.AddRange(filtered);
                    }
                }
                currentBlock.Clear();
            }

            foreach (var rawLine in body.Split(['\r', '\n']))
            {
                var trimmed = rawLine.Trim();
                if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';')) continue;

                if (Regex.IsMatch(trimmed, @"^if\b", RegexOptions.IgnoreCase))
                {
                    depth++;
                    currentBlock.Add(trimmed);
                    continue;
                }
                if (Regex.IsMatch(trimmed, @"^(?:elif|else\s+if|else)\b", RegexOptions.IgnoreCase))
                {
                    currentBlock.Add(trimmed);
                    continue;
                }
                if (Regex.IsMatch(trimmed, @"^endif\b", RegexOptions.IgnoreCase))
                {
                    currentBlock.Add(trimmed);
                    if (depth > 0) depth--;
                    if (depth == 0) FlushBlock();
                    continue;
                }

                currentBlock.Add(trimmed);
                if (depth == 0) FlushBlock();
            }
            FlushBlock();
        }

        return (presentOut, deferredOut);
    }

    private static bool ShouldStripPresentLine(
        string trimmedLine,
        HashSet<string> strippedSections,
        Dictionary<string, ShapeKeyPipeline> shapePipes)
    {
        var runM = Regex.Match(trimmedLine, @"^run\s*=\s*([^\s;]+)", RegexOptions.IgnoreCase);
        if (runM.Success && strippedSections.Contains(runM.Groups[1].Value.Trim()))
        {
            return true;
        }

        var copyDescM = Regex.Match(trimmedLine, @"^(Resource[^\s=]+)\s*=\s*copy_desc\b", RegexOptions.IgnoreCase);
        if (copyDescM.Success && shapePipes.ContainsKey(copyDescM.Groups[1].Value.Trim()))
        {
            return true;
        }

        return false;
    }

    private static bool ReferencesStrippedSection(string body, HashSet<string> strippedSections)
    {
        if (strippedSections.Count == 0) return false;
        foreach (Match m in Regex.Matches(body, @"^[ \t]*run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        {
            if (strippedSections.Contains(m.Groups[1].Value.Trim()))
            {
                return true;
            }
        }
        return false;
    }

    private static List<VbVariantPair> ExtractVbVariants(string body)
    {
        // Walk lines tracking non-DRAW_TYPE if/elif/else conditions and collect vb0 and vb2 branches independently
        // so both combined and split (vb2 block + DRAW_TYPE==1 vb0 block) multi-variant mods pair accurately.
        var posBranches = new List<(string? Cond, string Res)>();
        var blendBranches = new List<(string? Cond, string Res)>();
        var condStack = new Stack<(string Current, List<string> Siblings)>();

        static bool IsDx11Vb0NullCheckClause(string clause) =>
            Regex.IsMatch(clause.Trim(), @"^!?\(?\s*vb0\s*[!=]==?\s*null\s*\)?$", RegexOptions.IgnoreCase);

        static bool IsDx11Vb0IsNullBranch(IEnumerable<string> stackClauses) =>
            stackClauses.Any(c =>
                Regex.IsMatch(c.Trim(), @"^(?:vb0\s*===?\s*null|!\s*\(\s*vb0\s*!==?\s*null\s*\))$", RegexOptions.IgnoreCase));

        string? BuildEffectiveCond()
        {
            var nonDraw = condStack.Reverse()
                .Select(f => f.Current)
                .Where(c => !string.IsNullOrWhiteSpace(c)
                    && !c.Contains("DRAW_TYPE", StringComparison.OrdinalIgnoreCase)
                    && !IsDx11Vb0NullCheckClause(c))
                .ToList();
            return nonDraw.Count == 0 ? null : string.Join(" && ", nonDraw);
        }

        foreach (var rawLine in body.Split(['\r', '\n']))
        {
            var t = rawLine.Split(';')[0].Trim();
            if (string.IsNullOrEmpty(t)) continue;

            if (t.StartsWith("if ", StringComparison.OrdinalIgnoreCase))
            {
                var expr = t[3..].Trim();
                condStack.Push((expr, [expr]));
                continue;
            }
            if (t.StartsWith("elif ", StringComparison.OrdinalIgnoreCase) || t.StartsWith("else if ", StringComparison.OrdinalIgnoreCase))
            {
                var expr = t.StartsWith("elif", StringComparison.OrdinalIgnoreCase) ? t[5..].Trim() : t[8..].Trim();
                if (condStack.Count > 0)
                {
                    var prev = condStack.Pop();
                    prev.Siblings.Add(expr);
                    condStack.Push((expr, prev.Siblings));
                }
                else
                {
                    condStack.Push((expr, [expr]));
                }
                continue;
            }
            if (t.Equals("else", StringComparison.OrdinalIgnoreCase))
            {
                if (condStack.Count > 0)
                {
                    var prev = condStack.Pop();
                    var negated = string.Join(" && ", prev.Siblings.Select(NegateConditionExpr));
                    condStack.Push((negated, prev.Siblings));
                }
                continue;
            }
            if (t.Equals("endif", StringComparison.OrdinalIgnoreCase))
            {
                if (condStack.Count > 0) condStack.Pop();
                continue;
            }

            var vb0m = Regex.Match(t, @"^vb0\s*=\s*(?:ref\s+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (vb0m.Success)
            {
                if (IsDx11Vb0IsNullBranch(condStack.Select(f => f.Current)))
                {
                    continue;
                }
                var res = vb0m.Groups[1].Value.Trim();
                if (!res.Equals("null", StringComparison.OrdinalIgnoreCase))
                {
                    posBranches.Add((BuildEffectiveCond(), res));
                }
                continue;
            }

            var vb2m = Regex.Match(t, @"^vb2\s*=\s*(?:ref\s+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (vb2m.Success)
            {
                var res = vb2m.Groups[1].Value.Trim();
                if (!res.Equals("null", StringComparison.OrdinalIgnoreCase))
                {
                    blendBranches.Add((BuildEffectiveCond(), res));
                }
                continue;
            }
        }

        // Pair each Position branch with its matching Blend branch (exact condition -> suffix match -> single fallback).
        var variants = new List<VbVariantPair>();
        foreach (var (pCond, pRes) in posBranches)
        {
            string? bRes = null;
            var exact = blendBranches.FirstOrDefault(b => string.Equals(b.Cond, pCond, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(exact.Res))
            {
                bRes = exact.Res;
            }
            if (bRes is null)
            {
                var suffixIdx = pRes.IndexOf("Position", StringComparison.OrdinalIgnoreCase);
                if (suffixIdx >= 0)
                {
                    var suffix = pRes[(suffixIdx + "Position".Length)..];
                    var bySuffix = blendBranches.FirstOrDefault(b =>
                    {
                        var bi = b.Res.IndexOf("Blend", StringComparison.OrdinalIgnoreCase);
                        return bi >= 0 && b.Res[(bi + "Blend".Length)..].Equals(suffix, StringComparison.OrdinalIgnoreCase);
                    });
                    if (!string.IsNullOrEmpty(bySuffix.Res)) bRes = bySuffix.Res;
                }
            }
            bRes ??= blendBranches.FirstOrDefault().Res;
            if (string.IsNullOrEmpty(bRes)) continue;

            if (!variants.Any(v =>
                    v.PositionResource.Equals(pRes, StringComparison.OrdinalIgnoreCase)
                    && v.BlendResource.Equals(bRes, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Condition, pCond, StringComparison.OrdinalIgnoreCase)))
            {
                variants.Add(new VbVariantPair(pCond, pRes, bRes));
            }
        }

        // Filter out outer wrapper condition if all variants share only 1 unique (Pos, Blend) pair,
        // UNLESS the VB section only performs conditional `handling = skip` inside an `if` branch (e.g. conditional Ahegao face mesh swap!).
        if (variants.Count == 1)
        {
            var hasConditionalOnlySkip = !HasTopLevelHandlingSkip(body)
                && Regex.IsMatch(body, @"^[ \t]*handling[ \t]*=[ \t]*skip\b", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            return hasConditionalOnlySkip ? variants : [variants[0] with { Condition = null }];
        }

        // Strip common outer guard like `$i == 0 && ` if present on every variant.
        if (variants.Count > 1 && variants.All(v => v.Condition is not null && v.Condition.Contains(" && ")))
        {
            var firstPrefix = variants[0].Condition!.Split(" && ")[0] + " && ";
            if (variants.All(v => v.Condition!.StartsWith(firstPrefix, StringComparison.Ordinal)))
            {
                variants = variants.Select(v => v with { Condition = v.Condition![firstPrefix.Length..] }).ToList();
            }
        }

        return variants;
    }

    private static string NegateConditionExpr(string expr)
    {
        var t = expr.Trim();
        // Avoid unary `!` which some 3DMigoto expression versions reject; rewrite simple comparisons directly.
        if (!t.Contains("&&") && !t.Contains("||"))
        {
            var seq = Regex.Match(t, @"^(.+?)\s*===\s*(.+)$");
            if (seq.Success) return $"{seq.Groups[1].Value.Trim()} !== {seq.Groups[2].Value.Trim()}";
            var sneq = Regex.Match(t, @"^(.+?)\s*!==\s*(.+)$");
            if (sneq.Success) return $"{sneq.Groups[1].Value.Trim()} === {sneq.Groups[2].Value.Trim()}";
            var eq = Regex.Match(t, @"^(.+?)\s*==\s*(.+)$");
            if (eq.Success) return $"{eq.Groups[1].Value.Trim()} != {eq.Groups[2].Value.Trim()}";
            var neq = Regex.Match(t, @"^(.+?)\s*!=\s*(.+)$");
            if (neq.Success) return $"{neq.Groups[1].Value.Trim()} == {neq.Groups[2].Value.Trim()}";
        }
        return $"({t}) == 0";
    }

    private static string SanitizeUnbalancedControlFlow(string body)
    {
        var outLines = new List<string>();
        var depth = 0;
        foreach (var raw in body.Split(['\r', '\n']))
        {
            var t = raw.Trim();
            if (Regex.IsMatch(t, @"^if\b", RegexOptions.IgnoreCase))
            {
                depth++;
                outLines.Add(raw);
            }
            else if (Regex.IsMatch(t, @"^(?:elif|else\s+if|else)\b", RegexOptions.IgnoreCase))
            {
                if (depth > 0) outLines.Add(raw);
            }
            else if (Regex.IsMatch(t, @"^endif\b", RegexOptions.IgnoreCase))
            {
                if (depth > 0)
                {
                    depth--;
                    outLines.Add(raw);
                }
            }
            else
            {
                outLines.Add(raw);
            }
        }
        while (depth > 0)
        {
            outLines.Add("endif");
            depth--;
        }
        return string.Join(Environment.NewLine, outLines).TrimEnd();
    }

    private static string BuildCleanSkipBody(string rawBody)
    {
        var sb = new StringBuilder();
        foreach (var raw in rawBody.Split(['\r', '\n']))
        {
            var t = raw.Trim();
            if (string.IsNullOrEmpty(t) || t.StartsWith(';')) continue;
            if (Regex.IsMatch(t, @"^(?:hash|match_priority|match_first_index|match_index_count|filter_index)\s*=", RegexOptions.IgnoreCase)) continue;
            sb.AppendLine(raw.TrimEnd());
        }
        var cleaned = SanitizeUnbalancedControlFlow(sb.ToString());
        return string.IsNullOrWhiteSpace(cleaned) ? "handling = skip" : cleaned;
    }

    private static bool HasTopLevelHandlingSkip(string body)
    {
        var depth = 0;
        foreach (var raw in body.Split(['\r', '\n']))
        {
            var t = raw.Split(';')[0].Trim();
            if (string.IsNullOrEmpty(t)) continue;
            if (Regex.IsMatch(t, @"^if\b", RegexOptions.IgnoreCase)) { depth++; continue; }
            if (Regex.IsMatch(t, @"^endif\b", RegexOptions.IgnoreCase)) { if (depth > 0) depth--; continue; }
            if (depth == 0 && Regex.IsMatch(t, @"^handling\s*=\s*skip\b", RegexOptions.IgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasTopLevelAssignment(string body, string key)
    {
        var depth = 0;
        foreach (var raw in body.Split(['\r', '\n']))
        {
            var t = raw.Split(';')[0].Trim();
            if (string.IsNullOrEmpty(t)) continue;
            if (Regex.IsMatch(t, @"^if\b", RegexOptions.IgnoreCase)) { depth++; continue; }
            if (Regex.IsMatch(t, @"^endif\b", RegexOptions.IgnoreCase)) { if (depth > 0) depth--; continue; }
            if (depth == 0 && Regex.IsMatch(t, $@"^{Regex.Escape(key)}\s*=", RegexOptions.IgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static List<(string IniPath, string BaseDir, string Text)> FlattenModNamespaces(
        List<(string IniPath, string BaseDir, string Text)> rawDocs)
    {
        var docNamespaces = new string?[rawDocs.Count];
        var declaredNamespaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < rawDocs.Count; i++)
        {
            foreach (var rawLine in rawDocs[i].Text.Split(['\r', '\n']))
            {
                var line = rawLine.Split(';')[0].Trim();
                if (string.IsNullOrEmpty(line)) continue;
                if (line.StartsWith('[')) break;
                var nsM = Regex.Match(line, @"^namespace\s*=\s*([^\s;]+)$", RegexOptions.IgnoreCase);
                if (nsM.Success)
                {
                    var ns = nsM.Groups[1].Value.Trim();
                    docNamespaces[i] = ns;
                    declaredNamespaces.Add(ns);
                    break;
                }
            }
        }

        if (declaredNamespaces.Count == 0)
        {
            return rawDocs;
        }

        static string SanitizeNs(string ns) => Regex.Replace(ns, @"[^A-Za-z0-9_]", "_");

        // Index all Resource / CommandList / CustomShader / Key sections declared inside each namespace.
        var definedInNs = new HashSet<(string NsLower, string KindLower, string LocalLower)>();
        var prefixes = new[] { "Resource", "CommandList", "CustomShader", "Key" };

        for (var i = 0; i < rawDocs.Count; i++)
        {
            var docNs = docNamespaces[i];
            if (string.IsNullOrEmpty(docNs)) continue;
            var nsLower = docNs.ToLowerInvariant();

            foreach (var (secName, _) in ParseSections(rawDocs[i].Text))
            {
                if (secName.Contains('\\')) continue;
                foreach (var pfx in prefixes)
                {
                    if (secName.StartsWith(pfx, StringComparison.OrdinalIgnoreCase) && secName.Length > pfx.Length)
                    {
                        var local = secName[pfx.Length..];
                        definedInNs.Add((nsLower, pfx.ToLowerInvariant(), local.ToLowerInvariant()));
                        break;
                    }
                }
            }
        }

        var result = new List<(string IniPath, string BaseDir, string Text)>(rawDocs.Count);
        for (var i = 0; i < rawDocs.Count; i++)
        {
            var (iniPath, baseDir, rawText) = rawDocs[i];
            var docNs = docNamespaces[i];
            var docNsLower = docNs?.ToLowerInvariant();
            var safeDocNs = docNs is not null ? SanitizeNs(docNs) : null;

            var lines = rawText.Split(["\r\n", "\n"], StringSplitOptions.None);
            var sb = new StringBuilder(rawText.Length + 256);
            var sectionLocals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var li = 0; li < lines.Length; li++)
            {
                var rawLine = lines[li];
                var semiIdx = rawLine.IndexOf(';');
                var codePart = semiIdx >= 0 ? rawLine[..semiIdx] : rawLine;
                var commentPart = semiIdx >= 0 ? rawLine[semiIdx..] : string.Empty;
                var trimmedCode = codePart.Trim();

                if (string.IsNullOrEmpty(trimmedCode))
                {
                    sb.AppendLine(rawLine);
                    continue;
                }

                if (Regex.IsMatch(trimmedCode, @"^namespace\s*=", RegexOptions.IgnoreCase))
                {
                    continue;
                }

                var secM = Regex.Match(trimmedCode, @"^\[\s*([^\]\r\n]+?)\s*\]$");
                if (secM.Success)
                {
                    sectionLocals.Clear();
                    for (var scan = li + 1; scan < lines.Length; scan++)
                    {
                        var scanCode = lines[scan].Split(';')[0].Trim();
                        if (scanCode.StartsWith('[')) break;
                        var locM = Regex.Match(scanCode, @"^local\s+\$([A-Za-z_][A-Za-z0-9_]*)\b", RegexOptions.IgnoreCase);
                        if (locM.Success)
                        {
                            sectionLocals.Add(locM.Groups[1].Value);
                        }
                    }

                    var secName = secM.Groups[1].Value.Trim();
                    if (safeDocNs is not null && !secName.Contains('\\'))
                    {
                        foreach (var pfx in prefixes)
                        {
                            if (secName.StartsWith(pfx, StringComparison.OrdinalIgnoreCase) && secName.Length > pfx.Length)
                            {
                                secName = $"{pfx}_ns_{safeDocNs}_{secName[pfx.Length..]}";
                                break;
                            }
                        }
                    }
                    sb.Append('[').Append(secName).Append(']').AppendLine(commentPart);
                    continue;
                }

                // Never rewrite RHS file paths (`filename =`, `cs =`, `vs =`, `ps =`, `gs =`, `hs =`, `ds =`).
                if (Regex.IsMatch(trimmedCode, @"^(?:filename|cs|vs|ps|gs|hs|ds)\s*=", RegexOptions.IgnoreCase))
                {
                    sb.AppendLine(rawLine);
                    continue;
                }

                // 1. Cross-namespace qualified section/resource identifiers: Resource\Ns\Name, CommandList\Ns\Name, CustomShader\Ns\Name.
                var rewritten = Regex.Replace(
                    codePart,
                    @"\b(Resource|CommandList|CustomShader)\\([A-Za-z0-9_.\-]+)\\([A-Za-z0-9_.\-]+)",
                    m =>
                    {
                        var kind = m.Groups[1].Value;
                        var targetNs = m.Groups[2].Value;
                        var local = m.Groups[3].Value;
                        return declaredNamespaces.Contains(targetNs)
                            ? $"{kind}_ns_{SanitizeNs(targetNs)}_{local}"
                            : m.Value;
                    },
                    RegexOptions.IgnoreCase);

                // 2. Qualified `$\Ns\var` and unqualified namespace-local `$var` (excluding section `local $var`) in one single pass.
                rewritten = Regex.Replace(
                    rewritten,
                    @"\$\\([A-Za-z0-9_.\-]+)\\([A-Za-z_][A-Za-z0-9_]*)\b|\$(?!\\)([A-Za-z_][A-Za-z0-9_]*)\b",
                    m =>
                    {
                        if (m.Groups[1].Success)
                        {
                            var targetNs = m.Groups[1].Value;
                            var varName = m.Groups[2].Value.ToLowerInvariant();
                            return declaredNamespaces.Contains(targetNs)
                                ? $"$ns_{SanitizeNs(targetNs).ToLowerInvariant()}_{varName}"
                                : m.Value;
                        }

                        var localVar = m.Groups[3].Value;
                        if (safeDocNs is not null && !sectionLocals.Contains(localVar))
                        {
                            return $"$ns_{safeDocNs.ToLowerInvariant()}_{localVar.ToLowerInvariant()}";
                        }
                        return m.Value;
                    });

                // 3. Unqualified namespace-local ResourceFoo / CommandListBar / CustomShaderBaz references.
                if (safeDocNs is not null && docNsLower is not null)
                {
                    rewritten = Regex.Replace(
                        rewritten,
                        @"(?<![\\A-Za-z0-9_.])(Resource|CommandList|CustomShader)(?!_ns_)(?!\\)([A-Za-z0-9_.\-]+)(?!\\)",
                        m =>
                        {
                            var kind = m.Groups[1].Value;
                            var local = m.Groups[2].Value;
                            return definedInNs.Contains((docNsLower, kind.ToLowerInvariant(), local.ToLowerInvariant()))
                                ? $"{kind}_ns_{safeDocNs}_{local}"
                                : m.Value;
                        },
                        RegexOptions.IgnoreCase);
                }

                sb.Append(rewritten).AppendLine(commentPart);
            }

            result.Add((iniPath, baseDir, sb.ToString()));
        }

        return result;
    }

    private static List<string> ExtractTopLevelFlagAssignments(string body)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var depth = 0;
        foreach (var raw in body.Split(['\r', '\n']))
        {
            var trimmed = raw.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';')) continue;
            if (Regex.IsMatch(trimmed, @"^if\b", RegexOptions.IgnoreCase)) { depth++; continue; }
            if (Regex.IsMatch(trimmed, @"^endif\b", RegexOptions.IgnoreCase)) { if (depth > 0) depth--; continue; }
            if (depth > 0) continue;

            var m = TopLevelFlagSetRegex.Match(trimmed);
            if (m.Success && seen.Add(m.Groups[1].Value))
            {
                result.Add($"{m.Groups[1].Value} = {m.Groups[2].Value}");
            }
        }
        return result;
    }

    private static bool ContainsTextureBinding(string body) =>
        Regex.IsMatch(body, @"^[ \t]*(?:this|ps-t\d+|Resource\\ZZMI\\)[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase);

    private static string ExtractMeshStem(string sectionName)
    {
        var s = Regex.Replace(sectionName, @"^TextureOverride(?:_VB_|_IB_|_LOD\d+\.)?", string.Empty, RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"(?:Blend|Texcoord|Position|VertexLimitRaise|Draw|A|B|C|D|_[0-9]+_[0-9]+)$", string.Empty, RegexOptions.IgnoreCase);
        return s.Trim('_', '.').ToLowerInvariant();
    }

    private static string? CleanRef(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.StartsWith("ref ", StringComparison.OrdinalIgnoreCase)) s = s[4..].Trim();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
        }
        return sb.ToString();
    }

    private static string GetPosixParent(string posixPath)
    {
        var idx = posixPath.LastIndexOf('/');
        return idx < 0 ? string.Empty : posixPath[..idx];
    }

    private static List<(string Name, string Body)> ParseSections(string iniText)
    {
        var list = new List<(string, string)>();
        foreach (Match m in SectionRegex.Matches(iniText))
        {
            list.Add((m.Groups[1].Value.Trim(), m.Groups[2].Value));
        }
        return list;
    }

    private static Dictionary<string, string> ParseAssignments(string body)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in AssignmentRegex.Matches(body))
        {
            map[m.Groups[1].Value.Trim()] = m.Groups[2].Value.Trim();
        }
        return map;
    }

    private sealed class ModSourceVfs : IDisposable
    {
        private readonly Dictionary<string, byte[]> _memoryEntries = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _diskEntries = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> _entrySizes = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _allKeys = [];

        public static ModSourceVfs Open(string sourcePath, bool iniOnly)
        {
            var vfs = new ModSourceVfs();
            var full = Path.GetFullPath(sourcePath);

            if (Directory.Exists(full))
            {
                foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories)
                             .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    var rel = Path.GetRelativePath(full, file).Replace('\\', '/');
                    vfs._allKeys.Add(rel);
                    vfs._diskEntries[rel] = file;
                    try { vfs._entrySizes[rel] = new FileInfo(file).Length; } catch { }
                }
                return vfs;
            }

            if (!File.Exists(full))
            {
                throw new InvalidOperationException($"找不到源 Mod 文件或目录：{sourcePath}");
            }

            var ext = Path.GetExtension(full).ToLowerInvariant();
            if (ext == ".zip")
            {
                using var zip = ZipFile.OpenRead(full);
                foreach (var entry in zip.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name) || entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;
                    var key = entry.FullName.Replace('\\', '/').TrimStart('/');
                    vfs._allKeys.Add(key);
                    vfs._entrySizes[key] = entry.Length;
                    var isIni = key.EndsWith(".ini", StringComparison.OrdinalIgnoreCase);
                    var isSmallHlsl = key.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase)
                        && entry.Length <= 512L * 1024;
                    var isSmallBlendBuf = key.EndsWith(".buf", StringComparison.OrdinalIgnoreCase)
                        && Path.GetFileName(key).Contains("blend", StringComparison.OrdinalIgnoreCase)
                        && entry.Length <= 4L * 1024 * 1024;
                    if (iniOnly && !isIni && !isSmallHlsl && !isSmallBlendBuf) continue;
                    using var s = entry.Open();
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    vfs._memoryEntries[key] = ms.ToArray();
                }
                return vfs;
            }

            if (ext is ".7z" or ".rar")
            {
                using var archive = ArchiveFactory.OpenArchive(full);
                foreach (var entry in archive.Entries)
                {
                    if (entry.IsDirectory || string.IsNullOrWhiteSpace(entry.Key)) continue;
                    var key = entry.Key.Replace('\\', '/').TrimStart('/');
                    vfs._allKeys.Add(key);
                    vfs._entrySizes[key] = entry.Size;
                    var isIni = key.EndsWith(".ini", StringComparison.OrdinalIgnoreCase);
                    var isSmallHlsl = key.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase)
                        && entry.Size <= 512L * 1024;
                    var isSmallBlendBuf = key.EndsWith(".buf", StringComparison.OrdinalIgnoreCase)
                        && Path.GetFileName(key).Contains("blend", StringComparison.OrdinalIgnoreCase)
                        && entry.Size <= 4L * 1024 * 1024;
                    if (iniOnly && !isIni && !isSmallHlsl && !isSmallBlendBuf) continue;
                    using var s = entry.OpenEntryStream();
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    vfs._memoryEntries[key] = ms.ToArray();
                }
                return vfs;
            }

            throw new InvalidOperationException($"不支持的源 Mod 格式：{ext}（支持 .zip / .7z / .rar 或已解压目录）。");
        }

        public List<string> ListActiveIniPaths()
        {
            return _allKeys
                .Where(k =>
                    k.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)
                    && !k.Contains("__MACOSX/", StringComparison.OrdinalIgnoreCase)
                    && !Path.GetFileName(k).Equals("d3dx.ini", StringComparison.OrdinalIgnoreCase)
                    && !Path.GetFileName(k).Equals("d3dx_user.ini", StringComparison.OrdinalIgnoreCase)
                    && !Path.GetFileName(k).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
                    && !k.Split('/').Any(seg => seg.StartsWith("disabled", StringComparison.OrdinalIgnoreCase)))
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public bool HasBytes(string key) =>
            _memoryEntries.ContainsKey(key) || _diskEntries.ContainsKey(key);

        public long GetEntryLength(string key)
        {
            if (_entrySizes.TryGetValue(key, out var sz)) return sz;
            if (_memoryEntries.TryGetValue(key, out var bytes)) return bytes.LongLength;
            if (_diskEntries.TryGetValue(key, out var path) && File.Exists(path)) return new FileInfo(path).Length;
            return 0;
        }

        public byte[] ReadBytes(string key)
        {
            if (_memoryEntries.TryGetValue(key, out var bytes)) return bytes;
            if (_diskEntries.TryGetValue(key, out var path)) return File.ReadAllBytes(path);
            throw new FileNotFoundException($"压缩包内缺少文件：{key}");
        }

        public string? ResolvePath(string baseDirPosix, string rawRef)
        {
            var clean = rawRef.Trim().Trim('"').Replace('\\', '/');
            while (clean.StartsWith("./", StringComparison.Ordinal)) clean = clean[2..];

            var combined = string.IsNullOrEmpty(baseDirPosix) ? clean : $"{baseDirPosix}/{clean}";
            // Normalize `..` segments cleanly.
            var parts = new Stack<string>();
            foreach (var seg in combined.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (seg == ".") continue;
                if (seg == ".." && parts.Count > 0) parts.Pop();
                else parts.Push(seg);
            }
            var normalized = string.Join('/', parts.Reverse());

            var exact = _allKeys.FirstOrDefault(k => k.Equals(normalized, StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact;
            var byClean = _allKeys.FirstOrDefault(k => k.Equals(clean, StringComparison.OrdinalIgnoreCase));
            if (byClean is not null) return byClean;

            // Tolerate common XXMI generator typo where INI names `*MaterialMap.dds` while archive stores `*LightMap.dds` (or vice versa).
            if (normalized.Contains("MaterialMap.", StringComparison.OrdinalIgnoreCase))
            {
                var swapped = Regex.Replace(normalized, @"MaterialMap\.", "LightMap.", RegexOptions.IgnoreCase);
                var hit = _allKeys.FirstOrDefault(k => k.Equals(swapped, StringComparison.OrdinalIgnoreCase));
                if (hit is not null) return hit;
            }
            else if (normalized.Contains("LightMap.", StringComparison.OrdinalIgnoreCase))
            {
                var swapped = Regex.Replace(normalized, @"LightMap\.", "MaterialMap.", RegexOptions.IgnoreCase);
                var hit = _allKeys.FirstOrDefault(k => k.Equals(swapped, StringComparison.OrdinalIgnoreCase));
                if (hit is not null) return hit;
            }

            return null;
        }

        public string? FindPreviewImageEntry()
        {
            return _allKeys.FirstOrDefault(k =>
            {
                var fn = Path.GetFileName(k).ToLowerInvariant();
                return fn is "preview.jpg" or "preview.png" or "preview.jpeg" or "cover.jpg" or "cover.png";
            });
        }

        public void Dispose()
        {
            _memoryEntries.Clear();
            _diskEntries.Clear();
        }
    }
}
