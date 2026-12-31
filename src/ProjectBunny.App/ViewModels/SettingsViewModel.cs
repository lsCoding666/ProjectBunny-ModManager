using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using ProjectBunny.App.Localization;
using ProjectBunny.App.Services;
using ProjectBunny.Core.GameBanana;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace ProjectBunny.App.ViewModels;

public sealed record LanguageOption(string Key, string Label);
public sealed record ProxyModeOption(string Key, string Label);
public sealed record DownloadThreadOption(int Threads, string Label);
public sealed record ConverterEngineOption(string Key, string Label, string ShortLabel);
public sealed record TextureCompressionOption(string Key, string Label);

public sealed record CrashReportHistoryItemViewModel(
    string TimeDisplay,
    string TriggerLabel,
    string StatusLabel,
    bool Success,
    string ReportIdDisplay,
    string StorageKeyDisplay,
    string Signature,
    string CopyText,
    string TooltipText);

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly AppState _state;
    private int _suppressAutoSaveDepth;
    private bool _isMigratingMods;

    private bool IsSuppressingAutoSave => _suppressAutoSaveDepth > 0;

    public SettingsViewModel(AppState state)
    {
        _state = state;
        RebuildLocalizedOptions();
        LoadFromSettings();
        CliExecutablePath = Path.Combine(AppContext.BaseDirectory, "pbmm.exe");
        McpConfigJson = BuildMcpConfigJson(CliExecutablePath);
        RefreshCliPathState();
        RefreshMcpSkillState();
        RefreshCrashReportHistory();
        Loc.LanguageChanged += OnLanguageChanged;
        _state.SettingsChanged += SyncConverterEngineFromState;
        _state.ExternalSettingsReloaded += LoadFromSettings;
        _state.InputProtectionChanged += () => _ = RunDiagnosticsAsync();
        _state.CrashReportHistory.HistoryChanged += OnCrashReportHistoryChanged;
    }

    private void OnCrashReportHistoryChanged()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            RefreshCrashReportHistory();
        }
        else
        {
            dispatcher.BeginInvoke(RefreshCrashReportHistory);
        }
    }

    public ObservableCollection<CrashReportHistoryItemViewModel> CrashReportHistoryItems { get; } = [];
    [ObservableProperty] private bool _hasCrashReportHistory;

    private void SyncConverterEngineFromState()
    {
        var resolvedEngineMode = _state.Settings.ResolvedConverterEngineMode;
        if (!string.Equals(SelectedConverterEngineOption?.Key, resolvedEngineMode, StringComparison.OrdinalIgnoreCase))
        {
            _suppressAutoSaveDepth++;
            try
            {
                SelectedConverterEngineOption = ConverterEngineOptions.FirstOrDefault(x => x.Key == resolvedEngineMode)
                                                ?? ConverterEngineOptions.FirstOrDefault();
            }
            finally
            {
                _suppressAutoSaveDepth--;
            }
        }
    }

    public IReadOnlyList<string> ThemeOptions { get; } = ["Dark", "Light", "System"];
    public IReadOnlyList<string> NsfwOptions { get; } = ["Blur", "Hide", "Show"];
    [ObservableProperty] private IReadOnlyList<LanguageOption> _languageOptions = [];
    [ObservableProperty] private LanguageOption? _selectedLanguageOption;
    [ObservableProperty] private IReadOnlyList<ProxyModeOption> _proxyModeOptions = [];
    [ObservableProperty] private ProxyModeOption? _selectedProxyModeOption;
    [ObservableProperty] private IReadOnlyList<DownloadThreadOption> _downloadThreadOptions = [];
    [ObservableProperty] private DownloadThreadOption? _selectedDownloadThreadOption;
    [ObservableProperty] private IReadOnlyList<ConverterEngineOption> _converterEngineOptions = [];
    [ObservableProperty] private ConverterEngineOption? _selectedConverterEngineOption;
    [ObservableProperty] private IReadOnlyList<TextureCompressionOption> _textureCompressionOptions = [];
    [ObservableProperty] private TextureCompressionOption? _selectedTextureCompressionOption;
    [ObservableProperty] private string _textureCompressionStatusText = string.Empty;
    [ObservableProperty] private IReadOnlyList<GbSortOption> _sortOptions = GameBananaConstants.SortOptions;

    public static IReadOnlyList<TextureCompressionOption> BuildTextureCompressionOptions() =>
    [
        new(
            AppSettings.TextureCompressionOff,
            Loc.Pick("关闭（默认 · 原样保留所有源贴图，不做压缩或降分辨率）", "Off (Default · Keep all original textures verbatim)")),
        new(
            AppSettings.TextureCompressionBalanced,
            Loc.Pick("均衡（上限 4K 无损降 Mip + 超大未压缩图/PNG 转 BC7）", "Balanced (4K cap lossless mip-strip + large RGBA/PNG to BC7)")),
        new(
            AppSettings.TextureCompressionCompact,
            Loc.Pick("省显存（身体/材质上限 2K · 脸部保留 4K 锐度 + 全量转 BC7）", "Compact VRAM (2K body/material cap · 4K Face preserved + BC7)"))
    ];

    public static IReadOnlyList<ConverterEngineOption> BuildConverterEngineOptions() =>
    [
        new(
            AppSettings.EngineModeV4,
            Loc.Pick("V4 图编译引擎（默认 · 支持自定义 HLSL / ShaderRegex / SM6 DXIL）", "V4 Graph Compiler (Default · Custom HLSL / ShaderRegex / SM6 DXIL)"),
            Loc.Pick("引擎：V4 图编译", "Engine: V4 Graph")),
        new(
            AppSettings.EngineModeAuto,
            Loc.Pick("智能双引擎（V3 极速优先，遇自定义 HLSL / 阻断项自动升级 V4）", "Smart Dual-Engine (V3 fast path, auto-upgrades complex HLSL to V4)"),
            Loc.Pick("引擎：智能双擎 (V3→V4)", "Engine: Smart Auto")),
        new(
            AppSettings.EngineModeV3,
            Loc.Pick("V3 经典转换引擎（仅基础网格与贴图替换）", "V3 Classic Converter (Standard mesh & texture mods only)"),
            Loc.Pick("引擎：V3 经典", "Engine: V3 Classic"))
    ];

    [ObservableProperty] private string _gameDirectory = string.Empty;
    [ObservableProperty] private string _installedModsDirectory = string.Empty;
    [ObservableProperty] private string _pendingModsDirectory = string.Empty;

    public bool HasCustomInstalledModsDirectory => !string.IsNullOrWhiteSpace(InstalledModsDirectory);
    partial void OnInstalledModsDirectoryChanged(string value) => OnPropertyChanged(nameof(HasCustomInstalledModsDirectory));
    [ObservableProperty] private string _gameLaunchArguments = string.Empty;
    [ObservableProperty] private bool _forceD3d12Launch = true;
    [ObservableProperty] private bool _launchGameAsAdmin;
    [ObservableProperty] private bool _autoRestoreVanillaOnExit;
    [ObservableProperty] private bool _deletePendingAfterImport;
    [ObservableProperty] private bool _autoDisableConflictingMods = true;
    [ObservableProperty] private bool _enableCrashReportPrompt = true;
    [ObservableProperty] private string _selectedTheme = "Dark";
    [ObservableProperty] private string _selectedNsfwMode = "Blur";
    [ObservableProperty] private GbSortOption _selectedDefaultSort = GameBananaConstants.SortOptions[0];
    [ObservableProperty] private string _httpProxy = string.Empty;
    [ObservableProperty] private string _detectedProxyStatusText = string.Empty;
    [ObservableProperty] private string _appVersionStatusText = $"v{AppUpdateService.GetCurrentVersion()}";
    [ObservableProperty] private bool _isCheckingAppUpdate;
    [ObservableProperty] private bool _isAutoUpdatingApp;
    [ObservableProperty] private bool _hasAppUpdateAvailable;
    [ObservableProperty] private bool _hasAppDirectDownload;
    [ObservableProperty] private string? _latestAppReleaseUrl;
    private AppUpdateCheckResult? _latestAppUpdateResult;

    public bool CanCheckAppUpdate => !IsCheckingAppUpdate && !IsAutoUpdatingApp;
    public bool CanAutoUpdateApp => !IsAutoUpdatingApp && HasAppDirectDownload;
    partial void OnIsCheckingAppUpdateChanged(bool value) => OnPropertyChanged(nameof(CanCheckAppUpdate));
    partial void OnIsAutoUpdatingAppChanged(bool value)
    {
        OnPropertyChanged(nameof(CanCheckAppUpdate));
        OnPropertyChanged(nameof(CanAutoUpdateApp));
    }
    partial void OnHasAppDirectDownloadChanged(bool value) => OnPropertyChanged(nameof(CanAutoUpdateApp));
    [ObservableProperty] private bool _isCustomProxyEnabled;
    [ObservableProperty] private bool _isTestingProxy;
    [ObservableProperty] private string _runtimeDownloadUrl = AppSettings.DefaultRuntimeDownloadUrl;
    [ObservableProperty] private string _profileIndexUrl = AppSettings.DefaultProfileIndexUrl;
    [ObservableProperty] private string _imageCacheSizeText = "...";
    [ObservableProperty] private string _cliExecutablePath = string.Empty;
    [ObservableProperty] private bool _isCliOnUserPath;
    [ObservableProperty] private bool _canAddCliToUserPath = true;
    [ObservableProperty] private string _cliPathButtonText = Loc.Pick("加入用户 PATH", "Add to User PATH");
    [ObservableProperty] private string _mcpConfigJson = string.Empty;
    [ObservableProperty] private bool _canInstallMcpSkill = true;
    [ObservableProperty] private string _mcpSkillButtonText = Loc.Pick("安装配套 Skill", "Install Companion Skill");

    // Runtime (d3d12.dll) management state
    [ObservableProperty] private string _runtimeStatusSummary = Loc.Pick("未检查", "Not checked");
    [ObservableProperty] private string _bundledRuntimeBadge = Loc.Pick("未内置离线 d3d12.dll", "No bundled offline d3d12.dll");
    [ObservableProperty] private bool _hasBundledRuntime;
    [ObservableProperty] private bool _canInstallRuntime;
    [ObservableProperty] private bool _canInstallBundledRuntime;
    [ObservableProperty] private bool _canUninstallRuntime;
    [ObservableProperty] private bool _isRuntimeBusy;

    // Health diagnostic flags
    [ObservableProperty] private string _diagSummary = Loc.Pick("未检查", "Not checked");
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
    [ObservableProperty] private string _captureModeStatusText = Loc.Pick("未检查", "Not checked");
    [ObservableProperty] private bool _isModKeysLocked;
    [ObservableProperty] private bool _isTogglingModKeysLock;
    [ObservableProperty] private string _modKeysLockStatusText = Loc.Pick("未检查", "Not checked");
    [ObservableProperty] private bool _isForegroundWindowGuardEnabled;
    [ObservableProperty] private bool _isTogglingForegroundGuard;
    [ObservableProperty] private bool _isVerboseDx12LoggingEnabled;
    [ObservableProperty] private bool _isTogglingVerboseDx12Logging;
    [ObservableProperty] private bool _isUploadingCrashReport;

    public bool CanUploadCrashReport => !IsUploadingCrashReport;
    partial void OnIsUploadingCrashReportChanged(bool value) => OnPropertyChanged(nameof(CanUploadCrashReport));

    public string EffectiveLaunchCommandPreview =>
        $"ZenlessZoneZero.exe {GameLauncherService.BuildLaunchArguments(GameLaunchArguments, ForceD3d12Launch)}".Trim();

    partial void OnGameDirectoryChanged(string value)
    {
        if (IsSuppressingAutoSave) return;
        PersistCurrentSettings();
        if (string.IsNullOrWhiteSpace(value) || Directory.Exists(value.Trim()))
        {
            _ = RunDiagnosticsAsync();
        }
    }

    partial void OnPendingModsDirectoryChanged(string value)
    {
        if (IsSuppressingAutoSave) return;
        PersistCurrentSettings();
    }

    partial void OnGameLaunchArgumentsChanged(string value)
    {
        OnPropertyChanged(nameof(EffectiveLaunchCommandPreview));
        if (IsSuppressingAutoSave) return;
        PersistCurrentSettings();
    }

    partial void OnForceD3d12LaunchChanged(bool value)
    {
        OnPropertyChanged(nameof(EffectiveLaunchCommandPreview));
        if (IsSuppressingAutoSave) return;
        PersistCurrentSettings();
    }

    partial void OnLaunchGameAsAdminChanged(bool value)
    {
        if (IsSuppressingAutoSave) return;
        PersistCurrentSettings();
    }

    partial void OnAutoRestoreVanillaOnExitChanged(bool value)
    {
        if (IsSuppressingAutoSave) return;
        PersistCurrentSettings();
    }

    partial void OnDeletePendingAfterImportChanged(bool value)
    {
        if (IsSuppressingAutoSave) return;
        PersistCurrentSettings();
    }

    partial void OnAutoDisableConflictingModsChanged(bool value)
    {
        if (IsSuppressingAutoSave) return;
        PersistCurrentSettings();
    }

    partial void OnEnableCrashReportPromptChanged(bool value)
    {
        if (IsSuppressingAutoSave) return;
        PersistCurrentSettings();
    }

    partial void OnSelectedThemeChanged(string value)
    {
        if (IsSuppressingAutoSave) return;
        PersistCurrentSettings();
        ApplyTheme(value);
    }

    partial void OnSelectedNsfwModeChanged(string value)
    {
        if (IsSuppressingAutoSave) return;
        PersistCurrentSettings();
    }

    partial void OnSelectedDefaultSortChanged(GbSortOption value)
    {
        if (IsSuppressingAutoSave || value is null) return;
        PersistCurrentSettings();
    }

    partial void OnSelectedConverterEngineOptionChanged(ConverterEngineOption? value)
    {
        if (IsSuppressingAutoSave || value is null) return;
        PersistCurrentSettings();
    }

    partial void OnSelectedTextureCompressionOptionChanged(TextureCompressionOption? value)
    {
        if (IsSuppressingAutoSave || value is null) return;
        PersistCurrentSettings();
    }

    partial void OnSelectedProxyModeOptionChanged(ProxyModeOption? value)
    {
        IsCustomProxyEnabled = string.Equals(value?.Key, NetworkProxyHelper.ModeCustom, StringComparison.OrdinalIgnoreCase);
        RefreshDetectedProxyStatus();
        if (IsSuppressingAutoSave || value is null) return;
        PersistCurrentSettings();
    }

    partial void OnSelectedDownloadThreadOptionChanged(DownloadThreadOption? value)
    {
        if (IsSuppressingAutoSave || value is null) return;
        PersistCurrentSettings();
    }

    partial void OnHttpProxyChanged(string value)
    {
        if (IsSuppressingAutoSave) return;
        PersistCurrentSettings();
    }

    partial void OnRuntimeDownloadUrlChanged(string value)
    {
        if (IsSuppressingAutoSave) return;
        PersistCurrentSettings();
    }

    partial void OnProfileIndexUrlChanged(string value)
    {
        if (IsSuppressingAutoSave) return;
        PersistCurrentSettings();
    }

    partial void OnSelectedLanguageOptionChanged(LanguageOption? value)
    {
        if (IsSuppressingAutoSave || value is null) return;
        var normalized = LocalizationHelper.NormalizeSetting(value.Key);
        PersistCurrentSettings();
        Loc.Apply(normalized);
    }

    private void RebuildLocalizedOptions()
    {
        var currentLangKey = SelectedLanguageOption?.Key ?? _state.Settings.Language;
        var currentSortKey = SelectedDefaultSort?.Key ?? _state.Settings.DefaultSort;
        var currentProxyModeKey = SelectedProxyModeOption?.Key ?? _state.Settings.ResolvedProxyMode;
        var currentDownloadThreads = SelectedDownloadThreadOption?.Threads ?? _state.Settings.ResolvedDownloadThreadCount;
        var currentEngineModeKey = SelectedConverterEngineOption?.Key ?? _state.Settings.ResolvedConverterEngineMode;
        var currentTexCompKey = SelectedTextureCompressionOption?.Key ?? _state.Settings.ResolvedTextureCompressionModeKey;

        _suppressAutoSaveDepth++;
        try
        {
            LanguageOptions =
            [
                new(LocalizationHelper.SystemLanguage, Loc.Pick("跟随系统 (自动)", "Follow System (Auto)")),
                new(LocalizationHelper.ChineseLanguage, "简体中文"),
                new(LocalizationHelper.EnglishLanguage, "English")
            ];
            var normalizedLang = LocalizationHelper.NormalizeSetting(currentLangKey);
            SelectedLanguageOption = LanguageOptions.FirstOrDefault(x => x.Key == normalizedLang) ?? LanguageOptions[0];

            ProxyModeOptions =
            [
                new(NetworkProxyHelper.ModeSystem, Loc.Pick("自动检测系统代理（推荐）", "Auto-detect System Proxy (Recommended)")),
                new(NetworkProxyHelper.ModeCustom, Loc.Pick("手动指定代理", "Custom Proxy")),
                new(NetworkProxyHelper.ModeDirect, Loc.Pick("直连（不使用代理）", "Direct (No Proxy)"))
            ];
            var normalizedProxyMode = NetworkProxyHelper.NormalizeProxyMode(currentProxyModeKey, _state.Settings.HttpProxy);
            SelectedProxyModeOption = ProxyModeOptions.FirstOrDefault(x => x.Key == normalizedProxyMode) ?? ProxyModeOptions[0];

            DownloadThreadOptions =
            [
                new(1, Loc.Pick("1 线程（单连接）", "1 Thread (Single)")),
                new(2, Loc.Pick("2 线程", "2 Threads")),
                new(4, Loc.Pick("4 线程", "4 Threads")),
                new(8, Loc.Pick("8 线程（默认推荐）", "8 Threads (Recommended)")),
                new(12, Loc.Pick("12 线程", "12 Threads")),
                new(16, Loc.Pick("16 线程（高速）", "16 Threads (Max)"))
            ];
            var normalizedThreads = ParallelHttpDownloader.NormalizeThreadCount(currentDownloadThreads);
            SelectedDownloadThreadOption = DownloadThreadOptions.FirstOrDefault(x => x.Threads == normalizedThreads)
                                           ?? DownloadThreadOptions.FirstOrDefault(x => x.Threads == ParallelHttpDownloader.DefaultThreadCount)
                                           ?? DownloadThreadOptions[0];

            ConverterEngineOptions = BuildConverterEngineOptions();
            var normalizedEngineMode = AppSettings.NormalizeConverterEngineMode(currentEngineModeKey);
            SelectedConverterEngineOption = ConverterEngineOptions.FirstOrDefault(x => x.Key == normalizedEngineMode) ?? ConverterEngineOptions[0];

            TextureCompressionOptions = BuildTextureCompressionOptions();
            var normalizedTexComp = AppSettings.NormalizeTextureCompressionMode(currentTexCompKey);
            SelectedTextureCompressionOption = TextureCompressionOptions.FirstOrDefault(x => x.Key == normalizedTexComp) ?? TextureCompressionOptions[0];
            TextureCompressionStatusText = ProjectBunny.Core.Services.ConverterV4.Emit.TexconvInterop.IsAvailable
                ? Loc.Pick("编码器就绪：Tier 1 无损 Mip 剥离 + Tier 2 DirectXTex texconv.exe（GPU 加速 BC7）", "Encoder Ready: Tier 1 Lossless Mip-Strip + Tier 2 DirectXTex texconv.exe (GPU BC7)")
                : Loc.Pick("仅 Tier 1 就绪：纯 C# 无损 Mip 剥离（未检测到 runtime/texconv.exe，已自动跳过 BC7 重编码）", "Tier 1 Only: Pure-C# Lossless Mip-Strip (runtime/texconv.exe not found; BC7 re-encode skipped)");

            SortOptions = Loc.GetSortOptions();
            SelectedDefaultSort = SortOptions.FirstOrDefault(x => x.Key == currentSortKey) ?? SortOptions[0];
        }
        finally
        {
            _suppressAutoSaveDepth--;
        }
        RefreshDetectedProxyStatus();
    }

    private void OnLanguageChanged()
    {
        RebuildLocalizedOptions();
        RefreshCliPathState();
        RefreshMcpSkillState();
        RefreshCrashReportHistory();
        _ = RunDiagnosticsAsync();
    }

    private void RefreshCrashReportHistory()
    {
        var records = _state.CrashReportHistory.Load();
        CrashReportHistoryItems.Clear();
        foreach (var r in records)
        {
            var timeDisplay = DateTimeOffset.TryParse(r.UploadedAtUtc, out var dt)
                ? dt.ToLocalTime().ToString("MM-dd HH:mm:ss")
                : r.UploadedAtUtc;
            var triggerLabel = string.Equals(r.Trigger, "auto", StringComparison.OrdinalIgnoreCase)
                ? Loc.Pick("自动", "Auto")
                : Loc.Pick("手动", "Manual");
            var statusLabel = !r.Success
                ? Loc.Pick("失败", "Failed")
                : (r.Deduplicated ? Loc.Pick("已去重", "Quota") : Loc.Pick("已上传", "Uploaded"));
            var idDisplay = string.IsNullOrWhiteSpace(r.ReportId) ? "-" : r.ReportId;
            var keyDisplay = string.IsNullOrWhiteSpace(r.StorageKey) ? "-" : r.StorageKey;
            var copyText =
                $"ID: {idDisplay}\n" +
                $"Path: {keyDisplay}\n" +
                $"Signature: {r.CrashSignature}\n" +
                $"Source: {r.DetectionSource}\n" +
                $"Time: {timeDisplay} ({triggerLabel})";
            var tooltip = string.IsNullOrWhiteSpace(r.Message) ? copyText : $"{copyText}\nNote: {r.Message}";

            CrashReportHistoryItems.Add(new CrashReportHistoryItemViewModel(
                TimeDisplay: timeDisplay,
                TriggerLabel: triggerLabel,
                StatusLabel: statusLabel,
                Success: r.Success,
                ReportIdDisplay: idDisplay,
                StorageKeyDisplay: keyDisplay,
                Signature: r.CrashSignature,
                CopyText: copyText,
                TooltipText: tooltip));
        }

        HasCrashReportHistory = CrashReportHistoryItems.Count > 0;
    }

    [RelayCommand]
    private void CopyCrashHistoryEntry(CrashReportHistoryItemViewModel? item)
    {
        if (item is null) return;
        try
        {
            System.Windows.Clipboard.SetText(item.CopyText);
            _state.Notify(
                Loc.Pick("已复制日志信息", "Report Info Copied"),
                Loc.Pick($"已复制编号 {item.ReportIdDisplay} 与日志路径，可直接发送给开发者。", $"Copied ID {item.ReportIdDisplay} and log path."));
        }
        catch (Exception ex)
        {
            _state.Notify(Loc.Pick("复制失败", "Copy Failed"), ex.Message, isError: true);
        }
    }

    [RelayCommand]
    private void ClearCrashReportHistory()
    {
        _state.CrashReportHistory.Clear();
        _state.Notify(
            Loc.Pick("已清空上传记录", "Upload History Cleared"),
            Loc.Pick("本地诊断日志上传记录已清空。", "Local diagnostic upload history cleared."));
    }

    public void LoadFromSettings()
    {
        var s = _state.Settings;
        _suppressAutoSaveDepth++;
        try
        {
            GameDirectory = s.GameDirectory;
            InstalledModsDirectory = s.InstalledModsDirectory ?? string.Empty;
            PendingModsDirectory = s.ResolvedPendingModsDirectory;
            GameLaunchArguments = s.GameLaunchArguments;
            ForceD3d12Launch = s.ForceD3d12Launch;
            LaunchGameAsAdmin = s.LaunchGameAsAdmin;
            AutoRestoreVanillaOnExit = s.AutoRestoreVanillaOnExit;
            DeletePendingAfterImport = s.DeletePendingAfterImport;
            AutoDisableConflictingMods = s.AutoDisableConflictingMods;
            EnableCrashReportPrompt = s.EnableCrashReportPrompt;
            SelectedTheme = s.Theme;
            SelectedNsfwMode = s.NsfwFilterMode;
            var normalizedLang = LocalizationHelper.NormalizeSetting(s.Language);
            SelectedLanguageOption = LanguageOptions.FirstOrDefault(x => x.Key == normalizedLang) ?? LanguageOptions[0];
            SelectedDefaultSort = SortOptions.FirstOrDefault(x => x.Key == s.DefaultSort) ?? SortOptions[0];
            var resolvedEngineMode = s.ResolvedConverterEngineMode;
            SelectedConverterEngineOption = ConverterEngineOptions.FirstOrDefault(x => x.Key == resolvedEngineMode) ?? ConverterEngineOptions[0];
            var resolvedTexComp = s.ResolvedTextureCompressionModeKey;
            SelectedTextureCompressionOption = TextureCompressionOptions.FirstOrDefault(x => x.Key == resolvedTexComp) ?? TextureCompressionOptions[0];
            HttpProxy = s.HttpProxy;
            var resolvedMode = s.ResolvedProxyMode;
            SelectedProxyModeOption = ProxyModeOptions.FirstOrDefault(x => x.Key == resolvedMode) ?? ProxyModeOptions[0];
            IsCustomProxyEnabled = string.Equals(resolvedMode, NetworkProxyHelper.ModeCustom, StringComparison.OrdinalIgnoreCase);
            var resolvedThreads = s.ResolvedDownloadThreadCount;
            SelectedDownloadThreadOption = DownloadThreadOptions.FirstOrDefault(x => x.Threads == resolvedThreads)
                                           ?? DownloadThreadOptions.FirstOrDefault(x => x.Threads == ParallelHttpDownloader.DefaultThreadCount)
                                           ?? DownloadThreadOptions[0];
            RuntimeDownloadUrl = s.ResolvedRuntimeDownloadUrl;
            ProfileIndexUrl = s.ResolvedProfileIndexUrl;
        }
        finally
        {
            _suppressAutoSaveDepth--;
        }
        RefreshDetectedProxyStatus();
        OnPropertyChanged(nameof(EffectiveLaunchCommandPreview));
        RefreshCacheSize();
        _ = RunDiagnosticsAsync();
    }

    [RelayCommand]
    private void BrowseGameDir()
    {
        var dialog = new OpenFolderDialog
        {
            Title = Loc.Pick("选择包含 ZenlessZoneZero.exe 的游戏目录", "Select Game Folder containing ZenlessZoneZero.exe"),
            InitialDirectory = Directory.Exists(GameDirectory) ? GameDirectory : string.Empty
        };
        if (dialog.ShowDialog() == true)
        {
            GameDirectory = dialog.FolderName;
            _ = RunDiagnosticsAsync();
        }
    }

    [RelayCommand]
    private async Task BrowseInstalledModsDirAsync()
    {
        if (BlockIfGameRunningDuringModsDirChange())
        {
            return;
        }

        var currentResolved = Dx12ModService.ResolveModsRoot(GameDirectory, InstalledModsDirectory);
        var dialog = new OpenFolderDialog
        {
            Title = Loc.Pick("选择已安装 Mod 的存储目录", "Select Installed Mods Storage Folder"),
            InitialDirectory = !string.IsNullOrEmpty(currentResolved) && Directory.Exists(currentResolved)
                ? currentResolved
                : (Directory.Exists(GameDirectory) ? GameDirectory : string.Empty)
        };
        if (dialog.ShowDialog() == true)
        {
            InstalledModsDirectory = dialog.FolderName;
            await CommitInstalledModsDirectoryAsync();
        }
    }

    [RelayCommand]
    private async Task ResetInstalledModsDirAsync()
    {
        if (string.IsNullOrWhiteSpace(InstalledModsDirectory))
        {
            return;
        }

        if (BlockIfGameRunningDuringModsDirChange())
        {
            return;
        }

        InstalledModsDirectory = string.Empty;
        await CommitInstalledModsDirectoryAsync();
    }

    private bool BlockIfGameRunningDuringModsDirChange()
    {
        var gameDir = (GameDirectory ?? string.Empty).Trim();
        var currentRaw = _state.Settings.InstalledModsDirectory ?? string.Empty;
        var currentResolved = Dx12ModService.ResolveModsRoot(gameDir, currentRaw);
        if (string.IsNullOrWhiteSpace(gameDir)
            || !Directory.Exists(gameDir)
            || Dx12ModService.CountManagedModsInDirectory(currentResolved) <= 0
            || _state.Launcher.GetRunningGamePids().Count == 0)
        {
            return false;
        }

        var msg = Loc.Pick(
            "检测到《绝区零》正在运行，暂不允许更改或迁移已安装的 Mod 目录。\n\n请先完全退出游戏后再重试。",
            "Zenless Zone Zero is currently running. Changing or migrating the installed mods folder is disabled while the game is running.\n\nPlease close the game completely and try again.");
        System.Windows.MessageBox.Show(
            msg,
            Loc.Pick("无法迁移 Mod 目录", "Cannot Migrate Mods Folder"),
            System.Windows.MessageBoxButton.OK,
            MessageBoxImage.Warning);
        _state.Notify(
            Loc.Pick("游戏运行中，无法迁移", "Game Running — Blocked"),
            Loc.Pick("请先完全退出《绝区零》，再更改或迁移 Mod 存储目录。", "Close Zenless Zone Zero completely before changing or migrating the mods folder."),
            isError: true);
        return true;
    }

    public async Task CommitInstalledModsDirectoryAsync()
    {
        if (IsSuppressingAutoSave || _isMigratingMods)
        {
            return;
        }

        var previousRaw = _state.Settings.InstalledModsDirectory ?? string.Empty;
        var nextRaw = (InstalledModsDirectory ?? string.Empty).Trim();
        if (string.Equals(previousRaw.Trim(), nextRaw, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(nextRaw))
        {
            try
            {
                nextRaw = Path.GetFullPath(nextRaw);
                if (!string.Equals(InstalledModsDirectory, nextRaw, StringComparison.Ordinal))
                {
                    _suppressAutoSaveDepth++;
                    try { InstalledModsDirectory = nextRaw; }
                    finally { _suppressAutoSaveDepth--; }
                }
            }
            catch (Exception ex)
            {
                _state.Notify(
                    Loc.Pick("Mod 目录路径无效", "Invalid Mods Folder Path"),
                    ex.Message,
                    isError: true);
                _suppressAutoSaveDepth++;
                try { InstalledModsDirectory = previousRaw; }
                finally { _suppressAutoSaveDepth--; }
                return;
            }
        }

        var gameDir = (GameDirectory ?? string.Empty).Trim();
        var oldResolved = Dx12ModService.ResolveModsRoot(gameDir, previousRaw);
        var newResolved = Dx12ModService.ResolveModsRoot(gameDir, nextRaw);

        var isDistinctValidDir = !string.IsNullOrWhiteSpace(gameDir)
            && Directory.Exists(gameDir)
            && !string.IsNullOrWhiteSpace(oldResolved)
            && !string.IsNullOrWhiteSpace(newResolved)
            && !Dx12ModService.AreSameDirectory(oldResolved, newResolved);

        var existingCount = isDistinctValidDir
            ? await Task.Run(() => Dx12ModService.CountManagedModsInDirectory(oldResolved))
            : 0;

        if (existingCount > 0 && _state.Launcher.GetRunningGamePids().Count > 0)
        {
            _suppressAutoSaveDepth++;
            try { InstalledModsDirectory = previousRaw; }
            finally { _suppressAutoSaveDepth--; }
            BlockIfGameRunningDuringModsDirChange();
            return;
        }

        // Save new directory first so subsequent refreshes reflect the chosen location.
        PersistCurrentSettings();

        if (!isDistinctValidDir)
        {
            _state.RaiseInstalledModsChanged();
            return;
        }

        if (existingCount <= 0)
        {
            _state.RaiseInstalledModsChanged();
            _state.Notify(
                Loc.Pick("已更新 Mod 存储目录", "Mods Folder Updated"),
                Loc.Pick($"新安装的 Mod 将保存到：{newResolved}", $"Newly installed mods will be saved to: {newResolved}"));
            return;
        }

        var confirm = System.Windows.MessageBox.Show(
            Loc.Pick(
                $"检测到原目录中已有 {existingCount} 个已安装的 Mod：\n\n原目录：{oldResolved}\n新目录：{newResolved}\n\n是否立即自动迁移到新目录，并同步更新 d3dx.ini 中的引用路径？\n（选择「否」仅切换目录，原目录文件保留不动。）",
                $"Found {existingCount} installed mod(s) in the previous folder:\n\nFrom: {oldResolved}\nTo: {newResolved}\n\nAutomatically migrate them to the new folder and update d3dx.ini references now?\n(Choosing No switches the folder only and keeps existing files untouched.)"),
            Loc.Pick("迁移已安装的 Mod", "Migrate Installed Mods"),
            System.Windows.MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != System.Windows.MessageBoxResult.Yes)
        {
            _state.RaiseInstalledModsChanged();
            _state.Notify(
                Loc.Pick("已切换 Mod 存储目录", "Mods Folder Changed"),
                Loc.Pick(
                    $"已切换到 {newResolved}；原目录中的 {existingCount} 个 Mod 已保留在原处。",
                    $"Switched to {newResolved}; {existingCount} existing mod(s) kept in the previous folder."));
            return;
        }

        _isMigratingMods = true;
        try
        {
            var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "migrate-mods",
                GameDirectory = gameDir,
                SourceModsDirectory = oldResolved,
                InstalledModsDirectory = newResolved,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath
            });

            if (!res.Success)
            {
                // Roll back setting so existing mods remain active and visible.
                _suppressAutoSaveDepth++;
                try { InstalledModsDirectory = previousRaw; }
                finally { _suppressAutoSaveDepth--; }
                PersistCurrentSettings();
                _state.RaiseInstalledModsChanged();
                _state.Notify(
                    Loc.Pick("迁移失败，已保留原目录", "Migration Failed — Reverted"),
                    res.Message,
                    isError: true);
                return;
            }

            _state.RaiseInstalledModsChanged();
            _state.Notify(
                Loc.Pick("Mod 迁移完成", "Mods Migrated"),
                res.Message);
        }
        finally
        {
            _isMigratingMods = false;
        }
    }

    [RelayCommand]
    private void BrowsePendingDir()
    {
        var dialog = new OpenFolderDialog
        {
            Title = Loc.Pick("选择 PendingMods 待转换目录", "Select PendingMods Staging Folder"),
            InitialDirectory = Directory.Exists(PendingModsDirectory) ? PendingModsDirectory : string.Empty
        };
        if (dialog.ShowDialog() == true)
        {
            PendingModsDirectory = dialog.FolderName;
        }
    }

    private void PersistCurrentSettings()
    {
        var selectedProxyMode = NetworkProxyHelper.NormalizeProxyMode(SelectedProxyModeOption?.Key, HttpProxy);
        var proxyChanged = !string.Equals(_state.Settings.ResolvedProxyMode, selectedProxyMode, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(_state.Settings.HttpProxy?.Trim(), HttpProxy?.Trim(), StringComparison.OrdinalIgnoreCase);
        var selectedLang = LocalizationHelper.NormalizeSetting(SelectedLanguageOption?.Key);

        var updated = new AppSettings
        {
            GameDirectory = (GameDirectory ?? string.Empty).Trim(),
            InstalledModsDirectory = (InstalledModsDirectory ?? string.Empty).Trim(),
            PendingModsDirectory = string.IsNullOrWhiteSpace(PendingModsDirectory)
                ? _state.SettingsService.Profile.DefaultPendingModsDirectory
                : PendingModsDirectory.Trim(),
            GameLaunchArguments = (GameLaunchArguments ?? string.Empty).Trim(),
            ForceD3d12Launch = ForceD3d12Launch,
            LaunchGameAsAdmin = LaunchGameAsAdmin,
            AutoRestoreVanillaOnExit = AutoRestoreVanillaOnExit,
            DeletePendingAfterImport = DeletePendingAfterImport,
            AutoDisableConflictingMods = AutoDisableConflictingMods,
            EnableCrashReportPrompt = EnableCrashReportPrompt,
            CrashReportEndpoint = _state.Settings.CrashReportEndpoint,
            Theme = SelectedTheme,
            Language = selectedLang,
            NsfwFilterMode = SelectedNsfwMode,
            DefaultSort = SelectedDefaultSort?.Key ?? _state.Settings.DefaultSort,
            ProxyMode = selectedProxyMode,
            HttpProxy = (HttpProxy ?? string.Empty).Trim(),
            DownloadThreadCount = ParallelHttpDownloader.NormalizeThreadCount(SelectedDownloadThreadOption?.Threads ?? _state.Settings.ResolvedDownloadThreadCount),
            RuntimeDownloadUrl = string.IsNullOrWhiteSpace(RuntimeDownloadUrl)
                ? AppSettings.DefaultRuntimeDownloadUrl
                : RuntimeDownloadUrl.Trim(),
            ProfileIndexUrl = string.IsNullOrWhiteSpace(ProfileIndexUrl)
                ? AppSettings.DefaultProfileIndexUrl
                : ProfileIndexUrl.Trim(),
            CharacterCatalogPath = _state.Settings.CharacterCatalogPath,
            ItemsPerPage = _state.Settings.ItemsPerPage,
            AutoCheckV3Gate = _state.Settings.AutoCheckV3Gate,
            ConverterEngineMode = AppSettings.NormalizeConverterEngineMode(SelectedConverterEngineOption?.Key),
            TextureCompressionMode = AppSettings.NormalizeTextureCompressionMode(SelectedTextureCompressionOption?.Key)
        };

        _state.SaveSettings(updated, rebuildNetworkClient: proxyChanged);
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
        IsModKeysLocked = report.IsValid && (report.LiveModKeysLocked ?? report.IsModKeysLockedConfigured);
        IsForegroundWindowGuardEnabled = report.IsValid && report.IsForegroundWindowGuardConfigured;
        IsVerboseDx12LoggingEnabled = report.IsValid && report.IsVerboseDx12LoggingConfigured;
        CanRepairV3 = report.IsValid && (!report.HasNativePaletteGate || !report.HasReserveDirectDrawSlots || report.HasForwardSlashIncludes);
        CaptureModeStatusText = BuildCaptureModeStatusText(report);
        ModKeysLockStatusText = BuildModKeysLockStatusText(report);
        DiagSummary = report.Issues.Count == 0
            ? Loc.Pick("所有 DX12 v3 门控与路径规范检查均通过。", "All DX12 v3 gate and path hygiene checks passed.")
            : string.Join("\n", report.Issues.Select(i => "• " + i));

        HasBundledRuntime = rt.HasBundledRuntime;
        CanInstallRuntime = rt.HasGameExe && !IsRuntimeBusy;
        CanInstallBundledRuntime = rt.HasGameExe && rt.HasBundledRuntime && !IsRuntimeBusy;
        CanUninstallRuntime = rt.HasGameExe && rt.IsInstalled && !IsRuntimeBusy;
        BundledRuntimeBadge = rt.HasBundledRuntime
            ? Loc.Pick(
                $"内置离线包可用：{rt.BundledRuntimeVersion ?? "d3d12.dll"}（SHA-256: {rt.BundledRuntimeSha256?[..12]}…）",
                $"Bundled offline package available: {rt.BundledRuntimeVersion ?? "d3d12.dll"} (SHA-256: {rt.BundledRuntimeSha256?[..12]}…)")
            : Loc.Pick(
                "当前发布目录未内置 runtime\\d3d12.dll，可使用在线下载或选择本地 DLL/ZIP 安装。",
                "No bundled runtime\\d3d12.dll found in publish folder; use online download or pick a local DLL/ZIP.");
        RuntimeStatusSummary = BuildRuntimeStatusSummary(rt);
    }

    private static string BuildRuntimeStatusSummary(RuntimeStatusInfo rt)
    {
        if (!rt.HasGameExe)
        {
            return Loc.Pick("请先选择包含 ZenlessZoneZero.exe 的游戏目录。", "Select the game folder containing ZenlessZoneZero.exe first.");
        }

        if (!rt.IsInstalled)
        {
            if (rt.HasStashedRuntime)
            {
                return Loc.Pick(
                    "当前为原版纯净状态（Project Bunny d3d12.dll 已暂存于 DX12ModManager\\runtime-stash，点击「Mod 版本启动」会自动恢复；使用官方启动器将直接以原版运行）。",
                    "Vanilla state active (Project Bunny d3d12.dll is stashed in DX12ModManager\\runtime-stash; clicking Launch Modded restores it automatically).");
            }

            return Loc.Pick(
                "游戏目录尚未安装 Project Bunny d3d12.dll（点击下方按钮可一键安装并生成标准 v3 d3dx.ini）。",
                "Project Bunny d3d12.dll is not installed yet (use the buttons below to install and generate a v3 d3dx.ini).");
        }

        var sizeMb = rt.InstalledDllSize / 1024.0 / 1024.0;
        var shortSha = string.IsNullOrEmpty(rt.InstalledDllSha256) ? Loc.Pick("未知", "unknown") : rt.InstalledDllSha256[..Math.Min(12, rt.InstalledDllSha256.Length)];
        var kindLabel = rt.InstalledDllKind switch
        {
            RuntimeDllKind.ProjectBunnyV3 => "✓ Project Bunny DX12 v3",
            RuntimeDllKind.ProjectBunnyLegacy => Loc.Pick(
                "⚠ 旧版 Project Bunny（缺少 v3 PreSkin / NativePaletteViews，建议更新）",
                "⚠ Legacy Project Bunny DLL (missing v3 PreSkin / NativePaletteViews; upgrade recommended)"),
            RuntimeDllKind.ThirdPartyOrUnknown => Loc.Pick(
                "⚠ 非 Project Bunny 的 d3d12.dll（可能是其他代理 DLL，建议安装替换并自动备份）",
                "⚠ Non-Project Bunny d3d12.dll detected (replace to install v3; existing file will be backed up)"),
            _ => Loc.Pick("未安装", "Not installed")
        };
        var matchText = rt.HasBundledRuntime && rt.InstalledDllKind == RuntimeDllKind.ProjectBunnyV3
            ? (rt.MatchesBundled ? Loc.Pick(" · 与内置版本一致", " · matches bundled") : Loc.Pick(" · 与内置版本不同", " · differs from bundled"))
            : string.Empty;
        var iniText = rt.HasD3dxIni
            ? Loc.Pick("d3dx.ini 已就绪", "d3dx.ini ready")
            : Loc.Pick("缺少 d3dx.ini（重新安装会自动生成）", "d3dx.ini missing (reinstalling generates it)");
        return $"{kindLabel} ({sizeMb:F2} MB, SHA-256: {shortSha}…{matchText}) · {iniText}";
    }

    [RelayCommand]
    private async Task InstallBundledRuntimeAsync()
    {
        if (IsRuntimeBusy) return;
        var bundled = _state.Runtime.FindBundledRuntimeSource();
        if (string.IsNullOrWhiteSpace(bundled))
        {
            _state.Notify(
                Loc.Pick("未找到内置运行时", "Bundled Runtime Not Found"),
                Loc.Pick("发布目录 runtime\\ 下没有 d3d12.dll，请使用在线下载或选择本地文件。", "No d3d12.dll under runtime\\. Use online download or pick a local DLL/ZIP."),
                isError: true);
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
            Title = Loc.Pick("选择 Project Bunny d3d12.dll 或发布包 ZIP", "Select Project Bunny d3d12.dll or Release ZIP"),
            Filter = Loc.Pick(
                "Project Bunny 运行时 (*.dll;*.zip)|*.dll;*.zip|d3d12.dll|d3d12.dll|ZIP 压缩包|*.zip",
                "Project Bunny Runtime (*.dll;*.zip)|*.dll;*.zip|d3d12.dll|d3d12.dll|ZIP Archive|*.zip")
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
            _state.Notify(
                Loc.Pick("正在下载运行时", "Downloading Runtime"),
                Loc.Pick($"正在从 {url} 拉取 Project Bunny d3d12.dll…", $"Fetching Project Bunny d3d12.dll from {url}…"));
            var activeProxyMode = NetworkProxyHelper.NormalizeProxyMode(SelectedProxyModeOption?.Key, HttpProxy);
            var activeThreads = ParallelHttpDownloader.NormalizeThreadCount(SelectedDownloadThreadOption?.Threads ?? _state.Settings.ResolvedDownloadThreadCount);
            var (downloaded, label) = await _state.Runtime.DownloadRuntimeToTempAsync(url, HttpProxy, proxyMode: activeProxyMode, downloadThreadCount: activeThreads);
            tempFile = downloaded;

            var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "runtime-install",
                GameDirectory = GameDirectory,
                Target = downloaded,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath
            });
            _state.Notify(
                res.Success ? Loc.Pick($"在线安装完成 ({label})", $"Runtime Installed ({label})") : Loc.Pick("安装失败", "Install Failed"),
                res.Message,
                isError: !res.Success);
        }
        catch (Exception ex)
        {
            _state.Notify(Loc.Pick("下载或安装失败", "Download / Install Failed"), ex.Message, isError: true);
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
            _state.Notify(res.Success ? Loc.Pick("已卸载加载器", "Runtime Uninstalled") : Loc.Pick("卸载失败", "Uninstall Failed"), res.Message, isError: !res.Success);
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
            _state.Notify(res.Success ? Loc.Pick("运行时安装完成", "Runtime Installed") : Loc.Pick("安装失败", "Install Failed"), res.Message, isError: !res.Success);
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
            return Loc.Pick("请先配置有效的游戏目录。", "Configure a valid game folder first.");
        }

        if (report.IsCaptureModeConfigured)
        {
            var modStateHint = report.ActiveModCount > 0
                ? Loc.Pick(
                    $"⚠ 当前仍有 {report.ActiveModCount} 个 Mod 挂载，进图易崩溃，建议重新点击开启安全隔离或关闭抓帧。",
                    $"⚠ {report.ActiveModCount} mod(s) are still mounted; entering a map may crash. Isolate mods or exit capture mode.")
                : report.SuspendedCaptureModCount > 0
                    ? Loc.Pick(
                        $"已安全暂挂 {report.SuspendedCaptureModCount} 个 Mod（关闭抓帧后自动恢复）。",
                        $"Safely suspended {report.SuspendedCaptureModCount} mod(s) (auto-restored when capture mode turns off).")
                    : Loc.Pick("当前无挂载 Mod（纯净抓帧环境）。", "No mods mounted (clean capture environment).");

            if (report.RunningGamePids.Count == 0)
            {
                return Loc.Pick(
                    $"已开启安全抓帧模式（NativePaletteViews = 0，ReserveSlots = 0，hunting = 2）；{modStateHint}下次启动游戏即可抓帧。",
                    $"Safe capture mode enabled (NativePaletteViews = 0, ReserveSlots = 0, hunting = 2). {modStateHint} Ready on next game launch.");
            }

            if (report.LiveFrameCaptureReady == true)
            {
                return Loc.Pick(
                    $"抓帧模式已生效（可直接 F8 / MCP 抓帧）；{modStateHint}抓帧完成后请关闭以恢复满血 v3 性能。",
                    $"Capture mode active (ready for F8 / MCP capture). {modStateHint} Turn off after capture to restore full v3 performance.");
            }

            return Loc.Pick(
                $"配置已开启抓帧模式，但当前运行中的游戏仍为 v3 性能模式；{modStateHint}请重启游戏使抓帧模式生效。",
                $"Capture mode configured, but the running game is still in v3 mode. {modStateHint} Restart the game to take effect.");
        }

        if (report.RunningGamePids.Count > 0 && report.LiveFrameCaptureReady == true)
        {
            return Loc.Pick(
                "抓帧模式已关闭（d3dx.ini 已恢复 NativePaletteViews = 1），下次重启游戏后恢复满血 v3 性能。",
                "Capture mode turned off (d3dx.ini restored to NativePaletteViews = 1). Restart the game to restore full v3 performance.");
        }

        if (report.LiveSkinProbeSupported == true)
        {
            return Loc.Pick(
                "当前为标准 v3 高性能模式（descriptor_native_palette_views = 1），且已支持免重启运行时蒙皮探针（无需切抓帧模式即可秒级建档）。",
                "Standard v3 high-performance mode (descriptor_native_palette_views = 1) with zero-restart Skin Probe ready.");
        }

        return Loc.Pick(
            "当前为标准 v3 高性能模式（descriptor_native_palette_views = 1，抓帧已关闭）。",
            "Standard v3 high-performance mode (descriptor_native_palette_views = 1, capture off).");
    }

    private static string BuildModKeysLockStatusText(GameHealthReport report)
    {
        if (!report.IsValid)
        {
            return Loc.Pick("请先配置有效的游戏目录。", "Configure a valid game folder first.");
        }

        var effectiveLocked = report.LiveModKeysLocked ?? report.IsModKeysLockedConfigured;
        if (report.RunningGamePids.Count > 0)
        {
            if (effectiveLocked)
            {
                return Loc.Pick(
                    "运行中生效：所有 Mod 按键输入已锁定（键盘/鼠标/手柄均不会触发 Mod 切换；F10 热重载不受影响）。",
                    "Active in game: all Mod hotkeys are locked (keyboard/mouse/gamepad disabled for mods; F10 reload still works).");
            }
            return Loc.Pick(
                "运行中状态：Mod 按键已解锁，游戏内可正常切换外观。",
                "Active in game: Mod hotkeys are unlocked.");
        }

        return effectiveLocked
            ? Loc.Pick("已配置为锁定状态（d3dx.ini: mod_keys = 0），启动游戏后自动锁定所有 Mod 按键。", "Configured locked (d3dx.ini: mod_keys = 0); all Mod hotkeys will be locked on game launch.")
            : Loc.Pick("当前未锁定（d3dx.ini: mod_keys = 1），游戏内 Mod 按键正常生效。", "Currently unlocked (d3dx.ini: mod_keys = 1); Mod hotkeys work normally.");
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
                GameDirectory = GameDirectory,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath
            });
            _state.Notify(
                res.Success
                    ? (nextLocked ? Loc.Pick("Mod 按键已锁定", "Mod Keys Locked") : Loc.Pick("Mod 按键已解锁", "Mod Keys Unlocked"))
                    : Loc.Pick("切换按键锁定失败", "Toggle Mod Key Lock Failed"),
                res.Message,
                isError: !res.Success);
            _state.RaiseInputProtectionChanged();
            await RunDiagnosticsAsync();
        }
        finally
        {
            IsTogglingModKeysLock = false;
        }
    }

    [RelayCommand]
    private async Task ToggleForegroundGuardAsync()
    {
        if (!IsGameDirValid || IsTogglingForegroundGuard)
        {
            return;
        }

        IsTogglingForegroundGuard = true;
        try
        {
            var nextEnabled = !IsForegroundWindowGuardEnabled;
            var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
            {
                Action = nextEnabled ? "foreground-guard-on" : "foreground-guard-off",
                GameDirectory = GameDirectory,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath
            });
            _state.Notify(
                res.Success
                    ? (nextEnabled ? Loc.Pick("已开启前台焦点保护", "Foreground Input Guard Enabled") : Loc.Pick("已关闭前台焦点保护", "Foreground Input Guard Disabled"))
                    : Loc.Pick("切换前台焦点保护失败", "Toggle Foreground Guard Failed"),
                res.Message,
                isError: !res.Success);
            _state.RaiseInputProtectionChanged();
            await RunDiagnosticsAsync();
        }
        finally
        {
            IsTogglingForegroundGuard = false;
        }
    }

    [RelayCommand]
    private async Task ToggleVerboseDx12LoggingAsync()
    {
        if (!IsGameDirValid || IsTogglingVerboseDx12Logging)
        {
            return;
        }

        IsTogglingVerboseDx12Logging = true;
        try
        {
            var nextDebug = !IsVerboseDx12LoggingEnabled;
            var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
            {
                Action = nextDebug ? "dx12-logging-debug" : "dx12-logging-warning",
                GameDirectory = GameDirectory,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath
            });
            _state.Notify(
                res.Success
                    ? (nextDebug ? Loc.Pick("已开启详细 DX12 排障日志", "Verbose DX12 Debug Log Enabled") : Loc.Pick("已恢复轻量 DX12 诊断日志", "Lightweight DX12 Log Restored"))
                    : Loc.Pick("切换 DX12 日志级别失败", "Toggle DX12 Log Level Failed"),
                res.Message,
                isError: !res.Success);
            await RunDiagnosticsAsync();
        }
        finally
        {
            IsTogglingVerboseDx12Logging = false;
        }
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
                res.Success
                    ? (enableCapture ? Loc.Pick("已开启安全抓帧模式", "Safe Capture Mode Enabled") : Loc.Pick("已关闭抓帧模式", "Capture Mode Disabled"))
                    : Loc.Pick("切换抓帧模式失败", "Toggle Capture Mode Failed"),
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
        _state.Notify(res.Success ? Loc.Pick("修复完成", "Repair Complete") : Loc.Pick("修复失败", "Repair Failed"), res.Message, isError: !res.Success);
        await RunDiagnosticsAsync();
    }

    [RelayCommand]
    private async Task UploadDiagnosticReportAsync()
    {
        if (IsUploadingCrashReport) return;
        var dir = (GameDirectory ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            _state.Notify(
                Loc.Pick("无法收集日志", "Cannot Collect Logs"),
                Loc.Pick("请先配置有效的游戏目录。", "Configure a valid game folder first."),
                isError: true);
            return;
        }

        IsUploadingCrashReport = true;
        try
        {
            var detection = await Task.Run(() =>
            {
                var mods = _state.ModService.ListMods(dir);
                return _state.CrashReports.BuildManualDiagnosticReport(
                    dir,
                    mods,
                    AppUpdateService.GetCurrentVersion());
            });

            var p = detection.Payload;
            var sizeKb = detection.EstimatedJsonBytes / 1024.0;
            var moduleLine = string.IsNullOrWhiteSpace(p.FaultModule)
                ? Loc.Pick("无近期崩溃模块", "None detected")
                : (string.IsNullOrWhiteSpace(p.FaultModuleVersion) ? p.FaultModule : $"{p.FaultModule} ({p.FaultModuleVersion})");
            var logLines = p.D3d12LogTail.Count;
            var logStatus = string.IsNullOrWhiteSpace(p.D3d12LogStatus) ? "unknown" : p.D3d12LogStatus;
            var playerLogLines = p.PlayerLogTail?.Count ?? 0;

            var promptText = Loc.Pick(
                $"即将把脱敏后的诊断日志摘要上传给开发者用于排查，是否继续？\n\n" +
                $"• 摘要签名：{p.CrashSignature}\n" +
                $"• 检测来源：{p.DetectionSource}\n" +
                $"• 近期故障模块：{moduleLine}\n" +
                $"• 已启用 Mod：{p.ActiveModCount} 个\n" +
                $"• d3d12_log.txt 尾迹：{logLines} 行（状态：{logStatus}）\n" +
                $"• Player.log 尾迹：{playerLogLines} 行（最多 1000 行）\n" +
                $"• 上传体积：约 {sizeKb:F1} KB（自动隐藏用户名与本地路径，不含完整大日志）",
                $"Upload a sanitized diagnostic log summary to help diagnose issues?\n\n" +
                $"• Signature: {p.CrashSignature}\n" +
                $"• Source: {p.DetectionSource}\n" +
                $"• Recent Fault Module: {moduleLine}\n" +
                $"• Active Mods: {p.ActiveModCount}\n" +
                $"• d3d12_log.txt tail: {logLines} folded line(s) (status: {logStatus})\n" +
                $"• Player.log tail: {playerLogLines} line(s) (up to 1000)\n" +
                $"• Payload Size: ~{sizeKb:F1} KB (paths & username masked, no raw logs)");

            var confirm = System.Windows.MessageBox.Show(
                promptText,
                Loc.Pick("手动上传诊断日志", "Upload Diagnostic Log"),
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Question);

            if (confirm != System.Windows.MessageBoxResult.Yes)
            {
                return;
            }

            var mode = NetworkProxyHelper.NormalizeProxyMode(SelectedProxyModeOption?.Key, HttpProxy);
            var upload = await _state.CrashReports.UploadAsync(
                p,
                _state.Settings.ResolvedCrashReportEndpoint,
                mode,
                HttpProxy);

            _state.CrashReportHistory.Append(new CrashReportHistoryRecord(
                UploadedAtUtc: DateTimeOffset.UtcNow.ToString("O"),
                Trigger: "manual",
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
                    Loc.Pick("诊断日志已上传", "Diagnostic Log Uploaded"),
                    upload.Deduplicated
                        ? Loc.Pick($"该特征今日上报已达上限{idNote}，感谢反馈。", $"Daily quota reached for this signature{idNote}. Thank you!")
                        : Loc.Pick($"已成功上传脱敏诊断摘要{idNote}，反馈问题时可提供此 ID。", $"Sanitized diagnostic summary uploaded{idNote}. Share this ID when reporting issues."));
            }
            else
            {
                _state.Notify(
                    Loc.Pick("诊断日志上传失败", "Diagnostic Upload Failed"),
                    upload.Message,
                    isError: true);
            }
        }
        finally
        {
            IsUploadingCrashReport = false;
        }
    }

    [RelayCommand]
    private void DetectSystemProxy()
    {
        RefreshDetectedProxyStatus();
        var snap = NetworkProxyHelper.DetectSystemProxy();
        _state.Notify(
            Loc.Pick("系统代理检测完成", "System Proxy Detected"),
            snap.HasProxy
                ? Loc.Pick($"检测到系统代理：{snap.DisplaySummary}（来源：{snap.Source}）", $"Detected system proxy: {snap.DisplaySummary} ({snap.Source})")
                : Loc.Pick("未检测到系统代理，当前将使用直连。", "No system proxy detected; direct connection will be used."));
    }

    [RelayCommand]
    private async Task TestProxyConnectivityAsync()
    {
        if (IsTestingProxy) return;
        IsTestingProxy = true;
        try
        {
            var mode = NetworkProxyHelper.NormalizeProxyMode(SelectedProxyModeOption?.Key, HttpProxy);
            var (success, _, effectiveProxy, message) = await NetworkProxyHelper.TestConnectivityAsync(mode, HttpProxy);
            _state.Notify(
                success ? Loc.Pick("网络连通性正常", "Connection OK") : Loc.Pick("网络连接测试失败", "Connection Test Failed"),
                Loc.Pick($"当前通道：{effectiveProxy} · {message}", $"Route: {effectiveProxy} · {message}"),
                isError: !success);
        }
        finally
        {
            IsTestingProxy = false;
            RefreshDetectedProxyStatus();
        }
    }

    private void RefreshDetectedProxyStatus()
    {
        var mode = NetworkProxyHelper.NormalizeProxyMode(SelectedProxyModeOption?.Key, HttpProxy);
        if (mode == NetworkProxyHelper.ModeDirect)
        {
            DetectedProxyStatusText = Loc.Pick("当前模式：直连（忽略系统代理）", "Active mode: Direct (ignoring system proxy)");
            return;
        }

        if (mode == NetworkProxyHelper.ModeCustom)
        {
            var normalized = NetworkProxyHelper.NormalizeProxyAddress(HttpProxy);
            DetectedProxyStatusText = normalized is not null
                ? Loc.Pick($"当前模式：手动代理 → {normalized.ToString().TrimEnd('/')}", $"Active mode: Custom proxy → {normalized.ToString().TrimEnd('/')}")
                : Loc.Pick("手动代理地址为空或格式无效，将自动回退至系统代理检测。", "Custom proxy is empty or invalid; will fall back to system proxy.");
            return;
        }

        var snap = NetworkProxyHelper.DetectSystemProxy();
        DetectedProxyStatusText = snap.HasProxy
            ? Loc.Pick($"✓ 已自动检测到系统代理：{snap.DisplaySummary}（{snap.Source}，支持运行中实时切换）", $"✓ System proxy detected: {snap.DisplaySummary} ({snap.Source}, hot-switches live)")
            : Loc.Pick("未检测到系统代理（当前直连；开启代理软件系统代理后自动生效）", "No system proxy detected (direct; auto-activates when system proxy turns on)");
    }

    [RelayCommand]
    private void ClearImageCache()
    {
        _state.ImageCache.ClearCache();
        RefreshCacheSize();
        _state.Notify(
            Loc.Pick("缓存已清理", "Cache Cleared"),
            Loc.Pick("GameBanana 图片磁盘缓存已清空。", "GameBanana image disk cache has been cleared."));
    }

    [RelayCommand]
    private async Task CheckAppUpdateAsync()
    {
        if (IsCheckingAppUpdate) return;
        IsCheckingAppUpdate = true;
        AppVersionStatusText = Loc.Pick(
            $"当前版本 v{AppUpdateService.GetCurrentVersion()} · 正在检查最新版本…",
            $"Current v{AppUpdateService.GetCurrentVersion()} · Checking for updates…");

        try
        {
            var mode = NetworkProxyHelper.NormalizeProxyMode(SelectedProxyModeOption?.Key, HttpProxy);
            var result = await _state.AppUpdate.CheckForUpdatesAsync(mode, HttpProxy);
            if (!result.Success)
            {
                HasAppUpdateAvailable = false;
                LatestAppReleaseUrl = result.ReleaseUrl;
                AppVersionStatusText = Loc.Pick(
                    $"当前版本 v{result.CurrentVersion} · 检查更新失败：{result.ErrorMessage}",
                    $"Current v{result.CurrentVersion} · Update check failed: {result.ErrorMessage}");
                _state.Notify(
                    Loc.Pick("检查更新失败", "Update Check Failed"),
                    result.ErrorMessage ?? string.Empty,
                    isError: true);
                return;
            }

            _latestAppUpdateResult = result;
            LatestAppReleaseUrl = result.ReleaseUrl;
            HasAppUpdateAvailable = result.HasUpdate;
            HasAppDirectDownload = result.HasUpdate && !string.IsNullOrWhiteSpace(result.DownloadUrl);
            if (result.HasUpdate)
            {
                AppVersionStatusText = HasAppDirectDownload
                    ? Loc.Pick(
                        $"发现新版本 v{result.LatestVersion}（当前 v{result.CurrentVersion}）！点击「一键自动更新」自动下载并原地重启升级。",
                        $"New version v{result.LatestVersion} available (current v{result.CurrentVersion})! Click 'Update Now' for automatic in-place upgrade.")
                    : Loc.Pick(
                        $"发现新版本 v{result.LatestVersion}（当前 v{result.CurrentVersion}）！点击右侧按钮前往 Release 页面下载更新。",
                        $"New version v{result.LatestVersion} available (current v{result.CurrentVersion})! Click the button to download from Releases.");
                _state.Notify(
                    Loc.Pick($"发现新版本 v{result.LatestVersion}", $"Update Available: v{result.LatestVersion}"),
                    HasAppDirectDownload
                        ? Loc.Pick("支持一键下载并自动原地升级。", "Ready for one-click automatic in-place update.")
                        : Loc.Pick("可点击「前往下载新版」打开 Release 页面。", "Click 'Download New Version' to open the Releases page."));
            }
            else
            {
                AppVersionStatusText = Loc.Pick(
                    $"✓ 当前已是最新版本 v{result.CurrentVersion}（线上最新 v{result.LatestVersion}）。",
                    $"✓ You are up to date on v{result.CurrentVersion} (latest v{result.LatestVersion}).");
                _state.Notify(
                    Loc.Pick("已是最新版本", "Up to Date"),
                    Loc.Pick($"当前版本 v{result.CurrentVersion} 已是最新。", $"v{result.CurrentVersion} is the latest release."));
            }
        }
        finally
        {
            IsCheckingAppUpdate = false;
        }
    }

    [RelayCommand]
    private async Task DownloadAndApplyAppUpdateAsync()
    {
        if (IsAutoUpdatingApp || _latestAppUpdateResult is null || string.IsNullOrWhiteSpace(_latestAppUpdateResult.DownloadUrl))
        {
            _ = OpenAppReleasePageAsync();
            return;
        }

        var targetDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var confirm = System.Windows.MessageBox.Show(
            Loc.Pick(
                $"即将自动下载 v{_latestAppUpdateResult.LatestVersion} 并覆盖更新当前目录：\n{targetDir}\n\n更新完成后会自动重启管理器（所有配置与已安装 Mod 均不受影响）。是否继续？",
                $"Download v{_latestAppUpdateResult.LatestVersion} and update this folder in place?\n{targetDir}\n\nThe manager will restart automatically (settings & mods are preserved)."),
            Loc.Pick("一键自动更新", "Auto-Update Manager"),
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Question);

        if (confirm != System.Windows.MessageBoxResult.Yes) return;

        IsAutoUpdatingApp = true;
        try
        {
            var mode = NetworkProxyHelper.NormalizeProxyMode(SelectedProxyModeOption?.Key, HttpProxy);
            var progress = new Progress<(double Percent, string Status)>(p =>
            {
                AppVersionStatusText = Loc.Pick(
                    $"正在升级至 v{_latestAppUpdateResult.LatestVersion}：{p.Status}",
                    $"Updating to v{_latestAppUpdateResult.LatestVersion}: {p.Status}");
            });

            var activeThreads = ParallelHttpDownloader.NormalizeThreadCount(SelectedDownloadThreadOption?.Threads ?? _state.Settings.ResolvedDownloadThreadCount);
            var staged = await _state.AppUpdate.DownloadAndStageUpdateAsync(
                _latestAppUpdateResult,
                mode,
                HttpProxy,
                progress,
                downloadThreadCount: activeThreads);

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
            AppVersionStatusText = Loc.Pick(
                $"自动更新失败：{ex.Message}",
                $"Auto-update failed: {ex.Message}");
            _state.Notify(Loc.Pick("自动更新失败", "Auto-Update Failed"), ex.Message, isError: true);
        }
        finally
        {
            IsAutoUpdatingApp = false;
        }
    }

    [RelayCommand]
    private async Task OpenAppReleasePageAsync()
    {
        if (_latestAppUpdateResult is not null)
        {
            var dlg = new Views.UpdateNotesDialog(_latestAppUpdateResult)
            {
                Owner = Application.Current.MainWindow
            };
            if (dlg.ShowDialog() == true && dlg.RequestAutoUpdate)
            {
                await DownloadAndApplyAppUpdateAsync();
            }
            return;
        }

        AppState.OpenUrl(string.IsNullOrWhiteSpace(LatestAppReleaseUrl)
            ? AppUpdateService.DefaultReleasesPageUrl
            : LatestAppReleaseUrl);
    }

    public string ManagerRepositoryUrl => "https://github.com/lsCoding666/ProjectBunny-ModManager";
    public string RuntimeRepositoryUrl => "https://github.com/StarBobis/ProjectBunny";

    [RelayCommand]
    private void OpenManagerRepository() => AppState.OpenUrl(ManagerRepositoryUrl);

    [RelayCommand]
    private void OpenRuntimeRepository() => AppState.OpenUrl(RuntimeRepositoryUrl);

    [RelayCommand]
    private void CopyCliPath()
    {
        if (AppState.TryCopyToClipboard(CliExecutablePath, out var err))
        {
            _state.Notify(Loc.Pick("已复制路径", "Path Copied"), CliExecutablePath);
        }
        else
        {
            _state.Notify(Loc.Pick("剪贴板被占用", "Clipboard Busy"), err ?? string.Empty, isError: true);
        }
    }

    [RelayCommand]
    private void AddCliToUserPath()
    {
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var (success, _, message) = RuntimeRegistryService.AddDirectoryToUserPath(baseDir);
        RefreshCliPathState();
        _state.Notify(success ? Loc.Pick("用户 PATH 已更新", "User PATH Updated") : Loc.Pick("更新 PATH 失败", "Update PATH Failed"), message, isError: !success);
    }

    private void RefreshCliPathState()
    {
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        IsCliOnUserPath = RuntimeRegistryService.IsDirectoryOnUserPath(baseDir);
        CanAddCliToUserPath = !IsCliOnUserPath;
        CliPathButtonText = IsCliOnUserPath
            ? Loc.Pick("已在用户 PATH 中", "In User PATH")
            : Loc.Pick("加入用户 PATH", "Add to User PATH");
    }

    private static string BuildMcpConfigJson(string exePath)
    {
        var escaped = System.Text.Json.JsonEncodedText.Encode(exePath).ToString();
        return $$"""
{
  "mcpServers": {
    "projectbunny": {
      "command": "{{escaped}}",
      "args": ["mcp"]
    }
  }
}
""";
    }

    private static string BuildMcpServerEntryJson(string exePath)
    {
        var escaped = System.Text.Json.JsonEncodedText.Encode(exePath).ToString();
        return $$"""
"projectbunny": {
  "command": "{{escaped}}",
  "args": ["mcp"]
}
""";
    }

    [RelayCommand]
    private void CopyMcpConfig()
    {
        if (AppState.TryCopyToClipboard(McpConfigJson, out var err))
        {
            _state.Notify(
                Loc.Pick("已复制 MCP 配置", "MCP Config Copied"),
                Loc.Pick("可直接粘贴到 Claude / Cursor / Antigravity 等 Agent 客户端的 MCP 配置文件。", "Ready to paste into your Agent client's MCP configuration file."));
        }
        else
        {
            _state.Notify(Loc.Pick("剪贴板被占用", "Clipboard Busy"), err ?? string.Empty, isError: true);
        }
    }

    [RelayCommand]
    private void CopyMcpServerEntry()
    {
        var snippet = BuildMcpServerEntryJson(CliExecutablePath);
        if (AppState.TryCopyToClipboard(snippet, out var err))
        {
            _state.Notify(
                Loc.Pick("已复制 Server 片段", "MCP Entry Copied"),
                Loc.Pick("可粘贴到现有 mcpServers 对象内部。", "Ready to paste inside an existing mcpServers object."));
        }
        else
        {
            _state.Notify(Loc.Pick("剪贴板被占用", "Clipboard Busy"), err ?? string.Empty, isError: true);
        }
    }

    [RelayCommand]
    private void InstallMcpSkill()
    {
        var res = _state.SkillInstaller.InstallBundledSkill("projectbunny-manager", overwrite: true);
        RefreshMcpSkillState();
        _state.Notify(
            res.Success ? Loc.Pick("配套 Skill 已安装", "Companion Skill Installed") : Loc.Pick("安装 Skill 失败", "Skill Install Failed"),
            res.Message,
            isError: !res.Success);
    }

    private void RefreshMcpSkillState()
    {
        var bundled = _state.SkillInstaller
            .ListBundledSkills()
            .FirstOrDefault(s => s.Name.Equals("projectbunny-manager", StringComparison.OrdinalIgnoreCase));

        if (bundled is null)
        {
            CanInstallMcpSkill = false;
            McpSkillButtonText = Loc.Pick("未找到内置 Skill", "Bundled Skill Missing");
        }
        else if (bundled.IsInstalled && bundled.IsUpToDate)
        {
            CanInstallMcpSkill = true;
            McpSkillButtonText = Loc.Pick("配套 Skill 已最新（重装）", "Skill Up-to-Date (Reinstall)");
        }
        else if (bundled.IsInstalled)
        {
            CanInstallMcpSkill = true;
            McpSkillButtonText = Loc.Pick("更新配套 Skill", "Update Companion Skill");
        }
        else
        {
            CanInstallMcpSkill = true;
            McpSkillButtonText = Loc.Pick("一键安装配套 Skill", "Install Companion Skill");
        }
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
