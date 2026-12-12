using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services.Converter;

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
        string? skinOverride = null)
    {
        using var vfs = ModSourceVfs.Open(sourcePath, iniOnly: true);
        return AnalyzeMod(vfs, sourcePath, characterOverride, skinOverride).Report;
    }

    public AutoConvertResult ConvertToDx12Zip(
        string sourcePath,
        string outputZipPath,
        AutoConvertOptions? options = null)
    {
        options ??= new AutoConvertOptions();
        using var vfs = ModSourceVfs.Open(sourcePath, iniOnly: false);
        var analysis = AnalyzeMod(vfs, sourcePath, options.CharacterOverride, options.SkinOverride);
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
            var generatedIni = V3ScheduleEmitter.EmitPackage(vfs, analysis, pkgRoot, shadersDir, options);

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
