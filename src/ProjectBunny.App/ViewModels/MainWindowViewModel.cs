using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _pollTimer.Tick += (_, _) => _ = RefreshStatusAsync();
        _pollTimer.Start();

        _ = RefreshStatusAsync();
    }

    [ObservableProperty] private bool _isGameRunning;
    [ObservableProperty] private bool _isHotReloadReady;
    [ObservableProperty] private bool _isGameDirValid;
    [ObservableProperty] private bool _hasV3GateWarning;
    [ObservableProperty] private string _gameStatusText = "未配置游戏目录";
    [ObservableProperty] private string _launchButtonText = "启动游戏";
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
            GameStatusText = string.IsNullOrWhiteSpace(gameDir) ? "请先在「设置」或首页配置游戏目录" : "游戏目录未找到 ZenlessZoneZero.exe";
            LaunchButtonText = "启动游戏";
            V3StatusBadge = string.Empty;
        }
        else if (report.NeedsRuntimeInstall)
        {
            GameStatusText = IsGameRunning
                ? $"绝区零运行中 (PID {string.Join(",", report.RunningGamePids)})"
                : "未就绪 · 需要安装或替换 Project Bunny d3d12.dll";
            LaunchButtonText = IsGameRunning ? "切换至游戏" : "启动游戏";
            V3StatusBadge = report.InstalledDllKind switch
            {
                RuntimeDllKind.ThirdPartyOrUnknown => "非 Project Bunny DLL",
                RuntimeDllKind.ProjectBunnyLegacy => "旧版 DLL (需升级)",
                RuntimeDllKind.Missing => "未安装 d3d12.dll",
                _ => "缺少 d3dx.ini"
            };
        }
        else if (IsGameRunning)
        {
            var pidLabel = string.Join(",", report.RunningGamePids);
            GameStatusText = IsHotReloadReady
                ? $"绝区零运行中 (PID {pidLabel}) · 热重载就绪"
                : $"绝区零运行中 (PID {pidLabel})";
            LaunchButtonText = "切换至游戏";
            V3StatusBadge = FormatV3StatusBadge(report);
        }
        else
        {
            GameStatusText = "绝区零未运行 · 就绪";
            LaunchButtonText = "启动游戏";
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
                return "抓帧模式已生效";
            }
            if (report.RunningGamePids.Count > 0)
            {
                return "抓帧模式 (需重启生效)";
            }
            return "抓帧模式 (下次启动生效)";
        }

        if (report.RunningGamePids.Count > 0 && report.LiveFrameCaptureReady == true)
        {
            return "已关闭抓帧 (下次重启生效)";
        }

        return report.HasNativePaletteGate ? "v3 门控正常" : "v3 门控未开";
    }

    [RelayCommand]
    private async Task LaunchGameAsync()
    {
        var dir = _state.Settings.GameDirectory;
        var args = _state.Settings.GameLaunchArguments;
        var admin = _state.Settings.LaunchGameAsAdmin;
        var forceD3d12 = _state.Settings.ForceD3d12Launch;

        var result = await Task.Run(() => _state.Launcher.LaunchGame(dir, args, admin, forceD3d12));
        _state.Notify(result.Success ? "启动游戏" : "无法启动游戏", result.Message, isError: !result.Success);
        await Task.Delay(500);
        await RefreshStatusAsync();
    }

    [RelayCommand]
    private async Task TriggerHotReloadAsync()
    {
        var dir = _state.Settings.GameDirectory;
        var result = await Task.Run(() => _state.ModService.TriggerHotReload(dir));
        _state.Notify(result.Success ? "热重载完成" : "热重载提示", result.Message, isError: !result.Success);
        await RefreshStatusAsync();
    }

    private void UpdateDownloadSummary()
    {
        var active = _state.Downloads.ActiveCount;
        ActiveDownloadSummary = active > 0 ? $"正在下载 {active} 个 Mod" : string.Empty;
    }

    public void Dispose()
    {
        _pollTimer.Stop();
    }
}
