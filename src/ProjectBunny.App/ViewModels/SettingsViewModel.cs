using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using ProjectBunny.App.Services;
using ProjectBunny.Core.GameBanana;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace ProjectBunny.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly AppState _state;

    public SettingsViewModel(AppState state)
    {
        _state = state;
        LoadFromSettings();
        CliExecutablePath = Path.Combine(AppContext.BaseDirectory, "pbmm.exe");
        RefreshCliPathState();
    }

    public IReadOnlyList<string> ThemeOptions { get; } = ["Dark", "Light", "System"];
    public IReadOnlyList<string> NsfwOptions { get; } = ["Blur", "Hide", "Show"];
    public IReadOnlyList<GbSortOption> SortOptions => GameBananaConstants.SortOptions;

    [ObservableProperty] private string _gameDirectory = string.Empty;
    [ObservableProperty] private string _pendingModsDirectory = string.Empty;
    [ObservableProperty] private string _gameLaunchArguments = string.Empty;
    [ObservableProperty] private bool _forceD3d12Launch = true;
    [ObservableProperty] private bool _launchGameAsAdmin;
    [ObservableProperty] private bool _deletePendingAfterImport;
    [ObservableProperty] private string _selectedTheme = "Dark";
    [ObservableProperty] private string _selectedNsfwMode = "Blur";
    [ObservableProperty] private GbSortOption _selectedDefaultSort = GameBananaConstants.SortOptions[0];
    [ObservableProperty] private string _httpProxy = string.Empty;
    [ObservableProperty] private string _runtimeDownloadUrl = AppSettings.DefaultRuntimeDownloadUrl;
    [ObservableProperty] private string _imageCacheSizeText = "计算中…";
    [ObservableProperty] private string _cliExecutablePath = string.Empty;
    [ObservableProperty] private bool _isCliOnUserPath;
    [ObservableProperty] private bool _canAddCliToUserPath = true;
    [ObservableProperty] private string _cliPathButtonText = "加入用户 PATH";

    // Runtime (d3d12.dll) management state
    [ObservableProperty] private string _runtimeStatusSummary = "未检查";
    [ObservableProperty] private string _bundledRuntimeBadge = "未内置离线 d3d12.dll";
    [ObservableProperty] private bool _hasBundledRuntime;
    [ObservableProperty] private bool _canInstallRuntime;
    [ObservableProperty] private bool _canInstallBundledRuntime;
    [ObservableProperty] private bool _canUninstallRuntime;
    [ObservableProperty] private bool _isRuntimeBusy;

    // Health diagnostic flags
    [ObservableProperty] private string _diagSummary = "未检查";
    [ObservableProperty] private bool _hasGameExe;
    [ObservableProperty] private bool _hasD3d12Dll;
    [ObservableProperty] private bool _hasD3dxIni;
    [ObservableProperty] private bool _hasNativePaletteGate;
    [ObservableProperty] private bool _hasReserveDirectDrawSlots;
    [ObservableProperty] private bool _hasForwardSlashIncludes;
    [ObservableProperty] private bool _canRepairV3;
    [ObservableProperty] private bool _isGameDirValid;
    [ObservableProperty] private bool _isCaptureModeConfigured;
    [ObservableProperty] private bool _isTogglingCaptureMode;
    [ObservableProperty] private string _captureModeStatusText = "未检查";

    public string EffectiveLaunchCommandPreview =>
        $"ZenlessZoneZero.exe {GameLauncherService.BuildLaunchArguments(GameLaunchArguments, ForceD3d12Launch)}".Trim();

    partial void OnGameLaunchArgumentsChanged(string value) => OnPropertyChanged(nameof(EffectiveLaunchCommandPreview));
    partial void OnForceD3d12LaunchChanged(bool value) => OnPropertyChanged(nameof(EffectiveLaunchCommandPreview));

    public void LoadFromSettings()
    {
        var s = _state.Settings;
        GameDirectory = s.GameDirectory;
        PendingModsDirectory = s.ResolvedPendingModsDirectory;
        GameLaunchArguments = s.GameLaunchArguments;
        ForceD3d12Launch = s.ForceD3d12Launch;
        LaunchGameAsAdmin = s.LaunchGameAsAdmin;
        DeletePendingAfterImport = s.DeletePendingAfterImport;
        SelectedTheme = s.Theme;
        SelectedNsfwMode = s.NsfwFilterMode;
        SelectedDefaultSort = SortOptions.FirstOrDefault(x => x.Key == s.DefaultSort) ?? SortOptions[0];
        HttpProxy = s.HttpProxy;
        RuntimeDownloadUrl = s.ResolvedRuntimeDownloadUrl;
        OnPropertyChanged(nameof(EffectiveLaunchCommandPreview));
        RefreshCacheSize();
        _ = RunDiagnosticsAsync();
    }

    [RelayCommand]
    private void BrowseGameDir()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择包含 ZenlessZoneZero.exe 的游戏目录",
            InitialDirectory = Directory.Exists(GameDirectory) ? GameDirectory : string.Empty
        };
        if (dialog.ShowDialog() == true)
        {
            GameDirectory = dialog.FolderName;
            _ = RunDiagnosticsAsync();
        }
    }

    [RelayCommand]
    private void BrowsePendingDir()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择 PendingMods 待转换目录",
            InitialDirectory = Directory.Exists(PendingModsDirectory) ? PendingModsDirectory : string.Empty
        };
        if (dialog.ShowDialog() == true)
        {
            PendingModsDirectory = dialog.FolderName;
        }
    }

    [RelayCommand]
    private void Save()
    {
        var proxyChanged = !string.Equals(_state.Settings.HttpProxy?.Trim(), HttpProxy?.Trim(), StringComparison.OrdinalIgnoreCase);

        var updated = new AppSettings
        {
            GameDirectory = GameDirectory.Trim(),
            PendingModsDirectory = string.IsNullOrWhiteSpace(PendingModsDirectory)
                ? _state.SettingsService.Profile.DefaultPendingModsDirectory
                : PendingModsDirectory.Trim(),
            GameLaunchArguments = (GameLaunchArguments ?? string.Empty).Trim(),
            ForceD3d12Launch = ForceD3d12Launch,
            LaunchGameAsAdmin = LaunchGameAsAdmin,
            DeletePendingAfterImport = DeletePendingAfterImport,
            Theme = SelectedTheme,
            NsfwFilterMode = SelectedNsfwMode,
            DefaultSort = SelectedDefaultSort.Key,
            HttpProxy = (HttpProxy ?? string.Empty).Trim(),
            RuntimeDownloadUrl = string.IsNullOrWhiteSpace(RuntimeDownloadUrl)
                ? AppSettings.DefaultRuntimeDownloadUrl
                : RuntimeDownloadUrl.Trim(),
            CharacterCatalogPath = _state.Settings.CharacterCatalogPath,
            ItemsPerPage = _state.Settings.ItemsPerPage,
            AutoCheckV3Gate = _state.Settings.AutoCheckV3Gate
        };

        _state.SaveSettings(updated, rebuildNetworkClient: proxyChanged);
        ApplyTheme(SelectedTheme);
        _state.Notify("设置已保存", "所有配置已持久化并生效。");
        _ = RunDiagnosticsAsync();
    }

    [RelayCommand]
    public async Task RunDiagnosticsAsync()
    {
        var report = await Task.Run(() => _state.ModService.InspectHealth(GameDirectory));
        var rt = await Task.Run(() => _state.Runtime.InspectStatus(GameDirectory, RuntimeDownloadUrl));
        HasGameExe = report.HasGameExe;
        HasD3d12Dll = report.HasD3d12Dll;
        HasD3dxIni = report.HasD3dxIni;
        HasNativePaletteGate = report.HasNativePaletteGate;
        HasReserveDirectDrawSlots = report.HasReserveDirectDrawSlots;
        HasForwardSlashIncludes = report.HasForwardSlashIncludes;
        IsGameDirValid = report.IsValid;
        IsCaptureModeConfigured = report.IsCaptureModeConfigured;
        CanRepairV3 = report.IsValid && (!report.HasNativePaletteGate || !report.HasReserveDirectDrawSlots || report.HasForwardSlashIncludes);
        CaptureModeStatusText = BuildCaptureModeStatusText(report);
        DiagSummary = report.Issues.Count == 0
            ? "所有 DX12 v3 门控与路径规范检查均通过。"
            : string.Join("\n", report.Issues.Select(i => "• " + i));

        HasBundledRuntime = rt.HasBundledRuntime;
        CanInstallRuntime = rt.HasGameExe && !IsRuntimeBusy;
        CanInstallBundledRuntime = rt.HasGameExe && rt.HasBundledRuntime && !IsRuntimeBusy;
        CanUninstallRuntime = rt.HasGameExe && rt.IsInstalled && !IsRuntimeBusy;
        BundledRuntimeBadge = rt.HasBundledRuntime
            ? $"内置离线包可用：{rt.BundledRuntimeVersion ?? "d3d12.dll"}（SHA-256: {rt.BundledRuntimeSha256?[..12]}…）"
            : "当前发布目录未内置 runtime\\d3d12.dll，可使用在线下载或选择本地 DLL/ZIP 安装。";
        RuntimeStatusSummary = BuildRuntimeStatusSummary(rt);
    }

    private static string BuildRuntimeStatusSummary(RuntimeStatusInfo rt)
    {
        if (!rt.HasGameExe)
        {
            return "请先选择包含 ZenlessZoneZero.exe 的游戏目录。";
        }

        if (!rt.IsInstalled)
        {
            return "游戏目录尚未安装 Project Bunny d3d12.dll（点击下方按钮可一键安装并生成标准 v3 d3dx.ini）。";
        }

        var sizeMb = rt.InstalledDllSize / 1024.0 / 1024.0;
        var shortSha = string.IsNullOrEmpty(rt.InstalledDllSha256) ? "未知" : rt.InstalledDllSha256[..Math.Min(12, rt.InstalledDllSha256.Length)];
        var kindLabel = rt.InstalledDllKind switch
        {
            RuntimeDllKind.ProjectBunnyV3 => "✓ Project Bunny DX12 v3",
            RuntimeDllKind.ProjectBunnyLegacy => "⚠ 旧版 Project Bunny（缺少 v3 PreSkin / NativePaletteViews，建议更新）",
            RuntimeDllKind.ThirdPartyOrUnknown => "⚠ 非 Project Bunny 的 d3d12.dll（可能是其他代理 DLL，建议安装替换并自动备份）",
            _ => "未安装"
        };
        var matchText = rt.HasBundledRuntime && rt.InstalledDllKind == RuntimeDllKind.ProjectBunnyV3
            ? (rt.MatchesBundled ? " · 与内置版本一致" : " · 与内置版本不同")
            : string.Empty;
        var iniText = rt.HasD3dxIni ? "d3dx.ini 已就绪" : "缺少 d3dx.ini（重新安装会自动生成）";
        return $"{kindLabel}（{sizeMb:F2} MB，SHA-256: {shortSha}…{matchText}）· {iniText}";
    }

    [RelayCommand]
    private async Task InstallBundledRuntimeAsync()
    {
        if (IsRuntimeBusy) return;
        var bundled = _state.Runtime.FindBundledRuntimeSource();
        if (string.IsNullOrWhiteSpace(bundled))
        {
            _state.Notify("未找到内置运行时", "发布目录 runtime\\ 下没有 d3d12.dll，请使用在线下载或选择本地文件。", isError: true);
            return;
        }
        await ExecuteRuntimeInstallFromLocalAsync(bundled);
    }

    [RelayCommand]
    private async Task InstallLocalRuntimeAsync()
    {
        if (IsRuntimeBusy) return;
        var dialog = new OpenFileDialog
        {
            Title = "选择 Project Bunny d3d12.dll 或发布包 ZIP",
            Filter = "Project Bunny 运行时 (*.dll;*.zip)|*.dll;*.zip|d3d12.dll|d3d12.dll|ZIP 压缩包|*.zip"
        };
        if (dialog.ShowDialog() == true)
        {
            await ExecuteRuntimeInstallFromLocalAsync(dialog.FileName);
        }
    }

    [RelayCommand]
    private async Task DownloadAndInstallRuntimeAsync()
    {
        if (IsRuntimeBusy) return;
        IsRuntimeBusy = true;
        UpdateRuntimeButtons();
        string? tempFile = null;
        try
        {
            var url = string.IsNullOrWhiteSpace(RuntimeDownloadUrl)
                ? AppSettings.DefaultRuntimeDownloadUrl
                : RuntimeDownloadUrl.Trim();
            _state.Notify("正在下载运行时", $"正在从 {url} 拉取 Project Bunny d3d12.dll…");
            var (downloaded, label) = await _state.Runtime.DownloadRuntimeToTempAsync(url, HttpProxy);
            tempFile = downloaded;

            var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "runtime-install",
                GameDirectory = GameDirectory,
                Target = downloaded,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath
            });
            _state.Notify(
                res.Success ? $"在线安装完成 ({label})" : "安装失败",
                res.Message,
                isError: !res.Success);
        }
        catch (Exception ex)
        {
            _state.Notify("下载或安装失败", ex.Message, isError: true);
        }
        finally
        {
            if (!string.IsNullOrEmpty(tempFile))
            {
                try
                {
                    var dir = Path.GetDirectoryName(tempFile);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                }
                catch
                {
                    // Ignore cleanup errors.
                }
            }
            IsRuntimeBusy = false;
            await RunDiagnosticsAsync();
        }
    }

    [RelayCommand]
    private async Task UninstallRuntimeAsync()
    {
        if (IsRuntimeBusy) return;
        IsRuntimeBusy = true;
        UpdateRuntimeButtons();
        try
        {
            var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "runtime-uninstall",
                GameDirectory = GameDirectory,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath
            });
            _state.Notify(res.Success ? "已卸载加载器" : "卸载失败", res.Message, isError: !res.Success);
        }
        finally
        {
            IsRuntimeBusy = false;
            await RunDiagnosticsAsync();
        }
    }

    private async Task ExecuteRuntimeInstallFromLocalAsync(string localPath)
    {
        IsRuntimeBusy = true;
        UpdateRuntimeButtons();
        try
        {
            var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "runtime-install",
                GameDirectory = GameDirectory,
                Target = localPath,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath
            });
            _state.Notify(res.Success ? "运行时安装完成" : "安装失败", res.Message, isError: !res.Success);
        }
        finally
        {
            IsRuntimeBusy = false;
            await RunDiagnosticsAsync();
        }
    }

    private void UpdateRuntimeButtons()
    {
        CanInstallRuntime = HasGameExe && !IsRuntimeBusy;
        CanInstallBundledRuntime = HasGameExe && HasBundledRuntime && !IsRuntimeBusy;
        CanUninstallRuntime = HasGameExe && HasD3d12Dll && !IsRuntimeBusy;
    }

    private static string BuildCaptureModeStatusText(GameHealthReport report)
    {
        if (!report.IsValid)
        {
            return "请先配置有效的游戏目录。";
        }

        if (report.IsCaptureModeConfigured)
        {
            var modStateHint = report.ActiveModCount > 0
                ? $"⚠ 当前仍有 {report.ActiveModCount} 个 Mod 挂载，进图易崩溃，建议重新点击开启安全隔离或关闭抓帧。"
                : report.SuspendedCaptureModCount > 0
                    ? $"已安全暂挂 {report.SuspendedCaptureModCount} 个 Mod（关闭抓帧后自动恢复）。"
                    : "当前无挂载 Mod（纯净抓帧环境）。";

            if (report.RunningGamePids.Count == 0)
            {
                return $"已开启安全抓帧模式（NativePaletteViews = 0，ReserveSlots = 0，hunting = 2）；{modStateHint}下次启动游戏即可抓帧。";
            }

            if (report.LiveFrameCaptureReady == true)
            {
                return $"抓帧模式已生效（可直接 F8 / MCP 抓帧）；{modStateHint}抓帧完成后请关闭以恢复满血 v3 性能。";
            }

            return $"配置已开启抓帧模式，但当前运行中的游戏仍为 v3 性能模式；{modStateHint}请重启游戏使抓帧模式生效。";
        }

        if (report.RunningGamePids.Count > 0 && report.LiveFrameCaptureReady == true)
        {
            return "抓帧模式已关闭（d3dx.ini 已恢复 NativePaletteViews = 1），下次重启游戏后恢复满血 v3 性能。";
        }

        return "当前为标准 v3 高性能模式（descriptor_native_palette_views = 1，抓帧已关闭）。";
    }

    [RelayCommand]
    private async Task ToggleCaptureModeAsync()
    {
        if (!IsGameDirValid || IsTogglingCaptureMode)
        {
            return;
        }

        IsTogglingCaptureMode = true;
        try
        {
            var enableCapture = !IsCaptureModeConfigured;
            var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
            {
                Action = enableCapture ? "capture-mode-on" : "capture-mode-off",
                GameDirectory = GameDirectory,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath
            });
            _state.Notify(
                res.Success ? (enableCapture ? "已开启安全抓帧模式" : "已关闭抓帧模式") : "切换抓帧模式失败",
                res.Message,
                isError: !res.Success);
            _state.RaiseInstalledModsChanged();
            await RunDiagnosticsAsync();
        }
        finally
        {
            IsTogglingCaptureMode = false;
        }
    }

    [RelayCommand]
    private async Task RepairV3Async()
    {
        var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
        {
            Action = "repair-v3",
            GameDirectory = GameDirectory,
            CharacterCatalogPath = _state.Settings.CharacterCatalogPath
        });
        _state.Notify(res.Success ? "修复完成" : "修复失败", res.Message, isError: !res.Success);
        await RunDiagnosticsAsync();
    }

    [RelayCommand]
    private void ClearImageCache()
    {
        _state.ImageCache.ClearCache();
        RefreshCacheSize();
        _state.Notify("缓存已清理", "GameBanana 图片磁盘缓存已清空。");
    }

    [RelayCommand]
    private void CopyCliPath()
    {
        Clipboard.SetText(CliExecutablePath);
        _state.Notify("已复制路径", CliExecutablePath);
    }

    [RelayCommand]
    private void AddCliToUserPath()
    {
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var (success, _, message) = RuntimeRegistryService.AddDirectoryToUserPath(baseDir);
        RefreshCliPathState();
        _state.Notify(success ? "用户 PATH 已更新" : "更新 PATH 失败", message, isError: !success);
    }

    private void RefreshCliPathState()
    {
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        IsCliOnUserPath = RuntimeRegistryService.IsDirectoryOnUserPath(baseDir);
        CanAddCliToUserPath = !IsCliOnUserPath;
        CliPathButtonText = IsCliOnUserPath ? "已在用户 PATH 中" : "加入用户 PATH";
    }

    private void RefreshCacheSize()
    {
        var bytes = _state.ImageCache.GetCacheSizeBytes();
        ImageCacheSizeText = GbModFile.FormatBytes(bytes);
    }

    public static void ApplyTheme(string theme)
    {
        var appTheme = theme switch
        {
            "Light" => ApplicationTheme.Light,
            "System" => ApplicationThemeManager.GetSystemTheme() == SystemTheme.Light
                ? ApplicationTheme.Light
                : ApplicationTheme.Dark,
            _ => ApplicationTheme.Dark
        };
        ApplicationThemeManager.Apply(appTheme, WindowBackdropType.Mica, updateAccent: true);
    }
}
