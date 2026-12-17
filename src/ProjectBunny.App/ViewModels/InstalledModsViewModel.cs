using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using ProjectBunny.App.Localization;
using ProjectBunny.App.Services;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;

namespace ProjectBunny.App.ViewModels;

public sealed partial class InstalledModCardVm : ObservableObject
{
    private readonly InstalledModsViewModel _parent;
    private bool _suppressToggleCallback;

    public InstalledModCardVm(InstalledModsViewModel parent, Dx12ModItem model, BitmapImage? preview)
    {
        _parent = parent;
        Model = model;
        PreviewImage = preview;
        _isEnabled = model.Enabled;
        Hotkeys = model.Hotkeys ?? [];
        PreviewHotkeys = Hotkeys.Take(4).ToList();
    }

    public Dx12ModItem Model { get; }
    public BitmapImage? PreviewImage { get; }
    public string Id => Model.Id;
    public string Name => Model.Name;
    public string Character => ZzzCharacterRegistry.FormatCharacterName(Model.CharacterId ?? Model.Character, Loc.IsEnglish);
    public string IncludePath => Model.IncludePath;
    public string? SourceUrl => Model.SourceUrl;
    public string? Notes => Model.Notes;
    public bool HasSourceUrl => !string.IsNullOrWhiteSpace(Model.SourceUrl);
    public bool HasHotkeys => Hotkeys.Count > 0;
    public IReadOnlyList<ModHotkeyInfo> Hotkeys { get; }
    public IReadOnlyList<ModHotkeyInfo> PreviewHotkeys { get; }
    public string ExtraHotkeysLabel => Hotkeys.Count > 4 ? Loc.Pick($"+{Hotkeys.Count - 4} 更多热键", $"+{Hotkeys.Count - 4} more") : string.Empty;
    public bool HasExtraHotkeys => Hotkeys.Count > 4;
    public bool IsV3PreSkin => Model.IsV3PreSkin;
    public bool IsManualOrLegacy => Model.IsManual || Model.IsLegacy;
    public bool IsNonDefaultSkin =>
        !string.IsNullOrWhiteSpace(Model.SkinId)
        && !Model.SkinId.Equals("default", StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(Model.SkinName);
    public string SkinBadgeText => IsNonDefaultSkin
        ? Loc.Pick($"仅限皮肤：{Model.SkinName}", $"Skin Only: {Model.SkinName}")
        : string.Empty;
    public string SkinBadgeTooltip => IsNonDefaultSkin
        ? Loc.Pick(
            $"此 Mod 仅在游戏内穿戴【{Model.SkinName}】皮肤时生效，穿戴默认皮肤不会显示。",
            $"This mod only applies when wearing the \"{Model.SkinName}\" outfit in-game.")
        : string.Empty;
    public string BadgeText => Model.IsLegacy
        ? Loc.Pick("旧版 port.ini", "Legacy port.ini")
        : (Model.IsManual ? Loc.Pick("手动挂载", "Manual") : (Model.IsV3PreSkin ? "v3 PreSkin" : "DX12"));
    public string DeleteTooltip => Model.IsLegacy
        ? Loc.Pick("删除游戏根目录的旧版 port.ini", "Delete legacy port.ini from game root")
        : (Model.IsManual ? Loc.Pick("从 d3dx.ini 移除此手动挂载项", "Remove manual include from d3dx.ini") : Loc.Pick("卸载 Mod", "Uninstall Mod"));

    [ObservableProperty] private bool _isEnabled;
    [ObservableProperty] private bool _isBusy;

    public void SyncEnabledWithoutCallback(bool value)
    {
        _suppressToggleCallback = true;
        IsEnabled = value;
        _suppressToggleCallback = false;
    }

    partial void OnIsEnabledChanged(bool value)
    {
        if (_suppressToggleCallback) return;
        _ = _parent.ApplyModToggleAsync(this, value);
    }

    [RelayCommand]
    private void OpenDetails() => _parent.OpenModDetails(this);

    [RelayCommand]
    private void OpenSourceUrl()
    {
        if (string.IsNullOrWhiteSpace(SourceUrl)) return;
        var url = SourceUrl.Trim();
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            url = "https://" + url;
        }
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }

    [RelayCommand]
    private void OpenFolder()
    {
        if (!string.IsNullOrWhiteSpace(Model.InstalledDirectory))
        {
            AppState.OpenInExplorer(Model.InstalledDirectory);
        }
    }

    [RelayCommand]
    private void OpenIni()
    {
        var full = Path.Combine(_parent.GameDirectory, Model.IncludePath);
        AppState.OpenFileWithDefaultApp(full);
    }

    [RelayCommand]
    private Task UninstallAsync() => _parent.UninstallModAsync(this);
}

public sealed partial class CharacterModGroupVm : ObservableObject
{
    private readonly InstalledModsViewModel _parent;

    public CharacterModGroupVm(InstalledModsViewModel parent, string characterKey, string characterDisplay, IEnumerable<InstalledModCardVm> items, bool canMix)
    {
        _parent = parent;
        CharacterKey = characterKey;
        Character = characterDisplay;
        Mods = new ObservableCollection<InstalledModCardVm>(items);
        CanMix = canMix;
    }

    public string CharacterKey { get; }
    public string Character { get; }
    public ObservableCollection<InstalledModCardVm> Mods { get; }
    public bool CanMix { get; }
    public string MixButtonText => Loc.Pick("混搭部件", "Mix Parts");
    public int TotalCount => Mods.Count;
    public int EnabledCount => Mods.Count(m => m.IsEnabled);
    public string SummaryText => EnabledCount > 0
        ? Loc.Pick($"{EnabledCount}/{TotalCount} 已启用", $"{EnabledCount}/{TotalCount} enabled")
        : Loc.Pick($"{TotalCount} 个 Mod", $"{TotalCount} mod(s)");

    [RelayCommand]
    private void OpenMix() => _parent.OpenMixDialog(this);
}

public sealed partial class InstalledModsViewModel : ObservableObject
{
    private readonly AppState _state;
    private IReadOnlyList<Dx12ModItem> _allMods = [];
    private bool _suppressFilterCallback;

    private static string AllCharsLabel => Loc.Pick("全部角色", "All Characters");
    private static string AllStatusLabel => Loc.Pick("全部状态", "All Status");
    private static string EnabledOnlyLabel => Loc.Pick("仅已启用", "Enabled Only");
    private static string DisabledOnlyLabel => Loc.Pick("仅已禁用", "Disabled Only");

    public InstalledModsViewModel(AppState state)
    {
        _state = state;
        RebuildFilterOptions(preserveSelection: false);
        _state.SettingsChanged += () => _ = RefreshAsync();
        _state.InstalledModsChanged += () => _ = RefreshAsync();
        _state.ProfilesChanged += () => _ = RefreshAsync();
        Loc.LanguageChanged += OnLanguageChanged;
    }

    public ObservableCollection<CharacterModGroupVm> Groups { get; } = [];
    public ObservableCollection<string> CharacterFilters { get; } = [];
    public ObservableCollection<string> StatusFilters { get; } = [];

    [ObservableProperty] private string _gameDirectory = string.Empty;
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private string _selectedCharacterFilter = string.Empty;
    [ObservableProperty] private string _selectedStatusFilter = string.Empty;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _hasHealthWarning;
    [ObservableProperty] private bool _needsRuntimeInstall;
    [ObservableProperty] private bool _showRepairV3Button;
    [ObservableProperty] private bool _showExitCaptureModeButton;
    [ObservableProperty] private bool _showIsolateCaptureModsButton;
    [ObservableProperty] private string _healthWarningText = string.Empty;
    [ObservableProperty] private string _runtimeActionButtonText = Loc.Pick("一键下载安装 d3d12.dll", "Download & Install d3d12.dll");
    [ObservableProperty] private string _emptyHintText = Loc.Pick("请先选择包含 ZenlessZoneZero.exe 的游戏目录。", "Select the game folder containing ZenlessZoneZero.exe first.");
    [ObservableProperty] private int _totalModCount;
    [ObservableProperty] private int _enabledModCount;

    public string GameDirectoryDisplay => string.IsNullOrWhiteSpace(GameDirectory)
        ? Loc.Pick("未配置游戏目录", "Game folder not configured")
        : GameDirectory;

    public string ModCountSummary => Loc.Pick(
        $"共 {TotalModCount} 个，已启用 {EnabledModCount}",
        $"{TotalModCount} total · {EnabledModCount} enabled");

    public bool ShowEmptyState => !IsBusy && Groups.Count == 0;

    partial void OnGameDirectoryChanged(string value) => OnPropertyChanged(nameof(GameDirectoryDisplay));
    partial void OnTotalModCountChanged(int value) => OnPropertyChanged(nameof(ModCountSummary));
    partial void OnEnabledModCountChanged(int value) => OnPropertyChanged(nameof(ModCountSummary));
    partial void OnSearchTextChanged(string value) => RebuildGroups();
    partial void OnSelectedCharacterFilterChanged(string value)
    {
        if (!_suppressFilterCallback) RebuildGroups();
    }
    partial void OnSelectedStatusFilterChanged(string value)
    {
        if (!_suppressFilterCallback) RebuildGroups();
    }

    private void OnLanguageChanged()
    {
        RebuildFilterOptions(preserveSelection: true);
        OnPropertyChanged(nameof(GameDirectoryDisplay));
        OnPropertyChanged(nameof(ModCountSummary));
        _ = RefreshAsync();
    }

    private void RebuildFilterOptions(bool preserveSelection)
    {
        var prevStatusIdx = preserveSelection ? Math.Max(0, StatusFilters.IndexOf(SelectedStatusFilter)) : 0;
        var wasAllChars = !preserveSelection || CharacterFilters.Count == 0 || SelectedCharacterFilter == CharacterFilters[0];
        var prevChar = SelectedCharacterFilter;

        _suppressFilterCallback = true;
        try
        {
            StatusFilters.Clear();
            StatusFilters.Add(AllStatusLabel);
            StatusFilters.Add(EnabledOnlyLabel);
            StatusFilters.Add(DisabledOnlyLabel);
            SelectedStatusFilter = StatusFilters[Math.Clamp(prevStatusIdx, 0, StatusFilters.Count - 1)];

            CharacterFilters.Clear();
            CharacterFilters.Add(AllCharsLabel);
            var distinctCharDisplays = _allMods
                .Select(m => ZzzCharacterRegistry.FormatCharacterName(m.CharacterId ?? m.Character, Loc.IsEnglish))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(c => c);
            foreach (var ch in distinctCharDisplays)
            {
                CharacterFilters.Add(ch);
            }
            SelectedCharacterFilter = !wasAllChars && CharacterFilters.Contains(prevChar)
                ? prevChar
                : AllCharsLabel;
        }
        finally
        {
            _suppressFilterCallback = false;
        }
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        GameDirectory = _state.Settings.GameDirectory;
        if (string.IsNullOrWhiteSpace(GameDirectory))
        {
            _allMods = [];
            Groups.Clear();
            HasHealthWarning = false;
            NeedsRuntimeInstall = false;
            ShowRepairV3Button = false;
            ShowExitCaptureModeButton = false;
            ShowIsolateCaptureModsButton = false;
            TotalModCount = 0;
            EnabledModCount = 0;
            EmptyHintText = Loc.Pick(
                "尚未配置游戏目录。点击上方「选择游戏目录」开始管理 Mod。",
                "Game folder not configured yet. Click \"Game Folder\" above to get started.");
            OnPropertyChanged(nameof(ShowEmptyState));
            return;
        }

        IsBusy = true;
        OnPropertyChanged(nameof(ShowEmptyState));
        try
        {
            var pendingDir = _state.Settings.ResolvedPendingModsDirectory;
            var (health, mods) = await Task.Run(() =>
            {
                var h = _state.ModService.InspectHealth(GameDirectory);
                var list = h.IsValid ? _state.ModService.ListMods(GameDirectory, pendingDir) : [];
                return (h, list);
            });

            _allMods = mods;
            TotalModCount = mods.Count;
            EnabledModCount = mods.Count(m => m.Enabled);

            var noModsHint = Loc.Pick(
                "当前游戏目录还没有已安装的 DX12 Mod。可点击「安装 DX12 ZIP」或直接拖拽 ZIP 文件到窗口。",
                "No DX12 mods installed yet. Click \"Install DX12 ZIP\" or drag & drop a ZIP file anywhere onto this window.");

            NeedsRuntimeInstall = health.NeedsRuntimeInstall;
            if (health.NeedsRuntimeInstall)
            {
                HasHealthWarning = true;
                ShowRepairV3Button = false;
                ShowExitCaptureModeButton = false;
                ShowIsolateCaptureModsButton = false;
                RuntimeActionButtonText = health.InstalledDllKind switch
                {
                    RuntimeDllKind.ThirdPartyOrUnknown => Loc.Pick("一键下载替换 d3d12.dll", "Download & Replace d3d12.dll"),
                    RuntimeDllKind.ProjectBunnyLegacy => Loc.Pick("一键升级 v3 d3d12.dll", "Upgrade to v3 d3d12.dll"),
                    _ => Loc.Pick("一键下载安装 d3d12.dll", "Download & Install d3d12.dll")
                };
                HealthWarningText = string.Join("；", health.Issues);
                EmptyHintText = HealthWarningText;
            }
            else if (!health.IsValid)
            {
                HasHealthWarning = true;
                ShowRepairV3Button = false;
                ShowExitCaptureModeButton = false;
                ShowIsolateCaptureModsButton = false;
                HealthWarningText = string.Join("；", health.Issues);
                EmptyHintText = HealthWarningText;
            }
            else if (health.IsCaptureModeConfigured)
            {
                HasHealthWarning = true;
                ShowRepairV3Button = false;
                ShowExitCaptureModeButton = true;
                ShowIsolateCaptureModsButton = health.ActiveModCount > 0;
                HealthWarningText = health.ActiveModCount > 0
                    ? Loc.Pick(
                        $"当前处于抓帧模式（NativePaletteViews = 0），但仍有 {health.ActiveModCount} 个 Mod 处于启用状态，进图易引发 GPU 崩溃。建议点击「暂挂 Mod 隔离」安全抓帧，或「关闭抓帧并恢复」。",
                        $"Capture mode is ON (NativePaletteViews = 0), but {health.ActiveModCount} mod(s) are still enabled, which may crash on map load. Click \"Suspend Mods (Safe)\" or \"Exit Capture & Restore\".")
                    : health.SuspendedCaptureModCount > 0
                        ? Loc.Pick(
                            $"当前处于安全抓帧模式：已自动暂挂 {health.SuspendedCaptureModCount} 个 Mod（抓完帧点击「关闭抓帧并恢复」即可一键还原）。",
                            $"Safe Capture Mode ON: {health.SuspendedCaptureModCount} mod(s) auto-suspended. Click \"Exit Capture & Restore\" when finished.")
                        : Loc.Pick(
                            "当前处于安全抓帧模式（NativePaletteViews = 0，纯净无 Mod 环境）。抓帧完成后请关闭抓帧模式恢复满血 v3 性能。",
                            "Safe Capture Mode ON (NativePaletteViews = 0, no active mods). Turn off after capture to restore full v3 performance.");
                EmptyHintText = noModsHint;
            }
            else if (!health.HasNativePaletteGate || !health.HasReserveDirectDrawSlots || health.HasForwardSlashIncludes)
            {
                HasHealthWarning = true;
                ShowRepairV3Button = true;
                ShowExitCaptureModeButton = false;
                ShowIsolateCaptureModsButton = false;
                HealthWarningText = string.Join("；", health.Issues);
                EmptyHintText = noModsHint;
            }
            else
            {
                HasHealthWarning = false;
                ShowRepairV3Button = false;
                ShowExitCaptureModeButton = false;
                ShowIsolateCaptureModsButton = false;
                HealthWarningText = string.Empty;
                EmptyHintText = noModsHint;
            }

            RebuildFilterOptions(preserveSelection: true);
            RebuildGroups();
        }
        catch (Exception ex)
        {
            HasHealthWarning = true;
            HealthWarningText = ex.Message;
            EmptyHintText = ex.Message;
            _allMods = [];
            Groups.Clear();
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(ShowEmptyState));
        }
    }

    private void RebuildGroups()
    {
        Groups.Clear();
        IEnumerable<Dx12ModItem> query = _allMods;

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            var needle = SearchText.Trim();
            query = query.Where(m =>
            {
                var reg = ZzzCharacterRegistry.Resolve(m.CharacterId ?? m.Character);
                return m.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)
                    || m.Character.Contains(needle, StringComparison.OrdinalIgnoreCase)
                    || (reg is not null && (
                        reg.Id.Contains(needle, StringComparison.OrdinalIgnoreCase)
                        || reg.NameZh.Contains(needle, StringComparison.OrdinalIgnoreCase)
                        || reg.NameEn.Contains(needle, StringComparison.OrdinalIgnoreCase)
                        || reg.Aliases.Any(a => a.Contains(needle, StringComparison.OrdinalIgnoreCase))))
                    || m.Id.Contains(needle, StringComparison.OrdinalIgnoreCase)
                    || m.IncludePath.Contains(needle, StringComparison.OrdinalIgnoreCase);
            });
        }

        if (!string.IsNullOrWhiteSpace(SelectedCharacterFilter) && SelectedCharacterFilter != AllCharsLabel)
        {
            query = query.Where(m =>
                ZzzCharacterRegistry.FormatCharacterName(m.CharacterId ?? m.Character, Loc.IsEnglish)
                    .Equals(SelectedCharacterFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (SelectedStatusFilter == EnabledOnlyLabel)
        {
            query = query.Where(m => m.Enabled);
        }
        else if (SelectedStatusFilter == DisabledOnlyLabel)
        {
            query = query.Where(m => !m.Enabled);
        }

        var profileSvc = new CharacterProfileService();
        foreach (var grp in query.GroupBy(m => ZzzCharacterRegistry.ResolveGroupKey(m.CharacterId, m.Character), StringComparer.OrdinalIgnoreCase))
        {
            var modItems = grp.ToList();
            var first = modItems[0];
            var displayTitle = ZzzCharacterRegistry.FormatCharacterName(first.CharacterId ?? first.Character, Loc.IsEnglish);
            var cards = modItems.Select(m =>
            {
                var bmp = _state.ImageCache.LoadLocalImage(m.PreviewImagePath, 240);
                return new InstalledModCardVm(this, m, bmp);
            });
            var canMix = modItems.Count >= 2 && profileSvc.GetProfile(grp.Key) is not null;
            Groups.Add(new CharacterModGroupVm(this, grp.Key, displayTitle, cards, canMix));
        }

        OnPropertyChanged(nameof(ShowEmptyState));
    }

    [RelayCommand]
    private void BrowseGameDirectory()
    {
        var dialog = new OpenFolderDialog
        {
            Title = Loc.Pick("选择包含 ZenlessZoneZero.exe 的游戏目录", "Select Game Folder containing ZenlessZoneZero.exe"),
            InitialDirectory = Directory.Exists(GameDirectory) ? GameDirectory : string.Empty
        };

        if (dialog.ShowDialog() == true)
        {
            var settings = _state.Settings;
            settings.GameDirectory = dialog.FolderName;
            _state.SaveSettings(settings);
            _ = PromptRuntimeInstallIfNeededAsync();
        }
    }

    public async Task RunStartupOnboardingAsync()
    {
        var dir = _state.Settings.GameDirectory;
        var hasValidExe = !string.IsNullOrWhiteSpace(dir)
            && Directory.Exists(dir)
            && File.Exists(Path.Combine(dir, GameLauncherService.GameExeName));

        if (!hasValidExe)
        {
            var pick = MessageBox.Show(
                Loc.Pick(
                    "欢迎使用 Project Bunny DX12 Mod 管理器！\n\n" +
                    "尚未检测到有效的《绝区零》游戏目录。是否现在选择包含 ZenlessZoneZero.exe 的游戏目录？\n" +
                    "选好目录后将自动检测并为你下载安装 Project Bunny DX12 运行时（d3d12.dll）。",
                    "Welcome to Project Bunny DX12 Mod Manager!\n\n" +
                    "No valid Zenless Zone Zero game directory was detected. Would you like to select the folder containing ZenlessZoneZero.exe now?\n" +
                    "The manager will automatically detect and install the Project Bunny DX12 runtime (d3d12.dll)."),
                Loc.Pick("初次启动引导", "First-Time Setup"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);

            if (pick != MessageBoxResult.Yes)
            {
                return;
            }

            var dialog = new OpenFolderDialog
            {
                Title = Loc.Pick("选择包含 ZenlessZoneZero.exe 的游戏目录", "Select Game Folder containing ZenlessZoneZero.exe")
            };
            if (dialog.ShowDialog() != true)
            {
                return;
            }

            if (!File.Exists(Path.Combine(dialog.FolderName, GameLauncherService.GameExeName)))
            {
                _state.Notify(
                    Loc.Pick("目录无效", "Invalid Folder"),
                    Loc.Pick(
                        $"所选目录里找不到 {GameLauncherService.GameExeName}，请重新选择游戏根目录。",
                        $"{GameLauncherService.GameExeName} was not found in the selected folder."),
                    isError: true);
                return;
            }

            var settings = _state.Settings;
            settings.GameDirectory = dialog.FolderName;
            _state.SaveSettings(settings);
            await RefreshAsync();
        }

        await PromptRuntimeInstallIfNeededAsync();
    }

    public async Task PromptRuntimeInstallIfNeededAsync()
    {
        var dir = _state.Settings.GameDirectory;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return;
        }

        var rt = await Task.Run(() => _state.Runtime.InspectStatus(dir, _state.Settings.ResolvedRuntimeDownloadUrl));
        if (!rt.HasGameExe || !rt.NeedsInstallOrReplace)
        {
            return;
        }

        var promptText = rt.InstalledDllKind switch
        {
            RuntimeDllKind.ThirdPartyOrUnknown => Loc.Pick(
                "检测到游戏目录中的 d3d12.dll 不是 Project Bunny DX12 加载器（可能是原生或第三方代理 DLL）。\n\n" +
                "是否立即自动下载并替换为 Project Bunny DX12 v3？（原文件会自动备份至 DX12ModManager\\backups\\）",
                "The d3d12.dll in your game folder is not the Project Bunny DX12 loader.\n\n" +
                "Download and replace it with Project Bunny DX12 v3 now? (Existing file will be backed up to DX12ModManager\\backups\\)"),
            RuntimeDllKind.ProjectBunnyLegacy => Loc.Pick(
                "检测到游戏目录中的 Project Bunny d3d12.dll 为旧版，不支持 v3 NativePaletteViews / 单次 PreSkin。\n\n" +
                "是否立即自动下载并升级至最新 v3 运行时？",
                "A legacy Project Bunny d3d12.dll was detected (missing v3 NativePaletteViews / single-pass PreSkin).\n\n" +
                "Download and upgrade to the latest v3 runtime now?"),
            RuntimeDllKind.Missing => Loc.Pick(
                "游戏目录尚未安装 Project Bunny DX12 运行时（d3d12.dll）。\n\n" +
                "是否立即自动下载并安装（同时生成标准 v3 d3dx.ini）？",
                "Project Bunny DX12 runtime (d3d12.dll) is not installed in the game folder.\n\n" +
                "Download and install it now (also generates a standard v3 d3dx.ini)?"),
            _ => Loc.Pick(
                "游戏目录缺少标准 d3dx.ini 配置，是否立即自动安装并补全 Project Bunny DX12 v3 运行时？",
                "Standard d3dx.ini is missing. Install and initialize Project Bunny DX12 v3 runtime now?")
        };

        var answer = MessageBox.Show(
            promptText,
            Loc.Pick("安装 Project Bunny DX12 运行时", "Install Project Bunny DX12 Runtime"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (answer == MessageBoxResult.Yes)
        {
            await AutoInstallRuntimeAsync();
        }
    }

    [RelayCommand]
    private async Task AutoInstallRuntimeAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var dir = _state.Settings.GameDirectory;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            _state.Notify(
                Loc.Pick("未配置游戏目录", "Game Folder Not Set"),
                Loc.Pick("请先选择包含 ZenlessZoneZero.exe 的游戏目录。", "Select the game folder containing ZenlessZoneZero.exe first."),
                isError: true);
            return;
        }

        IsBusy = true;
        var prevLabel = RuntimeActionButtonText;
        RuntimeActionButtonText = Loc.Pick("正在获取并安装…", "Downloading & Installing…");
        string? tempFile = null;
        try
        {
            string? localSource = null;
            string sourceTag = Loc.Pick("内置版本", "Bundled");
            var url = _state.Settings.ResolvedRuntimeDownloadUrl;
            Exception? downloadError = null;

            try
            {
                _state.Notify(
                    Loc.Pick("正在下载运行时", "Downloading Runtime"),
                    Loc.Pick("正在尝试从在线源获取 Project Bunny d3d12.dll…", "Fetching Project Bunny d3d12.dll from online source…"));
                var (downloaded, label) = await _state.Runtime.DownloadRuntimeToTempAsync(
                    url,
                    _state.Settings.HttpProxy,
                    proxyMode: _state.Settings.ResolvedProxyMode);
                localSource = downloaded;
                tempFile = downloaded;
                sourceTag = Loc.Pick($"在线下载 ({label})", $"Online ({label})");
            }
            catch (Exception ex)
            {
                downloadError = ex;
                var bundled = _state.Runtime.FindBundledRuntimeSource();
                if (!string.IsNullOrWhiteSpace(bundled))
                {
                    localSource = bundled;
                    sourceTag = Loc.Pick("内置离线版本（在线下载暂不可用，已自动回退）", "Bundled Offline Fallback");
                }
            }

            if (string.IsNullOrWhiteSpace(localSource))
            {
                _state.Notify(
                    Loc.Pick("自动下载运行时失败", "Auto Runtime Download Failed"),
                    Loc.Pick(
                        $"{downloadError?.Message ?? "无法获取 d3d12.dll"} 可前往「设置」页配置代理、更换下载地址或选择本地 DLL/ZIP 安装。",
                        $"{downloadError?.Message ?? "Failed to fetch d3d12.dll."} Configure a proxy, change the URL, or pick a local DLL/ZIP in Settings."),
                    isError: true);
                return;
            }

            var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "runtime-install",
                GameDirectory = dir,
                Target = localSource,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath
            });

            _state.Notify(
                res.Success ? Loc.Pick($"运行时安装完成 · {sourceTag}", $"Runtime Installed · {sourceTag}") : Loc.Pick("运行时安装失败", "Runtime Install Failed"),
                res.Message,
                isError: !res.Success);
        }
        finally
        {
            if (!string.IsNullOrEmpty(tempFile))
            {
                try
                {
                    var parent = Path.GetDirectoryName(tempFile);
                    if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                    {
                        Directory.Delete(parent, recursive: true);
                    }
                }
                catch
                {
                    // Ignore temp cleanup failure.
                }
            }

            RuntimeActionButtonText = prevLabel;
            IsBusy = false;
            await RefreshAsync();
        }
    }

    [RelayCommand]
    private async Task InstallZipDialogAsync()
    {
        if (string.IsNullOrWhiteSpace(GameDirectory))
        {
            _state.Notify(Loc.Pick("未配置游戏目录", "Game Folder Not Set"), Loc.Pick("请先选择游戏目录。", "Select the game folder first."), isError: true);
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = Loc.Pick("选择 DX12 / DX11 Mod 安装包", "Select DX12 / DX11 Mod Package"),
            Filter = Loc.Pick("Mod 安装包 (*.zip;*.7z;*.rar)|*.zip;*.7z;*.rar", "Mod Package (*.zip;*.7z;*.rar)|*.zip;*.7z;*.rar"),
            Multiselect = true
        };

        if (dialog.ShowDialog() == true)
        {
            var converter = new Dx11AutoConverterService();
            foreach (var file in dialog.FileNames)
            {
                AutoConvertPreflightReport? preflight = null;
                try
                {
                    preflight = await Task.Run(() => converter.AnalyzePreflight(file));
                }
                catch
                {
                    // Fall back to standard ZIP installer if preflight fails.
                }

                if (preflight is null || preflight.Readiness == AutoConvertReadiness.AlreadyDx12)
                {
                    await InstallZipFileAsync(file);
                    continue;
                }

                if (preflight.Readiness is AutoConvertReadiness.Ready or AutoConvertReadiness.ReadyWithWarnings && preflight.MatchedSkin is not null)
                {
                    var isNonDefaultSkin = !string.IsNullOrWhiteSpace(preflight.MatchedSkin.SkinId)
                        && !preflight.MatchedSkin.SkinId.Equals("default", StringComparison.OrdinalIgnoreCase);
                    var skinNoticeBlock = isNonDefaultSkin
                        ? Loc.Pick(
                            $"\n\n⚠ 注意：此 Mod 仅在游戏内穿戴【{preflight.MatchedSkin.SkinName}】皮肤时生效（穿戴默认皮肤不会显示）！",
                            $"\n\n⚠ Note: This mod ONLY applies when wearing the \"{preflight.MatchedSkin.SkinName}\" outfit in-game!")
                        : string.Empty;
                    var preflightWarnBlock = preflight.Warnings.Count > 0
                        ? $"\n\n⚠ {string.Join("\n⚠ ", preflight.Warnings)}"
                        : string.Empty;
                    var ask = MessageBox.Show(
                        Loc.Pick(
                            $"检测到 DX11 Mod「{Path.GetFileName(file)}」命中内置皮肤指纹：\n\n  角色：{preflight.MatchedSkin.CharacterName}\n  皮肤：{preflight.MatchedSkin.SkinName}\n  命中网格：{preflight.MatchedMeshCount} 个{skinNoticeBlock}{preflightWarnBlock}\n\n是否免 AI 一键自动转换为 DX12 v3 并安装？",
                            $"DX11 Mod \"{Path.GetFileName(file)}\" matched skin profile:\n\n  Character: {preflight.MatchedSkin.CharacterName}\n  Skin: {preflight.MatchedSkin.SkinName}\n  Matched Meshes: {preflight.MatchedMeshCount}{skinNoticeBlock}{preflightWarnBlock}\n\nAuto-convert to DX12 v3 and install now?"),
                        Loc.Pick("免 AI 自动转换 DX12 v3", "Auto-Convert to DX12 v3"),
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question);

                    if (ask != MessageBoxResult.Yes) continue;

                    var outDir = Path.Combine(Path.GetTempPath(), "pbmm-drop-convert");
                    Directory.CreateDirectory(outDir);
                    var outZip = Path.Combine(outDir, $"{CharacterProfileService.NormalizeId(Path.GetFileNameWithoutExtension(file))}-DX12-v3.zip");
                    var conv = await Task.Run(() => converter.ConvertToDx12Zip(file, outZip));
                    if (conv.Success && !string.IsNullOrWhiteSpace(conv.OutputDx12ZipPath))
                    {
                        await InstallZipFileAsync(conv.OutputDx12ZipPath, overwriteExisting: true);
                        if (conv.Warnings is { Count: > 0 })
                        {
                            _state.Notify(
                                Loc.Pick("兼容性预警", "Compatibility Warning"),
                                "• " + string.Join("\n• ", conv.Warnings));
                        }
                    }
                    else
                    {
                        _state.Notify(Loc.Pick("自动转换失败", "Auto-Convert Failed"), conv.Message, isError: true);
                    }
                }
                else
                {
                    var reason = preflight.BlockingReasons.Count > 0
                        ? string.Join("；", preflight.BlockingReasons)
                        : Loc.Pick("未命中内置角色皮肤指纹。", "No matching character skin profile found.");
                    _state.Notify(Loc.Pick("需要抓帧或 AI 移植", "Needs Capture or AI Porting"), reason, isError: true);
                }
            }
        }
    }

    public async Task InstallZipFileAsync(string zipPath, bool overwriteExisting = false)
    {
        if (string.IsNullOrWhiteSpace(GameDirectory))
        {
            _state.Notify(
                Loc.Pick("未配置游戏目录", "Game Folder Not Set"),
                Loc.Pick("请先选择游戏目录后再拖入或安装 ZIP。", "Select the game folder before installing a ZIP."),
                isError: true);
            return;
        }

        IsBusy = true;
        try
        {
            var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "install",
                GameDirectory = GameDirectory,
                Target = zipPath,
                OverwriteExisting = overwriteExisting,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath
            });

            _state.Notify(res.Success ? Loc.Pick("安装成功", "Installed") : Loc.Pick("安装失败", "Install Failed"), res.Message, isError: !res.Success);
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task ApplyModToggleAsync(InstalledModCardVm card, bool enable)
    {
        card.IsBusy = true;
        try
        {
            var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
            {
                Action = enable ? "enable" : "disable",
                GameDirectory = GameDirectory,
                Target = card.Id,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath
            });

            if (!res.Success)
            {
                card.SyncEnabledWithoutCallback(!enable);
            }

            _state.Notify(
                res.Success
                    ? (enable ? Loc.Pick("已启用 Mod", "Mod Enabled") : Loc.Pick("已禁用 Mod", "Mod Disabled"))
                    : Loc.Pick("切换失败", "Toggle Failed"),
                res.Message,
                isError: !res.Success);
            await RefreshAsync();
        }
        finally
        {
            card.IsBusy = false;
        }
    }

    public async Task UninstallModAsync(InstalledModCardVm card)
    {
        var promptText = card.Model.IsLegacy
            ? Loc.Pick(
                $"确定要删除游戏根目录的旧版配置「{card.Name}」吗？\n\n这会先取消挂载，并仅删除单个文件：\n{Path.Combine(GameDirectory, Dx12ModService.LegacyIni)}\n（不会影响游戏目录其他文件。）",
                $"Delete legacy config \"{card.Name}\" from game root?\n\nThis will unmount it and remove only:\n{Path.Combine(GameDirectory, Dx12ModService.LegacyIni)}\n(No other game files will be touched.)")
            : card.Model.IsManual
                ? Loc.Pick(
                    $"确定要从 d3dx.ini 移除手动挂载项「{card.Name}」吗？\n\n（仅取消挂载，不会删除你的本地文件。）",
                    $"Remove manual include \"{card.Name}\" from d3dx.ini?\n\n(Your local files will NOT be deleted.)")
                : Loc.Pick(
                    $"确定要卸载「{card.Name}」吗？\n\n这会先停用该 Mod（如已启用），并删除 DX12ModManager\\mods\\{card.Id} 目录。",
                    $"Uninstall \"{card.Name}\"?\n\nThis will disable the mod if enabled and delete DX12ModManager\\mods\\{card.Id}.");

        var confirm = MessageBox.Show(
            promptText,
            card.Model.IsLegacy ? Loc.Pick("确认删除旧版 port.ini", "Confirm Delete port.ini") : Loc.Pick("确认卸载 Mod", "Confirm Uninstall Mod"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        IsBusy = true;
        try
        {
            var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "uninstall",
                GameDirectory = GameDirectory,
                Target = card.Id,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath
            });

            _state.Notify(res.Success ? Loc.Pick("已移除", "Removed") : Loc.Pick("移除失败", "Remove Failed"), res.Message, isError: !res.Success);
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async void OpenMixDialog(CharacterModGroupVm group)
    {
        var profileSvc = new CharacterProfileService();
        var profile = profileSvc.GetProfile(group.CharacterKey) ?? profileSvc.GetProfile(group.Character);
        if (profile is null)
        {
            _state.Notify(
                Loc.Pick("缺少角色指纹", "Missing Character Profile"),
                Loc.Pick($"未找到「{group.Character}」的皮肤指纹，请先使用 pbmm profile extract 提取。", $"No skin profile found for {group.Character}."),
                isError: true);
            return;
        }

        var mods = group.Mods.Select(c => c.Model).ToList();
        var dialog = new Views.MixOutfitDialog(profile, mods)
        {
            Owner = Application.Current.MainWindow
        };

        if (dialog.ShowDialog() != true) return;

        IsBusy = true;
        try
        {
            var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "create-mix",
                GameDirectory = GameDirectory,
                Character = profile.Id,
                SkinId = dialog.SelectedSkinId,
                ModName = dialog.MixName,
                MixPartSources = dialog.SelectedPartSources,
                EnableAfterInstall = dialog.EnableAfterCreate,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath
            });
            _state.Notify(res.Success ? Loc.Pick("混搭完成", "Mix Created") : Loc.Pick("混搭失败", "Mix Failed"), res.Message, isError: !res.Success);
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async void OpenModDetails(InstalledModCardVm card)
    {
        var fullPreview = _state.ImageCache.LoadLocalImage(card.Model.PreviewImagePath, 480);
        var dialog = new Views.ModDetailsDialog(
            card.Model,
            fullPreview,
            GameDirectory,
            _state.Settings.CharacterCatalogPath,
            req => _state.Elevation.ExecuteAsync(req))
        {
            Owner = Application.Current.MainWindow
        };

        if (dialog.ShowDialog() != true) return;

        IsBusy = true;
        try
        {
            var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "update-meta",
                GameDirectory = GameDirectory,
                Target = card.Id,
                ModName = dialog.EditedName,
                Character = dialog.EditedCharacter,
                SourceUrl = dialog.EditedSourceUrl,
                Notes = dialog.EditedNotes,
                PreviewImagePath = dialog.SelectedPreviewPath,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath
            });

            _state.Notify(res.Success ? Loc.Pick("已保存详情", "Details Saved") : Loc.Pick("保存失败", "Save Failed"), res.Message, isError: !res.Success);
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RepairV3GatesAsync()
    {
        IsBusy = true;
        try
        {
            var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "repair-v3",
                GameDirectory = GameDirectory,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath
            });
            _state.Notify(res.Success ? Loc.Pick("修复完成", "Repair Complete") : Loc.Pick("修复失败", "Repair Failed"), res.Message, isError: !res.Success);
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task IsolateCaptureModsAsync()
    {
        IsBusy = true;
        try
        {
            var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "capture-mode-on",
                GameDirectory = GameDirectory,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath
            });
            _state.Notify(res.Success ? Loc.Pick("已安全隔离 Mod", "Mods Safely Suspended") : Loc.Pick("隔离失败", "Isolation Failed"), res.Message, isError: !res.Success);
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ExitCaptureModeAsync()
    {
        IsBusy = true;
        try
        {
            var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "capture-mode-off",
                GameDirectory = GameDirectory,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath
            });
            _state.Notify(res.Success ? Loc.Pick("已关闭抓帧并恢复 Mod", "Capture Mode Off & Mods Restored") : Loc.Pick("关闭抓帧失败", "Exit Capture Mode Failed"), res.Message, isError: !res.Success);
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }
}
