using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using ProjectBunny.App.Localization;
using ProjectBunny.App.Services;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;

namespace ProjectBunny.App.ViewModels;

public partial class HealthCheckItemViewModel : ObservableObject
{
    public HealthCheckItem Model { get; }

    public HealthCheckItemViewModel(HealthCheckItem model)
    {
        Model = model;
    }

    public string Title => Loc.Pick(Model.TitleZh, Model.TitleEn);
    public string Detail => Loc.Pick(Model.DetailZh, Model.DetailEn);
    public bool IsPass => Model.Severity == HealthCheckSeverity.Pass;
    public bool IsWarning => Model.Severity == HealthCheckSeverity.Warning;
    public bool IsError => Model.Severity == HealthCheckSeverity.Error;

    public string SeverityBadge => Model.Severity switch
    {
        HealthCheckSeverity.Pass => Loc.Pick("通过", "PASS"),
        HealthCheckSeverity.Warning => Loc.Pick("注意", "WARN"),
        _ => Loc.Pick("需处理", "ERROR")
    };
}

public sealed class GraphicsRouteOptionViewModel
{
    public GraphicsRouteSpec? Spec { get; }

    public GraphicsRouteOptionViewModel(GraphicsRouteSpec? spec, bool isRecommended)
    {
        Spec = spec;
        IsRecommended = isRecommended;
    }

    public static GraphicsRouteOptionViewModel CreateDisabledOption() => new(null, false);

    public bool IsDisabledOption => Spec is null;
    public bool IsRecommended { get; }
    public string RouteId => Spec?.RouteId ?? string.Empty;
    public string DisplayTitle => Spec is null
        ? Loc.Pick("已关闭（不启用图形增强）", "Disabled (Off)")
        : IsRecommended
            ? $"{Loc.Pick(Spec.TitleZh, Spec.TitleEn)}  ★ {Loc.Pick("本机推荐", "Recommended")}"
            : Loc.Pick(Spec.TitleZh, Spec.TitleEn);

    public override string ToString() => DisplayTitle;
}

public sealed class ExtensionDownloadSourceOptionViewModel
{
    public string SourceCode { get; }
    public string DisplayName { get; }

    public ExtensionDownloadSourceOptionViewModel(string sourceCode, string displayName)
    {
        SourceCode = sourceCode;
        DisplayName = displayName;
    }

    public override string ToString() => DisplayName;
}

public sealed class MultiFrameGenOptionViewModel
{
    public MultiFrameGenMode Mode { get; }
    public string DisplayName { get; }

    public MultiFrameGenOptionViewModel(MultiFrameGenMode mode, string displayName)
    {
        Mode = mode;
        DisplayName = displayName;
    }

    public override string ToString() => DisplayName;
}

public partial class ExtensionPackageItemViewModel : ObservableObject
{
    private readonly ExtensionsViewModel _parent;
    public UpstreamPackageSpec Spec { get; }

    [ObservableProperty] private bool _isInstalled;

    public ExtensionPackageItemViewModel(ExtensionsViewModel parent, UpstreamPackageSpec spec, bool isInstalled)
    {
        _parent = parent;
        Spec = spec;
        _isInstalled = isInstalled;
    }

    public string DisplayName => Spec.DisplayName;
    public string AuthorAndLicense => $"{Spec.UpstreamAuthor} · {Spec.LicenseName}";

    // Both GitHub Release API packages and ReShade (reshade.me) support automated download!
    public bool CanAutoDownload =>
        Spec.PackageId.Equals(GraphicsExtensionCatalogService.PkgReShade64, StringComparison.OrdinalIgnoreCase)
        || (!string.IsNullOrWhiteSpace(Spec.OfficialReleaseApiOrDownloadUrl)
            && Spec.OfficialReleaseApiOrDownloadUrl.StartsWith("https://api.github.com/", StringComparison.OrdinalIgnoreCase));

    public string StatusBadge => IsInstalled
        ? Loc.Pick("已就绪", "Ready")
        : Loc.Pick("未下载", "Missing");

    partial void OnIsInstalledChanged(bool value) => OnPropertyChanged(nameof(StatusBadge));

    [RelayCommand]
    private Task DownloadAsync() => _parent.DownloadUpstreamPackageAsync(Spec);

    [RelayCommand]
    private Task ImportLocalAsync() => _parent.ImportLocalPackageAsync(Spec);

    [RelayCommand]
    private void OpenRepo() => AppState.OpenUrl(Spec.UpstreamRepoUrl);
}

public partial class ProprietarySlotItemViewModel : ObservableObject
{
    private readonly ExtensionsViewModel _parent;
    public string FileName { get; }

    [ObservableProperty] private bool _isReady;
    [ObservableProperty] private string _resolvedSourceText = string.Empty;

    public ProprietarySlotItemViewModel(ExtensionsViewModel parent, string fileName, string? resolvedPath)
    {
        _parent = parent;
        FileName = fileName;
        UpdateResolved(resolvedPath);
    }

    public string StatusBadge => IsReady
        ? Loc.Pick("已就绪", "Ready")
        : Loc.Pick("待定位", "Not Found");

    public void UpdateResolved(string? resolvedPath)
    {
        IsReady = !string.IsNullOrWhiteSpace(resolvedPath);
        ResolvedSourceText = IsReady
            ? Loc.Pick($"已就绪：{resolvedPath}", $"Ready: {resolvedPath}")
            : Loc.Pick("点击上方「一键全自动配置并启用」将自动在本机下载目录扫描定位，或手动选择本地 .dll", "Click 1-Click Auto Setup above to auto-scan your local Downloads/Desktop, or import manually");
        OnPropertyChanged(nameof(StatusBadge));
    }

    [RelayCommand]
    private Task AutoScanAsync() => _parent.AutoScanProprietaryBinaryAsync(FileName);

    [RelayCommand]
    private Task ImportFileAsync() => _parent.ImportProprietaryBinaryAsync(FileName);
}

public partial class ExtraDllItemViewModel : ObservableObject
{
    private readonly ExtensionsViewModel _parent;
    public ExtraDllEntry Entry { get; }
    private readonly PeValidationResult _validation;

    [ObservableProperty] private bool _enabled;

    public ExtraDllItemViewModel(ExtensionsViewModel parent, ExtraDllEntry entry, PeValidationResult validation)
    {
        _parent = parent;
        Entry = entry;
        _validation = validation;
        _enabled = entry.Enabled;
    }

    public string DisplayName => string.IsNullOrWhiteSpace(Entry.DisplayName)
        ? Path.GetFileName(Entry.DllPath)
        : Entry.DisplayName;

    public string DllPath => Entry.DllPath;
    public bool IsValid => _validation.IsValid;
    public bool IsManaged => !string.IsNullOrWhiteSpace(Entry.ManagedByExtensionId);
    public bool IsModeLockedToChain => Dlss5OrchestratorService.IsModeLockedToRuntimeChain(Entry);
    public bool CanSwitchMode => !IsModeLockedToChain;

    public string ModeSwitchTooltip => IsModeLockedToChain
        ? Loc.Pick(
            "OptiScaler / AMDNR 托管入口必须由 d3d12.dll 在创建设备前链式加载，已锁定并禁止切换为窗口钩子 (WH_CBT) 或晚注入，以免崩溃无响应。",
            "OptiScaler / AMDNR managed entries must load early via d3d12.dll RuntimeChain. Switching to WH_CBT or late injection is disabled to prevent hangs/crashes.")
        : Loc.Pick(
            "切换注入模式：d3d12 链式加载 / 外部远程线程 / 窗口钩子 (WH_CBT)",
            "Cycle injection mode: d3d12 Chain / External RemoteThread / Window Hook (WH_CBT)");

    public string ValidationBadge => _validation.IsValid
        ? "x64 DLL"
        : Loc.Pick("校验未过", "Invalid");

    public string ModeBadge => Entry.Mode switch
    {
        DllInjectionMode.RuntimeChain => Loc.Pick("模式：d3d12 内链加载 (推荐)", "Mode: d3d12 Chain (Recommended)"),
        DllInjectionMode.ExternalRemoteThread => Loc.Pick("模式：外部远程线程 (LoadLibraryW)", "Mode: External RemoteThread"),
        DllInjectionMode.ExternalCbtHook => Loc.Pick("模式：窗口钩子 (WH_CBT)", "Mode: Window Hook (WH_CBT)"),
        _ => Entry.Mode.ToString()
    };

    public string NotesText
    {
        get
        {
            if (!_validation.IsValid)
            {
                return _validation.Message;
            }
            if (!string.IsNullOrWhiteSpace(Entry.Notes))
            {
                return Entry.Notes!;
            }
            return IsManaged
                ? Loc.Pick("由内置图形增强路线自动托管", "Managed by built-in graphics route")
                : Loc.Pick("自定义附加库", "Custom extra library");
        }
    }

    partial void OnEnabledChanged(bool value)
    {
        if (Entry.Enabled == value) return;
        Entry.Enabled = value;
        _ = _parent.PersistAndSyncEntriesAsync();
    }

    [RelayCommand]
    private Task CycleModeAsync() => _parent.CycleEntryModeAsync(Entry);

    [RelayCommand]
    private Task MoveUpAsync() => _parent.MoveEntryAsync(Entry, -1);

    [RelayCommand]
    private Task MoveDownAsync() => _parent.MoveEntryAsync(Entry, +1);

    [RelayCommand]
    private void OpenFolder() => AppState.OpenInExplorer(Entry.DllPath, selectFile: true);

    [RelayCommand]
    private Task RemoveAsync() => _parent.RemoveEntryAsync(Entry);
}

public partial class ExtensionsViewModel : ObservableObject
{
    private readonly AppState _state;
    private GpuCapabilityReport? _cachedGpu;
    private bool _suppressMasterToggleSave;

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _extensionsRootPath = string.Empty;
    [ObservableProperty] private bool _enableExtraDllInjection;
    [ObservableProperty] private bool _enableOverlayChinese = true;
    [ObservableProperty] private ExtensionDownloadSourceOptionViewModel? _selectedDownloadSource;
    [ObservableProperty] private MultiFrameGenOptionViewModel? _selectedMultiFrameGen;
    [ObservableProperty] private bool _isMultiFrameGenEnabled = true;
    [ObservableProperty] private string _multiFrameGenHintText = string.Empty;
    [ObservableProperty] private bool _hasMultiFrameGenHint;
    [ObservableProperty] private string _gpuHeadlineText = string.Empty;
    [ObservableProperty] private string _runtimeLiveStatusText = string.Empty;
    [ObservableProperty] private string _oneClickProgressText = string.Empty;
    [ObservableProperty] private bool _hasOneClickProgress;
    [ObservableProperty] private bool _hasGpuAdvisories;
    [ObservableProperty] private bool _hasWildFilesToClean;
    [ObservableProperty] private bool _hasArchivedWildBackup;
    [ObservableProperty] private GraphicsRouteOptionViewModel? _selectedRoute;
    [ObservableProperty] private string _selectedRouteSummary = string.Empty;
    [ObservableProperty] private string _selectedRouteHotkeyText = string.Empty;
    [ObservableProperty] private string _activeRouteBadgeText = string.Empty;
    [ObservableProperty] private bool _hasActiveRoute;
    [ObservableProperty] private bool _hasRequiredProprietaryFiles;
    [ObservableProperty] private bool _hasNoDllEntries = true;

    public ObservableCollection<string> GpuAdvisories { get; } = [];
    public ObservableCollection<HealthCheckItemViewModel> HealthItems { get; } = [];
    public ObservableCollection<GraphicsRouteOptionViewModel> AvailableRoutes { get; } = [];
    public ObservableCollection<ExtensionDownloadSourceOptionViewModel> DownloadSourceOptions { get; } = [];
    public ObservableCollection<MultiFrameGenOptionViewModel> MultiFrameGenOptions { get; } = [];
    public ObservableCollection<ExtensionPackageItemViewModel> RequiredPackages { get; } = [];
    public ObservableCollection<ProprietarySlotItemViewModel> RequiredProprietaryFiles { get; } = [];
    public ObservableCollection<ExtraDllItemViewModel> DllEntries { get; } = [];

    public ExtensionsViewModel(AppState state)
    {
        _state = state;
        _extensionsRootPath = _state.ExtensionCatalog.ExtensionsRoot;
        _state.SettingsChanged += () => Application.Current?.Dispatcher.InvokeAsync(LoadFromState);
        Loc.LanguageChanged += () => Application.Current?.Dispatcher.InvokeAsync(LoadFromState);
    }

    partial void OnEnableExtraDllInjectionChanged(bool value)
    {
        if (_suppressMasterToggleSave) return;
        _state.Settings.EnableExtraDllInjection = value;
        _ = PersistAndSyncEntriesAsync();
    }

    partial void OnEnableOverlayChineseChanged(bool value)
    {
        if (_suppressMasterToggleSave) return;
        _state.Settings.EnableExtensionOverlayChinese = value;
        _state.SettingsService.Save(_state.Settings);
        var res = _state.Dlss5Orchestrator.ApplyOverlayChinesePreferenceToActiveWorkspace(_state.Settings);
        OneClickProgressText = res.Message;
    }

    partial void OnSelectedDownloadSourceChanged(ExtensionDownloadSourceOptionViewModel? value)
    {
        if (_suppressMasterToggleSave || value is null) return;
        _state.Settings.ExtensionDownloadSource = value.SourceCode;
        _state.SettingsService.Save(_state.Settings);
    }

    partial void OnSelectedMultiFrameGenChanged(MultiFrameGenOptionViewModel? value)
    {
        if (_suppressMasterToggleSave || value is null) return;
        _state.Settings.MultiFrameGen = value.Mode;
        _state.SettingsService.Save(_state.Settings);
        var tier = _cachedGpu?.PrimaryAdapter?.Tier ?? GpuArchitectureTier.Unknown;
        var res = _state.Dlss5Orchestrator.ApplyMultiFrameGenPreferenceToActiveWorkspace(_state.Settings, tier);
        var vramGiB = _cachedGpu?.PrimaryAdapter?.DedicatedVramGiB ?? 16.0;
        var vramTip = (value.Mode >= MultiFrameGenMode.Mfg4x && vramGiB > 0 && vramGiB <= 12.5)
            ? Loc.Pick("（提示：当前显存 ≤12GB，4K + 多角色 Mod 下若显存吃紧可切至 3x 甜点档）", " (Tip: ≤12GB VRAM detected; switch to 3x if VRAM gets tight at 4K with many mods)")
            : string.Empty;
        OneClickProgressText = res.Message + vramTip;
    }

    partial void OnSelectedRouteChanged(GraphicsRouteOptionViewModel? value)
    {
        RebuildSelectedRouteRequirements(value?.Spec);
        if (_suppressMasterToggleSave || value is null || IsBusy)
        {
            return;
        }

        if (value.IsDisabledOption)
        {
            if (!string.IsNullOrWhiteSpace(_state.Settings.ActiveGraphicsRouteId))
            {
                _ = DeactivateActiveRouteAsync();
            }
            return;
        }

        if (!value.RouteId.Equals(_state.Settings.ActiveGraphicsRouteId, StringComparison.OrdinalIgnoreCase))
        {
            _ = OneClickSetupAndActivateAsync();
        }
    }

    partial void OnOneClickProgressTextChanged(string value)
    {
        HasOneClickProgress = !string.IsNullOrWhiteSpace(value);
    }

    public void LoadFromState()
    {
        ExtensionsRootPath = _state.ExtensionCatalog.ExtensionsRoot;
        _suppressMasterToggleSave = true;
        EnableExtraDllInjection = _state.Settings.EnableExtraDllInjection;
        EnableOverlayChinese = _state.Settings.EnableExtensionOverlayChinese;

        DownloadSourceOptions.Clear();
        DownloadSourceOptions.Add(new ExtensionDownloadSourceOptionViewModel(
            AppSettings.ExtensionDownloadSourceCnbFirst,
            Loc.Pick("CNB 国内镜像加速优先（自动回退 GitHub）", "CNB Mirror First (Auto-fallback to GitHub)")));
        DownloadSourceOptions.Add(new ExtensionDownloadSourceOptionViewModel(
            AppSettings.ExtensionDownloadSourceOfficialDirect,
            Loc.Pick("仅官方源直连（GitHub / ReShade.me）", "Official Direct Only (GitHub / ReShade.me)")));
        var curSrc = _state.Settings.ResolvedExtensionDownloadSource;
        SelectedDownloadSource = DownloadSourceOptions.FirstOrDefault(o =>
            o.SourceCode.Equals(curSrc, StringComparison.OrdinalIgnoreCase)) ?? DownloadSourceOptions[0];
        _suppressMasterToggleSave = false;

        _cachedGpu ??= _state.GpuCapability.DetectSystemCapabilities();
        GpuHeadlineText = Loc.Pick(_cachedGpu.SummaryZh, _cachedGpu.SummaryEn);

        _suppressMasterToggleSave = true;
        RebuildMultiFrameGenOptions(_cachedGpu.PrimaryAdapter?.Tier ?? GpuArchitectureTier.Unknown);
        _suppressMasterToggleSave = false;

        GpuAdvisories.Clear();
        foreach (var adv in _cachedGpu.Advisories)
        {
            GpuAdvisories.Add(adv);
        }
        HasGpuAdvisories = GpuAdvisories.Count > 0;

        RebuildRoutes();
        RebuildDllEntries();
        RefreshHealthReportCore();
    }

    private void RebuildRoutes()
    {
        var activeId = _state.Settings.ActiveGraphicsRouteId;

        AvailableRoutes.Clear();
        AvailableRoutes.Add(GraphicsRouteOptionViewModel.CreateDisabledOption());
        foreach (var spec in GraphicsExtensionCatalogService.GetBuiltInRoutes())
        {
            var isRec = !string.IsNullOrWhiteSpace(_cachedGpu?.RecommendedRouteId)
                && spec.RouteId.Equals(_cachedGpu.RecommendedRouteId, StringComparison.OrdinalIgnoreCase);
            AvailableRoutes.Add(new GraphicsRouteOptionViewModel(spec, isRec));
        }

        _suppressMasterToggleSave = true;
        SelectedRoute = !string.IsNullOrWhiteSpace(activeId)
            ? AvailableRoutes.FirstOrDefault(r => r.RouteId.Equals(activeId, StringComparison.OrdinalIgnoreCase)) ?? AvailableRoutes[0]
            : AvailableRoutes[0];
        _suppressMasterToggleSave = false;

        UpdateActiveRouteBadge();
    }

    private void RebuildMultiFrameGenOptions(GpuArchitectureTier tier)
    {
        MultiFrameGenOptions.Clear();
        var isRtx50 = tier == GpuArchitectureTier.NvidiaBlackwellRtx50;
        var isRtx40 = tier == GpuArchitectureTier.NvidiaAdaRtx40;

        MultiFrameGenOptions.Add(new MultiFrameGenOptionViewModel(
            MultiFrameGenMode.GameDefault,
            Loc.Pick("跟随游戏内设置（默认）", "Follow In-Game Setting (Default)")));

        if (isRtx50)
        {
            MultiFrameGenOptions.Add(new MultiFrameGenOptionViewModel(
                MultiFrameGenMode.AutoDynamic,
                Loc.Pick("智能动态多倍 (2x–6x 自动贴合刷新率 ★ 推荐)", "Auto Dynamic MFG (2x–6x Match Refresh ★ Recommended)")));
            MultiFrameGenOptions.Add(new MultiFrameGenOptionViewModel(
                MultiFrameGenMode.Mfg2x,
                Loc.Pick("2x 双倍帧生成（原生 DLSS-G）", "2x Frame Gen (Native DLSS-G)")));
            MultiFrameGenOptions.Add(new MultiFrameGenOptionViewModel(
                MultiFrameGenMode.Mfg3x,
                Loc.Pick("3x 三倍帧生成（原生 DLSS-G）", "3x Multi-Frame Gen (Native DLSS-G)")));
            MultiFrameGenOptions.Add(new MultiFrameGenOptionViewModel(
                MultiFrameGenMode.Mfg4x,
                Loc.Pick("4x 四倍帧生成（原生 DLSS-G）", "4x Multi-Frame Gen (Native DLSS-G)")));
            MultiFrameGenOptions.Add(new MultiFrameGenOptionViewModel(
                MultiFrameGenMode.Mfg5x,
                Loc.Pick("5x 五倍帧生成（RTX 50 专属）", "5x Multi-Frame Gen (RTX 50 Exclusive)")));
            MultiFrameGenOptions.Add(new MultiFrameGenOptionViewModel(
                MultiFrameGenMode.Mfg6x,
                Loc.Pick("6x 六倍帧生成（RTX 50 专属）", "6x Multi-Frame Gen (RTX 50 Exclusive)")));
        }
        else
        {
            MultiFrameGenOptions.Add(new MultiFrameGenOptionViewModel(
                MultiFrameGenMode.AutoDynamic,
                Loc.Pick("智能 3x 甜点档（免改注册表 · 兼顾多 Mod 显存 ★ 推荐）", "Smart 3x Sweet Spot (No Registry Edit ★ Recommended)")));
            MultiFrameGenOptions.Add(new MultiFrameGenOptionViewModel(
                MultiFrameGenMode.Mfg2x,
                isRtx40
                    ? Loc.Pick("2x 双倍帧生成（RTX 40 原生 DLSS-G）", "2x Frame Gen (RTX 40 Native DLSS-G)")
                    : Loc.Pick("2x 双倍帧生成（无重影 XeFG + 内存伪装）", "2x Frame Gen (HUD-less XeFG + In-Memory Spoof)")));
            MultiFrameGenOptions.Add(new MultiFrameGenOptionViewModel(
                MultiFrameGenMode.Mfg3x,
                Loc.Pick("3x 三倍帧生成（无重影 XeFG + 内存态 RTX 5080 伪装）", "3x Multi-Frame Gen (HUD-less XeFG + In-Memory Spoof)")));
            MultiFrameGenOptions.Add(new MultiFrameGenOptionViewModel(
                MultiFrameGenMode.Mfg4x,
                Loc.Pick("4x 四倍帧生成（无重影 XeFG + 内存态 RTX 5080 伪装）", "4x Multi-Frame Gen (HUD-less XeFG + In-Memory Spoof)")));
        }

        var desired = _state.Settings.MultiFrameGen;
        SelectedMultiFrameGen = MultiFrameGenOptions.FirstOrDefault(o => o.Mode == desired)
            ?? MultiFrameGenOptions.LastOrDefault()
            ?? MultiFrameGenOptions[0];
    }

    private void UpdateActiveRouteBadge()
    {
        var activeId = _state.Settings.ActiveGraphicsRouteId;
        var activeSpec = GraphicsExtensionCatalogService.GetBuiltInRoutes()
            .FirstOrDefault(r => r.RouteId.Equals(activeId, StringComparison.OrdinalIgnoreCase));

        HasActiveRoute = activeSpec is not null;
        ActiveRouteBadgeText = activeSpec is not null
            ? Loc.Pick($"已启用：{activeSpec.TitleZh}", $"Active: {activeSpec.TitleEn}")
            : Loc.Pick("未启用", "Inactive");
    }

    private void RebuildSelectedRouteRequirements(GraphicsRouteSpec? spec)
    {
        RequiredPackages.Clear();
        RequiredProprietaryFiles.Clear();
        UpdateMultiFrameGenAvailability(spec);

        if (spec is null)
        {
            SelectedRouteSummary = string.Empty;
            SelectedRouteHotkeyText = string.Empty;
            HasRequiredProprietaryFiles = false;
            return;
        }

        SelectedRouteSummary = Loc.Pick(spec.SummaryZh, spec.SummaryEn);
        SelectedRouteHotkeyText = Loc.Pick(
            $"游戏内面板呼出快捷键：{spec.OverlayHotkeyHint}（已自动避开 F10 热重载）",
            $"In-Game Overlay Hotkey: {spec.OverlayHotkeyHint} (avoids F10 Mod Hot Reload)");

        var allPkgs = GraphicsExtensionCatalogService.GetBuiltInPackages();
        foreach (var pkgId in spec.RequiredPackageIds)
        {
            var pkgSpec = allPkgs.FirstOrDefault(p => p.PackageId.Equals(pkgId, StringComparison.OrdinalIgnoreCase));
            if (pkgSpec is not null)
            {
                RequiredPackages.Add(new ExtensionPackageItemViewModel(
                    this,
                    pkgSpec,
                    _state.ExtensionCatalog.IsPackageInstalled(pkgSpec.PackageId)));
            }
        }

        var gameDir = _state.Settings.GameDirectory;
        foreach (var fileName in spec.UserSuppliedFileNames)
        {
            var resolved = _state.ExtensionCatalog.TryResolveProprietaryFile(fileName, gameDir);
            RequiredProprietaryFiles.Add(new ProprietarySlotItemViewModel(this, fileName, resolved));
        }

        HasRequiredProprietaryFiles = RequiredProprietaryFiles.Count > 0;
    }

    private void UpdateMultiFrameGenAvailability(GraphicsRouteSpec? spec)
    {
        var isAmdnr = spec is not null
            && spec.RouteId.Equals(GpuCapabilityService.RouteAmdNativeAmdnr, StringComparison.OrdinalIgnoreCase);

        if (isAmdnr)
        {
            IsMultiFrameGenEnabled = false;
            HasMultiFrameGenHint = true;
            MultiFrameGenHintText = Loc.Pick(
                "AMD · AMDNR 原生路线已默认禁用多倍帧生成 (MFG)：叠开 XeFG + RTX 5080 伪装易导致崩溃无响应及停用后原版黑屏。",
                "Multi-Frame Gen (MFG) is disabled on AMDNR: combining XeFG + RTX 5080 spoofing causes hangs and post-cleanup black screens.");

            if (_state.Settings.MultiFrameGen != MultiFrameGenMode.GameDefault)
            {
                _state.Settings.MultiFrameGen = MultiFrameGenMode.GameDefault;
                _state.SettingsService.Save(_state.Settings);
            }

            if (MultiFrameGenOptions.Count > 0 && SelectedMultiFrameGen?.Mode != MultiFrameGenMode.GameDefault)
            {
                _suppressMasterToggleSave = true;
                SelectedMultiFrameGen = MultiFrameGenOptions.FirstOrDefault(o => o.Mode == MultiFrameGenMode.GameDefault)
                    ?? MultiFrameGenOptions[0];
                _suppressMasterToggleSave = false;
            }
            return;
        }

        IsMultiFrameGenEnabled = true;
        HasMultiFrameGenHint = false;
        MultiFrameGenHintText = string.Empty;
    }

    private void RebuildDllEntries()
    {
        DllEntries.Clear();
        var gameDir = _state.Settings.GameDirectory;
        var ordered = _state.Settings.ExtraDllEntries
            .OrderBy(e => e.Order)
            .ToList();
        var coercedAny = false;

        for (var i = 0; i < ordered.Count; i++)
        {
            ordered[i].Order = i;
            if (Dlss5OrchestratorService.IsModeLockedToRuntimeChain(ordered[i])
                && ordered[i].Mode != DllInjectionMode.RuntimeChain)
            {
                ordered[i].Mode = DllInjectionMode.RuntimeChain;
                coercedAny = true;
            }
            var fullPath = DllInjectionService.ResolveEntryFullPath(ordered[i].DllPath, gameDir);
            var validation = DllInjectionService.ValidatePeFile(fullPath, gameDir);
            DllEntries.Add(new ExtraDllItemViewModel(this, ordered[i], validation));
        }

        if (coercedAny)
        {
            _state.SettingsService.Save(_state.Settings);
        }

        HasNoDllEntries = DllEntries.Count == 0;
    }

    private void RefreshHealthReportCore()
    {
        var report = _state.GraphicsHealthCheck.RunHealthCheck(_state.Settings, _cachedGpu);
        RuntimeLiveStatusText = Loc.Pick(report.RuntimeInjectionStatusZh, report.RuntimeInjectionStatusEn);
        HasWildFilesToClean = report.WildGameRootFiles.Count > 0;
        HasArchivedWildBackup = Directory.Exists(_state.GraphicsHealthCheck.CleanupsRoot)
            && Directory.GetDirectories(_state.GraphicsHealthCheck.CleanupsRoot).Length > 0;

        HealthItems.Clear();
        foreach (var item in report.Items)
        {
            HealthItems.Add(new HealthCheckItemViewModel(item));
        }
    }

    /// <summary>
    /// Foolproof 1-Click end-to-end setup:
    /// 1) Auto-downloads any missing open-source packages (filtering out -source zips, supporting .zip/.7z/reshade.me);
    /// 2) Auto-discovers required user-supplied runtime DLLs on local disk (Downloads/Desktop/DriverStore),
    ///    prompting a single file picker ONLY if nowhere on disk;
    /// 3) Auto-archives any conflicting legacy wild files in the game root;
    /// 4) Stages isolated workspace, writes ready-to-run DLSS 5 config, and syncs d3dx.ini!
    /// </summary>
    [RelayCommand]
    private async Task OneClickSetupAndActivateAsync()
    {
        if (IsBusy) return;

        _cachedGpu ??= await Task.Run(() => _state.GpuCapability.DetectSystemCapabilities());
        var targetOption = (SelectedRoute is { IsDisabledOption: false } ? SelectedRoute : null)
            ?? AvailableRoutes.FirstOrDefault(r => r.IsRecommended)
            ?? AvailableRoutes.FirstOrDefault(r => !r.IsDisabledOption);

        if (targetOption?.Spec is null)
        {
            _state.Notify(Loc.Pick("无法启用", "Cannot Activate"), Loc.Pick("未找到可用增强路线。", "No graphics route available."), isError: true);
            return;
        }

        _suppressMasterToggleSave = true;
        SelectedRoute = targetOption;
        _suppressMasterToggleSave = false;
        var route = targetOption.Spec;
        var gameDir = _state.Settings.GameDirectory;

        IsBusy = true;
        try
        {
            var uiProgress = new Progress<string>(msg => OneClickProgressText = msg);
            var allPkgs = GraphicsExtensionCatalogService.GetBuiltInPackages();

            // Step 1: Auto-download missing open-source packages
            for (var i = 0; i < route.RequiredPackageIds.Count; i++)
            {
                var pkgId = route.RequiredPackageIds[i];
                if (_state.ExtensionCatalog.IsPackageInstalled(pkgId))
                {
                    continue;
                }

                var pkgSpec = allPkgs.First(p => p.PackageId.Equals(pkgId, StringComparison.OrdinalIgnoreCase));
                OneClickProgressText = Loc.Pick(
                    $"[{i + 1}/{route.RequiredPackageIds.Count}] 正在自动下载并解压 {pkgSpec.DisplayName}...",
                    $"[{i + 1}/{route.RequiredPackageIds.Count}] Auto-downloading & extracting {pkgSpec.DisplayName}...");

                var dlRes = await _state.ExtensionCatalog.DownloadPackageFromUpstreamAsync(
                    pkgSpec.PackageId,
                    _state.Settings,
                    uiProgress);

                if (!dlRes.Success)
                {
                    OneClickProgressText = dlRes.Message;
                    _state.Notify(Loc.Pick("自动下载组件失败", "Auto-Download Failed"), dlRes.Message, isError: true);
                    RebuildSelectedRouteRequirements(route);
                    return;
                }
            }

            // Step 2: Auto-resolve or auto-discover required proprietary binaries (e.g. nvngx_dlssnr.dll) on user's PC
            var gpuTier = _cachedGpu?.PrimaryAdapter?.Tier ?? GpuArchitectureTier.Unknown;
            if (route.TargetVendor == GpuVendor.Amd && route.UserSuppliedFileNames.Count == 0)
            {
                OneClickProgressText = Loc.Pick(
                    "正在本机自动扫描 AMD 神经渲染权重或原版 nvngx_dlssnr.dll...",
                    "Auto-scanning local PC for AMD neural weights or nvngx_dlssnr.dll...");
                _ = await Task.Run(() =>
                    _state.ExtensionCatalog.TryAutoDiscoverAndImportLocalProprietaryFile("nvngx_dlssnr.dll", gpuTier, gameDir));
            }

            foreach (var propFile in route.UserSuppliedFileNames)
            {
                OneClickProgressText = Loc.Pick(
                    $"正在本机自动查找 {propFile}（驱动目录 / 下载目录 / 桌面）...",
                    $"Auto-scanning local PC for {propFile}...");

                var found = await Task.Run(() =>
                    _state.ExtensionCatalog.TryAutoDiscoverAndImportLocalProprietaryFile(propFile, gpuTier, gameDir));

                if (string.IsNullOrWhiteSpace(found))
                {
                    // Prompt user directly with a single file picker right inside the 1-click flow!
                    var dlg = new OpenFileDialog
                    {
                        Title = Loc.Pick(
                            $"最后一步：请选择你本机的 {propFile}（管理器不捆绑专有库，导入一次以后永久免选）",
                            $"Final step: Select your local {propFile} (imported once and remembered)"),
                        Filter = $"{propFile}|{propFile}|64-bit DLL (*.dll)|*.dll"
                    };

                    if (dlg.ShowDialog() != true)
                    {
                        OneClickProgressText = Loc.Pick(
                            $"已暂停：未选择 {propFile}（其余开源组件均已下载就绪，随时重新点击即可完成启用）。",
                            $"Paused: {propFile} was not selected (open-source packages are ready).");
                        RebuildSelectedRouteRequirements(route);
                        return;
                    }

                    var impRes = await Task.Run(() => _state.ExtensionCatalog.ImportUserSuppliedBinary(dlg.FileName, propFile));
                    if (!impRes.Success)
                    {
                        OneClickProgressText = impRes.Message;
                        _state.Notify(Loc.Pick("运行库校验失败", "Runtime Validation Failed"), impRes.Message, isError: true);
                        RebuildSelectedRouteRequirements(route);
                        return;
                    }
                }
            }

            // Step 3: Auto-archive conflicting wild files in game root (when game is not currently locking them)
            if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
            {
                var wild = GraphicsHealthCheckService.ScanWildGameRootFiles(gameDir);
                if (wild.Count > 0 && _state.Launcher.GetRunningGamePids().Count == 0)
                {
                    OneClickProgressText = Loc.Pick("正在自动归档游戏根目录历史残留配置...", "Auto-archiving conflicting legacy files in game root...");
                    _ = await Task.Run(() => _state.GraphicsHealthCheck.ArchiveWildGameRootFiles(gameDir));
                }
            }

            // Step 4: Activate isolated route & sync d3dx.ini
            OneClickProgressText = Loc.Pick("正在生成隔离区 DLSS 5 配置并写入 d3dx.ini...", "Generating isolated DLSS 5 profile and syncing d3dx.ini...");
            var actRes = await Task.Run(() => _state.Dlss5Orchestrator.ActivateRoute(
                route.RouteId,
                _state.Settings,
                gameDir,
                detectedGpuTier: gpuTier));
            if (actRes.Success)
            {
                _state.SettingsService.Save(_state.Settings);
                await SyncIniWithElevationIfNeededAsync();

                _suppressMasterToggleSave = true;
                EnableExtraDllInjection = _state.Settings.EnableExtraDllInjection;
                _suppressMasterToggleSave = false;

                RebuildSelectedRouteRequirements(route);
                UpdateActiveRouteBadge();
                RebuildDllEntries();
                RefreshHealthReportCore();

                OneClickProgressText = Loc.Pick(
                    $"已全部自动配置完成！现在直接点击左下角「启动游戏」，进入游戏后按 {route.OverlayHotkeyHint} 即可呼出面板。",
                    $"All set! Click 'Launch Game' on the bottom-left and press {route.OverlayHotkeyHint} in-game to open the panel.");
            }
            else
            {
                OneClickProgressText = actRes.Message;
            }

            _state.Notify(
                actRes.Success ? Loc.Pick("一键配置并启用成功", "1-Click Setup & Activation Complete") : Loc.Pick("启用失败", "Activation Failed"),
                actRes.Message,
                isError: !actRes.Success);
        }
        catch (Exception ex)
        {
            var errMsg = Loc.Pick($"自动配置或切换方案失败：{ex.Message}", $"Auto-setup failed: {ex.Message}");
            OneClickProgressText = errMsg;
            _state.Notify(Loc.Pick("切换方案失败", "Route Switch Failed"), errMsg, isError: true);
        }
        finally
        {
            IsBusy = false;
            var actualId = _state.Settings.ActiveGraphicsRouteId;
            if (SelectedRoute is null || !SelectedRoute.RouteId.Equals(actualId, StringComparison.OrdinalIgnoreCase))
            {
                _suppressMasterToggleSave = true;
                SelectedRoute = AvailableRoutes.FirstOrDefault(r => r.RouteId.Equals(actualId, StringComparison.OrdinalIgnoreCase))
                    ?? AvailableRoutes.FirstOrDefault();
                _suppressMasterToggleSave = false;
            }
        }
    }

    [RelayCommand]
    private async Task RunHealthCheckAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            _cachedGpu = await Task.Run(() => _state.GpuCapability.DetectSystemCapabilities());
            LoadFromState();
            _state.Notify(
                Loc.Pick("只读体检已完成", "Read-Only Health Check Complete"),
                Loc.Pick("已刷新显卡架构、d3d12.dll 共存支持与游戏目录纯净度状态。", "Updated GPU tier, d3d12.dll coexistence status, and game root cleanliness."));
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ArchiveWildFilesAsync()
    {
        var gameDir = _state.Settings.GameDirectory;
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            _state.Notify(Loc.Pick("操作失败", "Action Failed"), Loc.Pick("请先配置游戏目录。", "Configure game folder first."), isError: true);
            return;
        }

        IsBusy = true;
        try
        {
            var res = await Task.Run(() => _state.GraphicsHealthCheck.ArchiveWildGameRootFiles(gameDir));
            RefreshHealthReportCore();
            _state.Notify(
                res.Success ? Loc.Pick("已安全归档野生残留", "Archived Legacy Files") : Loc.Pick("归档失败", "Archive Failed"),
                res.Message,
                isError: !res.Success);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RestoreWildFilesAsync()
    {
        var gameDir = _state.Settings.GameDirectory;
        IsBusy = true;
        try
        {
            var res = await Task.Run(() => _state.GraphicsHealthCheck.RestoreLatestArchivedWildFiles(gameDir));
            RefreshHealthReportCore();
            _state.Notify(
                res.Success ? Loc.Pick("已还原归档文件", "Restored Archived Files") : Loc.Pick("还原失败", "Restore Failed"),
                res.Message,
                isError: !res.Success);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ExportDiagnosticsAsync()
    {
        var dlg = new SaveFileDialog
        {
            Title = Loc.Pick("导出脱敏图形与注入诊断包", "Export Sanitized Graphics Diagnostic Bundle"),
            Filter = "ZIP Archive (*.zip)|*.zip",
            FileName = $"pbmm-graphics-diag-{DateTime.Now:yyyyMMdd-HHmmss}.zip"
        };

        if (dlg.ShowDialog() != true) return;

        IsBusy = true;
        try
        {
            var res = await Task.Run(() => _state.GraphicsHealthCheck.ExportDiagnosticBundle(dlg.FileName, _state.Settings, _cachedGpu));
            _state.Notify(
                res.Success ? Loc.Pick("诊断包导出成功", "Diagnostic Bundle Exported") : Loc.Pick("导出失败", "Export Failed"),
                res.Message,
                isError: !res.Success);
            if (res.Success)
            {
                AppState.OpenInExplorer(dlg.FileName, selectFile: true);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void ShowThirdPartyNotices()
    {
        var text = GraphicsExtensionCatalogService.GetCombinedThirdPartyNoticesText();
        MessageBox.Show(
            text,
            Loc.Pick("上游开源组件许可与署名声明", "Third-Party Open-Source Notices & Attributions"),
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    [RelayCommand]
    private void OpenExtensionsDirectory()
    {
        Directory.CreateDirectory(_state.ExtensionCatalog.ExtensionsRoot);
        AppState.OpenInExplorer(_state.ExtensionCatalog.ExtensionsRoot);
    }

    public async Task DownloadUpstreamPackageAsync(UpstreamPackageSpec spec)
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var uiProgress = new Progress<string>(msg => OneClickProgressText = msg);
            var res = await _state.ExtensionCatalog.DownloadPackageFromUpstreamAsync(spec.PackageId, _state.Settings, uiProgress);
            OneClickProgressText = res.Message;
            RebuildSelectedRouteRequirements(SelectedRoute?.Spec);
            RefreshHealthReportCore();
            _state.Notify(
                res.Success ? Loc.Pick("组件下载完成", "Component Downloaded") : Loc.Pick("在线拉取失败", "Download Failed"),
                res.Message,
                isError: !res.Success);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task ImportLocalPackageAsync(UpstreamPackageSpec spec)
    {
        var dlg = new OpenFileDialog
        {
            Title = Loc.Pick($"导入组件包：{spec.DisplayName}", $"Import Component: {spec.DisplayName}"),
            Filter = "Supported Packages (*.zip;*.7z;*.rar;*.exe;*.dll;*.addon64;*.asi)|*.zip;*.7z;*.rar;*.exe;*.dll;*.addon64;*.asi|All Files (*.*)|*.*"
        };

        if (dlg.ShowDialog() != true) return;

        IsBusy = true;
        try
        {
            var res = await Task.Run(() => _state.ExtensionCatalog.ImportLocalPackageArchiveOrDll(spec.PackageId, dlg.FileName));
            RebuildSelectedRouteRequirements(SelectedRoute?.Spec);
            RefreshHealthReportCore();
            _state.Notify(
                res.Success ? Loc.Pick("组件导入成功", "Component Imported") : Loc.Pick("导入失败", "Import Failed"),
                res.Message,
                isError: !res.Success);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task AutoScanProprietaryBinaryAsync(string expectedFileName)
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var tier = _cachedGpu?.PrimaryAdapter?.Tier ?? GpuArchitectureTier.Unknown;
            var found = await Task.Run(() => _state.ExtensionCatalog.TryAutoDiscoverAndImportLocalProprietaryFile(
                expectedFileName,
                tier,
                _state.Settings.GameDirectory));

            RebuildSelectedRouteRequirements(SelectedRoute?.Spec);
            RefreshHealthReportCore();

            if (!string.IsNullOrWhiteSpace(found))
            {
                _state.Notify(
                    Loc.Pick("本机自动查找成功", "Auto-Scan Succeeded"),
                    Loc.Pick($"已自动定位并导入 {expectedFileName}。", $"Automatically located and imported {expectedFileName}."));
            }
            else
            {
                _state.Notify(
                    Loc.Pick("未在本机常用目录找到该文件", "File Not Found in Common Folders"),
                    Loc.Pick($"未在驱动目录、下载目录或桌面找到 {expectedFileName}，请点击「导入本地 DLL」手动选择所在位置。", $"Could not find {expectedFileName} in DriverStore, Downloads, or Desktop. Please use 'Import Local DLL'."),
                    isError: true);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task ImportProprietaryBinaryAsync(string expectedFileName)
    {
        var dlg = new OpenFileDialog
        {
            Title = Loc.Pick($"导入本机 64 位运行库：{expectedFileName}", $"Import Local 64-bit Runtime: {expectedFileName}"),
            Filter = $"{expectedFileName}|{expectedFileName}|64-bit DLL (*.dll)|*.dll"
        };

        if (dlg.ShowDialog() != true) return;

        IsBusy = true;
        try
        {
            var res = await Task.Run(() => _state.ExtensionCatalog.ImportUserSuppliedBinary(dlg.FileName, expectedFileName));
            RebuildSelectedRouteRequirements(SelectedRoute?.Spec);
            RefreshHealthReportCore();
            _state.Notify(
                res.Success ? Loc.Pick("运行库已就绪", "Runtime Binary Ready") : Loc.Pick("导入失败", "Import Failed"),
                res.Message,
                isError: !res.Success);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeactivateActiveRouteAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var gameDir = _state.Settings.GameDirectory;
            var prevRouteId = _state.Settings.ActiveGraphicsRouteId;
            var prevRoute = GraphicsExtensionCatalogService.GetBuiltInRoutes()
                .FirstOrDefault(r => r.RouteId.Equals(prevRouteId, StringComparison.OrdinalIgnoreCase));
            var isAmdCleanup = _cachedGpu?.PrimaryAdapter?.Vendor == GpuVendor.Amd
                || prevRoute?.TargetVendor == GpuVendor.Amd;

            var res = await Task.Run(() => _state.Dlss5Orchestrator.DeactivateActiveRoute(_state.Settings, gameDir));
            _state.SettingsService.Save(_state.Settings);
            await SyncIniWithElevationIfNeededAsync();

            _suppressMasterToggleSave = true;
            EnableExtraDllInjection = _state.Settings.EnableExtraDllInjection;
            SelectedRoute = AvailableRoutes.FirstOrDefault(r => r.IsDisabledOption) ?? AvailableRoutes.FirstOrDefault();
            _suppressMasterToggleSave = false;
            OneClickProgressText = string.Empty;
            UpdateActiveRouteBadge();
            RebuildDllEntries();
            RefreshHealthReportCore();

            _state.Notify(Loc.Pick("已停用图形增强路线", "Graphics Route Deactivated"), res.Message);

            if (isAmdCleanup && res.Success)
            {
                MessageBox.Show(
                    Loc.Pick(
                        "已停用并清理图形增强路线。\n\n"
                        + "【AMD 显卡防黑屏提示】如果随后点击「原版启动」进入大世界出现 3D 画面黑屏但 2D UI 正常，请按以下 2 步快速恢复：\n"
                        + "1. 在游戏内按 Esc → 设置 → 画面，将「抗锯齿 / 超采样」切回 TAA 或关闭，并关闭「光线追踪」与「帧生成」（或直接点画面设置里的「恢复默认」）；\n"
                        + "2. 打开 AMD Software: Adrenalin Edition → 游戏 → 显卡 → 重置着色器缓存（或清空 %LOCALAPPDATA%\\AMD\\DxCache），然后重启游戏即可。",
                        "Graphics enhancement route deactivated and cleaned up.\n\n"
                        + "[AMD GPU Tip] If launching Vanilla shows a black 3D world with normal 2D UI:\n"
                        + "1. Press Esc -> Settings -> Graphics in-game, switch Anti-Aliasing / Upscaling back to TAA or Off, and disable Ray Tracing & Frame Gen (or click Reset Defaults);\n"
                        + "2. Open AMD Software: Adrenalin Edition -> Gaming -> Graphics -> Reset Shader Cache (or clear %LOCALAPPDATA%\\AMD\\DxCache), then restart the game."),
                    Loc.Pick("AMD 显卡停用后恢复提示", "AMD Post-Cleanup Tip"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task AddExtraDllAsync()
    {
        var dlg = new OpenFileDialog
        {
            Title = Loc.Pick("选择要附加注入的 64 位 DLL / 插件", "Select 64-bit DLL / Plugin to Inject"),
            Filter = "64-bit Plugins (*.dll;*.asi;*.addon64)|*.dll;*.asi;*.addon64|All Files (*.*)|*.*",
            Multiselect = true
        };

        if (dlg.ShowDialog() != true || dlg.FileNames.Length == 0)
        {
            return;
        }

        await ImportDroppedDllFilesAsync(dlg.FileNames);
    }

    public async Task ImportDroppedDllFilesAsync(IReadOnlyList<string> paths)
    {
        var gameDir = _state.Settings.GameDirectory;
        var added = 0;
        var errors = new List<string>();

        foreach (var raw in paths)
        {
            var full = DllInjectionService.ResolveEntryFullPath(raw, gameDir);
            var check = DllInjectionService.ValidatePeFile(full, gameDir);
            if (!check.IsValid)
            {
                errors.Add($"{Path.GetFileName(raw)}：{check.Message}");
                continue;
            }

            if (_state.Settings.ExtraDllEntries.Any(e =>
                    string.Equals(DllInjectionService.ResolveEntryFullPath(e.DllPath, gameDir), full, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var nextOrder = _state.Settings.ExtraDllEntries.Count == 0
                ? 0
                : _state.Settings.ExtraDllEntries.Max(e => e.Order) + 1;

            _state.Settings.ExtraDllEntries.Add(new ExtraDllEntry
            {
                Id = Guid.NewGuid().ToString("N"),
                DisplayName = Path.GetFileName(full),
                DllPath = full,
                Enabled = true,
                Order = nextOrder,
                Mode = DllInjectionMode.RuntimeChain
            });
            added++;
        }

        if (added > 0)
        {
            if (!_state.Settings.EnableExtraDllInjection)
            {
                _state.Settings.EnableExtraDllInjection = true;
                _suppressMasterToggleSave = true;
                EnableExtraDllInjection = true;
                _suppressMasterToggleSave = false;
            }

            await PersistAndSyncEntriesAsync();
            _state.Notify(
                Loc.Pick("已添加附加 DLL", "Added Extra DLL"),
                Loc.Pick($"已加入 {added} 个 64 位插件并开启附加注入队列。", $"Added {added} 64-bit plugin(s) to the injection queue."));
        }

        if (errors.Count > 0)
        {
            _state.Notify(
                Loc.Pick("部分 DLL 校验未通过", "DLL Validation Failed"),
                string.Join("\n", errors),
                isError: true);
        }
    }

    public async Task CycleEntryModeAsync(ExtraDllEntry entry)
    {
        if (Dlss5OrchestratorService.IsModeLockedToRuntimeChain(entry))
        {
            var changed = entry.Mode != DllInjectionMode.RuntimeChain;
            entry.Mode = DllInjectionMode.RuntimeChain;
            if (changed)
            {
                await PersistAndSyncEntriesAsync();
            }

            _state.Notify(
                Loc.Pick("已锁定链式加载模式", "Locked to d3d12 Chain Mode"),
                Loc.Pick(
                    "OptiScaler / AMDNR 托管入口必须由 d3d12.dll 提前链式加载，禁止切换为窗口钩子 (WH_CBT) 或晚注入，以免游戏崩溃无响应。",
                    "OptiScaler / AMDNR managed entries must load early via d3d12.dll RuntimeChain and cannot switch to WH_CBT or late injection."),
                isError: false);
            return;
        }

        entry.Mode = entry.Mode switch
        {
            DllInjectionMode.RuntimeChain => DllInjectionMode.ExternalRemoteThread,
            DllInjectionMode.ExternalRemoteThread => DllInjectionMode.ExternalCbtHook,
            _ => DllInjectionMode.RuntimeChain
        };
        await PersistAndSyncEntriesAsync();
    }

    public async Task MoveEntryAsync(ExtraDllEntry entry, int delta)
    {
        var list = _state.Settings.ExtraDllEntries.OrderBy(e => e.Order).ToList();
        var idx = list.FindIndex(e => e.Id == entry.Id);
        var targetIdx = idx + delta;
        if (idx < 0 || targetIdx < 0 || targetIdx >= list.Count)
        {
            return;
        }

        (list[idx], list[targetIdx]) = (list[targetIdx], list[idx]);
        for (var i = 0; i < list.Count; i++)
        {
            list[i].Order = i;
        }

        _state.Settings.ExtraDllEntries = list;
        await PersistAndSyncEntriesAsync();
    }

    public async Task RemoveEntryAsync(ExtraDllEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.ManagedByExtensionId))
        {
            await DeactivateActiveRouteAsync();
            return;
        }

        _state.Settings.ExtraDllEntries.RemoveAll(e => e.Id == entry.Id);
        await PersistAndSyncEntriesAsync();
    }

    public async Task PersistAndSyncEntriesAsync()
    {
        _state.SettingsService.Save(_state.Settings);
        await SyncIniWithElevationIfNeededAsync();
        RebuildDllEntries();
        RefreshHealthReportCore();
    }

    private async Task SyncIniWithElevationIfNeededAsync()
    {
        var gameDir = _state.Settings.GameDirectory;
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            return;
        }

        var iniPath = Path.Combine(gameDir, "d3dx.ini");
        if (!File.Exists(iniPath))
        {
            return;
        }

        var plan = _state.DllInjection.BuildInjectionPlan(_state.Settings, gameDir);
        var chainPaths = plan.MasterEnabled
            ? plan.RuntimeChainEntries.Select(e => e.DllPath).ToList()
            : [];

        await _state.Elevation.ExecuteAsync(new WorkerRequest
        {
            Action = "sync-extra-dlls",
            GameDirectory = gameDir,
            ExtraLibraryChainPaths = chainPaths
        });
    }
}
