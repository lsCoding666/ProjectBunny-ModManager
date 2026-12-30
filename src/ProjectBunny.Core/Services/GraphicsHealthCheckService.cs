using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ProjectBunny.Core.Models;

namespace ProjectBunny.Core.Services;

public sealed class GraphicsHealthCheckService
{
    public const string LegacyCleanupsFolderName = "legacy-cleanups";
    public const string CleanupManifestFileName = "cleanup-manifest.json";

    private static readonly string[] KnownWildGameRootFileNames =
    [
        "dxgi.dll",
        "d3d11.dll",
        "ReShade64.dll",
        "ReShade32.dll",
        "ReShade.ini",
        "ReShade.log",
        "OptiScaler.dll",
        "OptiScaler.ini",
        "OptiScaler.log",
        "fakenvapi.dll",
        "fakenvapi.ini",
        "dlss5-feed.addon64",
        "deep-fried-chicken.addon64",
        "renodx-dlss5.addon64",
        "renodx-dlss.addon64",
        "OpenNR.addon64",
        "dlssnr-amd.asi",
        "nvngx_dlssnr.dll",
        "dlssg_sm86.ini"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly GpuCapabilityService _gpuService;
    private readonly GraphicsExtensionCatalogService _catalogService;
    private readonly Dlss5OrchestratorService _orchestrator;
    private readonly DllInjectionService _injectionService;
    private readonly ProjectBunnyRuntimeService _runtimeService;
    private readonly string _cleanupsRoot;

    public GraphicsHealthCheckService(
        GpuCapabilityService? gpuService = null,
        GraphicsExtensionCatalogService? catalogService = null,
        Dlss5OrchestratorService? orchestrator = null,
        DllInjectionService? injectionService = null,
        ProjectBunnyRuntimeService? runtimeService = null,
        string? customCleanupsRoot = null)
    {
        _gpuService = gpuService ?? new GpuCapabilityService();
        _catalogService = catalogService ?? new GraphicsExtensionCatalogService();
        _injectionService = injectionService ?? new DllInjectionService();
        _orchestrator = orchestrator ?? new Dlss5OrchestratorService(_catalogService, _injectionService);
        _runtimeService = runtimeService ?? new ProjectBunnyRuntimeService();
        _cleanupsRoot = !string.IsNullOrWhiteSpace(customCleanupsRoot)
            ? Path.GetFullPath(customCleanupsRoot)
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Dx12ModService.StoreFolder,
                LegacyCleanupsFolderName);
    }

    public string CleanupsRoot => _cleanupsRoot;

    public GraphicsHealthReport RunHealthCheck(AppSettings settings, GpuCapabilityReport? cachedGpuReport = null)
    {
        var items = new List<HealthCheckItem>();
        var gameDir = settings.GameDirectory?.Trim() ?? string.Empty;
        var hasValidGameDir = !string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir);

        // 1. DX12 Launch Argument Check
        var finalArgs = GameLauncherService.BuildLaunchArguments(settings.GameLaunchArguments, settings.ForceD3d12Launch);
        var hasDx12Arg = finalArgs.Contains("-use-d3d12", StringComparison.OrdinalIgnoreCase)
            || finalArgs.Contains("-force-d3d12", StringComparison.OrdinalIgnoreCase);

        items.Add(hasDx12Arg
            ? new HealthCheckItem(
                "dx12-arg",
                "DX12 启动参数 (-use-d3d12)",
                "DX12 Launch Flag (-use-d3d12)",
                HealthCheckSeverity.Pass,
                $"已启用 DX12 启动参数（{finalArgs}）。",
                $"DX12 launch flag active ({finalArgs}).")
            : new HealthCheckItem(
                "dx12-arg",
                "DX12 启动参数 (-use-d3d12)",
                "DX12 Launch Flag (-use-d3d12)",
                HealthCheckSeverity.Error,
                "当前未开启「强制 DX12 (-use-d3d12)」，Project Bunny 与 DX12 DLSS 5 均要求以 DX12 模式启动。",
                "Force DX12 (-use-d3d12) is disabled; both Project Bunny and DX12 DLSS 5 require DirectX 12."));

        // 2. Project Bunny d3d12.dll Coexistence Version Check
        if (!hasValidGameDir)
        {
            items.Add(new HealthCheckItem(
                "game-dir",
                "《绝区零》游戏目录",
                "Zenless Zone Zero Game Folder",
                HealthCheckSeverity.Error,
                "尚未设置有效的《绝区零》游戏目录。",
                "A valid Zenless Zone Zero game directory is not configured."));
        }
        else
        {
            var gameD3d12 = Path.Combine(gameDir, "d3d12.dll");
            var bundledSource = _runtimeService.FindBundledRuntimeSource();
            var gameKind = ProjectBunnyRuntimeService.IdentifyDllFile(gameD3d12);
            var supportsCoexist = ProjectBunnyRuntimeService.SupportsExtraLibrariesCoexistenceFile(gameD3d12);

            if (supportsCoexist)
            {
                items.Add(new HealthCheckItem(
                    "pb-runtime",
                    "Project Bunny d3d12.dll 共存运行时",
                    "Project Bunny d3d12.dll Coexistence Runtime",
                    HealthCheckSeverity.Pass,
                    "游戏目录已安装支持 [System] extra_libraries 与 ReShade/OptiScaler 共存的新版 d3d12.dll。",
                    "Installed d3d12.dll supports [System] extra_libraries and ReShade/OptiScaler coexistence."));
            }
            else if (gameKind == RuntimeDllKind.ProjectBunnyV3)
            {
                var bundledHint = !string.IsNullOrWhiteSpace(bundledSource)
                    ? "管理器内置新版 d3d12.dll 已就绪：请先完全退出《绝区零》，然后点击「启动游戏」自动完成升级。"
                    : "当前游戏目录 d3d12.dll 为旧版 v3，建议升级至包含 extra_libraries 共存补丁的版本。";
                items.Add(new HealthCheckItem(
                    "pb-runtime",
                    "Project Bunny d3d12.dll 共存运行时",
                    "Project Bunny d3d12.dll Coexistence Runtime",
                    HealthCheckSeverity.Warning,
                    bundledHint,
                    "Game folder d3d12.dll predates the extra_libraries coexistence patch. Exit the game and relaunch to auto-upgrade."));
            }
            else
            {
                items.Add(new HealthCheckItem(
                    "pb-runtime",
                    "Project Bunny d3d12.dll 共存运行时",
                    "Project Bunny d3d12.dll Coexistence Runtime",
                    HealthCheckSeverity.Warning,
                    "游戏目录当前处于原版状态或未安装 Project Bunny d3d12.dll，正常点击「启动游戏」时将自动部署。",
                    "Project Bunny d3d12.dll is currently stashed or not installed; launching Modded mode will deploy it automatically."));
            }
        }

        // 3. Wild Conflicting Legacy Files in Game Root
        var wildFiles = hasValidGameDir ? ScanWildGameRootFiles(gameDir) : [];
        if (wildFiles.Count > 0)
        {
            var names = string.Join(", ", wildFiles);
            items.Add(new HealthCheckItem(
                "wild-files",
                "游戏根目录历史野生残留检测",
                "Legacy Conflicting Files in Game Root",
                HealthCheckSeverity.Warning,
                $"在游戏根目录发现 {wildFiles.Count} 个可能抢占代理链或导致冲突的历史残留文件（{names}）。强烈建议点击「一键安全归档残留」移至外部备份仓。",
                $"Found {wildFiles.Count} legacy graphics proxy/config files in the game root ({names}) that may hijack or break DLL loading. Use 1-Click Safe Archive.",
                CanAutoCleanup: true));
        }
        else if (hasValidGameDir)
        {
            items.Add(new HealthCheckItem(
                "wild-files",
                "游戏根目录纯净度",
                "Game Root Cleanliness",
                HealthCheckSeverity.Pass,
                "游戏根目录无野生 dxgi.dll / ReShade / OptiScaler 残留文件。",
                "No conflicting dxgi.dll / ReShade / OptiScaler files found in the game root."));
        }

        // 4. GPU & Multi-GPU Check
        var gpu = cachedGpuReport ?? _gpuService.DetectSystemCapabilities();
        if (gpu.PrimaryAdapter is null)
        {
            items.Add(new HealthCheckItem(
                "gpu-tier",
                "显卡硬件架构检测",
                "GPU Hardware Architecture",
                HealthCheckSeverity.Warning,
                gpu.SummaryZh,
                gpu.SummaryEn));
        }
        else
        {
            items.Add(new HealthCheckItem(
                "gpu-tier",
                "显卡硬件架构检测",
                "GPU Hardware Architecture",
                gpu.SupportsDlss5 ? HealthCheckSeverity.Pass : HealthCheckSeverity.Warning,
                gpu.SummaryZh,
                gpu.SummaryEn));
        }

        if (gpu.IsHybridMultiGpu)
        {
            items.Add(new HealthCheckItem(
                "hybrid-gpu",
                "双显卡（核显 + 独显）环境提示",
                "Hybrid Multi-GPU Advisory",
                HealthCheckSeverity.Warning,
                "检测到核显 + 独显并存：请确认已在 Windows 图形设置中将 ZenlessZoneZero.exe 绑定到高性能独显。",
                "Hybrid iGPU + dGPU detected: ensure ZenlessZoneZero.exe is assigned to the High-Performance GPU in Windows Graphics Settings."));
        }

        // 5. Active Route & Extra DLL Injection Plan Check
        var plan = _injectionService.BuildInjectionPlan(settings, hasValidGameDir ? gameDir : null);
        if (!string.IsNullOrWhiteSpace(settings.ActiveGraphicsRouteId))
        {
            var missing = _orchestrator.CheckMissingPrerequisites(settings.ActiveGraphicsRouteId, hasValidGameDir ? gameDir : null);
            items.Add(missing.Count == 0
                ? new HealthCheckItem(
                    "active-route",
                    "内置图形增强路线完整性",
                    "Active Graphics Route Integrity",
                    HealthCheckSeverity.Pass,
                    $"当前激活路线（{settings.ActiveGraphicsRouteId}）所需组件齐全。",
                    $"All components for active route ({settings.ActiveGraphicsRouteId}) are ready.")
                : new HealthCheckItem(
                    "active-route",
                    "内置图形增强路线完整性",
                    "Active Graphics Route Integrity",
                    HealthCheckSeverity.Error,
                    "当前激活路线存在缺失项：" + string.Join("；", missing),
                    "Active route has missing prerequisites: " + string.Join("; ", missing)));
        }

        if (plan.Warnings.Count > 0)
        {
            items.Add(new HealthCheckItem(
                "injection-plan",
                "附加 DLL 队列与互斥预检",
                "Extra DLL Queue & Mutex Preflight",
                HealthCheckSeverity.Warning,
                string.Join("；", plan.Warnings),
                string.Join("; ", plan.Warnings)));
        }
        else if (plan.MasterEnabled && (plan.RuntimeChainEntries.Count + plan.ExternalEntries.Count) > 0)
        {
            items.Add(new HealthCheckItem(
                "injection-plan",
                "附加 DLL 队列与互斥预检",
                "Extra DLL Queue & Mutex Preflight",
                HealthCheckSeverity.Pass,
                $"共就绪 {plan.RuntimeChainEntries.Count} 项内链加载 + {plan.ExternalEntries.Count} 项外部注入，64 位 PE 校验与互斥检查全部通过。",
                $"Ready: {plan.RuntimeChainEntries.Count} runtime-chain + {plan.ExternalEntries.Count} external DLL(s); x64 PE and mutex checks passed."));
        }

        var (statusZh, statusEn) = InspectRuntimeLogEvidence(settings, hasValidGameDir ? gameDir : null);
        var healthy = items.All(i => i.Severity != HealthCheckSeverity.Error);
        return new GraphicsHealthReport(
            DateTimeOffset.Now,
            healthy,
            statusZh,
            statusEn,
            items,
            wildFiles);
    }

    public static IReadOnlyList<string> ScanWildGameRootFiles(string gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
        {
            return [];
        }

        var found = new List<string>();
        foreach (var name in KnownWildGameRootFileNames)
        {
            if (File.Exists(Path.Combine(gameDirectory, name)))
            {
                found.Add(name);
            }
        }

        // Only flag dinput8.dll when paired with standalone dlssg_sm86 (which explicitly conflicts with OptiScaler)
        var hasDlssgSm86 = File.Exists(Path.Combine(gameDirectory, "dlssg_sm86.ini"))
            || Directory.Exists(Path.Combine(gameDirectory, "dlssg_sm86"));
        if (hasDlssgSm86 && File.Exists(Path.Combine(gameDirectory, "dinput8.dll")) && !found.Contains("dinput8.dll", StringComparer.OrdinalIgnoreCase))
        {
            found.Add("dinput8.dll");
        }

        return found;
    }

    public ModOperationResult ArchiveWildGameRootFiles(string gameDirectory)
    {
        var wildFiles = ScanWildGameRootFiles(gameDirectory);
        if (wildFiles.Count == 0)
        {
            return new ModOperationResult(true, "游戏根目录非常干净，无需归档野生残留文件。");
        }

        var backupId = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss");
        var backupDir = Path.Combine(_cleanupsRoot, backupId);
        Directory.CreateDirectory(backupDir);

        var manifest = new LegacyCleanupManifest
        {
            BackupId = backupId,
            GameDirectory = Path.GetFullPath(gameDirectory.Trim()),
            ArchivedAt = DateTimeOffset.Now
        };

        try
        {
            foreach (var rel in wildFiles)
            {
                var src = Path.Combine(manifest.GameDirectory, rel);
                if (!File.Exists(src))
                {
                    continue;
                }

                var dst = Path.Combine(backupDir, rel);
                var sizeBytes = new FileInfo(src).Length;
                File.Move(src, dst, overwrite: true);
                manifest.Files.Add(new ArchivedWildFileEntry
                {
                    RelativePath = rel,
                    ArchivedFullPath = dst,
                    SizeBytes = sizeBytes
                });
            }

            File.WriteAllText(
                Path.Combine(backupDir, CleanupManifestFileName),
                JsonSerializer.Serialize(manifest, JsonOptions),
                new UTF8Encoding(false));

            return new ModOperationResult(
                true,
                $"已将 {manifest.Files.Count} 个野生残留文件安全归档至备份仓（ID: {backupId}），随时可一键还原。");
        }
        catch (Exception ex)
        {
            return new ModOperationResult(
                false,
                $"归档残留文件失败（若《绝区零》正在运行，请先退出游戏再清理锁定的 DLL）：{ex.Message}");
        }
    }

    public ModOperationResult RestoreLatestArchivedWildFiles(string gameDirectory)
    {
        if (!Directory.Exists(_cleanupsRoot))
        {
            return new ModOperationResult(false, "尚无历史残留归档记录可还原。");
        }

        var latestManifestPath = Directory.GetDirectories(_cleanupsRoot)
            .OrderByDescending(Path.GetFileName)
            .Select(d => Path.Combine(d, CleanupManifestFileName))
            .FirstOrDefault(File.Exists);

        if (string.IsNullOrWhiteSpace(latestManifestPath))
        {
            return new ModOperationResult(false, "未找到有效的归档清单文件。");
        }

        try
        {
            var manifest = JsonSerializer.Deserialize<LegacyCleanupManifest>(
                File.ReadAllText(latestManifestPath, Encoding.UTF8),
                JsonOptions);
            if (manifest is null || manifest.Files.Count == 0)
            {
                return new ModOperationResult(false, "归档清单为空。");
            }

            var targetDir = !string.IsNullOrWhiteSpace(gameDirectory) && Directory.Exists(gameDirectory)
                ? Path.GetFullPath(gameDirectory.Trim())
                : manifest.GameDirectory;

            var restored = 0;
            foreach (var item in manifest.Files)
            {
                if (!File.Exists(item.ArchivedFullPath))
                {
                    continue;
                }

                var dest = Path.Combine(targetDir, item.RelativePath);
                File.Move(item.ArchivedFullPath, dest, overwrite: true);
                restored++;
            }

            var backupFolder = Path.GetDirectoryName(latestManifestPath)!;
            Directory.Delete(backupFolder, recursive: true);

            return new ModOperationResult(true, $"已将 {restored} 个文件从归档备份（{manifest.BackupId}）还原回游戏目录。");
        }
        catch (Exception ex)
        {
            return new ModOperationResult(false, $"还原归档文件失败：{ex.Message}");
        }
    }

    public ModOperationResult ExportDiagnosticBundle(
        string outputZipPath,
        AppSettings settings,
        GpuCapabilityReport? cachedGpu = null)
    {
        try
        {
            var gpu = cachedGpu ?? _gpuService.DetectSystemCapabilities();
            var health = RunHealthCheck(settings, gpu);
            var utf8NoBom = new UTF8Encoding(false);

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputZipPath))!);
            if (File.Exists(outputZipPath))
            {
                File.Delete(outputZipPath);
            }

            using var fs = new FileStream(outputZipPath, FileMode.CreateNew, FileAccess.Write);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

            WriteTextZipEntry(zip, "gpu-capability.json", RedactUserPaths(JsonSerializer.Serialize(gpu, JsonOptions)), utf8NoBom);
            WriteTextZipEntry(zip, "health-report.json", RedactUserPaths(JsonSerializer.Serialize(health, JsonOptions)), utf8NoBom);

            var stateFile = Path.Combine(_catalogService.ExtensionsRoot, Dlss5OrchestratorService.StateManifestFileName);
            if (File.Exists(stateFile))
            {
                WriteTextZipEntry(zip, "extension-state.json", RedactUserPaths(File.ReadAllText(stateFile, Encoding.UTF8)), utf8NoBom);
            }

            var gameDir = settings.GameDirectory?.Trim();
            if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
            {
                TryAddRedactedTextFile(zip, Path.Combine(gameDir, "d3dx.ini"), "game/d3dx.ini", utf8NoBom);
                TryAddRedactedTextFile(zip, Path.Combine(gameDir, "d3d12_log.txt"), "logs/game_d3d12_log.txt", utf8NoBom);
                TryAddRedactedTextFile(zip, Path.Combine(gameDir, "ReShade.log"), "logs/game_ReShade.log", utf8NoBom);
                TryAddRedactedTextFile(zip, Path.Combine(gameDir, "OptiScaler.log"), "logs/game_OptiScaler.log", utf8NoBom);
            }

            var activeDir = _catalogService.ActiveWorkspaceRoot;
            if (Directory.Exists(activeDir))
            {
                foreach (var logPath in Directory.GetFiles(activeDir, "*.log"))
                {
                    TryAddRedactedTextFile(zip, logPath, $"logs/isolated_{Path.GetFileName(logPath)}", utf8NoBom);
                }
                foreach (var iniPath in Directory.GetFiles(activeDir, "*.ini"))
                {
                    TryAddRedactedTextFile(zip, iniPath, $"isolated/{Path.GetFileName(iniPath)}", utf8NoBom);
                }
            }

            return new ModOperationResult(true, $"已导出脱敏图形诊断包：{outputZipPath}");
        }
        catch (Exception ex)
        {
            return new ModOperationResult(false, $"导出诊断包失败：{ex.Message}");
        }
    }

    private (string Zh, string En) InspectRuntimeLogEvidence(AppSettings settings, string? gameDirectory)
    {
        if (!settings.EnableExtraDllInjection || settings.ExtraDllEntries.Count(e => e.Enabled) == 0)
        {
            return ("附加 DLL 注入总开关当前未开启", "Extra DLL injection master switch is currently off");
        }

        var candidateLogs = new List<string>();
        if (Directory.Exists(_catalogService.ActiveWorkspaceRoot))
        {
            candidateLogs.AddRange(Directory.GetFiles(_catalogService.ActiveWorkspaceRoot, "*.log"));
        }

        foreach (var entry in settings.ExtraDllEntries.Where(e => e.Enabled))
        {
            var dir = Path.GetDirectoryName(DllInjectionService.ResolveEntryFullPath(entry.DllPath, gameDirectory));
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                candidateLogs.Add(Path.Combine(dir, "ReShade.log"));
                candidateLogs.Add(Path.Combine(dir, "OptiScaler.log"));
                candidateLogs.Add(Path.Combine(dir, "dlss5-feed.log"));
            }
        }

        if (!string.IsNullOrWhiteSpace(gameDirectory) && Directory.Exists(gameDirectory))
        {
            candidateLogs.Add(Path.Combine(gameDirectory, "ReShade.log"));
            candidateLogs.Add(Path.Combine(gameDirectory, "OptiScaler.log"));
            candidateLogs.Add(Path.Combine(gameDirectory, "dlss5-feed.log"));
        }

        var recentLog = candidateLogs
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(File.Exists)
            .Select(p => new FileInfo(p))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .FirstOrDefault();

        if (recentLog is not null && (DateTimeOffset.UtcNow - recentLog.LastWriteTimeUtc) < TimeSpan.FromHours(6))
        {
            return (
                $"最近检测到插件运行日志：{recentLog.Name}（更新于 {recentLog.LastWriteTime:HH:mm:ss}）",
                $"Detected recent plugin log: {recentLog.Name} (updated {recentLog.LastWriteTime:HH:mm:ss})");
        }

        return (
            "待启动验证（启动游戏后若未呼出面板，可在列表将注入模式从「内链加载」一键切换为「外部远程线程」重试）",
            "Awaiting in-game verification (if overlay does not appear after launch, switch mode from Runtime Chain to External Remote Thread)");
    }

    private static string RedactUserPaths(string text)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(userProfile))
        {
            return text;
        }

        var escapedSlash = userProfile.Replace('\\', '/');
        var escapedJson = userProfile.Replace("\\", "\\\\");
        return text
            .Replace(escapedJson, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase)
            .Replace(userProfile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase)
            .Replace(escapedSlash, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
    }

    private static void WriteTextZipEntry(ZipArchive zip, string entryName, string content, Encoding encoding)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var stream = entry.Open();
        var bytes = encoding.GetBytes(content);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static void TryAddRedactedTextFile(ZipArchive zip, string filePath, string entryName, Encoding encoding)
    {
        if (!File.Exists(filePath))
        {
            return;
        }

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var text = reader.ReadToEnd();
            WriteTextZipEntry(zip, entryName, RedactUserPaths(text), encoding);
        }
        catch
        {
            // Ignore locked or unreadable log file.
        }
    }
}
