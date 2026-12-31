using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4.Emit;
using ProjectBunny.Core.Services.ConverterV4.Graph;

namespace ProjectBunny.Core.Services.ConverterV4;

/// <summary>
/// Converter V4 Graph Compiler orchestrator (<c>ProjectBunny.Core.Services.ConverterV4</c>).
/// Executes lossless AST parsing, multi-INI namespace flattening, HLSL bytecode reflection + DXC SM6 verification,
/// ShaderRegex intent lowering, ModExecutionGraph optimization passes, DX12 Native 2.0 emission, and offline self-diagnostics.
/// </summary>
public sealed class V4ConverterService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly CharacterProfileService _profileService;
    private readonly string? _shadersDirectoryOverride;

    public V4ConverterService(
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
        using var vfs = ModSourceVfs.Open(sourcePath, iniOnly: false);
        var megForUi = ModExecutionGraph.Build(vfs, sourcePath);
        if (V4UiTexturePackageConverter.TryAnalyze(megForUi, sourcePath, _profileService.LoadAllProfiles(), out var uiPlan))
        {
            return uiPlan!.Report;
        }

        var (_, analysis, _) = BuildGraphAndMatch(vfs, sourcePath, characterOverride, skinOverride);
        return analysis.Report;
    }

    public AutoConvertResult ConvertToDx12Zip(
        string sourcePath,
        string outputZipPath,
        AutoConvertOptions? options = null)
    {
        options ??= new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4);
        using var vfs = ModSourceVfs.Open(sourcePath, iniOnly: false);
        var megForUi = ModExecutionGraph.Build(vfs, sourcePath);
        if (V4UiTexturePackageConverter.TryAnalyze(megForUi, sourcePath, _profileService.LoadAllProfiles(), out var uiPlan))
        {
            return ConvertUiTexturePackToDx12Zip(megForUi, uiPlan!, outputZipPath, options);
        }

        var (meg, analysis, plan) = BuildGraphAndMatch(
            vfs,
            sourcePath,
            options.CharacterOverride,
            options.SkinOverride,
            options.TextureCompression);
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

        var tempWork = Path.Combine(Path.GetTempPath(), "pbmm-autoconvert-v4-" + Guid.NewGuid().ToString("N"));
        var pkgRoot = Path.Combine(tempWork, "pkg");
        Directory.CreateDirectory(pkgRoot);

        try
        {
            if (plan is null)
            {
                return new AutoConvertResult(
                    false,
                    "无法构建 Converter V4 编译计划（未命中角色或皮肤）。",
                    null,
                    report.MatchedSkin,
                    report,
                    null,
                    report.Warnings);
            }

            CrossPartBorrowPass.Apply(plan);
            GeometryMergePass.Apply(plan);
            DrawLoweringPass.Apply(plan, options.UseSharedCoreFallbackResources);
            PresentAndControlFlowPass.Apply(plan);
            analysis = plan.LegacyMatch;

            var (generatedIni, v4Report) = V4IniCodeGenerator.EmitPackage(
                plan,
                pkgRoot,
                shadersDir,
                options);

            if (generatedIni is null || v4Report is null)
            {
                var irErrors = plan.VerificationDiagnostics
                    .Where(d => d.Severity == V4DiagnosticSeverity.Error)
                    .ToList();
                var errMsg = irErrors.Count > 0
                    ? string.Join("；", irErrors.Select(e => $"[{e.Code}] {e.Message}").Distinct())
                    : "未知 IR 校验错误";
                return new AutoConvertResult(
                    false,
                    $"V4 IR 校验未通过：{errMsg}",
                    null,
                    report.MatchedSkin,
                    report,
                    null,
                    report.Warnings);
            }

            // Offline self-validation via ModDiagnosticService + strict PortIniValidator.
            var diag = RunOfflineDiagnostics(tempWork, pkgRoot, generatedIni.ModId, profile.DisplayName);
            var generatedIniText = File.ReadAllText(generatedIni.EntryIniPath);
            var strictVarErrors = PortIniValidator.Validate(generatedIni.EntryIniPath, strictVariables: true)
                .Where(f => f.Code == "v3-undeclared-variable" && f.Severity == "error")
                .ToList();

            var expectsPreSkin = analysis.MatchedDraws.Any(m =>
                !m.Draw.IsNullIb
                && m.Part.PreSkin is not null
                && m.VbGroup is not null
                && (!string.IsNullOrEmpty(m.Draw.IndexResource)
                    || Regex.IsMatch(m.Draw.Body, @"^[ \t]*ib[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase)));
            var expectsReplacementIb = analysis.MatchedDraws.Any(m =>
                !m.Draw.IsNullIb
                && !m.Draw.IsSkipOnlyPreSkinProducer
                && (!string.IsNullOrEmpty(m.Draw.IndexResource)
                    || Regex.IsMatch(m.Draw.Body, @"^[ \t]*ib[ \t]*=[ \t]*(?!null\b)\S+", RegexOptions.Multiline | RegexOptions.IgnoreCase)));
            var hasEmittedReplacementIb = Regex.IsMatch(
                generatedIniText,
                @"^[ \t]*ib[ \t]*=[ \t]*(?:ref[ \t]+)?(?!null\b)\S+",
                RegexOptions.Multiline | RegexOptions.IgnoreCase);
            if ((expectsPreSkin && !diag.IsV3PreSkin) || (expectsReplacementIb && !hasEmittedReplacementIb))
            {
                return new AutoConvertResult(
                    false,
                    "V4 转换产物未通过诊断校验：检测到 3D 网格替换但产物未生成完整的 PreSkin 或替换 IB（已阻断缺少 IB 导致实机爆面或退化为原版透传）。",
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
                    $"V4 转换产物未通过诊断校验：{errText}",
                    null,
                    report.MatchedSkin,
                    report,
                    diag,
                    report.Warnings);
            }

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

            var learnedCount = 0;
            if (options.EnableProfileAutoLearn)
            {
                try
                {
                    var learnedMappings = Dx11ProfileMatcher.CollectLearnedMappings(analysis);
                    if (learnedMappings.Count > 0)
                    {
                        learnedCount = _profileService.LearnDx11Mappings(profile.Id, skin.SkinId, learnedMappings);
                    }
                }
                catch (IOException)
                {
                    // Best-effort profile enrichment; conversion output is already verified and sealed on disk.
                }
                catch (UnauthorizedAccessException)
                {
                    // Best-effort profile enrichment under read-only test profile directories.
                }
            }

            var warnings = report.Warnings.ToList();
            foreach (var w in diag.Findings.Where(f => f.Severity == "warning"))
            {
                if (!warnings.Contains(w.Message, StringComparer.Ordinal))
                {
                    warnings.Add(w.Message);
                }
            }

            var v4Summary = v4Report.PrecompiledSm6ShaderCount > 0
                ? $"，预编译 {v4Report.PrecompiledSm6ShaderCount} 个签名 SM6 着色器"
                : string.Empty;
            var texOptHint = v4Report.TextureOptimization is { } texOpt
                             && (texOpt.Tier1MipStrippedCount > 0 || texOpt.Tier2Bc7EncodedCount > 0)
                ? $"，贴图压缩 {texOpt.OriginalBytes / (1024.0 * 1024.0):F1}→{texOpt.OptimizedBytes / (1024.0 * 1024.0):F1} MB (-{texOpt.SavedPercent:F0}%)"
                : string.Empty;
            var learnedHint = learnedCount > 0
                ? $" 已自动学习 {learnedCount} 个 DX11→DX12 哈希映射写入本地指纹库。"
                : string.Empty;

            return new AutoConvertResult(
                true,
                $"已通过 V4 图编译器转换为 DX12 安装包（命中 {profile.DisplayName} / {skin.DisplayName}，共转换 {report.MatchedMeshCount} 个网格{v4Summary}{texOptHint}，通过零错误自检）。{learnedHint}",
                outZipFull,
                report.MatchedSkin,
                report,
                diag,
                warnings,
                v4Report.TextureOptimization);
        }
        finally
        {
            if (Directory.Exists(tempWork))
            {
                try
                {
                    Directory.Delete(tempWork, recursive: true);
                }
                catch (IOException)
                {
                    // Temporary directory cleanup is best-effort if Windows Defender holds an ephemeral scan handle.
                }
            }
        }
    }

    private AutoConvertResult ConvertUiTexturePackToDx12Zip(
        ModExecutionGraph meg,
        V4UiTexturePackPlan uiPlan,
        string outputZipPath,
        AutoConvertOptions options)
    {
        var report = uiPlan.Report;
        if (report.Readiness == AutoConvertReadiness.NeedsManualOrAi)
        {
            return new AutoConvertResult(
                false,
                "UI 贴图包无法自动转换：" + string.Join("；", report.BlockingReasons),
                null,
                null,
                report,
                null,
                report.Warnings);
        }

        var outZipFull = Path.GetFullPath(outputZipPath);
        Directory.CreateDirectory(Path.GetDirectoryName(outZipFull)!);

        var tempWork = Path.Combine(Path.GetTempPath(), "pbmm-autoconvert-v4-ui-" + Guid.NewGuid().ToString("N"));
        var pkgRoot = Path.Combine(tempWork, "pkg");
        Directory.CreateDirectory(pkgRoot);

        try
        {
            var generated = V4UiTexturePackageConverter.EmitPackage(meg, uiPlan, pkgRoot, options);
            var diag = RunOfflineDiagnostics(tempWork, pkgRoot, generated.ModId, "通用 / 全局");
            var strictVarErrors = PortIniValidator.Validate(generated.EntryIniPath, strictVariables: true)
                .Where(f => f.Code == "v3-undeclared-variable" && f.Severity == "error")
                .ToList();

            if (diag.ErrorCount > 0 || strictVarErrors.Count > 0)
            {
                var allErrors = diag.Findings.Where(f => f.Severity == "error").Concat(strictVarErrors);
                var errText = string.Join("；", allErrors.Select(f => f.Message).Distinct());
                return new AutoConvertResult(
                    false,
                    $"V4 UI 贴图包转换产物未通过诊断校验：{errText}",
                    null,
                    null,
                    report,
                    diag,
                    report.Warnings);
            }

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

            var warnings = report.Warnings.ToList();
            foreach (var w in diag.Findings.Where(f => f.Severity == "warning"))
            {
                if (!warnings.Contains(w.Message, StringComparer.Ordinal))
                {
                    warnings.Add(w.Message);
                }
            }

            var probeNote = uiPlan.RemappedCharacterProbeCount > 0
                ? $"，重映射 {uiPlan.RemappedCharacterProbeCount} 个 3D 角色在场探针"
                : string.Empty;
            var msg = $"已通过 V4 图编译器自动转换 UI / 2D 贴图包（静态替换 {uiPlan.StaticTextureOverrideCount} 项，动态替换 {uiPlan.DynamicTextureOverrideCount} 项{probeNote}，共打包 {uiPlan.ReferencedTextureFiles.Count} 张贴图，通过零错误自检）。";

            return new AutoConvertResult(
                true,
                msg,
                outZipFull,
                null,
                report,
                diag,
                warnings);
        }
        finally
        {
            if (Directory.Exists(tempWork))
            {
                try { Directory.Delete(tempWork, recursive: true); } catch (IOException) { }
            }
        }
    }

    internal (ModExecutionGraph Graph, Dx11MatchedModIr Analysis, V4CompiledPlan? Plan) BuildGraphAndMatch(
        ModSourceVfs vfs,
        string sourcePath,
        string? characterOverride,
        string? skinOverride,
        TextureCompressionMode textureCompression = TextureCompressionMode.Off)
    {
        var meg = ModExecutionGraph.Build(vfs, sourcePath);
        if (!meg.HasActiveInis || meg.AnyDx12)
        {
            var rawSemantics = V4SemanticAnalyzer.Analyze(meg);
            var profiles = ResolveCandidateProfiles(characterOverride);
            var rawPlan = Dx11ProfileMatcher.MatchFromGraph(
                meg,
                rawSemantics,
                sourcePath,
                profiles,
                characterOverride,
                skinOverride,
                multiPartSkeletonGroupsByVbHash: null,
                out var rawMatched);
            return (meg, rawMatched, rawPlan);
        }

        // Execute V4 ModExecutionGraph passes in deterministic compiler order:
        SaveRestoreEliminationPass.Apply(meg);
        ZzmiExternalFrameworkPass.Apply(meg);
        PrintTextOverlayPass.Apply(meg);
        ShaderRegexInlinePsPass.Apply(meg);
        ShaderRegexAlbedoBakePass.Apply(meg, TextureSemanticAnalyzer.ResolveAlbedoBakeMaxDim(textureCompression));
        UnsupportedEffectPruner.Apply(meg);
        PreSkinChainBuilder.Apply(meg);
        OffscreenBakeBuilder.Apply(meg);
        TemporalLatchPass.Apply(meg);

        IEnumerable<string>? syntheticActiveFlags = null;
        if (meg.NamespaceResolution.InjectedSyntheticActive)
        {
            var resolvedActives = meg.NamespaceResolution.SymbolTable.Values
                .Where(s => s.Kind == Ast.IniSymbolKind.GlobalVariable
                            && s.LocalName.Equals("active", StringComparison.OrdinalIgnoreCase))
                .Select(s => s.FlattenedUniqueName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            syntheticActiveFlags = resolvedActives.Count > 0 ? resolvedActives : ["$active"];
        }
        var extraCallables = meg.EmittedCbvPatchShaderSections
            .Select(s => s.Name)
            .Concat(meg.EmittedStandaloneMorphShaderSections.Select(s => s.Name))
            .Concat(meg.EmittedUiOverlayShaderSections.Select(s => s.Name))
            .Concat(meg.EmittedInlinePsShaderSections.Select(s => s.Name))
            .ToList();

        // Phase 1: Analyze AST directly without BuildNormalizedOverlayVfs -> Dx11ModFrontend.Parse round-trip.
        var semantics = V4SemanticAnalyzer.Analyze(
            meg,
            extraActiveFlags: syntheticActiveFlags,
            extraValidCallableSections: extraCallables);
        var candidateProfiles = ResolveCandidateProfiles(characterOverride);
        var multiPartGroups = meg.MultiPartSkeletonAssemblyChains
            .Select(c => (IReadOnlyList<string>)c.CaptureSources.Select(s => s.VbDx11Hash).ToList())
            .ToList();
        var plan = Dx11ProfileMatcher.MatchFromGraph(
            meg,
            semantics,
            sourcePath,
            candidateProfiles,
            characterOverride,
            skinOverride,
            multiPartSkeletonGroupsByVbHash: multiPartGroups.Count > 0 ? multiPartGroups : null,
            out var matched);

        // Merge V4 structured compiler warnings into the preflight report without duplication.
        var mergedWarnings = matched.Report.Warnings.ToList();
        foreach (var w in meg.Diagnostics.GetUserFacingWarnings())
        {
            if (!mergedWarnings.Contains(w, StringComparer.Ordinal))
            {
                mergedWarnings.Add(w);
            }
        }

        var newReadiness = matched.Report.Readiness switch
        {
            AutoConvertReadiness.Ready when mergedWarnings.Count > 0 => AutoConvertReadiness.ReadyWithWarnings,
            _ => matched.Report.Readiness
        };

        var enrichedReport = matched.Report with
        {
            Readiness = newReadiness,
            Warnings = mergedWarnings
        };

        var enrichedMatch = matched with { Report = enrichedReport };
        if (plan is not null)
        {
            plan.Report = enrichedReport;
            plan.LegacyMatch = enrichedMatch;
        }

        return (meg, enrichedMatch, plan);
    }

    private IReadOnlyList<CharacterProfile> ResolveCandidateProfiles(string? characterOverride)
    {
        if (string.IsNullOrWhiteSpace(characterOverride))
        {
            return _profileService.LoadAllProfiles();
        }
        return _profileService.GetProfile(characterOverride) is { } single ? [single] : [];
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

        throw new InvalidOperationException("找不到内置的 DX12 通用蒙皮着色器目录（shaders/generic_lbs_skin_dx12.cso）。");
    }
}
