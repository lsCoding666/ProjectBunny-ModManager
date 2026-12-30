using System.IO;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProjectBunny.App.Localization;
using ProjectBunny.App.Services;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;

namespace ProjectBunny.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly AppState _state;
    private readonly DispatcherTimer _pollTimer;
    private string? _autoRestoreGameDir;
    private bool _autoRestoreSawRunning;
    private DateTimeOffset _autoRestoreArmedAt;
    private bool _isAutoRestoring;
    private bool _wasGameRunning;
    private DateTimeOffset _gameSessionStartedUtc;
    private bool _isCheckingCrash;

    public MainWindowViewModel(AppState state)
    {
        _state = state;
        _state.SettingsChanged += () => _ = RefreshStatusAsync();
        _state.InputProtectionChanged += () => _ = RefreshStatusAsync();
        _state.Downloads.DownloadCompleted += (_, _) => UpdateDownloadSummary();
        Loc.LanguageChanged += OnLanguageChanged;

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _pollTimer.Tick += (_, _) => _ = RefreshStatusAsync();
        _pollTimer.Start();

        _ = RefreshStatusAsync();
        _ = CheckAppUpdateSilentlyAsync();
        _ = SyncProfilesSilentlyAsync();
    }

    [ObservableProperty] private bool _isGameRunning;
    [ObservableProperty] private bool _isHotReloadReady;
    [ObservableProperty] private bool _isGameDirValid;
    [ObservableProperty] private bool _hasV3GateWarning;
    [ObservableProperty] private bool _isLaunchBusy;
    [ObservableProperty] private bool _isModKeysLocked;
    [ObservableProperty] private bool _isTogglingModKeysLock;
    [ObservableProperty] private string _modKeysLockButtonText = Loc.Pick("锁定 Mod 按键", "Lock Mod Keys");
    [ObservableProperty] private string _gameStatusText = Loc.Pick("未配置游戏目录", "Game folder not configured");
    [ObservableProperty] private string _launchButtonText = Loc.Pick("Mod 版本启动", "Launch Modded");
    [ObservableProperty] private string _v3StatusBadge = string.Empty;
    [ObservableProperty] private string _activeDownloadSummary = string.Empty;
    [ObservableProperty] private string _appVersionBadge = $"v{AppUpdateService.GetCurrentVersion()}";
    [ObservableProperty] private bool _isUpdateBannerVisible;
    [ObservableProperty] private string _updateBannerText = string.Empty;
    [ObservableProperty] private bool _isAutoUpdating;
    [ObservableProperty] private bool _hasDirectUpdateAsset;
    private AppUpdateCheckResult? _latestUpdateResult;
    private string? _updateReleaseUrl;

    public bool CanRunAppAutoUpdate => !IsAutoUpdating && HasDirectUpdateAsset;
    partial void OnIsAutoUpdatingChanged(bool value) => OnPropertyChanged(nameof(CanRunAppAutoUpdate));
    partial void OnHasDirectUpdateAssetChanged(bool value) => OnPropertyChanged(nameof(CanRunAppAutoUpdate));

    public bool CanLaunchModGame => !IsLaunchBusy;
    public bool CanLaunchVanillaGame => !IsLaunchBusy && !IsGameRunning;
    public bool CanToggleModKeysLock => IsGameDirValid && !IsTogglingModKeysLock;

    partial void OnIsGameRunningChanged(bool value) => OnPropertyChanged(nameof(CanLaunchVanillaGame));
    partial void OnIsGameDirValidChanged(bool value) => OnPropertyChanged(nameof(CanToggleModKeysLock));
    partial void OnIsTogglingModKeysLockChanged(bool value) => OnPropertyChanged(nameof(CanToggleModKeysLock));
    partial void OnIsModKeysLockedChanged(bool value)
    {
        ModKeysLockButtonText = value
            ? Loc.Pick("已锁定 Mod 按键", "Mod Keys Locked")
            : Loc.Pick("锁定 Mod 按键", "Lock Mod Keys");
    }
    partial void OnIsLaunchBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanLaunchModGame));
        OnPropertyChanged(nameof(CanLaunchVanillaGame));
    }

    [RelayCommand]
    public async Task RefreshStatusAsync()
    {
        var gameDir = _state.Settings.GameDirectory;
        var report = await Task.Run(() => _state.ModService.InspectHealth(gameDir));

        IsGameDirValid = report.IsValid;
        IsGameRunning = report.RunningGamePids.Count > 0;
        IsHotReloadReady = report.IsHotReloadReady;
        HasV3GateWarning = report.NeedsRuntimeInstall || (report.IsValid && (!report.HasNativePaletteGate || report.HasForwardSlashIncludes));
        var effectiveLocked = report.IsValid && (report.LiveModKeysLocked ?? report.IsModKeysLockedConfigured);
        IsModKeysLocked = effectiveLocked;
        ModKeysLockButtonText = effectiveLocked
            ? Loc.Pick("已锁定 Mod 按键", "Mod Keys Locked")
            : Loc.Pick("锁定 Mod 按键", "Lock Mod Keys");

        if (!report.HasGameExe)
        {
            GameStatusText = string.IsNullOrWhiteSpace(gameDir)
                ? Loc.Pick("请先在「设置」或首页配置游戏目录", "Configure the game folder in Settings or Installed Mods")
                : Loc.Pick("游戏目录未找到 ZenlessZoneZero.exe", "ZenlessZoneZero.exe not found in game folder");
            LaunchButtonText = Loc.Pick("Mod 版本启动", "Launch Modded");
            V3StatusBadge = string.Empty;
        }
        else if (report.NeedsRuntimeInstall)
        {
            GameStatusText = IsGameRunning
                ? Loc.Pick($"绝区零运行中 (PID {string.Join(",", report.RunningGamePids)})", $"ZZZ Running (PID {string.Join(",", report.RunningGamePids)})")
                : Loc.Pick("未就绪 · 需要安装或替换 Project Bunny d3d12.dll", "Not Ready · Install or replace Project Bunny d3d12.dll");
            LaunchButtonText = IsGameRunning ? Loc.Pick("切换至游戏", "Focus Game") : Loc.Pick("Mod 版本启动", "Launch Modded");
            V3StatusBadge = report.InstalledDllKind switch
            {
                RuntimeDllKind.ThirdPartyOrUnknown => Loc.Pick("非 Project Bunny DLL", "Non-ProjectBunny DLL"),
                RuntimeDllKind.ProjectBunnyLegacy => Loc.Pick("旧版 DLL (需升级)", "Legacy DLL (Upgrade)"),
                RuntimeDllKind.Missing => Loc.Pick("未安装 d3d12.dll", "Missing d3d12.dll"),
                _ => Loc.Pick("缺少 d3dx.ini", "Missing d3dx.ini")
            };
        }
        else if (IsGameRunning)
        {
            var pidLabel = string.Join(",", report.RunningGamePids);
            var modeTag = report.HasD3d12Dll
                ? (IsHotReloadReady ? Loc.Pick(" · 热重载就绪", " · Hot Reload Ready") : string.Empty)
                : Loc.Pick(" · 原版模式", " · Vanilla Mode");
            GameStatusText = Loc.Pick($"绝区零运行中 (PID {pidLabel}){modeTag}", $"ZZZ Running (PID {pidLabel}){modeTag}");
            LaunchButtonText = Loc.Pick("切换至游戏", "Focus Game");
            V3StatusBadge = report.HasD3d12Dll
                ? FormatV3StatusBadge(report)
                : Loc.Pick("原版模式运行中", "Vanilla Running");
        }
        else if (report.HasStashedRuntime)
        {
            GameStatusText = Loc.Pick("绝区零未运行 · 原版纯净态", "ZZZ Idle · Vanilla State");
            LaunchButtonText = Loc.Pick("Mod 版本启动", "Launch Modded");
            V3StatusBadge = Loc.Pick("原版态 (DLL 已暂存)", "Vanilla (DLL Stashed)");
        }
        else
        {
            GameStatusText = Loc.Pick("绝区零未运行 · Mod 就绪", "ZZZ Idle · Mod Ready");
            LaunchButtonText = Loc.Pick("Mod 版本启动", "Launch Modded");
            V3StatusBadge = FormatV3StatusBadge(report);
        }

        UpdateDownloadSummary();
        await CheckCrashOnExitAsync(IsGameRunning, gameDir);
        await CheckAutoRestoreOnExitAsync(IsGameRunning);
    }

    private async Task CheckCrashOnExitAsync(bool isRunning, string gameDir)
    {
        if (isRunning)
        {
            if (!_wasGameRunning)
            {
                _wasGameRunning = true;
                _gameSessionStartedUtc = DateTimeOffset.UtcNow;
            }
            return;
        }

        if (!_wasGameRunning)
        {
            return;
        }

        _wasGameRunning = false;
        var sessionStart = _gameSessionStartedUtc;

        if (!_state.Settings.EnableCrashReportPrompt
            || _isCheckingCrash
            || string.IsNullOrWhiteSpace(gameDir)
            || !Directory.Exists(gameDir))
        {
            return;
        }

        _isCheckingCrash = true;
        try
        {
            // Give Windows Error Reporting / Unity CrashHandler ~2s to flush EventID 1000 & error.log.
            await Task.Delay(2000);
            if (_state.Launcher.GetRunningGamePids().Count > 0)
            {
                return;
            }

            var detection = await Task.Run(() =>
            {
                var mods = _state.ModService.ListMods(gameDir);
                return _state.CrashReports.DetectCrashAfterExit(
                    gameDir,
                    sessionStart,
                    mods,
                    AppUpdateService.GetCurrentVersion());
            });

            if (detection is null)
            {
                return;
            }

            var p = detection.Payload;
            var sizeKb = detection.EstimatedJsonBytes / 1024.0;
            var isHang = p.IsApplicationHang == true && string.IsNullOrWhiteSpace(p.FaultModule);
            var moduleLine = string.IsNullOrWhiteSpace(p.FaultModule)
                ? (isHang ? Loc.Pick("无响应挂起 (Application Hang)", "Application Hang (Not Responding)") : Loc.Pick("未知模块", "Unknown"))
                : (string.IsNullOrWhiteSpace(p.FaultModuleVersion) ? p.FaultModule : $"{p.FaultModule} ({p.FaultModuleVersion})");
            var codeLine = string.IsNullOrWhiteSpace(p.ExceptionCode)
                ? (isHang ? "EventID 1002" : Loc.Pick("无异常码", "N/A"))
                : p.ExceptionCode;

            var headlineZh = isHang
                ? "检测到《绝区零》刚才无响应挂起并被结束，是否将脱敏后的诊断摘要上传给开发者用于排查？"
                : "检测到《绝区零》刚才异常崩溃，是否将脱敏后的崩溃摘要上传给开发者用于排查？";
            var headlineEn = isHang
                ? "Zenless Zone Zero appears to have hung and been terminated. Upload a sanitized diagnostic summary to help diagnose it?"
                : "Zenless Zone Zero appears to have crashed. Upload a sanitized crash summary to help diagnose it?";

            var promptText = Loc.Pick(
                $"{headlineZh}\n\n" +
                $"• 崩溃签名：{p.CrashSignature}\n" +
                $"• 故障模块：{moduleLine} ({codeLine})\n" +
                $"• 检测来源：{p.DetectionSource}\n" +
                $"• 已启用 Mod：{p.ActiveModCount} 个\n" +
                $"• Player.log 尾迹：{p.PlayerLogTail?.Count ?? 0} 行（最多 1000 行）\n" +
                $"• 上传体积：约 {sizeKb:F1} KB（仅摘要，已自动隐藏用户名与本地路径，不含完整日志）",
                $"{headlineEn}\n\n" +
                $"• Signature: {p.CrashSignature}\n" +
                $"• Fault Module: {moduleLine} ({codeLine})\n" +
                $"• Source: {p.DetectionSource}\n" +
                $"• Active Mods: {p.ActiveModCount}\n" +
                $"• Player.log tail: {p.PlayerLogTail?.Count ?? 0} line(s) (up to 1000)\n" +
                $"• Payload Size: ~{sizeKb:F1} KB (summary only; user/local paths stripped, no raw logs)");

            var confirm = MessageBox.Show(
                promptText,
                isHang
                    ? Loc.Pick("检测到游戏无响应退出", "Game Hang Detected")
                    : Loc.Pick("检测到游戏崩溃", "Game Crash Detected"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes)
            {
                return;
            }

            var settings = _state.Settings;
            var upload = await _state.CrashReports.UploadAsync(
                p,
                settings.ResolvedCrashReportEndpoint,
                settings.ResolvedProxyMode,
                settings.HttpProxy);

            _state.CrashReportHistory.Append(new CrashReportHistoryRecord(
                UploadedAtUtc: DateTimeOffset.UtcNow.ToString("O"),
                Trigger: "auto",
                Success: upload.Success,
                Deduplicated: upload.Deduplicated,
                ReportId: upload.ReportId,
                StorageKey: upload.StorageKey,
                CrashSignature: p.CrashSignature,
                DetectionSource: p.DetectionSource,
                FaultModule: p.FaultModule,
                FaultModuleVersion: p.FaultModuleVersion,
                Message: upload.Message));

            if (upload.Success)
            {
                var idNote = string.IsNullOrWhiteSpace(upload.ReportId) ? string.Empty : $" (ID: {upload.ReportId})";
                _state.Notify(
                    Loc.Pick("崩溃摘要已上传", "Crash Summary Uploaded"),
                    upload.Deduplicated
                        ? Loc.Pick($"该崩溃特征今日已记录{idNote}，可在「设置与诊断」查看上传记录。", $"This crash signature was already recorded today{idNote}. View history in Settings.")
                        : Loc.Pick($"已成功上传脱敏崩溃摘要{idNote}，可在「设置与诊断」复制编号与日志路径。", $"Sanitized crash summary uploaded{idNote}. Copy ID & path in Settings."));
            }
            else
            {
                _state.Notify(
                    Loc.Pick("崩溃摘要上传失败", "Crash Upload Failed"),
                    upload.Message,
                    isError: true);
            }
        }
        finally
        {
            _isCheckingCrash = false;
        }
    }

    private async Task CheckAutoRestoreOnExitAsync(bool isRunning)
    {
        if (string.IsNullOrWhiteSpace(_autoRestoreGameDir) || _isAutoRestoring)
        {
            return;
        }

        if (isRunning)
        {
            _autoRestoreSawRunning = true;
            return;
        }

        // Wait up to 30s after launch for the game process to appear before disarming.
        if (!_autoRestoreSawRunning)
        {
            if (DateTimeOffset.UtcNow - _autoRestoreArmedAt > TimeSpan.FromSeconds(30))
            {
                _autoRestoreGameDir = null;
            }
            return;
        }

        var targetDir = _autoRestoreGameDir;
        _autoRestoreGameDir = null;
        _autoRestoreSawRunning = false;
        _isAutoRestoring = true;
        try
        {
            await Task.Delay(1500);
            if (_state.Launcher.GetRunningGamePids().Count > 0)
            {
                return;
            }

            var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "runtime-restore-vanilla",
                GameDirectory = targetDir,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath
            });
            _state.Notify(
                res.Success ? Loc.Pick("已自动还原原版 DLL", "Auto-restored Vanilla DLL") : Loc.Pick("自动还原原版 DLL 失败", "Auto-restore Vanilla Failed"),
                res.Message,
                isError: !res.Success);
            await RefreshStatusAsync();
        }
        finally
        {
            _isAutoRestoring = false;
        }
    }

    private static string FormatV3StatusBadge(GameHealthReport report)
    {
        if (report.IsCaptureModeConfigured)
        {
            if (report.RunningGamePids.Count > 0 && report.LiveFrameCaptureReady == true)
            {
                return Loc.Pick("抓帧模式已生效", "Capture Mode Active");
            }
            if (report.RunningGamePids.Count > 0)
            {
                return Loc.Pick("抓帧模式 (需重启生效)", "Capture Mode (Restart Req.)");
            }
            return Loc.Pick("抓帧模式 (下次启动生效)", "Capture Mode (On Next Launch)");
        }

        if (report.RunningGamePids.Count > 0 && report.LiveFrameCaptureReady == true)
        {
            return Loc.Pick("已关闭抓帧 (下次重启生效)", "Capture Off (Restart Req.)");
        }

        return report.HasNativePaletteGate
            ? Loc.Pick("v3 门控正常", "v3 Gates OK")
            : Loc.Pick("v3 门控未开", "v3 Gates Off");
    }

    [RelayCommand]
    private async Task LaunchGameAsync()
    {
        if (IsLaunchBusy) return;
        var dir = _state.Settings.GameDirectory;
        var args = _state.Settings.GameLaunchArguments;
        var admin = _state.Settings.LaunchGameAsAdmin;
        var forceD3d12 = _state.Settings.ForceD3d12Launch;

        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            _state.Notify(
                Loc.Pick("无法启动游戏", "Launch Failed"),
                Loc.Pick("请先在设置或主界面配置游戏目录。", "Configure the game folder in Settings or Installed Mods first."),
                isError: true);
            return;
        }

        IsLaunchBusy = true;
        try
        {
            // If game is already running, just focus the window without touching DLLs.
            var alreadyRunning = await Task.Run(() => _state.Launcher.GetRunningGamePids().Count > 0);
            if (!alreadyRunning)
            {
                var rtStatus = await Task.Run(() => _state.Runtime.InspectStatus(dir));
                var iniPrecheck = await Task.Run(() =>
                {
                    try
                    {
                        var iniPath = Path.Combine(dir, "d3dx.ini");
                        if (!File.Exists(iniPath))
                        {
                            return (MissingLogging: false, MissingIncludeCount: 0);
                        }
                        var iniText = D3dxIniParser.DecodeUtf8(File.ReadAllBytes(iniPath));
                        return (
                            MissingLogging: !D3dxIniParser.HasExplicitLoggingSetting(iniText),
                            MissingIncludeCount: D3dxIniParser.FindMissingIncludes(
                                iniText,
                                dir,
                                Dx12ModService.IsSystemManagedInclude).Count);
                    }
                    catch
                    {
                        return (MissingLogging: false, MissingIncludeCount: 0);
                    }
                });
                var needsPrepare = rtStatus.NeedsInstallOrReplace
                    || !rtStatus.IsInstalled
                    || (rtStatus.HasBundledRuntime && !rtStatus.MatchesBundled)
                    || iniPrecheck.MissingLogging
                    || iniPrecheck.MissingIncludeCount > 0;

                if (needsPrepare)
                {
                    var prep = await _state.Elevation.ExecuteAsync(new WorkerRequest
                    {
                        Action = "runtime-prepare-mod",
                        GameDirectory = dir,
                        CharacterCatalogPath = _state.Settings.CharacterCatalogPath
                    });
                    if (!prep.Success)
                    {
                        _state.Notify(Loc.Pick("准备 Mod 运行时失败", "Prepare Mod Runtime Failed"), prep.Message, isError: true);
                        return;
                    }
                    if (iniPrecheck.MissingIncludeCount > 0)
                    {
                        _state.Notify(
                            Loc.Pick("已自动清理失联引用", "Cleaned Missing Includes"),
                            prep.Message,
                            isError: false);
                    }
                }

                // Sync [System] extra_libraries to d3dx.ini prior to game launch.
                var preLaunchPlan = _state.DllInjection.BuildInjectionPlan(_state.Settings, dir);
                var chainPaths = preLaunchPlan.MasterEnabled
                    ? preLaunchPlan.RuntimeChainEntries.Select(e => e.DllPath).ToList()
                    : [];
                var syncRes = await _state.Elevation.ExecuteAsync(new WorkerRequest
                {
                    Action = "sync-extra-dlls",
                    GameDirectory = dir,
                    ExtraLibraryChainPaths = chainPaths
                });
                if (!syncRes.Success)
                {
                    _state.Notify(
                        Loc.Pick("同步附加 DLL 配置提示", "Extra DLL Sync Notice"),
                        syncRes.Message,
                        isError: true);
                }
            }

            var result = await Task.Run(() => _state.Launcher.LaunchGame(dir, args, admin, forceD3d12));
            if (result.Success && !result.AlreadyRunning)
            {
                var extPlan = _state.DllInjection.BuildInjectionPlan(_state.Settings, dir);
                if (extPlan.MasterEnabled && extPlan.ExternalEntries.Count > 0)
                {
                    await Task.Delay(350);
                    var targetPid = result.ProcessId
                        ?? await Task.Run(() => _state.Launcher.GetRunningGamePids().FirstOrDefault());

                    if (targetPid > 0)
                    {
                        var extRes = await _state.DllInjection.InjectExternalEntriesAsync(targetPid, extPlan.ExternalEntries);
                        if (extRes.AccessDeniedNeedsElevation)
                        {
                            var elevRes = await _state.Elevation.ExecuteAsync(new WorkerRequest
                            {
                                Action = "inject-extra-dlls",
                                GameDirectory = dir,
                                TargetPid = targetPid,
                                ExternalDllEntries = extPlan.ExternalEntries.ToList(),
                                ForceElevation = true
                            });
                            if (!elevRes.Success)
                            {
                                _state.Notify(Loc.Pick("外部 DLL 注入失败", "External DLL Injection Failed"), elevRes.Message, isError: true);
                            }
                        }
                        else if (!extRes.Success)
                        {
                            _state.Notify(Loc.Pick("外部 DLL 注入部分失败", "External DLL Injection Warning"), extRes.Message, isError: true);
                        }
                    }
                }
            }

            if (result.Success && !result.AlreadyRunning && _state.Settings.AutoRestoreVanillaOnExit)
            {
                _autoRestoreGameDir = dir;
                _autoRestoreSawRunning = false;
                _autoRestoreArmedAt = DateTimeOffset.UtcNow;
            }

            _state.Notify(
                result.Success ? Loc.Pick("Mod 版本启动", "Launch Modded") : Loc.Pick("无法启动游戏", "Launch Failed"),
                result.Message,
                isError: !result.Success);
            await Task.Delay(500);
            await RefreshStatusAsync();
        }
        finally
        {
            IsLaunchBusy = false;
        }
    }

    [RelayCommand]
    private async Task LaunchVanillaGameAsync()
    {
        if (IsLaunchBusy) return;
        var dir = _state.Settings.GameDirectory;
        var args = _state.Settings.GameLaunchArguments;
        var admin = _state.Settings.LaunchGameAsAdmin;
        var forceD3d12 = _state.Settings.ForceD3d12Launch;

        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            _state.Notify(
                Loc.Pick("无法启动原版游戏", "Vanilla Launch Failed"),
                Loc.Pick("请先在设置或主界面配置游戏目录。", "Configure the game folder in Settings or Installed Mods first."),
                isError: true);
            return;
        }

        IsLaunchBusy = true;
        try
        {
            var alreadyRunning = await Task.Run(() => _state.Launcher.GetRunningGamePids().Count > 0);
            if (alreadyRunning)
            {
                _state.Notify(
                    Loc.Pick("游戏正在运行", "Game Already Running"),
                    Loc.Pick("请先完全退出《绝区零》，再切换为原版启动。", "Exit Zenless Zone Zero completely before launching Vanilla mode."),
                    isError: true);
                return;
            }

            var dllPath = Path.Combine(dir, ProjectBunnyRuntimeService.DllFileName);
            if (File.Exists(dllPath))
            {
                var restore = await _state.Elevation.ExecuteAsync(new WorkerRequest
                {
                    Action = "runtime-restore-vanilla",
                    GameDirectory = dir,
                    CharacterCatalogPath = _state.Settings.CharacterCatalogPath
                });
                if (!restore.Success)
                {
                    _state.Notify(Loc.Pick("还原原版 DLL 失败", "Restore Vanilla DLL Failed"), restore.Message, isError: true);
                    return;
                }
            }

            // Disarm any previous Mod auto-restore since we are already in vanilla state.
            _autoRestoreGameDir = null;
            _autoRestoreSawRunning = false;

            var result = await Task.Run(() => _state.Launcher.LaunchGame(dir, args, admin, forceD3d12));
            _state.Notify(
                result.Success ? Loc.Pick("原版启动", "Launch Vanilla") : Loc.Pick("无法启动原版游戏", "Vanilla Launch Failed"),
                result.Success
                    ? Loc.Pick($"已还原原版纯净态并启动：{result.Message}", $"Vanilla state restored: {result.Message}")
                    : result.Message,
                isError: !result.Success);
            await Task.Delay(500);
            await RefreshStatusAsync();
        }
        finally
        {
            IsLaunchBusy = false;
        }
    }

    [RelayCommand]
    private async Task TriggerHotReloadAsync()
    {
        var dir = _state.Settings.GameDirectory;
        var result = await Task.Run(() => _state.ModService.TriggerHotReload(dir));
        _state.Notify(
            result.Success ? Loc.Pick("热重载完成", "Hot Reload Complete") : Loc.Pick("热重载提示", "Hot Reload Notice"),
            result.Message,
            isError: !result.Success);
        await RefreshStatusAsync();
    }

    [RelayCommand]
    private async Task ToggleModKeysLockAsync()
    {
        if (!IsGameDirValid || IsTogglingModKeysLock)
        {
            return;
        }

        IsTogglingModKeysLock = true;
        try
        {
            var nextLocked = !IsModKeysLocked;
            var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
            {
                Action = nextLocked ? "mod-keys-lock-on" : "mod-keys-lock-off",
                GameDirectory = _state.Settings.GameDirectory,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath
            });
            _state.Notify(
                res.Success
                    ? (nextLocked ? Loc.Pick("Mod 按键已锁定", "Mod Keys Locked") : Loc.Pick("Mod 按键已解锁", "Mod Keys Unlocked"))
                    : Loc.Pick("切换按键锁定失败", "Toggle Mod Key Lock Failed"),
                res.Message,
                isError: !res.Success);
            _state.RaiseInputProtectionChanged();
            await RefreshStatusAsync();
        }
        finally
        {
            IsTogglingModKeysLock = false;
        }
    }

    private async Task CheckAppUpdateSilentlyAsync()
    {
        try
        {
            await Task.Delay(1800);
            var settings = _state.Settings;
            var result = await _state.AppUpdate.CheckForUpdatesAsync(settings.ResolvedProxyMode, settings.HttpProxy);
            if (result.Success && result.HasUpdate && !string.IsNullOrWhiteSpace(result.LatestVersion))
            {
                _latestUpdateResult = result;
                _updateReleaseUrl = result.ReleaseUrl;
                HasDirectUpdateAsset = !string.IsNullOrWhiteSpace(result.DownloadUrl);
                UpdateBannerText = HasDirectUpdateAsset
                    ? Loc.Pick(
                        $"发现新版 Mod 管理器 v{result.LatestVersion}（当前 v{result.CurrentVersion}），支持一键自动下载并原地更新。",
                        $"New Mod Manager v{result.LatestVersion} is available (current v{result.CurrentVersion}). Click Update Now to install automatically.")
                    : Loc.Pick(
                        $"发现新版 Mod 管理器 v{result.LatestVersion}（当前 v{result.CurrentVersion}），点击查看更新内容与下载链接。",
                        $"New Mod Manager v{result.LatestVersion} is available (current v{result.CurrentVersion}).");
                IsUpdateBannerVisible = true;
            }
        }
        catch
        {
            // Silent startup check: never disrupt offline users.
        }
    }

    [RelayCommand]
    private async Task DownloadAndApplyUpdateAsync()
    {
        if (IsAutoUpdating || _latestUpdateResult is null || string.IsNullOrWhiteSpace(_latestUpdateResult.DownloadUrl))
        {
            _ = OpenUpdateReleaseAsync();
            return;
        }

        var targetDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var confirm = MessageBox.Show(
            Loc.Pick(
                $"即将自动下载 v{_latestUpdateResult.LatestVersion} 并覆盖更新当前目录：\n{targetDir}\n\n更新完成后会自动重启管理器（所有配置与已安装 Mod 均不受影响）。是否继续？",
                $"Download v{_latestUpdateResult.LatestVersion} and update this folder in place?\n{targetDir}\n\nThe manager will restart automatically (settings & mods are preserved)."),
            Loc.Pick("一键自动更新", "Auto-Update Manager"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        IsAutoUpdating = true;
        try
        {
            var settings = _state.Settings;
            var progress = new Progress<(double Percent, string Status)>(p =>
            {
                UpdateBannerText = Loc.Pick(
                    $"正在更新至 v{_latestUpdateResult.LatestVersion}：{p.Status}",
                    $"Updating to v{_latestUpdateResult.LatestVersion}: {p.Status}");
            });

            var staged = await _state.AppUpdate.DownloadAndStageUpdateAsync(
                _latestUpdateResult,
                settings.ResolvedProxyMode,
                settings.HttpProxy,
                progress,
                downloadThreadCount: settings.ResolvedDownloadThreadCount);

            AppUpdateService.LaunchExternalUpdater(
                sourcePayloadDir: staged.PayloadDirectory,
                targetInstallDir: targetDir,
                waitForPid: Environment.ProcessId,
                cleanupStagingRoot: staged.StagingRoot,
                restartTarget: true,
                restartArgs: "--post-upgrade");

            Application.Current.Shutdown(0);
        }
        catch (Exception ex)
        {
            UpdateBannerText = Loc.Pick(
                $"自动更新失败：{ex.Message}（可点击右侧「查看更新」手动下载）",
                $"Auto-update failed: {ex.Message}");
            _state.Notify(Loc.Pick("自动更新失败", "Auto-Update Failed"), ex.Message, isError: true);
        }
        finally
        {
            IsAutoUpdating = false;
        }
    }

    private async Task SyncProfilesSilentlyAsync()
    {
        try
        {
            await Task.Delay(2600);
            var settings = _state.Settings;
            var url = settings.ResolvedProfileIndexUrl;
            if (string.IsNullOrWhiteSpace(url)) return;

            var svc = new CharacterProfileService();
            var res = await svc.SyncFromRemoteIfUpdatedAsync(url, settings.HttpProxy, proxyMode: settings.ResolvedProxyMode);
            if (res.Success && res.DownloadedCount > 0)
            {
                _state.RaiseProfilesChanged();
                _state.Notify(
                    Loc.Pick("角色指纹库已自动更新", "Character Profiles Synced"),
                    Loc.Pick($"已从线上同步 {res.DownloadedCount} 份最新角色指纹。", $"Synced {res.DownloadedCount} character profile(s) in background."));
            }
        }
        catch
        {
            // Silent background sync: never disrupt offline startup.
        }
    }

    [RelayCommand]
    private async Task OpenUpdateReleaseAsync()
    {
        if (_latestUpdateResult is not null)
        {
            var dlg = new Views.UpdateNotesDialog(_latestUpdateResult)
            {
                Owner = Application.Current.MainWindow
            };
            if (dlg.ShowDialog() == true && dlg.RequestAutoUpdate)
            {
                await DownloadAndApplyUpdateAsync();
            }
            return;
        }

        AppState.OpenUrl(string.IsNullOrWhiteSpace(_updateReleaseUrl)
            ? AppUpdateService.DefaultReleasesPageUrl
            : _updateReleaseUrl);
    }

    [RelayCommand]
    private void DismissUpdateBanner()
    {
        IsUpdateBannerVisible = false;
    }

    private void UpdateDownloadSummary()
    {
        var active = _state.Downloads.ActiveCount;
        ActiveDownloadSummary = active > 0
            ? Loc.Pick($"正在下载 {active} 个 Mod", $"Downloading {active} mod(s)")
            : string.Empty;
    }

    private void OnLanguageChanged()
    {
        _ = RefreshStatusAsync();
        _ = CheckAppUpdateSilentlyAsync();
        _ = SyncProfilesSilentlyAsync();
    }

    public void Dispose()
    {
        Loc.LanguageChanged -= OnLanguageChanged;
        _pollTimer.Stop();
    }
}
