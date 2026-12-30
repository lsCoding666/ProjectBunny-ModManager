using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;

namespace ProjectBunny.Core.Services;

public sealed class Dlss5OrchestratorService
{
    public const string NeuralRenderingMutexGroup = "NeuralRenderingStack";
    public const string StateManifestFileName = "extension-state.json";
    public const string OverlayI18nDictionaryFileName = "pb_i18n.json";
    public const string EmbeddedZhDictionaryResourceName = "ProjectBunny.Core.Resources.extensions-i18n-zh-CN.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly GraphicsExtensionCatalogService _catalog;
    private readonly DllInjectionService _injection;

    public Dlss5OrchestratorService(
        GraphicsExtensionCatalogService? catalog = null,
        DllInjectionService? injection = null)
    {
        _catalog = catalog ?? new GraphicsExtensionCatalogService();
        _injection = injection ?? new DllInjectionService();
    }

    public GraphicsExtensionCatalogService Catalog => _catalog;

    public ExtensionStateManifest? LoadActiveManifest()
    {
        var path = Path.Combine(_catalog.ExtensionsRoot, StateManifestFileName);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ExtensionStateManifest>(File.ReadAllText(path, Encoding.UTF8), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public IReadOnlyList<string> CheckMissingPrerequisites(string routeId, string? gameDirectory = null)
    {
        var route = GraphicsExtensionCatalogService.GetBuiltInRoutes()
            .FirstOrDefault(r => r.RouteId.Equals(routeId, StringComparison.OrdinalIgnoreCase));
        if (route is null)
        {
            return [$"未知的图形增强路线：{routeId}"];
        }

        var missing = new List<string>();
        foreach (var pkgId in route.RequiredPackageIds)
        {
            if (!_catalog.IsPackageInstalled(pkgId))
            {
                var spec = GraphicsExtensionCatalogService.GetBuiltInPackages()
                    .FirstOrDefault(p => p.PackageId.Equals(pkgId, StringComparison.OrdinalIgnoreCase));
                missing.Add($"缺少开源组件包：{spec?.DisplayName ?? pkgId}");
            }
        }

        foreach (var propFile in route.UserSuppliedFileNames)
        {
            if (_catalog.TryResolveProprietaryFile(propFile, gameDirectory) is null)
            {
                missing.Add($"缺少需本机提供的运行库：{propFile}");
            }
        }

        return missing;
    }

    public ModOperationResult ActivateRoute(
        string routeId,
        AppSettings settings,
        string? gameDirectory = null,
        DllInjectionMode? overrideMode = null,
        GpuArchitectureTier detectedGpuTier = GpuArchitectureTier.Unknown)
    {
        var route = GraphicsExtensionCatalogService.GetBuiltInRoutes()
            .FirstOrDefault(r => r.RouteId.Equals(routeId, StringComparison.OrdinalIgnoreCase));
        if (route is null)
        {
            return new ModOperationResult(false, $"未知的图形增强路线：{routeId}");
        }

        var missing = CheckMissingPrerequisites(route.RouteId, gameDirectory);
        if (missing.Count > 0)
        {
            return new ModOperationResult(
                false,
                "启用路线前需先补齐以下组件：\n• " + string.Join("\n• ", missing));
        }

        var activeDir = _catalog.ActiveWorkspaceRoot;
        Directory.CreateDirectory(activeDir);
        var generatedFiles = new List<string>();
        string? amdWeightsNote = null;

        try
        {
            CleanupActiveWorkspace();
            Directory.CreateDirectory(activeDir);

            foreach (var pkgId in route.RequiredPackageIds)
            {
                var srcDir = _catalog.GetPackageDirectory(pkgId);
                CopyDirectoryRecursive(srcDir, activeDir, generatedFiles);
            }

            foreach (var propFile in route.UserSuppliedFileNames)
            {
                var resolved = _catalog.TryResolveProprietaryFile(propFile, gameDirectory);
                if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
                {
                    var dest = Path.Combine(activeDir, propFile);
                    SafeCopyFile(resolved, dest);
                    generatedFiles.Add(dest);
                }
            }

            var gameDlss = _catalog.TryResolveProprietaryFile("nvngx_dlss.dll", gameDirectory);
            if (route.UsesNativeGameHooks && !string.IsNullOrWhiteSpace(gameDlss) && File.Exists(gameDlss))
            {
                var destDlss = Path.Combine(activeDir, "nvngx_dlss.dll");
                if (!File.Exists(destDlss))
                {
                    SafeCopyFile(gameDlss, destDlss);
                    generatedFiles.Add(destDlss);
                }
            }

            if (route.TargetVendor == GpuVendor.Amd)
            {
                var weightsDir = _catalog.TryResolveLocalAmdWeightsDirectory(gameDirectory);
                if (string.IsNullOrWhiteSpace(weightsDir))
                {
                    var localNvngx = _catalog.TryResolveProprietaryFile("nvngx_dlssnr.dll", gameDirectory);
                    if (!string.IsNullOrWhiteSpace(localNvngx))
                    {
                        var extRes = _catalog.TryExtractAmdWeightsFromNvngxDll(localNvngx, activeDir);
                        if (extRes.Success)
                        {
                            weightsDir = _catalog.AmdWeightsRoot;
                            amdWeightsNote = $"（{extRes.Message}）";
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(weightsDir) && Directory.Exists(weightsDir))
                {
                    StageAmdWeightsIntoWorkspace(weightsDir, activeDir, generatedFiles);
                    amdWeightsNote ??= "（已自动挂载本机 AMD 模型权重）";
                }
                else
                {
                    amdWeightsNote = "（提示：本机暂未检测到 AMD 模型权重；将官方 nvngx_dlssnr.dll 或已有权重包放到下载目录后重新启用，即可自动本地提取并挂载）";
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ModOperationResult(
                false,
                $"无法更新隔离运行区文件（文件正被占用）：请先关闭正在运行的《绝区零》，然后再切换或启用方案。\n详细信息：{ex.Message}");
        }

        RemoveManagedEntriesOnly(settings);

        var zhFontPath = settings.EnableExtensionOverlayChinese ? ResolveSystemChineseFontPath() : null;
        var effectiveTier = ResolveEffectiveGpuTier(detectedGpuTier, route);

        var isReShadeEntry = route.EntryDllRelativePath.Equals("ReShade64.dll", StringComparison.OrdinalIgnoreCase)
            || route.EntryDllRelativePath.Equals("ReShade64.asi", StringComparison.OrdinalIgnoreCase);
        var effectiveMode = (!isReShadeEntry && route.UsesNativeGameHooks)
            ? DllInjectionMode.RuntimeChain
            : (overrideMode ?? route.RecommendedInjectionMode);

        if (!isReShadeEntry)
        {
            var optiIni = Path.Combine(activeDir, "OptiScaler.ini");
            var existingText = File.Exists(optiIni) ? File.ReadAllText(optiIni, Encoding.UTF8) : string.Empty;
            var configuredIni = PatchOrCreateOptiScalerIni(
                existingText,
                route,
                activeDir,
                settings.EnableExtensionOverlayChinese,
                zhFontPath,
                settings.MultiFrameGen,
                effectiveTier);
            File.WriteAllText(optiIni, configuredIni, new UTF8Encoding(false));
            if (!generatedFiles.Contains(optiIni, StringComparer.OrdinalIgnoreCase))
            {
                generatedFiles.Add(optiIni);
            }
        }
        else
        {
            var reshadeIni = Path.Combine(activeDir, "ReShade.ini");
            var presetIni = Path.Combine(activeDir, "ReShadePreset.ini");
            File.WriteAllText(reshadeIni, BuildSafeReShadeIni(activeDir, presetIni, zhFontPath), new UTF8Encoding(false));
            File.WriteAllText(presetIni, BuildDefaultReShadePresetIni(activeDir), new UTF8Encoding(false));
            generatedFiles.Add(reshadeIni);
            generatedFiles.Add(presetIni);
        }

        var i18nPath = SyncOverlayChineseDictionaryFile(activeDir, settings.EnableExtensionOverlayChinese);
        if (!string.IsNullOrWhiteSpace(i18nPath) && !generatedFiles.Contains(i18nPath, StringComparer.OrdinalIgnoreCase))
        {
            generatedFiles.Add(i18nPath);
        }

        var entryDllPath = Path.Combine(activeDir, route.EntryDllRelativePath);
        if (!File.Exists(entryDllPath))
        {
            return new ModOperationResult(false, $"路线工作区缺少入口 DLL：{entryDllPath}");
        }

        // ReShade's DllMain checks its own filename: when loaded as "ReShade64.dll" (not a proxy or .asi),
        // it defaults base_path to the game exe folder and returns FALSE (ERROR_DLL_INIT_FAILED 1114) if no
        // ReShade.ini exists beside the game exe. Loading it as "ReShade64.asi" sets base_path to our isolated
        // active-route directory so ReShade.ini, ReShade.log, and *.addon64 stay 100% isolated from the game root.
        if (isReShadeEntry
            && route.EntryDllRelativePath.Equals("ReShade64.dll", StringComparison.OrdinalIgnoreCase))
        {
            var asiPath = Path.Combine(activeDir, "ReShade64.asi");
            try
            {
                SafeCopyFile(entryDllPath, asiPath);
                generatedFiles.Add(asiPath);
                entryDllPath = asiPath;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new ModOperationResult(
                    false,
                    $"无法更新隔离运行区 ReShade64.asi（文件正被占用）：请先关闭正在运行的《绝区零》，然后再切换方案。\n详细信息：{ex.Message}");
            }
        }

        var maxOrder = settings.ExtraDllEntries.Count == 0 ? 0 : settings.ExtraDllEntries.Max(e => e.Order) + 1;
        var managedEntry = new ExtraDllEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            DisplayName = route.TitleZh,
            DllPath = entryDllPath,
            Enabled = true,
            Order = maxOrder,
            Mode = effectiveMode,
            MutexGroup = NeuralRenderingMutexGroup,
            ManagedByExtensionId = route.RouteId,
            Notes = $"隔离目录托管 · 面板快捷键 {route.OverlayHotkeyHint}（避开 F10）"
        };

        settings.ExtraDllEntries.Add(managedEntry);
        settings.EnableExtraDllInjection = true;
        settings.ActiveGraphicsRouteId = route.RouteId;

        var manifest = new ExtensionStateManifest
        {
            ActiveRouteId = route.RouteId,
            ActivatedAt = DateTimeOffset.UtcNow,
            GeneratedConfigFiles = generatedFiles,
            ManagedInjectionEntryIds = [managedEntry.Id]
        };
        SaveManifest(manifest);

        if (!string.IsNullOrWhiteSpace(gameDirectory) && Directory.Exists(gameDirectory))
        {
            _ = _injection.SyncToD3dxIni(gameDirectory, settings);
        }

        return new ModOperationResult(
            true,
            $"已一键启用「{route.TitleZh}」！现在直接点击左侧「启动游戏」，进游戏后按 {route.OverlayHotkeyHint} 呼出面板即可查看效果。{amdWeightsNote ?? string.Empty}");
    }

    public ModOperationResult DeactivateActiveRoute(AppSettings settings, string? gameDirectory = null)
    {
        var removedCount = RemoveManagedEntriesOnly(settings);
        settings.ActiveGraphicsRouteId = string.Empty;
        CleanupActiveWorkspace();

        var manifestPath = Path.Combine(_catalog.ExtensionsRoot, StateManifestFileName);
        if (File.Exists(manifestPath))
        {
            File.Delete(manifestPath);
        }

        if (settings.ExtraDllEntries.Count == 0)
        {
            settings.EnableExtraDllInjection = false;
        }

        if (!string.IsNullOrWhiteSpace(gameDirectory) && Directory.Exists(gameDirectory))
        {
            _ = _injection.SyncToD3dxIni(gameDirectory, settings);
        }

        return new ModOperationResult(
            true,
            removedCount > 0
                ? "已停用内置图形增强路线并完整清理隔离运行区（自定义附加 DLL 已保留）。"
                : "当前没有启用中的内置图形增强路线。");
    }

    public ModOperationResult ApplyOverlayChinesePreferenceToActiveWorkspace(AppSettings settings)
    {
        var activeDir = _catalog.ActiveWorkspaceRoot;
        if (string.IsNullOrWhiteSpace(settings.ActiveGraphicsRouteId) || !Directory.Exists(activeDir))
        {
            return new ModOperationResult(
                true,
                settings.EnableExtensionOverlayChinese
                    ? "已开启游戏内插件面板中文汉化（启用图形增强路线时将自动注入中文字库与词典）。"
                    : "已关闭游戏内插件面板中文汉化（将保持英文原版面板）。");
        }

        var route = GraphicsExtensionCatalogService.GetBuiltInRoutes()
            .FirstOrDefault(r => r.RouteId.Equals(settings.ActiveGraphicsRouteId, StringComparison.OrdinalIgnoreCase));
        if (route is null)
        {
            return new ModOperationResult(false, $"未找到当前启用路线：{settings.ActiveGraphicsRouteId}");
        }

        var zhFontPath = settings.EnableExtensionOverlayChinese ? ResolveSystemChineseFontPath() : null;
        var effectiveTier = ResolveEffectiveGpuTier(GpuArchitectureTier.Unknown, route);
        if (route.UsesNativeGameHooks)
        {
            var optiIni = Path.Combine(activeDir, "OptiScaler.ini");
            var existingText = File.Exists(optiIni) ? File.ReadAllText(optiIni, Encoding.UTF8) : string.Empty;
            var configuredIni = PatchOrCreateOptiScalerIni(
                existingText,
                route,
                activeDir,
                settings.EnableExtensionOverlayChinese,
                zhFontPath,
                settings.MultiFrameGen,
                effectiveTier);
            File.WriteAllText(optiIni, configuredIni, new UTF8Encoding(false));
        }
        else
        {
            var reshadeIni = Path.Combine(activeDir, "ReShade.ini");
            var presetIni = Path.Combine(activeDir, "ReShadePreset.ini");
            File.WriteAllText(reshadeIni, BuildSafeReShadeIni(activeDir, presetIni, zhFontPath), new UTF8Encoding(false));
        }

        _ = SyncOverlayChineseDictionaryFile(activeDir, settings.EnableExtensionOverlayChinese);
        return new ModOperationResult(
            true,
            settings.EnableExtensionOverlayChinese
                ? "已为当前隔离工作区启用中文汉化与系统雅黑/黑体字库（下次启动游戏即可生效，零修改原版 DLL）。"
                : "已恢复当前隔离工作区为英文原版面板（下次启动游戏生效）。");
    }

    public ModOperationResult ApplyMultiFrameGenPreferenceToActiveWorkspace(
        AppSettings settings,
        GpuArchitectureTier detectedGpuTier = GpuArchitectureTier.Unknown)
    {
        var summary = DescribeMultiFrameGenStrategy(settings.MultiFrameGen, detectedGpuTier);
        var activeDir = _catalog.ActiveWorkspaceRoot;
        if (string.IsNullOrWhiteSpace(settings.ActiveGraphicsRouteId) || !Directory.Exists(activeDir))
        {
            return new ModOperationResult(true, $"已保存多倍帧生成策略：{summary}（启用 OptiScaler 路线时将自动写入）。");
        }

        var route = GraphicsExtensionCatalogService.GetBuiltInRoutes()
            .FirstOrDefault(r => r.RouteId.Equals(settings.ActiveGraphicsRouteId, StringComparison.OrdinalIgnoreCase));
        if (route is null || !route.UsesNativeGameHooks)
        {
            return new ModOperationResult(
                true,
                $"已保存多倍帧生成偏好（{summary}）。注意：多倍帧生成仅在基于 OptiScaler 的原生 DX12 路线下生效。");
        }

        var zhFontPath = settings.EnableExtensionOverlayChinese ? ResolveSystemChineseFontPath() : null;
        var effectiveTier = ResolveEffectiveGpuTier(detectedGpuTier, route);
        var optiIni = Path.Combine(activeDir, "OptiScaler.ini");
        var existingText = File.Exists(optiIni) ? File.ReadAllText(optiIni, Encoding.UTF8) : string.Empty;
        var configuredIni = PatchOrCreateOptiScalerIni(
            existingText,
            route,
            activeDir,
            settings.EnableExtensionOverlayChinese,
            zhFontPath,
            settings.MultiFrameGen,
            effectiveTier);
        File.WriteAllText(optiIni, configuredIni, new UTF8Encoding(false));

        if (!SupportsMultiFrameGen(route))
        {
            return new ModOperationResult(
                true,
                settings.MultiFrameGen == MultiFrameGenMode.GameDefault
                    ? "当前为 AMD · AMDNR 原生路线，已保持多倍帧生成关闭（跟随游戏内设置）。"
                    : "注意：AMD · AMDNR 原生路线不支持叠开多倍帧生成（强行叠开 XeFG + RTX 5080 伪装会导致崩溃无响应及停用后黑屏），已自动保持关闭。");
        }

        return new ModOperationResult(
            true,
            $"已将多倍帧生成更新为「{summary}」！请确保游戏画面设置内已开启「DLSS 帧生成」（如游戏正在运行，重启一次游戏生效）。");
    }

    public static bool SupportsMultiFrameGen(GraphicsRouteSpec? route)
    {
        if (route is null || !route.UsesNativeGameHooks)
        {
            return false;
        }

        if (route.RouteId.Equals(GpuCapabilityService.RouteAmdNativeAmdnr, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    public static bool IsModeLockedToRuntimeChain(ExtraDllEntry? entry)
    {
        if (entry is null || string.IsNullOrWhiteSpace(entry.ManagedByExtensionId))
        {
            return false;
        }

        var route = GraphicsExtensionCatalogService.GetBuiltInRoutes()
            .FirstOrDefault(r => r.RouteId.Equals(entry.ManagedByExtensionId, StringComparison.OrdinalIgnoreCase));
        if (route is not null)
        {
            return route.EntryDllRelativePath.Equals("OptiScaler.dll", StringComparison.OrdinalIgnoreCase);
        }

        return Path.GetFileName(entry.DllPath)
            .Equals("OptiScaler.dll", StringComparison.OrdinalIgnoreCase);
    }

    public static string DescribeMultiFrameGenStrategy(MultiFrameGenMode mode, GpuArchitectureTier tier)
    {
        if (mode == MultiFrameGenMode.GameDefault)
        {
            return "跟随游戏内设置（不强制覆盖倍率）";
        }

        if (tier == GpuArchitectureTier.NvidiaBlackwellRtx50)
        {
            return mode switch
            {
                MultiFrameGenMode.AutoDynamic => "RTX 50 原生 DLSS 动态多倍 (2x–6x 智能贴合屏幕刷新率)",
                MultiFrameGenMode.Mfg2x => "RTX 50 原生 DLSS 2x 帧生成",
                MultiFrameGenMode.Mfg3x => "RTX 50 原生 DLSS 3x 多倍帧生成",
                MultiFrameGenMode.Mfg4x => "RTX 50 原生 DLSS 4x 多倍帧生成",
                MultiFrameGenMode.Mfg5x => "RTX 50 原生 DLSS 5x 多倍帧生成",
                MultiFrameGenMode.Mfg6x => "RTX 50 原生 DLSS 6x 多倍帧生成",
                _ => "跟随游戏内设置"
            };
        }

        if (tier == GpuArchitectureTier.NvidiaAdaRtx40 && mode == MultiFrameGenMode.Mfg2x)
        {
            return "RTX 40 原生 DLSS 2x 帧生成";
        }

        var xefgMult = mode switch
        {
            MultiFrameGenMode.Mfg2x => "2x",
            MultiFrameGenMode.Mfg3x or MultiFrameGenMode.AutoDynamic => "3x",
            _ => "4x"
        };
        return $"跨显卡无重影 XeFG {xefgMult} 多倍帧生成（复用游戏自带 libxess_fg + 内存态 DXGI 伪装，免改注册表）";
    }

    private static GpuArchitectureTier ResolveEffectiveGpuTier(GpuArchitectureTier providedTier, GraphicsRouteSpec route)
    {
        if (providedTier != GpuArchitectureTier.Unknown)
        {
            return providedTier;
        }

        try
        {
            var detected = new GpuCapabilityService().DetectSystemCapabilities();
            if (detected.PrimaryAdapter is not null && detected.PrimaryAdapter.Tier != GpuArchitectureTier.Unknown)
            {
                return detected.PrimaryAdapter.Tier;
            }
        }
        catch
        {
            // Ignore live DXGI probe errors in headless unit tests.
        }

        return route.TargetVendor == GpuVendor.Amd
            ? GpuArchitectureTier.AmdRdna3Rx7000
            : GpuArchitectureTier.NvidiaBlackwellRtx50;
    }

    public static string? ResolveSystemChineseFontPath(string? customFontsDir = null)
    {
        var fontsDir = !string.IsNullOrWhiteSpace(customFontsDir)
            ? customFontsDir
            : Environment.GetFolderPath(Environment.SpecialFolder.Fonts);

        if (string.IsNullOrWhiteSpace(fontsDir) || !Directory.Exists(fontsDir))
        {
            var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrWhiteSpace(winDir))
            {
                fontsDir = Path.Combine(winDir, "Fonts");
            }
        }

        if (string.IsNullOrWhiteSpace(fontsDir) || !Directory.Exists(fontsDir))
        {
            return null;
        }

        foreach (var candidate in new[] { "msyh.ttc", "msyh.ttf", "simhei.ttf", "simsun.ttc", "Deng.ttf" })
        {
            var full = Path.Combine(fontsDir, candidate);
            if (File.Exists(full))
            {
                return full;
            }
        }

        return null;
    }

    public static string LoadEmbeddedChineseDictionaryJson()
    {
        var asm = typeof(Dlss5OrchestratorService).Assembly;
        using var stream = asm.GetManifestResourceStream(EmbeddedZhDictionaryResourceName);
        if (stream is not null)
        {
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }

        var fallbackDisk = Path.Combine(AppContext.BaseDirectory, "extensions-i18n-zh-CN.json");
        if (File.Exists(fallbackDisk))
        {
            return File.ReadAllText(fallbackDisk, Encoding.UTF8);
        }

        throw new FileNotFoundException($"找不到内置中文汉化词典资源：{EmbeddedZhDictionaryResourceName}");
    }

    public static string? SyncOverlayChineseDictionaryFile(string activeWorkspaceDir, bool enableChinese)
    {
        Directory.CreateDirectory(activeWorkspaceDir);
        var dictPath = Path.Combine(activeWorkspaceDir, OverlayI18nDictionaryFileName);
        if (!enableChinese)
        {
            if (File.Exists(dictPath))
            {
                File.Delete(dictPath);
            }
            return null;
        }

        var json = LoadEmbeddedChineseDictionaryJson();
        File.WriteAllText(dictPath, json, new UTF8Encoding(false));
        return dictPath;
    }

    public static string PatchOrCreateOptiScalerIni(
        string templateText,
        GraphicsRouteSpec route,
        string activeWorkspaceDir,
        bool enableChineseOverlay = false,
        string? chineseFontPath = null,
        MultiFrameGenMode multiFrameGen = MultiFrameGenMode.GameDefault,
        GpuArchitectureTier gpuTier = GpuArchitectureTier.NvidiaBlackwellRtx50)
    {
        var isAmd = route.TargetVendor == GpuVendor.Amd;
        var useZhFont = enableChineseOverlay && !string.IsNullOrWhiteSpace(chineseFontPath);
        var menuMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["OverlayMenu"] = "true",
            ["ShortcutKey"] = "45", // VK_INSERT (avoids Project Bunny F10)
            ["UseHQFont"] = useZhFont ? "true" : "auto",
            ["TTFFontPath"] = useZhFont ? chineseFontPath! : "auto",
            ["FontSize"] = useZhFont ? "16.0" : "auto"
        };

        var spoofingMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Dxgi"] = isAmd ? "true" : "auto",
            ["StreamlineSpoofing"] = "auto",
            ["SpoofHAGS"] = "auto",
            ["SpoofedVendorId"] = "auto",
            ["SpoofedDeviceId"] = "auto",
            ["SpoofedGPUName"] = "auto"
        };

        var effectiveMultiFrameGen = SupportsMultiFrameGen(route)
            ? multiFrameGen
            : MultiFrameGenMode.GameDefault;

        var frameGenMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Enabled"] = "auto",
            ["FGInput"] = "auto",
            ["FGOutput"] = "auto",
            ["AutoMultiplier"] = "auto",
            ["AutoMultiplierTarget"] = "auto",
            ["Meter"] = effectiveMultiFrameGen == MultiFrameGenMode.GameDefault ? "auto" : "true"
        };

        var dlssgMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["OverrideInterpolationCount"] = "auto",
            ["OverrideForceDMFG"] = "auto"
        };

        var xefgMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["InterpolationCount"] = "auto"
        };

        var mfgUnlockMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["XeFG"] = "auto",
            ["RTX40"] = "auto",
            ["RTX2030"] = "auto"
        };

        if (effectiveMultiFrameGen != MultiFrameGenMode.GameDefault)
        {
            if (gpuTier == GpuArchitectureTier.NvidiaBlackwellRtx50 && !isAmd)
            {
                // Native NVIDIA Blackwell Streamline 2.12 DLSS-G Multi-Frame Generation (2x..6x + Dynamic AutoMultiplier)
                if (effectiveMultiFrameGen == MultiFrameGenMode.AutoDynamic)
                {
                    frameGenMap["AutoMultiplier"] = "true";
                    frameGenMap["AutoMultiplierTarget"] = "0";
                    dlssgMap["OverrideInterpolationCount"] = "auto";
                    dlssgMap["OverrideForceDMFG"] = "false";
                }
                else
                {
                    var interpCount = Math.Clamp((int)effectiveMultiFrameGen - 1, 1, 5); // 1=2x .. 5=6x
                    frameGenMap["AutoMultiplier"] = "false";
                    dlssgMap["OverrideInterpolationCount"] = interpCount.ToString();
                    dlssgMap["OverrideForceDMFG"] = "false";
                }
            }
            else if (gpuTier == GpuArchitectureTier.NvidiaAdaRtx40 && effectiveMultiFrameGen == MultiFrameGenMode.Mfg2x && !isAmd)
            {
                // Native NVIDIA Ada RTX 40 2x DLSS-G
                frameGenMap["AutoMultiplier"] = "false";
                dlssgMap["OverrideInterpolationCount"] = "1";
                dlssgMap["OverrideForceDMFG"] = "false";
            }
            else
            {
                // Universal Cross-Vendor HUD-less Multi-Frame Generation (RTX 40 >=3x, RTX 30/20, AMD RedOtter fallback, Intel):
                // Uses ZZZ's built-in libxess_fg.dll + Streamline HUD-less dlssg input + in-memory DXGI RTX 5080 spoofing (zero HKLM registry changes!)
                var xefgInterp = effectiveMultiFrameGen switch
                {
                    MultiFrameGenMode.Mfg2x => 1,
                    MultiFrameGenMode.Mfg3x or MultiFrameGenMode.AutoDynamic => 2,
                    _ => 3 // XeFG caps at 3 generated frames = 4x MFG
                };

                frameGenMap["Enabled"] = "true";
                frameGenMap["FGInput"] = "dlssg";
                frameGenMap["FGOutput"] = "xefg";
                frameGenMap["AutoMultiplier"] = "false";
                xefgMap["InterpolationCount"] = xefgInterp.ToString();

                mfgUnlockMap["XeFG"] = "true";
                mfgUnlockMap["RTX40"] = gpuTier == GpuArchitectureTier.NvidiaAdaRtx40 ? "detect" : "auto";
                mfgUnlockMap["RTX2030"] = gpuTier is GpuArchitectureTier.NvidiaAmpereRtx30 or GpuArchitectureTier.NvidiaTuringRtx20
                    ? "detect"
                    : "auto";

                spoofingMap["Dxgi"] = "true";
                spoofingMap["StreamlineSpoofing"] = "true";
                spoofingMap["SpoofHAGS"] = "true";
                spoofingMap["SpoofedVendorId"] = "0x10de";
                spoofingMap["SpoofedDeviceId"] = "0x2c02";
                spoofingMap["SpoofedGPUName"] = "NVIDIA GeForce RTX 5080";
            }
        }

        var nestedOptiDir = Path.Combine(activeWorkspaceDir, "OptiScaler");
        var optiDllPath = Directory.Exists(nestedOptiDir) ? nestedOptiDir : activeWorkspaceDir;

        var overrides = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Menu"] = menuMap,
            ["FrameGen"] = frameGenMap,
            ["DLSSG"] = dlssgMap,
            ["XeFG"] = xefgMap,
            ["MFGUnlock"] = mfgUnlockMap,
            ["Libraries"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["OptiDllPath"] = optiDllPath,
                ["NvngxFeaturePath"] = activeWorkspaceDir
            },
            ["Spoofing"] = spoofingMap,
            ["Upscalers"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["Dx12Upscaler"] = isAmd ? "fsr31" : "dlss"
            },
            ["Log"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["LogToFile"] = "true",
                ["LogLevel"] = "2"
            }
        };

        if (route.RouteId.Equals(GpuCapabilityService.RouteNvidiaNativeOptiScaler, StringComparison.OrdinalIgnoreCase))
        {
            overrides["DlssNr"] = new(StringComparer.OrdinalIgnoreCase)
            {
                ["Enabled"] = "true",
                ["CacheEnabled"] = "true",
                ["CacheInterval"] = "1",
                ["PreSr"] = "true",
                ["WorkingScale"] = "0.67",
                ["JbuUpsample"] = "true",
                ["CacheRefreshBlend"] = "1.0",
                ["WhitePointSource"] = "3"
            };
        }

        if (string.IsNullOrWhiteSpace(templateText))
        {
            var sb = new StringBuilder();
            sb.AppendLine("; Auto-generated by Project Bunny DX12 Mod Manager (Isolated Workspace)");
            foreach (var (sec, kvMap) in overrides)
            {
                sb.AppendLine($"[{sec}]");
                foreach (var (k, v) in kvMap)
                {
                    sb.AppendLine($"{k}={v}");
                }
                sb.AppendLine();
            }
            return sb.ToString();
        }

        var outLines = new List<string>();
        string? currentSection = null;
        var writtenSections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var writtenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void FlushRemainingKeysForCurrentSection()
        {
            if (currentSection is null || !overrides.TryGetValue(currentSection, out var secOverrides))
            {
                return;
            }
            writtenSections.Add(currentSection);
            foreach (var (k, v) in secOverrides)
            {
                var tag = $"{currentSection}.{k}";
                if (writtenKeys.Add(tag))
                {
                    outLines.Add($"{k}={v}");
                }
            }
        }

        foreach (var rawLine in templateText.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']') && trimmed.Length > 2)
            {
                FlushRemainingKeysForCurrentSection();
                currentSection = trimmed[1..^1].Trim();
                outLines.Add(rawLine);
                continue;
            }

            if (currentSection is not null
                && overrides.TryGetValue(currentSection, out var secMap))
            {
                // Match either active `Key=...` or commented `; Key=...` in upstream template!
                var m = Regex.Match(rawLine, @"^\s*;?\s*([A-Za-z0-9_]+)\s*=");
                if (m.Success && secMap.TryGetValue(m.Groups[1].Value, out var replacementVal))
                {
                    var keyName = m.Groups[1].Value;
                    var tag = $"{currentSection}.{keyName}";
                    if (writtenKeys.Add(tag))
                    {
                        outLines.Add($"{keyName}={replacementVal}");
                    }
                    continue;
                }
            }

            outLines.Add(rawLine);
        }

        FlushRemainingKeysForCurrentSection();

        foreach (var (sec, secOverrides) in overrides)
        {
            if (writtenSections.Contains(sec))
            {
                continue;
            }
            outLines.Add(string.Empty);
            outLines.Add($"[{sec}]");
            foreach (var (k, v) in secOverrides)
            {
                outLines.Add($"{k}={v}");
            }
        }

        return string.Join("\r\n", outLines) + "\r\n";
    }

    private static int RemoveManagedEntriesOnly(AppSettings settings) =>
        settings.ExtraDllEntries.RemoveAll(e => !string.IsNullOrWhiteSpace(e.ManagedByExtensionId));

    private void CleanupActiveWorkspace()
    {
        var activeDir = _catalog.ActiveWorkspaceRoot;
        if (Directory.Exists(activeDir))
        {
            try
            {
                Directory.Delete(activeDir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup if a file handle is still releasing.
            }
        }
    }

    private void SaveManifest(ExtensionStateManifest manifest)
    {
        Directory.CreateDirectory(_catalog.ExtensionsRoot);
        var path = Path.Combine(_catalog.ExtensionsRoot, StateManifestFileName);
        File.WriteAllText(path, JsonSerializer.Serialize(manifest, JsonOptions), new UTF8Encoding(false));
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir, List<string> copiedFiles)
    {
        if (!Directory.Exists(sourceDir))
        {
            return;
        }

        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var dest = Path.Combine(destDir, Path.GetFileName(file));
            SafeCopyFile(file, dest);
            copiedFiles.Add(dest);
        }

        foreach (var sub in Directory.GetDirectories(sourceDir))
        {
            var destSub = Path.Combine(destDir, Path.GetFileName(sub));
            CopyDirectoryRecursive(sub, destSub, copiedFiles);
        }
    }

    private static void SafeCopyFile(string sourcePath, string destPath)
    {
        try
        {
            File.Copy(sourcePath, destPath, overwrite: true);
        }
        catch (IOException) when (File.Exists(destPath))
        {
            // If the exact same binary (e.g. nvngx_dlssnr.dll) is already in place with matching size, reuse it.
            var srcLen = new FileInfo(sourcePath).Length;
            var dstLen = new FileInfo(destPath).Length;
            if (srcLen == dstLen && srcLen > 0)
            {
                return;
            }
            throw;
        }
    }

    private static string BuildSafeReShadeIni(string activeDir, string presetPath, string? chineseFontPath = null)
    {
        var shadersDir = Path.Combine(activeDir, "reshade-shaders", "Shaders");
        var texturesDir = Path.Combine(activeDir, "reshade-shaders", "Textures");
        var fontLine = !string.IsNullOrWhiteSpace(chineseFontPath)
            ? $"\r\nFont={chineseFontPath}"
            : string.Empty;
        return $"""
            ; Auto-generated by Project Bunny DX12 Mod Manager (Isolated Workspace)
            ; KeyOverlay = 45 (Insert) so F10 remains dedicated to Project Bunny Mod Hot Reload.
            [GENERAL]
            AddonSearchPaths={activeDir}
            EffectSearchPaths={shadersDir},{activeDir}
            TextureSearchPaths={texturesDir},{activeDir}
            IntermediateCachePath={Path.Combine(activeDir, "cache")}
            PresetPath={presetPath}
            SkipTutorial=1{fontLine}

            [INPUT]
            ForceShortcutModifiers=1
            KeyOverlay=45,0,0,0
            """;
    }

    private static void StageAmdWeightsIntoWorkspace(string sourceWeightsRoot, string activeDir, List<string> generatedFiles)
    {
        foreach (var singleFile in new[] { "LmxxfNrRuntime.pak", "dlssnr_on_amd_weights.bin" })
        {
            var src = Path.Combine(sourceWeightsRoot, singleFile);
            if (File.Exists(src))
            {
                var dest = Path.Combine(activeDir, singleFile);
                if (!File.Exists(dest))
                {
                    SafeCopyFile(src, dest);
                    generatedFiles.Add(dest);
                }
            }
        }

        var srcDlssnrDir = Path.Combine(sourceWeightsRoot, "dlssnr-amd");
        if (Directory.Exists(srcDlssnrDir))
        {
            CopyDirectoryRecursive(srcDlssnrDir, Path.Combine(activeDir, "dlssnr-amd"), generatedFiles);
        }
    }

    private static string BuildDefaultReShadePresetIni(string activeDir)
    {
        var feedFx = Path.Combine(activeDir, "reshade-shaders", "Shaders", "DLSS5_Feed.fx");
        if (File.Exists(feedFx))
        {
            return """
              PreprocessorDefinitions=DLSS5_MV_PROVIDER=5
              Techniques=DLSS5_Feed@DLSS5_Feed.fx
              TechniqueSorting=DLSS5_Feed@DLSS5_Feed.fx
              """;
        }

        var amdFeedFx = Path.Combine(activeDir, "AMD_Neural_Feed.fx");
        var amdFeedInShaders = Path.Combine(activeDir, "reshade-shaders", "Shaders", "AMD_Neural_Feed.fx");
        if (File.Exists(amdFeedFx) || File.Exists(amdFeedInShaders))
        {
            return """
              Techniques=AMD_Neural_Feed@AMD_Neural_Feed.fx
              TechniqueSorting=AMD_Neural_Feed@AMD_Neural_Feed.fx
              """;
        }

        return string.Empty;
    }
}
