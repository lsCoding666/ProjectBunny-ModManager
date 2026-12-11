using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProjectBunny.App.Localization;
using ProjectBunny.App.Services;
using ProjectBunny.Core.Models;

namespace ProjectBunny.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly AppState _state;
    private readonly DispatcherTimer _pollTimer;

    public MainWindowViewModel(AppState state)
    {
        _state = state;
        _state.SettingsChanged += () => _ = RefreshStatusAsync();
        _state.Downloads.DownloadCompleted += (_, _) => UpdateDownloadSummary();
        Loc.LanguageChanged += OnLanguageChanged;

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _pollTimer.Tick += (_, _) => _ = RefreshStatusAsync();
        _pollTimer.Start();

        _ = RefreshStatusAsync();
    }

    [ObservableProperty] private bool _isGameRunning;
    [ObservableProperty] private bool _isHotReloadReady;
    [ObservableProperty] private bool _isGameDirValid;
    [ObservableProperty] private bool _hasV3GateWarning;
    [ObservableProperty] private string _gameStatusText = Loc.Pick("未配置游戏目录", "Game folder not configured");
    [ObservableProperty] private string _launchButtonText = Loc.Pick("启动游戏", "Launch Game");
    [ObservableProperty] private string _v3StatusBadge = string.Empty;
    [ObservableProperty] private string _activeDownloadSummary = string.Empty;

    [RelayCommand]
    public async Task RefreshStatusAsync()
    {
        var gameDir = _state.Settings.GameDirectory;
        var report = await Task.Run(() => _state.ModService.InspectHealth(gameDir));

        IsGameDirValid = report.IsValid;
        IsGameRunning = report.RunningGamePids.Count > 0;
        IsHotReloadReady = report.IsHotReloadReady;
        HasV3GateWarning = report.NeedsRuntimeInstall || (report.IsValid && (!report.HasNativePaletteGate || report.HasForwardSlashIncludes));

        if (!report.HasGameExe)
        {
            GameStatusText = string.IsNullOrWhiteSpace(gameDir)
                ? Loc.Pick("请先在「设置」或首页配置游戏目录", "Configure the game folder in Settings or Installed Mods")
                : Loc.Pick("游戏目录未找到 ZenlessZoneZero.exe", "ZenlessZoneZero.exe not found in game folder");
            LaunchButtonText = Loc.Pick("启动游戏", "Launch Game");
            V3StatusBadge = string.Empty;
        }
        else if (report.NeedsRuntimeInstall)
        {
            GameStatusText = IsGameRunning
                ? Loc.Pick($"绝区零运行中 (PID {string.Join(",", report.RunningGamePids)})", $"ZZZ Running (PID {string.Join(",", report.RunningGamePids)})")
                : Loc.Pick("未就绪 · 需要安装或替换 Project Bunny d3d12.dll", "Not Ready · Install or replace Project Bunny d3d12.dll");
            LaunchButtonText = IsGameRunning ? Loc.Pick("切换至游戏", "Focus Game") : Loc.Pick("启动游戏", "Launch Game");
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
            GameStatusText = IsHotReloadReady
                ? Loc.Pick($"绝区零运行中 (PID {pidLabel}) · 热重载就绪", $"ZZZ Running (PID {pidLabel}) · Hot Reload Ready")
                : Loc.Pick($"绝区零运行中 (PID {pidLabel})", $"ZZZ Running (PID {pidLabel})");
            LaunchButtonText = Loc.Pick("切换至游戏", "Focus Game");
            V3StatusBadge = FormatV3StatusBadge(report);
        }
        else
        {
            GameStatusText = Loc.Pick("绝区零未运行 · 就绪", "ZZZ Idle · Ready");
            LaunchButtonText = Loc.Pick("启动游戏", "Launch Game");
            V3StatusBadge = FormatV3StatusBadge(report);
        }

        UpdateDownloadSummary();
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
        var dir = _state.Settings.GameDirectory;
        var args = _state.Settings.GameLaunchArguments;
        var admin = _state.Settings.LaunchGameAsAdmin;
        var forceD3d12 = _state.Settings.ForceD3d12Launch;

        var result = await Task.Run(() => _state.Launcher.LaunchGame(dir, args, admin, forceD3d12));
        _state.Notify(
            result.Success ? Loc.Pick("启动游戏", "Launch Game") : Loc.Pick("无法启动游戏", "Launch Failed"),
            result.Message,
            isError: !result.Success);
        await Task.Delay(500);
        await RefreshStatusAsync();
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
    }

    public void Dispose()
    {
        Loc.LanguageChanged -= OnLanguageChanged;
        _pollTimer.Stop();
    }
}
