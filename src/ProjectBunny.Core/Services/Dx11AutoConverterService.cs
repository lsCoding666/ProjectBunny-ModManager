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
        @"^([ \t]*)Resource\\ZZMI\\(Diffuse|NormalMap|LightMap|MaterialMap)[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)(.*)$",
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

            // Self-validate with ModDiagnosticService in an isolated stub game dir before zipping.
            var diag = RunOfflineDiagnostics(tempWork, pkgRoot, generatedIni.ModId, profile.DisplayName);
            if (diag.ErrorCount > 0)
            {
                var errText = string.Join("；", diag.Findings.Where(f => f.Severity == "error").Select(f => f.Message));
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
        if (analysis.SelectedProfile is null || analysis.SelectedSkin is null || analysis.MatchedDraws.Count == 0)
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
            }
            list.Add(new LearnedPartDx11Mapping(part.Dx12IbHash, [draw.Dx11Hash], vbHashes));
        }

        foreach (var (pt, part) in analysis.MatchedPureTextures)
        {
            // Only learn IB-level hashes (skip-only or Face IB overrides), never individual .dds texture `this =` hashes.
            if (pt.IsSkipOnly || !Regex.IsMatch(pt.Body, @"^[ \t]*this[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                list.Add(new LearnedPartDx11Mapping(part.Dx12IbHash, [pt.Dx11Hash]));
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
        string? TexcoordDx11Hash = null);

    private sealed record IbDrawInfo(
        string SourceIni,
        string SectionName,
        string Body,
        string Dx11Hash,
        int FirstIndex,
        int? IndexCount,
        string? IndexResource,
        string? InlineVb1Texcoord);

    private sealed record PureTexOverrideInfo(
        string SourceIni,
        string SectionName,
        string Body,
        string Dx11Hash,
        bool IsSkipOnly = false);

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

    private sealed record InternalAnalysis(
        AutoConvertPreflightReport Report,
        List<ParsedIniDoc> Inis,
        CharacterProfile? SelectedProfile,
        CharacterSkinProfile? SelectedSkin,
        List<(IbDrawInfo Draw, CharacterPartProfile Part, PartDrawRange Range, VbGroupInfo? VbGroup)> MatchedDraws,
        List<(PureTexOverrideInfo Override, CharacterPartProfile Part)> MatchedPureTextures,
        List<string> ActiveFlagsToInject,
        Dictionary<string, ShapeKeyPipeline> ShapeKeyPipelines,
        HashSet<string> StrippedSectionNames);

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
        var shapeShaderSections = new Dictionary<string, (string IniPath, string BaseDir, string Name, string Body, bool IsAnim)>(StringComparer.OrdinalIgnoreCase);

        var vbGroups = new List<VbGroupInfo>();
        var texcoordByHash = new Dictionary<string, (string Ini, string Res, string Body)>(StringComparer.OrdinalIgnoreCase);
        var texcoordByStem = new Dictionary<string, (string Ini, string Res, string Body, string Hash)>(StringComparer.OrdinalIgnoreCase);
        var ibDraws = new List<IbDrawInfo>();
        var pureTexOverrides = new List<PureTexOverrideInfo>();
        var skipOnlyOverrides = new List<PureTexOverrideInfo>();
        var resourcesByKey = new Dictionary<(string Ini, string Name), Dictionary<string, string>>();
        var allActiveFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var iniPath in iniPaths)
        {
            var rawBytes = vfs.ReadBytes(iniPath);
            var text = D3dxIniParser.DecodeUtf8(rawBytes);
            if (D3dxIniParser.HasDx12Marker(text))
            {
                anyDx12 = true;
            }

            var baseDir = GetPosixParent(iniPath);
            var sections = ParseSections(text);
            docs.Add(new ParsedIniDoc(iniPath, baseDir, text, sections));

            foreach (var (name, body) in sections)
            {
                var kv = ParseAssignments(body);
                if (name.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                {
                    resourcesByKey[(iniPath, name.ToLowerInvariant())] = kv;
                }
                else if (name.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase))
                {
                    if (HlslShaderBindRegex.IsMatch(body))
                    {
                        if (Is2dUiOverlayShader(name, body))
                        {
                            uiOverlayShaders[name] = body;
                        }
                        else if (TryClassifyShapeKeyShader(vfs, baseDir, name, body, out var isAnim))
                        {
                            shapeShaderSections[name] = (iniPath, baseDir, name, body, isAnim);
                        }
                        else
                        {
                            hasCustomHlsl = true;
                            hlslNames.Add(name);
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

                var hasVb02 = !string.IsNullOrEmpty(vb0) || !string.IsNullOrEmpty(vb2);
                var hasOnlyVb1 = !hasVb02 && !string.IsNullOrEmpty(vb1) && string.IsNullOrEmpty(ibRes);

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

                if (hasVb02 && string.IsNullOrEmpty(ibRes))
                {
                    var variants = ExtractVbVariants(body);
                    var vbFlags = ExtractTopLevelFlagAssignments(body);
                    vbGroups.Add(new VbGroupInfo(iniPath, name, body, hash, vb0, vb2, vb1, null, vbFlags, variants));
                    continue;
                }

                if (name.Contains("VertexLimitRaise", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var lodMatch = LodNamedRangeRegex.Match(name);
                int? count = kv.TryGetValue("match_index_count", out var cStr) && int.TryParse(cStr, out var cVal)
                    ? cVal
                    : (lodMatch.Success ? int.Parse(lodMatch.Groups[1].Value) : null);
                int fVal = 0;
                var hasFirst = kv.TryGetValue("match_first_index", out var fStr) && int.TryParse(fStr, out fVal);
                var first = hasFirst ? fVal : (lodMatch.Success ? int.Parse(lodMatch.Groups[2].Value) : 0);

                if (!string.IsNullOrEmpty(ibRes) || count.HasValue || hasFirst)
                {
                    ibDraws.Add(new IbDrawInfo(iniPath, name, body, hash, first, count, ibRes, vb1));
                }
                else if (ContainsTextureBinding(body))
                {
                    pureTexOverrides.Add(new PureTexOverrideInfo(iniPath, name, body, hash));
                }
                else if (Regex.IsMatch(body, @"^[ \t]*handling[ \t]*=[ \t]*skip\b", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                {
                    skipOnlyOverrides.Add(new PureTexOverrideInfo(iniPath, name, body, hash, IsSkipOnly: true));
                }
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

        // Parse recognized DX11 ShapeKey/Anim CustomShader sections into native DX12 compute pipelines.
        var shapeKeyPipelines = BuildShapeKeyPipelines(shapeShaderSections, out var parsedShapeShaderNames);
        var unconsumedShapeShaders = shapeShaderSections.Keys
            .Where(k => !parsedShapeShaderNames.Contains(k))
            .ToList();
        if (unconsumedShapeShaders.Count > 0)
        {
            hasCustomHlsl = true;
            hlslNames.AddRange(unconsumedShapeShaders);
        }
        if (shapeKeyPipelines.Count > 0)
        {
            warnings.Add($"已自动转换 DX11 形态键/循环动画着色器（{string.Join(", ", parsedShapeShaderNames)}）为 DX12 脏标记按需计算管线。");
        }
        if (uiOverlayShaders.Count > 0)
        {
            warnings.Add($"已自动转换 DX11 2D 交互菜单（{string.Join(", ", uiOverlayShaders.Keys)}）为 DX12 原生 Present 叠加菜单。");
        }

        // Strip translated DX11 ShapeKey CustomShaders and any CommandLists referencing missing external DX11 ShaderFixes\help.ini helpers (which would block DX12 Present overlay validation).
        var strippedSections = new HashSet<string>(parsedShapeShaderNames, StringComparer.OrdinalIgnoreCase);
        CollectUnsupportedPresentCommandLists(docs, strippedSections);

        if (hasCustomHlsl)
        {
            blockers.Add($"包含自定义 HLSL 着色器（{string.Join(", ", hlslNames)}），需要人工/AI 适配 DX12 管线。");
        }

        // Fill missing texcoord resources on VB groups via stem match.
        for (var i = 0; i < vbGroups.Count; i++)
        {
            var vg = vbGroups[i];
            var stem = ExtractMeshStem(vg.SectionName);
            if (!string.IsNullOrEmpty(stem) && texcoordByStem.TryGetValue(stem, out var tc) && tc.Ini == vg.SourceIni)
            {
                vbGroups[i] = vg with
                {
                    TexcoordResource = string.IsNullOrEmpty(vg.TexcoordResource) ? tc.Res : vg.TexcoordResource,
                    TexcoordSectionBody = string.IsNullOrEmpty(vg.TexcoordSectionBody) ? tc.Body : vg.TexcoordSectionBody,
                    TexcoordDx11Hash = tc.Hash
                };
            }
        }

        // Score all candidate (Character, Skin) profiles.
        var candidateProfiles = string.IsNullOrWhiteSpace(characterOverride)
            ? _profileService.LoadAllProfiles()
            : (_profileService.GetProfile(characterOverride) is { } single ? [single] : []);

        var hintedCharIds = DetectCharacterHints(sourcePath, docs, ibDraws, candidateProfiles, characterOverride);
        var hintedSkinTokens = ExtractHintTokens(sourcePath, docs);

        CharacterProfile? bestProfile = null;
        CharacterSkinProfile? bestSkin = null;
        List<(IbDrawInfo Draw, CharacterPartProfile Part, PartDrawRange Range, VbGroupInfo? VbGroup)> bestMatches = [];
        List<(PureTexOverrideInfo Override, CharacterPartProfile Part)> bestPureTex = [];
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
                var curPureTex = new List<(PureTexOverrideInfo Override, CharacterPartProfile Part)>();

                foreach (var draw in ibDraws)
                {
                    var match = MatchDrawToSkin(draw, skin, isCharHinted);
                    if (match is null) continue;
                    score += match.Value.Score;
                    var vg = ResolveVbGroup(draw, match.Value.Part, vbGroups, texcoordByHash);
                    curMatches.Add((draw, match.Value.Part, match.Value.Range, vg));
                }

                foreach (var pt in pureTexOverrides)
                {
                    var part = skin.Parts.FirstOrDefault(p =>
                        p.KnownDx11Hashes is not null
                        && p.KnownDx11Hashes.Any(h => h.Equals(pt.Dx11Hash, StringComparison.OrdinalIgnoreCase)));
                    if (part is null && isCharHinted)
                    {
                        var sem = ExtractSemanticPartFromSection(pt.SectionName);
                        if (sem is not null)
                        {
                            part = skin.Parts.FirstOrDefault(p =>
                                p.PartId.Equals(sem.Value.CanonicalPart, StringComparison.OrdinalIgnoreCase));
                        }
                    }
                    if (part is not null)
                    {
                        score += 3;
                        curPureTex.Add((pt, part));
                    }
                }

                if (curMatches.Count > 0)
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

        if (bestProfile is null || bestSkin is null || bestMatches.Count == 0)
        {
            blockers.Add("未命中内置角色皮肤指纹库（可能是尚未收录的新角色或新官方皮肤），需抓帧或使用 AI 移植。");
            return new InternalAnalysis(
                new AutoConvertPreflightReport(AutoConvertReadiness.NeedsManualOrAi, sourcePath, null, 0, ibDraws.Count, pureTexOverrides.Count, hasCustomHlsl, blockers, warnings, []),
                docs, null, null, [], [], [], shapeKeyPipelines, strippedSections);
        }

        var plans = new List<MatchedMeshPlan>();
        foreach (var (draw, part, range, vg) in bestMatches)
        {
            if (part.PreSkin is not null && !string.IsNullOrEmpty(draw.IndexResource) && (vg is null || (vg.Variants.Count == 0 && (string.IsNullOrEmpty(vg.PositionResource) || string.IsNullOrEmpty(vg.BlendResource)))))
            {
                warnings.Add($"部位 {part.PartId} ({draw.SectionName}) 未关联到新的 Position/Blend 顶点流，将按静态/跳过方式处理。");
            }

            var blendStride = part.PreSkin?.BlendStride ?? 32;
            if (vg?.BlendResource is not null
                && resourcesByKey.TryGetValue((vg.SourceIni, vg.BlendResource.ToLowerInvariant()), out var blendKv)
                && blendKv.TryGetValue("stride", out var strideStr)
                && int.TryParse(strideStr, out var parsedStride))
            {
                blendStride = parsedStride;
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

        return new InternalAnalysis(report, docs, bestProfile, bestSkin, bestMatches, bestPureTex, allActiveFlags.ToList(), shapeKeyPipelines, strippedSections);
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
        var allUiOverlayShaders = new List<(string Name, string Body)>();
        var allKeySections = new List<(string Name, string Body)>();
        var mergedConstantsLines = new List<string>();
        var seenGlobals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mergedPresentLines = new List<string>();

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
                    foreach (var rawLine in sBody.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        var trimmed = rawLine.Trim();
                        if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';')) continue;
                        if (ShouldStripPresentLine(trimmed, analysis.StrippedSectionNames, analysis.ShapeKeyPipelines)) continue;
                        mergedPresentLines.Add(trimmed);
                    }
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
                else if (sName.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase) && Is2dUiOverlayShader(sName, sBody))
                {
                    allUiOverlayShaders.Add((sName, sBody));
                }
                else if (sName.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase) && !HlslShaderBindRegex.IsMatch(sBody))
                {
                    allBlendCustomShaders.Add((doc.RelativePosixPath, sName, sBody));
                }
                else if (sName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                {
                    allResources[sName] = (doc.RelativePosixPath, doc.BaseDirPosix, sName, ParseAssignments(sBody));
                }
            }
        }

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

        // Emit Face ShaderOverrides if needed by pure texture overrides.
        if (analysis.MatchedPureTextures.Count > 0 && skin.ShaderFilters is { Count: > 0 })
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

        // Deduplicated PreSkin emission keyed by Part.PreSkin.T0PositionHash (supports single & multi-variant VB switching!).
        var emittedPreSkins = new Dictionary<string, (string SkinnedOutRes, string? TexcoordBlock, string? BlendBlock)>(StringComparer.OrdinalIgnoreCase);
        var neededShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var referencedTextureResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var needsOriginalT7 = false;

        foreach (var (draw, part, range, vg) in analysis.MatchedDraws)
        {
            if (part.PreSkin is null || vg is null)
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
            var resolvedVariants = new List<(VbVariantPair Pair, string PosOutName, string BlendOutName, int PosStride, int BlendStride, int VertexCount, int GroupsX, string ShaderFile, List<string> PreSkinMorphRunLines)>();
            var maxVertexCount = 0;
            var sharedPosStride = 40;

            for (var vi = 0; vi < variants.Count; vi++)
            {
                var vpair = variants[vi];
                var hasShapePipe = analysis.ShapeKeyPipelines.TryGetValue(vpair.PositionResource, out var shapePipe);
                var actualPosKey = hasShapePipe ? shapePipe!.BasePosResource : vpair.PositionResource;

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

                if (hasShapePipe && shapePipe!.Steps.Count > 0)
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
                resolvedVariants.Add((vpair, skinInputPosName, blendOutName, posStride, blendStride, vCount, gX, sFile, morphRunLines));
            }

            if (resolvedVariants.Count == 0) continue;

            // Emit Texcoord resource(s) (supporting both single vb1 and conditional multi-variant vb1 like Belle).
            string? texcoordEmitBlock = null;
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
                                var tcStride = tcInfo.Kv.TryGetValue("stride", out var tsStr) && int.TryParse(tsStr, out var ts) ? ts : 20;
                                var tcRel = CopyAsset(tcVfs, "PortMeshes", meshesDir);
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
                        var tcStride = tcInfo.Kv.TryGetValue("stride", out var tsStr) && int.TryParse(tsStr, out var ts) ? ts : 20;
                        var tcRel = CopyAsset(tcVfs, "PortMeshes", meshesDir);
                        var texcoordOutName = $"Resource_{part.PartId}_Texcoord";
                        sb.AppendLine($"[{texcoordOutName}]");
                        sb.AppendLine("type = Buffer");
                        sb.AppendLine($"stride = {tcStride}");
                        sb.AppendLine($"filename = {tcRel}");
                        sb.AppendLine();
                        texcoordEmitBlock = $"vb1 = {texcoordOutName}";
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
            // Keep transient command_list pooling for meshes <= 4 MB (RecordedStreamBuffers::MaximumBytes);
            // mega-meshes (>4 MB, e.g. 295k vertices = 11.8 MB) use a single persistent UAV to avoid overflowing the 192 MB multi-allocator pool into kernel CreateCommittedResource stalls!
            if ((long)maxVertexCount * sharedPosStride <= 4L * 1024 * 1024)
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
            string blendEmitBlock;
            if (resolvedVariants.Count == 1)
            {
                foreach (var ml in resolvedVariants[0].PreSkinMorphRunLines)
                {
                    sb.AppendLine(ml);
                }
                sb.AppendLine($"run = CustomShader_{part.PartId}_Skin");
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

            emittedPreSkins[preSkinKey] = (skinnedOutName, texcoordEmitBlock, blendEmitBlock);
        }

        // Emit Draw sections for each matched IB draw (supporting both single IB and conditional multi-IB!).
        var drawIdx = 0;
        var customShaderBodiesByName = allBlendCustomShaders.ToDictionary(x => x.Name, x => x.Body, StringComparer.OrdinalIgnoreCase);

        foreach (var (draw, part, range, vg) in analysis.MatchedDraws)
        {
            drawIdx++;
            var ibRenameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var distinctIbResources = Regex.Matches(draw.Body, @"^[ \t]*ib[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                .Select(m => m.Groups[1].Value.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (distinctIbResources.Count == 0 && !string.IsNullOrEmpty(draw.IndexResource))
            {
                distinctIbResources.Add(draw.IndexResource);
            }

            Dictionary<(int Count, int Start, int Base), (int Count, int Start, int Base)>? drawRemap = null;
            var sectionDraws = CollectDrawCalls(draw.Body, customShaderBodiesByName);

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

            var hasT7InDraw = Regex.IsMatch(draw.Body, @"^[ \t]*ps-t7[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            if (hasT7InDraw) needsOriginalT7 = true;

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

            if (part.PreSkin is not null && emittedPreSkins.TryGetValue(part.PreSkin.T0PositionHash.ToLowerInvariant(), out var psOut))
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

            if (ibRenameMap.Count == 1 && !Regex.IsMatch(draw.Body, @"^[ \t]*ib[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                sb.AppendLine($"ib = {ibRenameMap.Values.First()}");
            }

            var knownResNames = new HashSet<string>(allResources.Values.Select(r => r.OrigName), StringComparer.OrdinalIgnoreCase);
            var translatedBody = TranslateDrawBody(draw.Body, part.TextureSlotMap, drawRemap, referencedTextureResources, ibRenameMap, knownResNames, is3dDrawSection: true);
            translatedBody = SanitizeUnbalancedControlFlow(translatedBody);
            if (!string.IsNullOrWhiteSpace(translatedBody))
            {
                sb.AppendLine(translatedBody);
            }
            // If DX11 relied on an outer [TextureOverride*IB] `drawindexed = auto` wrapper (no drawindexed or drawing CustomShader in this section),
            // emit `drawindexed = auto` so `handling = skip` draws the replacement IB instead of making the mesh invisible!
            var hasExplicitDraw = Regex.IsMatch(translatedBody, @"^[ \t]*(?:drawindexed|draw)\s*=", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                || Regex.IsMatch(translatedBody, @"^[ \t]*run\s*=\s*CustomShader", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            if (!hasExplicitDraw && distinctIbResources.Count > 0)
            {
                sb.AppendLine("drawindexed = auto");
            }
            sb.AppendLine();
        }

        // Emit matched pure texture overrides (e.g., Face / EyeBrows makeup) and standalone skip-only overrides (e.g., FaceShadow / conditional Tail toggle).
        var knownPureResNames = new HashSet<string>(allResources.Values.Select(r => r.OrigName), StringComparer.OrdinalIgnoreCase);
        var ptIdx = 0;
        foreach (var (pt, part) in analysis.MatchedPureTextures)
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

            sb.AppendLine($"[TextureOverride_{part.PartId}_{ptIdx}]");
            sb.AppendLine($"hash = {part.Dx12IbHash}");
            var translated = TranslatePureTextureBody(pt.Body, part.TextureSlotMap, referencedTextureResources, knownPureResNames);
            if (skin.ShaderFilters is { Count: > 0 })
            {
                sb.AppendLine("if ps == 3");
                foreach (var line in translated.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    sb.AppendLine("    " + line);
                }
                sb.AppendLine("endif");
            }
            else
            {
                sb.AppendLine(translated);
            }
            sb.AppendLine();
        }

        // Emit preserved CommandLists, 2D UI Overlay CustomShaderElements, and non-HLSL blend CustomShaders.
        foreach (var (_, cmdName, cmdBody) in allCommandLists)
        {
            if (cmdName.Contains("ZZMI", StringComparison.OrdinalIgnoreCase)) continue;
            var rewritten = TranslateDrawBody(cmdBody, null, null, referencedTextureResources, is3dDrawSection: false);
            sb.AppendLine($"[{cmdName}]");
            sb.AppendLine(rewritten);
            sb.AppendLine();
        }

        foreach (var (uiName, uiBody) in allUiOverlayShaders)
        {
            neededShaders.Add("generic_draw_2d_dx12.hlsl");
            sb.AppendLine($"[{uiName}]");
            sb.AppendLine("vs = shaders\\generic_draw_2d_dx12.hlsl");
            sb.AppendLine("ps = shaders\\generic_draw_2d_dx12.hlsl");
            foreach (var rawLine in uiBody.Split(['\r', '\n']))
            {
                var t = rawLine.Trim();
                if (string.IsNullOrEmpty(t) || t.StartsWith(';')) continue;
                if (Regex.IsMatch(t, @"^(?:vs|ps|cs|hs|ds|gs)\s*=", RegexOptions.IgnoreCase)) continue;
                if (Regex.IsMatch(t, @"^run\s*=\s*BuiltInCommandList", RegexOptions.IgnoreCase)) continue;
                sb.AppendLine(t);
            }
            sb.AppendLine();
        }

        foreach (var (_, csName, csBody) in allBlendCustomShaders)
        {
            var rewritten = TranslateDrawBody(csBody, null, null, referencedTextureResources, is3dDrawSection: true);
            sb.AppendLine($"[{csName}]");
            sb.AppendLine(rewritten);
            sb.AppendLine();
        }

        if (needsOriginalT7)
        {
            sb.AppendLine("[Resource_OriginalT7]");
            sb.AppendLine();
        }

        // Emit all referenced texture / auxiliary resources and copy their files into PortTextures\.
        // Also collect any resources referenced inside preserved CommandLists or Key/Present blocks.
        var emittedResourceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var resName in referencedTextureResources.OrderBy(r => r, StringComparer.OrdinalIgnoreCase))
        {
            if (!emittedResourceNames.Add(resName)) continue;
            if (!allResources.TryGetValue(resName, out var rInfo)) continue;
            if (!rInfo.Kv.TryGetValue("filename", out var rawFile))
            {
                // Empty/scratch resource declaration (keep intact).
                sb.AppendLine($"[{rInfo.OrigName}]");
                foreach (var (k, v) in rInfo.Kv) sb.AppendLine($"{k} = {v}");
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
        cleaned = Regex.Replace(cleaned, @"(?:IB|Draw|Blend|Position|Texcoord|VertexLimitRaise)$", string.Empty, RegexOptions.IgnoreCase);

        var subpartIdx = 0;
        var subM = Regex.Match(cleaned, @"([A-D])$");
        if (subM.Success && cleaned.Length >= 4)
        {
            var before = cleaned[..^1];
            // Only treat trailing A-D as subpart letter if preceded by a known part word.
            if (Regex.IsMatch(before, @"(?:Body|Hair|Head|Face|Legs?|Wings?|Tail|Cloak|Cape|Horns?|Weapon|Jacket|Coat|Dress|Skirt|EyeBrows?|Hat|Shoes?)\d*$", RegexOptions.IgnoreCase))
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
            (@"(?:Weapon|Sword|Staff|Gun|Wheel)\d*$", "Weapon"),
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

    private static (CharacterPartProfile Part, PartDrawRange Range, int Score)? MatchDrawToSkin(
        IbDrawInfo draw,
        CharacterSkinProfile skin,
        bool isCharacterHinted = false)
    {
        (CharacterPartProfile Part, PartDrawRange Range, int Score)? best = null;
        var semantic = isCharacterHinted ? ExtractSemanticPartFromSection(draw.SectionName) : null;

        foreach (var part in skin.Parts)
        {
            var hashHit = part.KnownDx11Hashes is not null
                && part.KnownDx11Hashes.Any(h => h.Equals(draw.Dx11Hash, StringComparison.OrdinalIgnoreCase));

            var semanticPartHit = semantic is not null
                && !draw.IndexCount.HasValue
                && part.PartId.Equals(semantic.Value.CanonicalPart, StringComparison.OrdinalIgnoreCase);

            for (var rIdx = 0; rIdx < part.Ranges.Count; rIdx++)
            {
                var rng = part.Ranges[rIdx];
                var rangeHit = draw.IndexCount.HasValue
                    && rng.FirstIndex == draw.FirstIndex
                    && rng.IndexCount == draw.IndexCount.Value;
                var firstOnlyHit = !draw.IndexCount.HasValue && hashHit && rng.FirstIndex == draw.FirstIndex;
                var semanticRangeHit = semanticPartHit
                    && (rng.FirstIndex == draw.FirstIndex || (draw.FirstIndex == 0 && rIdx == semantic!.Value.SubpartIndex));

                var score = (hashHit ? 10 : 0) + (rangeHit ? 6 : 0) + (firstOnlyHit ? 3 : 0) + (semanticRangeHit ? 4 : 0);
                if (score <= 0) continue;
                // Require exact range match, explicit known DX11 hash match, or character-hinted semantic part match (for freshly captured DX12-only profiles).
                if (!hashHit && !rangeHit && !semanticRangeHit) continue;
                if (hashHit && draw.IndexCount.HasValue && !rangeHit && part.Ranges.Any(r => r.FirstIndex == draw.FirstIndex && r.IndexCount == draw.IndexCount.Value))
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
        // 1. Exact profile KnownDx11VbHashes match (works for obfuscated mods like BelleCOS.ini).
        if (part.KnownDx11VbHashes is { Count: > 0 })
        {
            var knownSet = part.KnownDx11VbHashes.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var byHash = vbGroups.FirstOrDefault(v => v.SourceIni == draw.SourceIni && knownSet.Contains(v.Dx11Hash))
                ?? vbGroups.FirstOrDefault(v => knownSet.Contains(v.Dx11Hash));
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
        Dictionary<string, string> customShaders)
    {
        var draws = new List<(int, int, int)>();
        foreach (Match m in DrawIndexedRegex.Matches(body))
        {
            draws.Add((int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value)));
        }

        foreach (Match rm in Regex.Matches(body, @"^[ \t]*run[ \t]*=[ \t]*(CustomShader[^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        {
            if (customShaders.TryGetValue(rm.Groups[1].Value.Trim(), out var csBody))
            {
                foreach (Match dm in DrawIndexedRegex.Matches(csBody))
                {
                    draws.Add((int.Parse(dm.Groups[1].Value), int.Parse(dm.Groups[2].Value), int.Parse(dm.Groups[3].Value)));
                }
            }
        }
        return draws;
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
        bool is3dDrawSection = true)
    {
        var sb = new StringBuilder();
        foreach (var rawLine in body.Split(['\r', '\n']))
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';')) continue;

            // Rewrite `ib = Resource...` in-place when ibRenameMap is supplied (handles single & multi-IB sections!).
            var ibMatch = Regex.Match(rawLine, @"^([ \t]*)ib[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)", RegexOptions.IgnoreCase);
            if (ibMatch.Success)
            {
                var srcIb = ibMatch.Groups[2].Value.Trim();
                if (ibRenameMap is not null && ibRenameMap.TryGetValue(srcIb, out var dstIb))
                {
                    sb.AppendLine($"{ibMatch.Groups[1].Value}ib = {dstIb}");
                }
                continue;
            }

            // Drop DX11 header/routing directives and uninstalled DX11 RabbitFX calls.
            if (Regex.IsMatch(trimmed, @"^(?:hash|match_first_index|match_index_count|match_priority|handling|vb0|vb1|vb2|checktextureoverride)\s*=", RegexOptions.IgnoreCase))
            {
                continue;
            }
            if (Regex.IsMatch(trimmed, @"^(?:run\s*=\s*(?:CommandList\\ZZMI\\SetTextures|CommandList\\RabbitFX\\|CommandListSkinTexture\b|BuiltInCommandList)|Resource\\RabbitFX\\|\$\\RabbitFX\\)", RegexOptions.IgnoreCase))
            {
                continue;
            }

            // Translate Resource\ZZMI\Diffuse|NormalMap|LightMap|MaterialMap = ref X -> ps-t3/4/5/6 = X (skipping Outline Pass ps == 2!).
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
                if (is3dDrawSection)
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

            // Remap drawindexed if packed.
            var dm = DrawIndexedRegex.Match(rawLine);
            if (dm.Success && drawRemap is not null)
            {
                var key = (int.Parse(dm.Groups[1].Value), int.Parse(dm.Groups[2].Value), int.Parse(dm.Groups[3].Value));
                if (drawRemap.TryGetValue(key, out var mapped))
                {
                    var indent = rawLine[..rawLine.IndexOf("drawindexed", StringComparison.OrdinalIgnoreCase)];
                    sb.AppendLine($"{indent}drawindexed = {mapped.Count}, {mapped.Start}, {mapped.Base}");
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

    private static string TranslatePureTextureBody(
        string body,
        Dictionary<string, string>? slotMap,
        HashSet<string> referencedResources,
        HashSet<string>? knownResourceNames = null)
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
                var slot = ResolveTextureSlot("Diffuse", slotMap);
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

    private static Dictionary<string, ShapeKeyPipeline> BuildShapeKeyPipelines(
        Dictionary<string, (string IniPath, string BaseDir, string Name, string Body, bool IsAnim)> shapeShaders,
        out HashSet<string> consumedShaders)
    {
        var pipelines = new Dictionary<string, ShapeKeyPipeline>(StringComparer.OrdinalIgnoreCase);
        consumedShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (shapeShaders.Count == 0) return pipelines;

        foreach (var (_, _, name, body, _) in shapeShaders.Values.Where(s => !s.IsAnim))
        {
            string? targetPos = null;
            string? basePos = null;
            string? curParam = null;
            string? curShape = null;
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

                var xM = Regex.Match(line, @"^x\d+\s*=\s*(.+)$", RegexOptions.IgnoreCase);
                if (xM.Success)
                {
                    curParam = xM.Groups[1].Value.Trim();
                    continue;
                }

                var t50M = Regex.Match(line, @"^cs-t50\s*=\s*(?:copy\s+|ref\s+)?(Resource[^\s;]+)", RegexOptions.IgnoreCase);
                if (t50M.Success)
                {
                    basePos ??= t50M.Groups[1].Value.Trim();
                    continue;
                }

                var t51M = Regex.Match(line, @"^cs-t51\s*=\s*(?:copy\s+|ref\s+)?(Resource[^\s;]+)", RegexOptions.IgnoreCase);
                if (t51M.Success)
                {
                    curShape = t51M.Groups[1].Value.Trim();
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
                    if (!string.IsNullOrWhiteSpace(curParam) && !string.IsNullOrWhiteSpace(curShape))
                    {
                        var cond = condStack.Count > 0 ? string.Join(" && ", condStack.Reverse()) : null;
                        steps.Add(new ShapeKeyStep(false, curParam, curShape, cond, []));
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
            }
        }

        return pipelines;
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
                    foreach (Match m in Regex.Matches(sBody, @"^[ \t]*(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^\s;]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    {
                        var target = m.Groups[1].Value.Trim();
                        if (strippedOut.Contains(target))
                        {
                            strippedOut.Add(sName);
                            changed = true;
                            break;
                        }
                    }
                }
            }
        }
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

        string? BuildEffectiveCond()
        {
            var nonDraw = condStack.Reverse()
                .Select(f => f.Current)
                .Where(c => !string.IsNullOrWhiteSpace(c) && !c.Contains("DRAW_TYPE", StringComparison.OrdinalIgnoreCase))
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

        // Filter out outer wrapper condition if all variants share only 1 unique (Pos, Blend) pair.
        if (variants.Count == 1)
        {
            return [variants[0] with { Condition = null }];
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
                    if (iniOnly && !key.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)) continue;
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
                    if (iniOnly && !key.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)) continue;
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
            return _allKeys.FirstOrDefault(k => k.Equals(clean, StringComparison.OrdinalIgnoreCase));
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
