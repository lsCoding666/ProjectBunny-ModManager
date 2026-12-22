using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4;

namespace ProjectBunny.Core.Services;

public sealed class Dx11AutoConverterService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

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
        string? skinOverride = null,
        ConverterEngineVersion engineVersion = ConverterEngineVersion.V3)
    {
        if (engineVersion == ConverterEngineVersion.V4)
        {
            return new V4ConverterService(_profileService, _shadersDirectoryOverride)
                .AnalyzePreflight(sourcePath, characterOverride, skinOverride);
        }

        using var vfs = ModSourceVfs.Open(sourcePath, iniOnly: true);
        return AnalyzeMod(vfs, sourcePath, characterOverride, skinOverride).Report;
    }

    public ResolvedAutoConvertPreflight AnalyzePreflightWithMode(
        string sourcePath,
        string? engineMode,
        string? characterOverride = null,
        string? skinOverride = null)
    {
        var normalizedMode = AppSettings.NormalizeConverterEngineMode(engineMode);
        if (normalizedMode == AppSettings.EngineModeV4)
        {
            var v4Only = AnalyzePreflight(sourcePath, characterOverride, skinOverride, ConverterEngineVersion.V4);
            return new ResolvedAutoConvertPreflight(v4Only, ConverterEngineVersion.V4);
        }

        var v3Report = AnalyzePreflight(sourcePath, characterOverride, skinOverride, ConverterEngineVersion.V3);
        if (normalizedMode == AppSettings.EngineModeV3 || v3Report.Readiness == AutoConvertReadiness.AlreadyDx12)
        {
            return new ResolvedAutoConvertPreflight(v3Report, ConverterEngineVersion.V3);
        }

        // Auto mode: escalate to V4 when V3 is blocked, has custom HLSL, or leaves unmatched meshes.
        var shouldProbeV4 = v3Report.Readiness == AutoConvertReadiness.NeedsManualOrAi
                            || v3Report.HasCustomHlslShader
                            || v3Report.UnmatchedMeshCount > 0;
        if (!shouldProbeV4)
        {
            return new ResolvedAutoConvertPreflight(v3Report, ConverterEngineVersion.V3);
        }

        var v4Report = AnalyzePreflight(sourcePath, characterOverride, skinOverride, ConverterEngineVersion.V4);
        var v3Ready = v3Report.Readiness is AutoConvertReadiness.Ready or AutoConvertReadiness.ReadyWithWarnings;
        var v4Ready = v4Report.Readiness is AutoConvertReadiness.Ready or AutoConvertReadiness.ReadyWithWarnings;

        if ((v4Ready && !v3Ready)
            || (v4Ready && v4Report.MatchedMeshCount > v3Report.MatchedMeshCount)
            || (v4Ready && v4Report.MatchedMeshCount == v3Report.MatchedMeshCount && v4Report.UnmatchedMeshCount < v3Report.UnmatchedMeshCount))
        {
            return new ResolvedAutoConvertPreflight(v4Report, ConverterEngineVersion.V4, EscalatedFromV3: true);
        }

        return new ResolvedAutoConvertPreflight(v3Report, ConverterEngineVersion.V3);
    }

    public static string BuildOutputZipFileName(string rawStem, ConverterEngineVersion engineVersion)
    {
        var safeStem = CharacterProfileService.NormalizeId(rawStem);
        var suffix = engineVersion == ConverterEngineVersion.V4 ? "v4" : "v3";
        return $"{safeStem}-DX12-{suffix}.zip";
    }

    public LocalPackageStagingInspection InspectPackageForStaging(string sourcePath, string? engineMode = null)
    {
        var fullPath = Path.GetFullPath(sourcePath);
        var fileName = Path.GetFileName(fullPath);
        var fileSize = File.Exists(fullPath) ? new FileInfo(fullPath).Length : 0L;

        using var vfs = ModSourceVfs.Open(fullPath, iniOnly: true, includePreviewImages: true);
        var frontend = Dx11ModFrontend.Parse(vfs);
        var candidateProfiles = _profileService.LoadAllProfiles();
        ZzzCharacterRegistry.EnsureProfileCharactersRegistered(candidateProfiles);
        var analysis = Dx11ProfileMatcher.Match(vfs, frontend, fullPath, candidateProfiles, characterOverride: null, skinOverride: null);
        var report = analysis.Report;
        var suggestedEngine = ConverterEngineVersion.V3;

        var resolvedPreflight = AnalyzePreflightWithMode(fullPath, string.IsNullOrWhiteSpace(engineMode) ? AppSettings.EngineModeAuto : engineMode);
        report = resolvedPreflight.Report;
        suggestedEngine = resolvedPreflight.SelectedEngine;

        string? manifestName = null;
        string? manifestChar = null;
        string? manifestAuthor = null;
        string? manifestUrl = null;
        string? manifestNotes = null;

        var manifestKey = vfs.AllKeys.FirstOrDefault(k =>
            Path.GetFileName(k).Equals(Dx12ModService.PackageManifestName, StringComparison.OrdinalIgnoreCase)
            && vfs.HasBytes(k));
        if (manifestKey is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(vfs.ReadBytes(manifestKey));
                var rootEl = doc.RootElement;
                if (rootEl.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String) manifestName = nEl.GetString();
                if (rootEl.TryGetProperty("character", out var cEl) && cEl.ValueKind == JsonValueKind.String) manifestChar = cEl.GetString();
                if (rootEl.TryGetProperty("author", out var aEl) && aEl.ValueKind == JsonValueKind.String) manifestAuthor = aEl.GetString();
                if (rootEl.TryGetProperty("sourceUrl", out var uEl) && uEl.ValueKind == JsonValueKind.String) manifestUrl = uEl.GetString();
                if (rootEl.TryGetProperty("notes", out var noEl) && noEl.ValueKind == JsonValueKind.String) manifestNotes = noEl.GetString();
            }
            catch
            {
                // Ignore malformed mod.json.
            }
        }

        // Suggested display name: mod.json > archive filename (or top folder when archive filename is purely numeric).
        var rawStem = Path.GetFileNameWithoutExtension(fileName);
        if (Regex.IsMatch(rawStem, @"^\d+$"))
        {
            var topFolder = vfs.ListActiveIniPaths()
                .Select(p => p.Contains('/') ? p.Split('/')[0] : Path.GetFileNameWithoutExtension(p))
                .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            if (!string.IsNullOrWhiteSpace(topFolder))
            {
                rawStem = topFolder;
            }
        }

        var cleanedStem = Regex.Replace(rawStem, @"_[0-9a-f]{5}$", string.Empty, RegexOptions.IgnoreCase);
        if (!cleanedStem.Contains(' ') && cleanedStem.Contains('_'))
        {
            cleanedStem = cleanedStem.Replace('_', ' ');
        }
        var suggestedName = !string.IsNullOrWhiteSpace(manifestName)
            ? manifestName.Trim()
            : (string.IsNullOrWhiteSpace(cleanedStem) ? rawStem : cleanedStem.Trim());

        // Character auto-detection across 4 tiers:
        // 1) Matched skin profile (100% hash-verified)
        // 2) Embedded mod.json character
        // 3) Internal INI paths + TextureOverride section names against full ZzzCharacterRegistry
        // 4) Archive filename / internal top-level folder against full ZzzCharacterRegistry
        ZzzCharacterEntry? matchedChar = null;
        if (!report.IsUiTexturePack)
        {
            if (report.MatchedSkin is not null)
            {
                matchedChar = ZzzCharacterRegistry.Resolve(report.MatchedSkin.CharacterId)
                              ?? ZzzCharacterRegistry.Resolve(report.MatchedSkin.CharacterName);
            }
            if (matchedChar is null && !string.IsNullOrWhiteSpace(manifestChar))
            {
                matchedChar = ZzzCharacterRegistry.Resolve(manifestChar);
            }
            if (matchedChar is null)
            {
                var iniCorpusSb = new StringBuilder();
                foreach (var doc in frontend.Inis)
                {
                    iniCorpusSb.Append(' ').Append(doc.RelativePosixPath);
                    foreach (var sec in doc.Sections)
                    {
                        if (sec.Name.StartsWith("TextureOverride", StringComparison.OrdinalIgnoreCase))
                        {
                            iniCorpusSb.Append(' ').Append(sec.Name);
                        }
                    }
                }
                matchedChar = MatchBestRegistryCharacterFromCorpus(iniCorpusSb.ToString());
            }
            if (matchedChar is null)
            {
                var outerCorpus = fileName + " " + string.Join(' ', vfs.AllKeys.Select(k => k.Split('/')[0]).Distinct(StringComparer.OrdinalIgnoreCase));
                matchedChar = MatchBestRegistryCharacterFromCorpus(outerCorpus);
            }
        }

        // Collect all INI [Resource*] filename targets so shader textures are never mistaken for cover previews.
        var excludedResourceKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ((sourceIni, _), kv) in frontend.ResourcesByKey)
        {
            if (kv.TryGetValue("filename", out var relFile) && !string.IsNullOrWhiteSpace(relFile))
            {
                var baseDir = sourceIni.Contains('/')
                    ? sourceIni[..sourceIni.LastIndexOf('/')]
                    : string.Empty;
                var resolved = vfs.ResolvePath(baseDir, relFile);
                if (resolved is not null)
                {
                    excludedResourceKeys.Add(resolved);
                }
            }
        }

        byte[]? previewBytes = null;
        string? previewExt = null;
        var extractedPreview = vfs.TryExtractBestPreviewImage(excludedResourceKeys);
        if (extractedPreview is not null)
        {
            previewBytes = extractedPreview.Value.Bytes;
            previewExt = extractedPreview.Value.Extension;
        }
        else if (File.Exists(fullPath))
        {
            var parentDir = Path.GetDirectoryName(fullPath);
            var stem = Path.GetFileNameWithoutExtension(fullPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".webp" })
                {
                    var sibling = Path.Combine(parentDir, stem + ext);
                    if (File.Exists(sibling) && new FileInfo(sibling).Length <= 12L * 1024 * 1024)
                    {
                        previewBytes = File.ReadAllBytes(sibling);
                        previewExt = ext;
                        break;
                    }
                }
            }
        }

        return new LocalPackageStagingInspection(
            SourcePath: fullPath,
            FileName: fileName,
            FileSize: fileSize,
            SuggestedName: suggestedName,
            SuggestedCharacterId: matchedChar?.Id,
            SuggestedCharacterNameZh: matchedChar?.NameZh,
            SuggestedCharacterNameEn: matchedChar?.NameEn,
            SuggestedAuthor: manifestAuthor,
            SuggestedSourceUrl: manifestUrl,
            SuggestedNotes: manifestNotes,
            EmbeddedPreviewBytes: previewBytes,
            EmbeddedPreviewExtension: previewExt,
            Preflight: report,
            SuggestedEngine: suggestedEngine);
    }

    private static ZzzCharacterEntry? MatchBestRegistryCharacterFromCorpus(string rawCorpus)
    {
        if (string.IsNullOrWhiteSpace(rawCorpus)) return null;
        var compactCorpus = Regex.Replace(rawCorpus.ToLowerInvariant(), @"[\s·・•\-_'\""\.\\/]+", string.Empty);
        if (string.IsNullOrEmpty(compactCorpus)) return null;

        ZzzCharacterEntry? best = null;
        var bestTokenLen = 0;

        foreach (var entry in ZzzCharacterRegistry.GetAllCharacters())
        {
            var tokens = new List<string?> { entry.Id, entry.NameZh, entry.NameEn };
            if (entry.Aliases is not null) tokens.AddRange(entry.Aliases);

            foreach (var tok in tokens)
            {
                if (string.IsNullOrWhiteSpace(tok)) continue;
                var compactTok = Regex.Replace(tok.Trim().ToLowerInvariant(), @"[\s·・•\-_'\""\.\\/]+", string.Empty);
                var hasCjk = compactTok.Any(c => c >= 0x4E00 && c <= 0x9FFF);
                if (!hasCjk && compactTok.Length < 4) continue;
                if (hasCjk && compactTok.Length < 2) continue;

                if (compactCorpus.Contains(compactTok, StringComparison.Ordinal))
                {
                    var weight = hasCjk ? compactTok.Length * 3 : compactTok.Length;
                    if (weight > bestTokenLen)
                    {
                        bestTokenLen = weight;
                        best = entry;
                    }
                }
            }
        }

        return best;
    }

    public AutoConvertResult ConvertToDx12Zip(
        string sourcePath,
        string outputZipPath,
        AutoConvertOptions? options = null)
    {
        options ??= new AutoConvertOptions();
        if (options.EngineVersion == ConverterEngineVersion.V4)
        {
            return new V4ConverterService(_profileService, _shadersDirectoryOverride)
                .ConvertToDx12Zip(sourcePath, outputZipPath, options);
        }

        using var vfs = ModSourceVfs.Open(sourcePath, iniOnly: false);
        var analysis = AnalyzeMod(vfs, sourcePath, options.CharacterOverride, options.SkinOverride);
        var report = analysis.Report;

        if (report.Readiness == AutoConvertReadiness.AlreadyDx12)
        {
            return new AutoConvertResult(false, "该压缩包已经是 DX12 Mod，无需转换，可直接安装。", null, report.MatchedSkin, report, null, []);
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
            var generatedIni = V3ScheduleEmitter.EmitPackage(vfs, analysis, pkgRoot, shadersDir, options);

            // Self-validate with ModDiagnosticService + strict PortIniValidator in an isolated stub game dir before zipping.
            var diag = RunOfflineDiagnostics(tempWork, pkgRoot, generatedIni.ModId, profile.DisplayName);
            var generatedIniText = File.ReadAllText(generatedIni.EntryIniPath);
            var strictVarErrors = PortIniValidator.Validate(generatedIni.EntryIniPath, strictVariables: true)
                .Where(f => f.Code == "v3-undeclared-variable" && f.Severity == "error")
                .ToList();

            // Guard against silent degradation to vanilla passthrough: if the source mod has matched 3D replacement meshes
            // with PreSkin-capable parts + VB groups, the emitted port_v2.ini MUST contain PreSkin or replacement `ib =`.
            var expects3dMeshReplacement = analysis.MatchedDraws.Any(m =>
                !m.Draw.IsNullIb
                && m.Part.PreSkin is not null
                && m.VbGroup is not null
                && (!string.IsNullOrEmpty(m.Draw.IndexResource)
                    || Regex.IsMatch(m.Draw.Body, @"^[ \t]*ib[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase)));
            var hasEmittedMeshReplacement = diag.IsV3PreSkin
                || Regex.IsMatch(generatedIniText, @"^[ \t]*ib[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            if (expects3dMeshReplacement && !hasEmittedMeshReplacement)
            {
                return new AutoConvertResult(
                    false,
                    "自动转换产物未通过 v3 诊断校验：检测到 3D 网格替换但产物未生成任何 PreSkin / 替换 IB（已阻断静默退化为原版透传）。",
                    null,
                    report.MatchedSkin,
                    report,
                    diag,
                    report.Warnings);
            }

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
                var learnedMappings = Dx11ProfileMatcher.CollectLearnedMappings(analysis);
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
                warnings);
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
        var analysis = AnalyzeMod(vfs, sourcePath, characterOverride, skinOverride);
        if (analysis.SelectedProfile is null || analysis.SelectedSkin is null || (analysis.MatchedDraws.Count == 0 && analysis.MatchedPureTextures.Count == 0))
        {
            return (false, 0, null, $"未命中角色指纹库（{Path.GetFileName(sourcePath)}）");
        }

        var learnedMappings = Dx11ProfileMatcher.CollectLearnedMappings(analysis);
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

    private Dx11MatchedModIr AnalyzeMod(
        ModSourceVfs vfs,
        string sourcePath,
        string? characterOverride,
        string? skinOverride)
    {
        var frontend = Dx11ModFrontend.Parse(vfs);
        var candidateProfiles = string.IsNullOrWhiteSpace(characterOverride)
            ? _profileService.LoadAllProfiles()
            : (_profileService.GetProfile(characterOverride) is { } single ? [single] : []);

        return Dx11ProfileMatcher.Match(vfs, frontend, sourcePath, candidateProfiles, characterOverride, skinOverride);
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
}
