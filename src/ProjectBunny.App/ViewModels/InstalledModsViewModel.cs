using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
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
    public string Character => Model.Character;
    public string IncludePath => Model.IncludePath;
    public string? SourceUrl => Model.SourceUrl;
    public string? Notes => Model.Notes;
    public bool HasSourceUrl => !string.IsNullOrWhiteSpace(Model.SourceUrl);
    public bool HasHotkeys => Hotkeys.Count > 0;
    public IReadOnlyList<ModHotkeyInfo> Hotkeys { get; }
    public IReadOnlyList<ModHotkeyInfo> PreviewHotkeys { get; }
    public string ExtraHotkeysLabel => Hotkeys.Count > 4 ? $"+{Hotkeys.Count - 4} 更多热键" : string.Empty;
    public bool HasExtraHotkeys => Hotkeys.Count > 4;
    public bool IsV3PreSkin => Model.IsV3PreSkin;
    public bool IsManualOrLegacy => Model.IsManual || Model.IsLegacy;
    public string BadgeText => Model.IsLegacy ? "旧版 port.ini" : (Model.IsManual ? "手动挂载" : (Model.IsV3PreSkin ? "v3 PreSkin" : "DX12"));
    public string DeleteTooltip => Model.IsLegacy
        ? "删除游戏根目录的旧版 port.ini"
        : (Model.IsManual ? "从 d3dx.ini 移除此手动挂载项" : "卸载 Mod");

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
    public CharacterModGroupVm(string character, IEnumerable<InstalledModCardVm> items)
    {
        Character = character;
        Mods = new ObservableCollection<InstalledModCardVm>(items);
    }

    public string Character { get; }
    public ObservableCollection<InstalledModCardVm> Mods { get; }
    public int TotalCount => Mods.Count;
    public int EnabledCount => Mods.Count(m => m.IsEnabled);
    public string SummaryText => EnabledCount > 0 ? $"{EnabledCount}/{TotalCount} 已启用" : $"{TotalCount} 个 Mod";
}

public sealed partial class InstalledModsViewModel : ObservableObject
{
    private readonly AppState _state;
    private IReadOnlyList<Dx12ModItem> _allMods = [];

    public InstalledModsViewModel(AppState state)
    {
        _state = state;
        _state.SettingsChanged += () => _ = RefreshAsync();
        _state.InstalledModsChanged += () => _ = RefreshAsync();
    }

    public ObservableCollection<CharacterModGroupVm> Groups { get; } = [];
    public ObservableCollection<string> CharacterFilters { get; } = ["全部角色"];
    public IReadOnlyList<string> StatusFilters { get; } = ["全部状态", "仅已启用", "仅已禁用"];

    [ObservableProperty] private string _gameDirectory = string.Empty;
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private string _selectedCharacterFilter = "全部角色";
    [ObservableProperty] private string _selectedStatusFilter = "全部状态";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _hasHealthWarning;
    [ObservableProperty] private bool _needsRuntimeInstall;
    [ObservableProperty] private bool _showRepairV3Button;
    [ObservableProperty] private bool _showExitCaptureModeButton;
    [ObservableProperty] private bool _showIsolateCaptureModsButton;
    [ObservableProperty] private string _healthWarningText = string.Empty;
    [ObservableProperty] private string _runtimeActionButtonText = "一键下载安装 d3d12.dll";
    [ObservableProperty] private string _emptyHintText = "请先选择包含 ZenlessZoneZero.exe 的游戏目录。";
    [ObservableProperty] private int _totalModCount;
    [ObservableProperty] private int _enabledModCount;

    public bool ShowEmptyState => !IsBusy && Groups.Count == 0;

    partial void OnSearchTextChanged(string value) => RebuildGroups();
    partial void OnSelectedCharacterFilterChanged(string value) => RebuildGroups();
    partial void OnSelectedStatusFilterChanged(string value) => RebuildGroups();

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
            EmptyHintText = "尚未配置游戏目录。点击上方「选择游戏目录」开始管理 Mod。";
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

            NeedsRuntimeInstall = health.NeedsRuntimeInstall;
            if (health.NeedsRuntimeInstall)
            {
                HasHealthWarning = true;
                ShowRepairV3Button = false;
                ShowExitCaptureModeButton = false;
                ShowIsolateCaptureModsButton = false;
                RuntimeActionButtonText = health.InstalledDllKind switch
                {
                    RuntimeDllKind.ThirdPartyOrUnknown => "一键下载替换 d3d12.dll",
                    RuntimeDllKind.ProjectBunnyLegacy => "一键升级 v3 d3d12.dll",
                    _ => "一键下载安装 d3d12.dll"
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
                    ? $"当前处于抓帧模式（NativePaletteViews = 0），但仍有 {health.ActiveModCount} 个 Mod 处于启用状态，进图易引发 GPU 崩溃。建议点击「暂挂 Mod 隔离」安全抓帧，或「关闭抓帧并恢复」。"
                    : health.SuspendedCaptureModCount > 0
                        ? $"当前处于安全抓帧模式：已自动暂挂 {health.SuspendedCaptureModCount} 个 Mod（抓完帧点击「关闭抓帧并恢复」即可一键还原）。"
                        : "当前处于安全抓帧模式（NativePaletteViews = 0，纯净无 Mod 环境）。抓帧完成后请关闭抓帧模式恢复满血 v3 性能。";
                EmptyHintText = "当前游戏目录还没有已安装的 DX12 Mod。可点击「安装 DX12 ZIP」或直接拖拽 ZIP 文件到窗口。";
            }
            else if (!health.HasNativePaletteGate || !health.HasReserveDirectDrawSlots || health.HasForwardSlashIncludes)
            {
                HasHealthWarning = true;
                ShowRepairV3Button = true;
                ShowExitCaptureModeButton = false;
                ShowIsolateCaptureModsButton = false;
                HealthWarningText = string.Join("；", health.Issues);
                EmptyHintText = "当前游戏目录还没有已安装的 DX12 Mod。可点击「安装 DX12 ZIP」或直接拖拽 ZIP 文件到窗口。";
            }
            else
            {
                HasHealthWarning = false;
                ShowRepairV3Button = false;
                ShowExitCaptureModeButton = false;
                ShowIsolateCaptureModsButton = false;
                HealthWarningText = string.Empty;
                EmptyHintText = "当前游戏目录还没有已安装的 DX12 Mod。可点击「安装 DX12 ZIP」或直接拖拽 ZIP 文件到窗口。";
            }

            var currentChar = SelectedCharacterFilter;
            CharacterFilters.Clear();
            CharacterFilters.Add("全部角色");
            foreach (var ch in mods.Select(m => m.Character).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(c => c))
            {
                CharacterFilters.Add(ch);
            }
            SelectedCharacterFilter = CharacterFilters.Contains(currentChar) ? currentChar : "全部角色";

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
                m.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || m.Character.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || m.Id.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || m.IncludePath.Contains(needle, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(SelectedCharacterFilter) && SelectedCharacterFilter != "全部角色")
        {
            query = query.Where(m => m.Character.Equals(SelectedCharacterFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (SelectedStatusFilter == "仅已启用")
        {
            query = query.Where(m => m.Enabled);
        }
        else if (SelectedStatusFilter == "仅已禁用")
        {
            query = query.Where(m => !m.Enabled);
        }

        foreach (var grp in query.GroupBy(m => m.Character))
        {
            var cards = grp.Select(m =>
            {
                var bmp = _state.ImageCache.LoadLocalImage(m.PreviewImagePath, 240);
                return new InstalledModCardVm(this, m, bmp);
            });
            Groups.Add(new CharacterModGroupVm(grp.Key, cards));
        }

        OnPropertyChanged(nameof(ShowEmptyState));
    }

    [RelayCommand]
    private void BrowseGameDirectory()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择包含 ZenlessZoneZero.exe 的游戏目录",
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
                "欢迎使用 Project Bunny DX12 Mod 管理器！\n\n" +
                "尚未检测到有效的《绝区零》游戏目录。是否现在选择包含 ZenlessZoneZero.exe 的游戏目录？\n" +
                "选好目录后将自动检测并为你下载安装 Project Bunny DX12 运行时（d3d12.dll）。",
                "初次启动引导",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);

            if (pick != MessageBoxResult.Yes)
            {
                return;
            }

            var dialog = new OpenFolderDialog
            {
                Title = "选择包含 ZenlessZoneZero.exe 的游戏目录"
            };
            if (dialog.ShowDialog() != true)
            {
                return;
            }

            if (!File.Exists(Path.Combine(dialog.FolderName, GameLauncherService.GameExeName)))
            {
                _state.Notify("目录无效", $"所选目录里找不到 {GameLauncherService.GameExeName}，请重新选择游戏根目录。", isError: true);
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
            RuntimeDllKind.ThirdPartyOrUnknown =>
                "检测到游戏目录中的 d3d12.dll 不是 Project Bunny DX12 加载器（可能是原生或第三方代理 DLL）。\n\n" +
                "是否立即自动下载并替换为 Project Bunny DX12 v3？（原文件会自动备份至 DX12ModManager\\backups\\）",
            RuntimeDllKind.ProjectBunnyLegacy =>
                "检测到游戏目录中的 Project Bunny d3d12.dll 为旧版，不支持 v3 NativePaletteViews / 单次 PreSkin。\n\n" +
                "是否立即自动下载并升级至最新 v3 运行时？",
            RuntimeDllKind.Missing =>
                "游戏目录尚未安装 Project Bunny DX12 运行时（d3d12.dll）。\n\n" +
                "是否立即自动下载并安装（同时生成标准 v3 d3dx.ini）？",
            _ =>
                "游戏目录缺少标准 d3dx.ini 配置，是否立即自动安装并补全 Project Bunny DX12 v3 运行时？"
        };

        var answer = MessageBox.Show(
            promptText,
            "安装 Project Bunny DX12 运行时",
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
            _state.Notify("未配置游戏目录", "请先选择包含 ZenlessZoneZero.exe 的游戏目录。", isError: true);
            return;
        }

        IsBusy = true;
        var prevLabel = RuntimeActionButtonText;
        RuntimeActionButtonText = "正在获取并安装…";
        string? tempFile = null;
        try
        {
            string? localSource = null;
            string sourceTag = "内置版本";
            var url = _state.Settings.ResolvedRuntimeDownloadUrl;
            Exception? downloadError = null;

            try
            {
                _state.Notify("正在下载运行时", "正在尝试从在线源获取 Project Bunny d3d12.dll…");
                var (downloaded, label) = await _state.Runtime.DownloadRuntimeToTempAsync(url, _state.Settings.HttpProxy);
                localSource = downloaded;
                tempFile = downloaded;
                sourceTag = $"在线下载 ({label})";
            }
            catch (Exception ex)
            {
                downloadError = ex;
                var bundled = _state.Runtime.FindBundledRuntimeSource();
                if (!string.IsNullOrWhiteSpace(bundled))
                {
                    localSource = bundled;
                    sourceTag = "内置离线版本（在线下载暂不可用，已自动回退）";
                }
            }

            if (string.IsNullOrWhiteSpace(localSource))
            {
                _state.Notify(
                    "自动下载运行时失败",
                    $"{downloadError?.Message ?? "无法获取 d3d12.dll"} 可前往「设置」页配置代理、更换下载地址或选择本地 DLL/ZIP 安装。",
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
                res.Success ? $"运行时安装完成 · {sourceTag}" : "运行时安装失败",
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
            _state.Notify("未配置游戏目录", "请先选择游戏目录。", isError: true);
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "选择 DX12 Mod ZIP 安装包",
            Filter = "DX12 Mod 安装包 (*.zip)|*.zip",
            Multiselect = true
        };

        if (dialog.ShowDialog() == true)
        {
            foreach (var file in dialog.FileNames)
            {
                await InstallZipFileAsync(file);
            }
        }
    }

    public async Task InstallZipFileAsync(string zipPath)
    {
        if (string.IsNullOrWhiteSpace(GameDirectory))
        {
            _state.Notify("未配置游戏目录", "请先选择游戏目录后再拖入或安装 ZIP。", isError: true);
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
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath
            });

            _state.Notify(res.Success ? "安装成功" : "安装失败", res.Message, isError: !res.Success);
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

            _state.Notify(res.Success ? (enable ? "已启用 Mod" : "已禁用 Mod") : "切换失败", res.Message, isError: !res.Success);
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
            ? $"确定要删除游戏根目录的旧版配置「{card.Name}」吗？\n\n这会先取消挂载，并仅删除单个文件：\n{Path.Combine(GameDirectory, Dx12ModService.LegacyIni)}\n（不会影响游戏目录其他文件。）"
            : card.Model.IsManual
                ? $"确定要从 d3dx.ini 移除手动挂载项「{card.Name}」吗？\n\n（仅取消挂载，不会删除你的本地文件。）"
                : $"确定要卸载「{card.Name}」吗？\n\n这会先停用该 Mod（如已启用），并删除 DX12ModManager\\mods\\{card.Id} 目录。";

        var confirm = MessageBox.Show(
            promptText,
            card.Model.IsLegacy ? "确认删除旧版 port.ini" : "确认卸载 Mod",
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

            _state.Notify(res.Success ? "已移除" : "移除失败", res.Message, isError: !res.Success);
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
        var dialog = new Views.ModDetailsDialog(card.Model, fullPreview)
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

            _state.Notify(res.Success ? "已保存详情" : "保存失败", res.Message, isError: !res.Success);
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
            _state.Notify(res.Success ? "修复完成" : "修复失败", res.Message, isError: !res.Success);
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
            _state.Notify(res.Success ? "已安全隔离 Mod" : "隔离失败", res.Message, isError: !res.Success);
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
            _state.Notify(res.Success ? "已关闭抓帧并恢复 Mod" : "关闭抓帧失败", res.Message, isError: !res.Success);
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }
}
