using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using ProjectBunny.App.Localization;
using ProjectBunny.App.Services;
using ProjectBunny.App.Views;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;

namespace ProjectBunny.App.ViewModels;

public sealed partial class PendingModItemVm : ObservableObject
{
    private readonly StagingQueueViewModel _parent;
    private readonly ImageCacheService _imageCache;
    private bool _previewLoadStarted;

    public PendingModItemVm(StagingQueueViewModel parent, ImageCacheService imageCache, PendingModEntry entry)
    {
        _parent = parent;
        _imageCache = imageCache;
        Entry = entry;
        _previewImage = imageCache.TryGetCachedLocalImage(entry.PreviewImagePath, 240);
    }

    public PendingModEntry Entry { get; }
    [ObservableProperty] private BitmapImage? _previewImage;

    public void EnsurePreviewLoaded()
    {
        if (_previewLoadStarted || PreviewImage is not null || string.IsNullOrWhiteSpace(Entry.PreviewImagePath))
        {
            return;
        }

        _previewLoadStarted = true;
        _ = LoadPreviewAsync();
    }

    private async Task LoadPreviewAsync()
    {
        var bmp = await _imageCache.GetLocalImageAsync(Entry.PreviewImagePath, 240);
        if (bmp is not null)
        {
            PreviewImage = bmp;
        }
    }
    public string Id => Entry.Id;
    public string Name => Entry.Name;
    public string Character => ZzzCharacterRegistry.FormatCharacterName(Entry.Character, Loc.IsEnglish);
    public string Status => Entry.Status;
    public string StatusLabel => Entry.Status switch
    {
        PendingModStatus.Converted => Loc.Pick("已转换待导入", "Converted"),
        PendingModStatus.Installed => Loc.Pick("已导入游戏", "Imported"),
        _ => Loc.Pick("待转换", "Pending")
    };
    public bool IsInstalled => Entry.Status == PendingModStatus.Installed;
    public bool IsActiveQueueItem => !IsInstalled;
    public string FileName => Entry.ArchivePath is not null
        ? (Directory.Exists(Entry.ArchivePath)
            ? Loc.Pick($"[文件夹] {Path.GetFileName(Entry.ArchivePath)}", $"[Folder] {Path.GetFileName(Entry.ArchivePath)}")
            : Path.GetFileName(Entry.ArchivePath))
        : Loc.Pick("(无压缩包)", "(No archive)");
    public string FormattedSize => Entry.FormattedSize;
    public string DownloadedAtText => Entry.DownloadedAt.ToString("yyyy-MM-dd HH:mm");
    public string SubmitterInlineText => string.IsNullOrWhiteSpace(Entry.Submitter)
        ? string.Empty
        : Loc.Pick($" · 作者：{Entry.Submitter}", $" · By {Entry.Submitter}");
    public bool HasNotes => !string.IsNullOrWhiteSpace(Entry.Notes);
    public string NotesText => Entry.Notes ?? string.Empty;
    public bool CanExtractZip => !IsInstalled && Entry.ArchivePath is not null && Entry.ArchivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
    public bool HasDetectedOutputZip => !string.IsNullOrWhiteSpace(Entry.OutputDx12ZipPath);
    public string ImportButtonText => IsInstalled
        ? Loc.Pick("重新导入 ZIP…", "Re-import ZIP…")
        : (HasDetectedOutputZip ? Loc.Pick("一键导入 DX12 ZIP", "Import DX12 ZIP") : Loc.Pick("选择已转换 ZIP 导入…", "Pick DX12 ZIP…"));

    [ObservableProperty] private bool _canAutoConvert;
    [ObservableProperty] private bool _isAlreadyDx12;
    [ObservableProperty] private bool _isConverting;
    [ObservableProperty] private ConverterEngineVersion _resolvedEngine = ConverterEngineVersion.V4;
    [ObservableProperty] private string _autoConvertBadge = string.Empty;
    [ObservableProperty] private string _autoConvertTooltip = string.Empty;
    public bool HasAutoConvertBadge => !string.IsNullOrWhiteSpace(AutoConvertBadge);
    public string DirectInstallDx12ButtonText => Loc.Pick("直接导入", "Install Directly");
    partial void OnAutoConvertBadgeChanged(string value) => OnPropertyChanged(nameof(HasAutoConvertBadge));

    [RelayCommand]
    private Task AutoConvertAndImportAsync() => _parent.AutoConvertAndImportAsync(this);

    [RelayCommand]
    private Task DirectInstallDx12Async() => _parent.DirectInstallDx12FromQueueAsync(this);

    [RelayCommand]
    private void CopyAiPrompt() => _parent.CopyAiPrompt(this);

    [RelayCommand]
    private void OpenFolder() => AppState.OpenInExplorer(
        Entry.ArchivePath ?? Entry.FolderPath,
        selectFile: Entry.ArchivePath is not null && File.Exists(Entry.ArchivePath));

    [RelayCommand]
    private void ExtractZip() => _parent.ExtractZip(this);

    [RelayCommand]
    private Task ImportConvertedZipAsync() => _parent.ImportConvertedZipAsync(this);

    [RelayCommand]
    private Task MarkStatusAsync(string status) => _parent.MarkStatusAsync(this, status);

    [RelayCommand]
    private void Delete() => _parent.DeleteItem(this);
}

public sealed partial class StagingQueueViewModel : ObservableObject
{
    private sealed record CachedPreflightEntry(
        long FileSize,
        long LastWriteUtcTicks,
        bool CanAutoConvert,
        string BadgeZh,
        string BadgeEn,
        string TooltipZh,
        string TooltipEn,
        long ConverterBuildTicks = 0,
        string EngineMode = AppSettings.EngineModeV3,
        ConverterEngineVersion SelectedEngine = ConverterEngineVersion.V3,
        bool IsAlreadyDx12 = false);

    private static readonly long CurrentConverterBuildTicks = ResolveConverterBuildTicks();

    private static long ResolveConverterBuildTicks()
    {
        try
        {
            var coreDll = Path.Combine(AppContext.BaseDirectory, "ProjectBunny.Core.dll");
            var loc = File.Exists(coreDll) ? coreDll : Environment.ProcessPath;
            return !string.IsNullOrEmpty(loc) && File.Exists(loc)
                ? File.GetLastWriteTimeUtc(loc).Ticks
                : 1L;
        }
        catch (IOException)
        {
            return 1L;
        }
        catch (UnauthorizedAccessException)
        {
            return 1L;
        }
    }

    private static string BuildPreflightCacheKey(string archivePath, string engineMode) =>
        $"{archivePath}||{AppSettings.NormalizeConverterEngineMode(engineMode)}";

    private static readonly JsonSerializerOptions CacheJsonOptions = new() { WriteIndented = true };
    private static readonly string PreflightCachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Dx12ModService.StoreFolder,
        "preflight-cache.json");

    private readonly AppState _state;
    private readonly object _cacheLock = new();
    private Dictionary<string, CachedPreflightEntry> _preflightCache = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<PendingModEntry> _allEntries = [];
    private bool _isViewActive;
    private bool _isDirty;
    private bool _isRefreshing;
    private bool _refreshQueued;
    private bool _suppressEngineModeSave;

    [ObservableProperty] private IReadOnlyList<ConverterEngineOption> _converterEngineOptions = [];
    [ObservableProperty] private ConverterEngineOption? _selectedConverterEngineOption;

    public StagingQueueViewModel(AppState state)
    {
        _state = state;
        LoadPreflightCache();
        RebuildEngineOptions();
        _state.Downloads.DownloadCompleted += (_, _) => RequestRefresh();
        _state.SettingsChanged += OnSettingsChanged;
        _state.ProfilesChanged += RequestRefresh;
        Loc.LanguageChanged += OnLanguageChanged;
    }

    private void RebuildEngineOptions()
    {
        _suppressEngineModeSave = true;
        try
        {
            ConverterEngineOptions = SettingsViewModel.BuildConverterEngineOptions();
            var mode = _state.Settings.ResolvedConverterEngineMode;
            SelectedConverterEngineOption = ConverterEngineOptions.FirstOrDefault(x => x.Key == mode) ?? ConverterEngineOptions[0];
        }
        finally
        {
            _suppressEngineModeSave = false;
        }
    }

    private void OnSettingsChanged()
    {
        RebuildEngineOptions();
        RequestRefresh();
    }

    partial void OnSelectedConverterEngineOptionChanged(ConverterEngineOption? value)
    {
        if (_suppressEngineModeSave || value is null) return;
        var normalized = AppSettings.NormalizeConverterEngineMode(value.Key);
        if (!string.Equals(_state.Settings.ResolvedConverterEngineMode, normalized, StringComparison.OrdinalIgnoreCase))
        {
            _state.Settings.ConverterEngineMode = normalized;
            _state.SaveSettings(_state.Settings, rebuildNetworkClient: false);
        }
    }

    public void SetViewActive(bool active, bool refreshIfDirty = true)
    {
        _isViewActive = active;
        if (active && _isDirty && refreshIfDirty)
        {
            _isDirty = false;
            _ = RefreshAsync();
        }
    }

    private void RequestRefresh()
    {
        if (!_isViewActive)
        {
            _isDirty = true;
            return;
        }
        _ = RefreshAsync();
    }

    private void OnLanguageChanged()
    {
        RebuildEngineOptions();
        OnPropertyChanged(nameof(PendingTabLabel));
        OnPropertyChanged(nameof(ArchivedTabLabel));
        OnPropertyChanged(nameof(EmptyHintText));
        RebuildVisibleList(forceReprobe: false);
    }

    public ObservableCollection<DownloadTaskItem> DownloadTasks => _state.Downloads.Tasks;
    public BulkObservableCollection<PendingModItemVm> Items { get; } = [];

    [ObservableProperty] private string _pendingDirectory = string.Empty;
    [ObservableProperty] private bool _isViewingArchived;
    [ObservableProperty] private int _pendingCount;
    [ObservableProperty] private int _archivedCount;
    [ObservableProperty] private bool _isLoading;

    public bool IsViewingPending => !IsViewingArchived;
    public string PendingTabLabel => Loc.Pick($"待转换队列 ({PendingCount})", $"Pending Queue ({PendingCount})");
    public string ArchivedTabLabel => Loc.Pick($"已导入归档 ({ArchivedCount})", $"Imported Archive ({ArchivedCount})");
    public bool ShowEmptyState => !IsLoading && Items.Count == 0;
    public bool HasDownloads => DownloadTasks.Count > 0;
    public bool CanClearArchive => IsViewingArchived && ArchivedCount > 0;

    public string EmptyHintText => IsViewingArchived
        ? Loc.Pick(
            "暂无已导入归档记录。转换并导入游戏的皮肤会自动移到这里（或在设置中开启导入后自动删除原包）。",
            "No archived packages yet. Imported mods move here automatically (or enable auto-delete in Settings).")
        : Loc.Pick(
            "待转换队列已清空！可点击右上角「导入 DX11 压缩包…」或前往「GameBanana 浏览」下载需要转换的 Mod。",
            "Pending queue is empty! Click \"Import DX11 Package…\" above or browse GameBanana to add mods.");

    partial void OnIsViewingArchivedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsViewingPending));
        OnPropertyChanged(nameof(CanClearArchive));
        OnPropertyChanged(nameof(EmptyHintText));
        RebuildVisibleList(forceReprobe: false);
    }

    [RelayCommand]
    private void ShowPendingTab() => IsViewingArchived = false;

    [RelayCommand]
    private void ShowArchivedTab() => IsViewingArchived = true;

    [RelayCommand]
    public Task RefreshAsync() => RefreshCoreAsync(forceReprobe: false, notifySummary: false);

    [RelayCommand]
    private Task ManualRefreshAsync() => RefreshCoreAsync(forceReprobe: true, notifySummary: true);

    private async Task RefreshCoreAsync(bool forceReprobe, bool notifySummary)
    {
        if (_isRefreshing && !forceReprobe && !notifySummary)
        {
            _refreshQueued = true;
            return;
        }

        _isRefreshing = true;
        _isDirty = false;
        PendingDirectory = _state.Settings.ResolvedPendingModsDirectory;
        IsLoading = true;
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(HasDownloads));

        List<Task> probeTasks = [];
        try
        {
            var scanned = await Task.Run(() => _state.Staging.ScanPendingMods(PendingDirectory));
            _allEntries = scanned;
            PendingCount = scanned.Count(e => e.Status != PendingModStatus.Installed);
            ArchivedCount = scanned.Count(e => e.Status == PendingModStatus.Installed);
            OnPropertyChanged(nameof(PendingTabLabel));
            OnPropertyChanged(nameof(ArchivedTabLabel));
            OnPropertyChanged(nameof(CanClearArchive));
            probeTasks = RebuildVisibleList(forceReprobe);
            if (probeTasks.Count > 0)
            {
                await Task.WhenAll(probeTasks);
                SavePreflightCache();
            }

            if (notifySummary && IsViewingPending)
            {
                var activeItems = Items.Where(i => i.IsActiveQueueItem).ToList();
                var readyCount = activeItems.Count(i => i.CanAutoConvert);
                var manualCount = activeItems.Count - readyCount;
                _state.Notify(
                    Loc.Pick("可移植性重新判定完成", "Portability Re-evaluated"),
                    Loc.Pick(
                        $"已重新检测 {activeItems.Count} 个待转换 Mod：{readyCount} 个可免 AI 一键转换，{manualCount} 个需介入。",
                        $"Re-checked {activeItems.Count} pending mod(s): {readyCount} auto-convert ready, {manualCount} need attention."));
            }
        }
        finally
        {
            IsLoading = false;
            _isRefreshing = false;
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(HasDownloads));
            if (_refreshQueued)
            {
                _refreshQueued = false;
                _ = RefreshAsync();
            }
        }
    }

    private List<Task> RebuildVisibleList(bool forceReprobe)
    {
        var probeTasks = new List<Task>();
        var filtered = IsViewingArchived
            ? _allEntries.Where(e => e.Status == PendingModStatus.Installed)
            : _allEntries.Where(e => e.Status != PendingModStatus.Installed);

        var built = new List<PendingModItemVm>();
        foreach (var entry in filtered)
        {
            var vm = new PendingModItemVm(this, _state.ImageCache, entry);
            built.Add(vm);
            if (vm.IsActiveQueueItem
                && !string.IsNullOrWhiteSpace(entry.ArchivePath)
                && (File.Exists(entry.ArchivePath) || Directory.Exists(entry.ArchivePath)))
            {
                if (!forceReprobe && File.Exists(entry.ArchivePath) && TryApplyCachedPreflight(vm, entry.ArchivePath))
                {
                    continue;
                }

                vm.AutoConvertBadge = Loc.Pick("正在重新判定…", "Checking portability…");
                vm.AutoConvertTooltip = vm.AutoConvertBadge;
                probeTasks.Add(ProbeAutoConvertAsync(vm));
            }
        }

        Items.ReplaceAll(built);
        OnPropertyChanged(nameof(ShowEmptyState));
        return probeTasks;
    }

    private bool TryApplyCachedPreflight(PendingModItemVm item, string archivePath)
    {
        try
        {
            var fi = new FileInfo(archivePath);
            var activeMode = _state.Settings.ResolvedConverterEngineMode;
            var cacheKey = BuildPreflightCacheKey(archivePath, activeMode);
            CachedPreflightEntry? cached;
            lock (_cacheLock)
            {
                _preflightCache.TryGetValue(cacheKey, out cached);
            }
            if (cached is null
                || cached.FileSize != fi.Length
                || cached.LastWriteUtcTicks != fi.LastWriteTimeUtc.Ticks
                || cached.ConverterBuildTicks != CurrentConverterBuildTicks
                || !string.Equals(cached.EngineMode, activeMode, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            item.CanAutoConvert = cached.CanAutoConvert;
            item.IsAlreadyDx12 = cached.IsAlreadyDx12 && item.IsActiveQueueItem;
            item.ResolvedEngine = cached.SelectedEngine;
            item.AutoConvertBadge = Loc.Pick(cached.BadgeZh, cached.BadgeEn);
            item.AutoConvertTooltip = Loc.Pick(cached.TooltipZh, cached.TooltipEn);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void LoadPreflightCache()
    {
        try
        {
            if (!File.Exists(PreflightCachePath)) return;
            var json = File.ReadAllText(PreflightCachePath);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, CachedPreflightEntry>>(json);
            if (loaded is null) return;
            lock (_cacheLock)
            {
                _preflightCache = new Dictionary<string, CachedPreflightEntry>(loaded, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch
        {
            // Ignore corrupt cache; will regenerate cleanly on next probe.
        }
    }

    private void SavePreflightCache()
    {
        try
        {
            Dictionary<string, CachedPreflightEntry> snapshot;
            lock (_cacheLock)
            {
                snapshot = _preflightCache
                    .Where(kv =>
                    {
                        var sepIdx = kv.Key.IndexOf("||", StringComparison.Ordinal);
                        var filePath = sepIdx >= 0 ? kv.Key[..sepIdx] : kv.Key;
                        return File.Exists(filePath);
                    })
                    .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                _preflightCache = snapshot;
            }
            var dir = Path.GetDirectoryName(PreflightCachePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(PreflightCachePath, JsonSerializer.Serialize(snapshot, CacheJsonOptions));
        }
        catch
        {
            // Best-effort cache persistence.
        }
    }

    private async Task ProbeAutoConvertAsync(PendingModItemVm item)
    {
        var archivePath = item.Entry.ArchivePath!;
        var activeMode = _state.Settings.ResolvedConverterEngineMode;
        try
        {
            var converter = new Dx11AutoConverterService();
            var resolved = await Task.Run(() =>
            {
                var initial = converter.AnalyzePreflightWithMode(archivePath, activeMode);
                if (initial.Report.Readiness == AutoConvertReadiness.NeedsManualOrAi
                    && ZzzCharacterRegistry.Resolve(item.Entry.Character) is { } confirmedChar)
                {
                    var withChar = converter.AnalyzePreflightWithMode(archivePath, activeMode, characterOverride: confirmedChar.Id);
                    if (withChar.Report.Readiness is AutoConvertReadiness.Ready or AutoConvertReadiness.ReadyWithWarnings)
                    {
                        return withChar;
                    }
                }
                return initial;
            });

            var preflight = resolved.Report;
            var selectedEngine = resolved.SelectedEngine;
            bool canConvert;
            string badgeZh;
            string badgeEn;
            string tooltipZh;
            string tooltipEn;

            if (preflight.Readiness is AutoConvertReadiness.Ready or AutoConvertReadiness.ReadyWithWarnings
                && (preflight.MatchedSkin is not null || preflight.IsUiTexturePack))
            {
                canConvert = true;
                var engTagZh = selectedEngine == ConverterEngineVersion.V4 ? "V4 图编译" : "V3";
                var engTagEn = selectedEngine == ConverterEngineVersion.V4 ? "V4 Graph" : "V3";
                if (preflight.IsUiTexturePack)
                {
                    badgeZh = $"可免 AI 转换 ({engTagZh}) · UI / 2D 贴图包 ({preflight.PureTextureOverrideCount} 项)";
                    badgeEn = $"Auto-Convert Ready ({engTagEn}) · UI / 2D Texture Pack ({preflight.PureTextureOverrideCount} tex)";
                    var headerZh = $"[{engTagZh}] 识别为 UI / 2D 贴图替换包（共 {preflight.PureTextureOverrideCount} 项贴图，动态 {preflight.DynamicUiOverrideCount} 项）";
                    var headerEn = $"[{engTagEn}] UI / 2D Texture Pack ({preflight.PureTextureOverrideCount} textures, {preflight.DynamicUiOverrideCount} dynamic)";
                    tooltipZh = preflight.Warnings.Count > 0 ? headerZh + "\n" + string.Join("\n", preflight.Warnings) : headerZh;
                    tooltipEn = preflight.Warnings.Count > 0 ? headerEn + "\n" + string.Join("\n", preflight.Warnings) : headerEn;
                }
                else
                {
                    badgeZh = $"可免 AI 转换 ({engTagZh}) · {preflight.MatchedSkin!.CharacterName} ({preflight.MatchedSkin.SkinName})";
                    badgeEn = $"Auto-Convert Ready ({engTagEn}) · {preflight.MatchedSkin.CharacterName} ({preflight.MatchedSkin.SkinName})";

                    var headerZh = $"[{engTagZh}] 命中 {preflight.MatchedMeshCount} 个网格";
                    var headerEn = $"[{engTagEn}] Matched {preflight.MatchedMeshCount} mesh(es)";
                    tooltipZh = preflight.Warnings.Count > 0
                        ? headerZh + "\n" + string.Join("\n", preflight.Warnings)
                        : badgeZh + " · " + headerZh;
                    tooltipEn = preflight.Warnings.Count > 0
                        ? headerEn + "\n" + string.Join("\n", preflight.Warnings)
                        : badgeEn + " · " + headerEn;
                }
            }
            else if (preflight.Readiness == AutoConvertReadiness.AlreadyDx12)
            {
                canConvert = false;
                badgeZh = "已是 DX12 包";
                badgeEn = "Already DX12";
                tooltipZh = badgeZh;
                tooltipEn = badgeEn;
            }
            else if (preflight.BlockingReasons.Count > 0)
            {
                canConvert = false;
                var isRabbitFx = preflight.BlockingReasons.Any(r => r.Contains("RabbitFX", StringComparison.OrdinalIgnoreCase));
                badgeZh = isRabbitFx
                    ? "暂不支持（纯 RabbitFX 发光包）"
                    : (preflight.HasCustomHlslShader && activeMode == AppSettings.EngineModeV3
                        ? "需切换 V4 或 AI 移植（含自定义 HLSL）"
                        : "需抓帧 / AI 介入");
                badgeEn = isRabbitFx
                    ? "Unsupported (Pure RabbitFX)"
                    : (preflight.HasCustomHlslShader && activeMode == AppSettings.EngineModeV3
                        ? "Switch to V4 or AI (Custom HLSL)"
                        : "Needs Capture / AI");
                tooltipZh = string.Join("\n", preflight.BlockingReasons);
                tooltipEn = tooltipZh;
            }
            else
            {
                canConvert = false;
                badgeZh = "需抓帧 / AI 介入";
                badgeEn = "Needs Capture / AI";
                tooltipZh = badgeZh;
                tooltipEn = badgeEn;
            }

            var isAlreadyDx12 = preflight.Readiness == AutoConvertReadiness.AlreadyDx12;
            item.CanAutoConvert = canConvert;
            item.IsAlreadyDx12 = isAlreadyDx12 && item.IsActiveQueueItem;
            item.ResolvedEngine = selectedEngine;
            item.AutoConvertBadge = Loc.Pick(badgeZh, badgeEn);
            item.AutoConvertTooltip = Loc.Pick(tooltipZh, tooltipEn);

            try
            {
                var fi = new FileInfo(archivePath);
                var cacheKey = BuildPreflightCacheKey(archivePath, activeMode);
                lock (_cacheLock)
                {
                    _preflightCache[cacheKey] = new CachedPreflightEntry(
                        fi.Length,
                        fi.LastWriteTimeUtc.Ticks,
                        canConvert,
                        badgeZh,
                        badgeEn,
                        tooltipZh,
                        tooltipEn,
                        CurrentConverterBuildTicks,
                        activeMode,
                        selectedEngine,
                        isAlreadyDx12);
                }
            }
            catch (IOException)
            {
                // Best-effort in-memory cache update if source archive metadata is transiently unavailable.
            }
        }
        catch (Exception ex)
        {
            item.CanAutoConvert = false;
            item.AutoConvertBadge = Loc.Pick("预检读取失败", "Preflight Failed");
            item.AutoConvertTooltip = ex.Message;
        }
    }

    public async Task AutoConvertAndImportAsync(PendingModItemVm item)
    {
        if (item.IsConverting || string.IsNullOrWhiteSpace(item.Entry.ArchivePath)) return;
        var gameDir = _state.Settings.GameDirectory;
        if (string.IsNullOrWhiteSpace(gameDir))
        {
            _state.Notify(
                Loc.Pick("未配置游戏目录", "Game Folder Not Set"),
                Loc.Pick("请先在「已安装 Mod」或「设置」中选择游戏目录。", "Select the game folder first."),
                isError: true);
            return;
        }

        item.IsConverting = true;
        try
        {
            var activeMode = _state.Settings.ResolvedConverterEngineMode;
            var converter = new Dx11AutoConverterService();
            var conv = await Task.Run(() =>
            {
                var targetEngine = activeMode switch
                {
                    AppSettings.EngineModeV4 => ConverterEngineVersion.V4,
                    AppSettings.EngineModeV3 => ConverterEngineVersion.V3,
                    _ => item.CanAutoConvert
                        ? item.ResolvedEngine
                        : converter.AnalyzePreflightWithMode(item.Entry.ArchivePath, activeMode).SelectedEngine
                };

                AutoConvertResult TryConvertWithEngine(ConverterEngineVersion eng)
                {
                    var outZip = Path.Combine(
                        item.Entry.FolderPath,
                        Dx11AutoConverterService.BuildOutputZipFileName(item.Name, eng));
                    var baseOpts = new AutoConvertOptions(
                        ModName: item.Name,
                        SourceUrl: item.Entry.ProfileUrl,
                        PreviewImagePath: item.Entry.PreviewImagePath,
                        Notes: item.Entry.Notes,
                        EngineVersion: eng,
                        TextureCompression: _state.Settings.ResolvedTextureCompressionMode);
                    var direct = converter.ConvertToDx12Zip(item.Entry.ArchivePath, outZip, baseOpts);
                    if (!direct.Success
                        && ZzzCharacterRegistry.Resolve(item.Entry.Character) is { } confirmedChar)
                    {
                        var retry = converter.ConvertToDx12Zip(
                            item.Entry.ArchivePath,
                            outZip,
                            baseOpts with { CharacterOverride = confirmedChar.Id });
                        if (retry.Success) return retry;
                    }
                    return direct;
                }

                var primary = TryConvertWithEngine(targetEngine);
                if (!primary.Success
                    && activeMode == AppSettings.EngineModeAuto
                    && targetEngine == ConverterEngineVersion.V3)
                {
                    var escalated = TryConvertWithEngine(ConverterEngineVersion.V4);
                    if (escalated.Success) return escalated;
                }
                return primary;
            });

            if (!conv.Success || string.IsNullOrWhiteSpace(conv.OutputDx12ZipPath))
            {
                _state.Notify(Loc.Pick("自动转换未完成", "Auto-Convert Stopped"), conv.Message, isError: true);
                return;
            }

            var installRes = await _state.Elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "install",
                GameDirectory = gameDir,
                Target = conv.OutputDx12ZipPath,
                EnableAfterInstall = true,
                OverwriteExisting = true,
                AutoDisableConflictingMods = _state.Settings.AutoDisableConflictingMods,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath,
                SourceUrl = item.Entry.ProfileUrl,
                PreviewImagePath = item.Entry.PreviewImagePath,
                Notes = item.Entry.Notes
            });

            if (installRes.Success)
            {
                if (item.Entry.HasMetadata)
                {
                    await _state.Staging.UpdateStatusAsync(
                        PendingDirectory,
                        item.Id,
                        PendingModStatus.Installed,
                        outputDx12ZipPath: conv.OutputDx12ZipPath,
                        installedModId: installRes.InstalledModId);
                }

                _state.RaiseInstalledModsChanged();
                _state.RaisePendingModsChanged();
                await RefreshAsync();

                if (conv.Warnings is { Count: > 0 })
                {
                    var warnBody = string.Join("\n• ", conv.Warnings);
                    _state.Notify(
                        Loc.Pick("已转换并导入（含兼容性提示）", "Converted & Installed (With Warnings)"),
                        $"{conv.Message}\n• {warnBody}");
                }
                else
                {
                    _state.Notify(
                        Loc.Pick("免 AI 自动转换并导入成功", "Auto-Converted & Installed"),
                        $"{conv.Message} {installRes.Message}");
                }
            }
            else
            {
                _state.Notify(Loc.Pick("转换成功但导入失败", "Converted, Install Failed"), installRes.Message, isError: true);
            }
        }
        catch (Exception ex)
        {
            _state.Notify(Loc.Pick("自动转换失败", "Auto-Convert Failed"), ex.Message, isError: true);
        }
        finally
        {
            item.IsConverting = false;
        }
    }

    public async Task DirectInstallDx12FromQueueAsync(PendingModItemVm item)
    {
        if (item.IsConverting || string.IsNullOrWhiteSpace(item.Entry.ArchivePath)) return;
        var gameDir = _state.Settings.GameDirectory;
        if (string.IsNullOrWhiteSpace(gameDir))
        {
            _state.Notify(Loc.Pick("未配置游戏目录", "Game Folder Not Set"), Loc.Pick("请先在设置中指定《绝区零》游戏目录。", "Set your ZZZ game directory in Settings first."), isError: true);
            return;
        }

        item.IsConverting = true;
        try
        {
            var installRes = await _state.Elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "install",
                GameDirectory = gameDir,
                Target = item.Entry.ArchivePath,
                EnableAfterInstall = true,
                OverwriteExisting = true,
                AutoDisableConflictingMods = _state.Settings.AutoDisableConflictingMods,
                CharacterCatalogPath = _state.Settings.CharacterCatalogPath,
                SourceUrl = item.Entry.ProfileUrl,
                PreviewImagePath = item.Entry.PreviewImagePath,
                Notes = item.Entry.Notes
            });

            if (installRes.Success)
            {
                if (item.Entry.HasMetadata)
                {
                    await _state.Staging.UpdateStatusAsync(
                        PendingDirectory,
                        item.Id,
                        PendingModStatus.Installed,
                        outputDx12ZipPath: item.Entry.ArchivePath,
                        installedModId: installRes.InstalledModId);
                }

                _state.RaiseInstalledModsChanged();
                _state.RaisePendingModsChanged();
                await RefreshAsync();
                _state.Notify(Loc.Pick("直接导入 DX12 Mod 成功", "DX12 Mod Installed"), installRes.Message);
            }
            else
            {
                _state.Notify(Loc.Pick("直接导入失败", "Direct Install Failed"), installRes.Message, isError: true);
            }
        }
        catch (Exception ex)
        {
            _state.Notify(Loc.Pick("直接导入失败", "Direct Install Failed"), ex.Message, isError: true);
        }
        finally
        {
            item.IsConverting = false;
        }
    }

    [RelayCommand]
    private async Task ImportLocalDx11PackageAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = Loc.Pick("选择本地 DX11 Mod 压缩包（导入至待转换队列）", "Select Local DX11 Mod Package (Import to Pending Queue)"),
            Filter = Loc.Pick("Mod 压缩包 (*.zip;*.7z;*.rar)|*.zip;*.7z;*.rar", "Mod Archives (*.zip;*.7z;*.rar)|*.zip;*.7z;*.rar"),
            Multiselect = true
        };

        if (dialog.ShowDialog() != true || dialog.FileNames.Length == 0)
        {
            return;
        }

        await ImportLocalPackagesWithDialogAsync(dialog.FileNames);
    }

    [RelayCommand]
    private async Task ImportLocalDx11FolderAsync()
    {
        var dialog = new OpenFolderDialog
        {
            Title = Loc.Pick(
                "选择 DX11 Mod 文件夹（支持单个 Mod 或 ZZMI\\Mods 总文件夹）",
                "Select DX11 Mod Folder (single mod or a ZZMI\\Mods collection folder)"),
            Multiselect = true
        };

        var zzmiMods = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "XXMI Launcher", "ZZMI", "Mods");
        if (Directory.Exists(zzmiMods))
        {
            dialog.InitialDirectory = zzmiMods;
        }

        if (dialog.ShowDialog() != true || dialog.FolderNames.Length == 0)
        {
            return;
        }

        await ImportLocalPackagesWithDialogAsync(dialog.FolderNames);
    }

    public async Task ImportLocalPackagesWithDialogAsync(IEnumerable<string> archivePaths)
    {
        var rawSources = archivePaths.Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
        if (rawSources.Count == 0) return;

        IsViewingArchived = false;
        var pendingDir = _state.Settings.ResolvedPendingModsDirectory;
        var activeMode = _state.Settings.ResolvedConverterEngineMode;
        var converter = new Dx11AutoConverterService();
        var importedCount = 0;
        var skippedCount = 0;
        var failedCount = 0;
        PendingModEntry? lastImported = null;

        var files = new List<string>();
        var batchFolders = new List<string>();

        foreach (var source in rawSources)
        {
            if (!Directory.Exists(source))
            {
                files.Add(source);
                continue;
            }

            List<string> discovered;
            try
            {
                IsLoading = true;
                discovered = await Task.Run(() => StagingQueueService.DiscoverDx11ModFolders(source));
            }
            catch (Exception ex)
            {
                IsLoading = false;
                _state.Notify(
                    Loc.Pick("扫描文件夹失败", "Failed to Scan Folder"),
                    $"{Path.GetFileName(source)}：{ex.Message}",
                    isError: true);
                continue;
            }
            finally
            {
                IsLoading = false;
            }

            if (discovered.Count == 0)
            {
                _state.Notify(
                    Loc.Pick("未发现 DX11 Mod", "No DX11 Mods Found"),
                    Loc.Pick(
                        $"在「{source}」下未找到包含 .ini 的 Mod 文件夹。",
                        $"No mod folders containing .ini files were found under \"{source}\"."),
                    isError: true);
                continue;
            }

            if (discovered.Count == 1)
            {
                files.Add(discovered[0]);
                continue;
            }

            var previewNames = string.Join("\n", discovered.Take(6).Select(p => "  • " + Path.GetFileName(p)));
            if (discovered.Count > 6)
            {
                previewNames += $"\n  … (+{discovered.Count - 6})";
            }

            var confirm = MessageBox.Show(
                Application.Current?.MainWindow,
                Loc.Pick(
                    $"在「{Path.GetFileName(source)}」下共识别到 {discovered.Count} 个独立的 DX11 Mod 文件夹：\n\n{previewNames}\n\n" +
                    "是否按「原位引用」模式批量加入待转换队列？\n（不会打包压缩成单个大文件，也不会移动或修改原文件夹）",
                    $"Found {discovered.Count} separate DX11 mod folder(s) under \"{Path.GetFileName(source)}\":\n\n{previewNames}\n\n" +
                    "Batch-link them into the pending queue in place?\n(No giant zip will be created and original folders will not be modified.)"),
                Loc.Pick("批量导入 DX11 Mod 文件夹", "Batch Import DX11 Mod Folders"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm == MessageBoxResult.Yes)
            {
                batchFolders.AddRange(discovered);
            }
        }

        if (batchFolders.Count > 0)
        {
            var existingLinked = _state.Staging.ScanPendingMods(pendingDir)
                .Where(e => !string.IsNullOrWhiteSpace(e.ArchivePath) && Directory.Exists(e.ArchivePath))
                .Select(e => Path.GetFullPath(e.ArchivePath!).TrimEnd('\\', '/'))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            IsLoading = true;
            try
            {
                foreach (var modDir in batchFolders)
                {
                    var normalizedDir = Path.GetFullPath(modDir).TrimEnd('\\', '/');
                    if (existingLinked.Contains(normalizedDir))
                    {
                        skippedCount++;
                        continue;
                    }

                    try
                    {
                        var inspection = await Task.Run(() => converter.InspectPackageForStaging(normalizedDir, activeMode));
                        var req = new LocalPendingImportRequest(
                            SourceArchivePath: inspection.SourcePath,
                            Name: inspection.SuggestedName,
                            Character: inspection.SuggestedCharacterNameEn ?? "General",
                            Submitter: inspection.SuggestedAuthor,
                            ProfileUrl: inspection.SuggestedSourceUrl,
                            Notes: inspection.SuggestedNotes,
                            PreviewImageBytes: inspection.EmbeddedPreviewBytes,
                            PreviewImageExtension: inspection.EmbeddedPreviewExtension,
                            LinkFolderInPlace: true);
                        lastImported = await _state.Staging.ImportLocalPackageAsync(pendingDir, req);
                        existingLinked.Add(normalizedDir);
                        importedCount++;
                    }
                    catch
                    {
                        failedCount++;
                    }
                }
            }
            finally
            {
                IsLoading = false;
            }
        }

        foreach (var file in files)
        {
            LocalPackageStagingInspection inspection;
            try
            {
                IsLoading = true;
                inspection = await Task.Run(() => converter.InspectPackageForStaging(file, activeMode));
            }
            catch (Exception ex)
            {
                IsLoading = false;
                _state.Notify(
                    Loc.Pick("读取压缩包失败", "Failed to Read Package"),
                    $"{Path.GetFileName(file)}：{ex.Message}",
                    isError: true);
                continue;
            }
            finally
            {
                IsLoading = false;
            }

            var confirmDialog = new ImportPendingModDialog(inspection, pendingDir)
            {
                Owner = Application.Current?.MainWindow
            };

            if (confirmDialog.ShowDialog() != true)
            {
                continue;
            }

            if (confirmDialog.DirectInstallDx12Requested)
            {
                var gameDir = _state.Settings.GameDirectory;
                if (string.IsNullOrWhiteSpace(gameDir))
                {
                    _state.Notify(
                        Loc.Pick("未配置游戏目录", "Game Folder Not Set"),
                        Loc.Pick("请先在设置中指定《绝区零》游戏目录。", "Set your ZZZ game directory in Settings first."),
                        isError: true);
                    continue;
                }

                var req = confirmDialog.BuildImportRequest();
                string? tempPreviewFile = null;
                try
                {
                    var previewPath = req.PreviewImagePath;
                    if (string.IsNullOrWhiteSpace(previewPath) && req.PreviewImageBytes is { Length: > 0 })
                    {
                        var ext = string.IsNullOrWhiteSpace(req.PreviewImageExtension) ? ".png" : req.PreviewImageExtension;
                        tempPreviewFile = Path.Combine(Path.GetTempPath(), $"pbmm-direct-preview-{Guid.NewGuid():N}{ext}");
                        await File.WriteAllBytesAsync(tempPreviewFile, req.PreviewImageBytes);
                        previewPath = tempPreviewFile;
                    }

                    IsLoading = true;
                    var installRes = await _state.Elevation.ExecuteAsync(new WorkerRequest
                    {
                        Action = "install",
                        GameDirectory = gameDir,
                        Target = req.SourceArchivePath,
                        EnableAfterInstall = false,
                        OverwriteExisting = false,
                        AutoDisableConflictingMods = _state.Settings.AutoDisableConflictingMods,
                        CharacterCatalogPath = _state.Settings.CharacterCatalogPath,
                        SourceUrl = req.ProfileUrl,
                        PreviewImagePath = previewPath,
                        Notes = req.Notes
                    });

                    if (installRes.Success)
                    {
                        _state.RaiseInstalledModsChanged();
                        _state.Notify(Loc.Pick("直接导入 DX12 Mod 成功", "DX12 Mod Installed"), installRes.Message);
                    }
                    else
                    {
                        _state.Notify(Loc.Pick("直接导入失败", "Direct Install Failed"), installRes.Message, isError: true);
                    }
                }
                catch (Exception ex)
                {
                    _state.Notify(Loc.Pick("直接导入失败", "Direct Install Failed"), ex.Message, isError: true);
                }
                finally
                {
                    IsLoading = false;
                    if (!string.IsNullOrWhiteSpace(tempPreviewFile) && File.Exists(tempPreviewFile))
                    {
                        try { File.Delete(tempPreviewFile); } catch { }
                    }
                }
                continue;
            }

            try
            {
                var req = confirmDialog.BuildImportRequest();
                lastImported = await _state.Staging.ImportLocalPackageAsync(pendingDir, req);
                importedCount++;
            }
            catch (Exception ex)
            {
                _state.Notify(
                    Loc.Pick("导入待转换队列失败", "Failed to Stage Package"),
                    ex.Message,
                    isError: true);
            }
        }

        if (importedCount > 0 || skippedCount > 0 || failedCount > 0)
        {
            if (importedCount > 0)
            {
                _state.RaisePendingModsChanged();
                await RefreshCoreAsync(forceReprobe: true, notifySummary: false);
            }
            var charLabel = lastImported is not null
                ? ZzzCharacterRegistry.FormatCharacterName(lastImported.Character, Loc.IsEnglish)
                : string.Empty;
            var summaryZh = importedCount == 1 && skippedCount == 0 && failedCount == 0 && lastImported is not null
                ? $"「{lastImported.Name}」（{charLabel}）已加入待转换队列。"
                : $"已导入 {importedCount} 个"
                  + (skippedCount > 0 ? $"，跳过已存在 {skippedCount} 个" : string.Empty)
                  + (failedCount > 0 ? $"，失败 {failedCount} 个" : string.Empty)
                  + "。";
            var summaryEn = importedCount == 1 && skippedCount == 0 && failedCount == 0 && lastImported is not null
                ? $"\"{lastImported.Name}\" ({charLabel}) has been added to the pending queue."
                : $"Imported {importedCount}"
                  + (skippedCount > 0 ? $", skipped {skippedCount} existing" : string.Empty)
                  + (failedCount > 0 ? $", failed {failedCount}" : string.Empty)
                  + ".";
            _state.Notify(
                importedCount > 0
                    ? Loc.Pick("已导入待转换队列", "Added to Pending Queue")
                    : Loc.Pick("导入结果", "Import Summary"),
                Loc.Pick(summaryZh, summaryEn),
                isError: importedCount == 0 && failedCount > 0);
        }
    }

    [RelayCommand]
    private void OpenPendingDirectory()
    {
        var dir = _state.Settings.ResolvedPendingModsDirectory;
        Directory.CreateDirectory(dir);
        AppState.OpenInExplorer(dir);
    }

    [RelayCommand]
    private void ClearFinishedDownloads()
    {
        _state.Downloads.ClearFinished();
        OnPropertyChanged(nameof(HasDownloads));
    }

    [RelayCommand]
    private async Task ClearArchivedItemsAsync()
    {
        var archived = _allEntries.Where(e => e.Status == PendingModStatus.Installed).ToList();
        if (archived.Count == 0) return;

        var confirm = MessageBox.Show(
            Loc.Pick(
                $"确定要删除全部 {archived.Count} 个「已导入归档」的原版待转换目录吗？\n\n（不会影响已安装到游戏目录内的 DX12 Mod。）",
                $"Delete all {archived.Count} archived source packages in PendingMods?\n\n(Installed DX12 mods in your game folder are NOT affected.)"),
            Loc.Pick("清空已导入归档", "Clear Imported Archive"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        var removed = 0;
        foreach (var entry in archived)
        {
            try
            {
                _state.Staging.DeleteEntry(PendingDirectory, entry);
                removed++;
            }
            catch
            {
                // Continue deleting remaining entries.
            }
        }

        _state.RaisePendingModsChanged();
        await RefreshAsync();
        _state.Notify(
            Loc.Pick("已清空归档", "Archive Cleared"),
            Loc.Pick($"已清理 {removed} 个已导入的原版下载目录。", $"Removed {removed} archived source package(s)."));
    }

    public void CopyAiPrompt(PendingModItemVm item)
    {
        var prompt = StagingQueueService.BuildAiPortingPrompt(item.Entry);
        if (AppState.TryCopyToClipboard(prompt, out var err))
        {
            _state.Notify(
                Loc.Pick("已复制 AI 移植指令", "AI Port Prompt Copied"),
                Loc.Pick($"可直接粘贴给 AI 转换「{item.Name}」。", $"Paste directly to your AI agent to port \"{item.Name}\"."));
        }
        else
        {
            _state.Notify(
                Loc.Pick("剪贴板被其他程序占用", "Clipboard Busy"),
                Loc.Pick($"复制失败（请稍后再试）：{err}", $"Failed to copy to clipboard: {err}"),
                isError: true);
        }
    }

    public void ExtractZip(PendingModItemVm item)
    {
        try
        {
            var dir = _state.Staging.ExtractZipInPlace(item.Entry);
            _state.Notify(Loc.Pick("解压完成", "Extracted"), Loc.Pick($"已解压到：{dir}", $"Extracted to: {dir}"));
            AppState.OpenInExplorer(dir);
        }
        catch (Exception ex)
        {
            _state.Notify(Loc.Pick("解压失败", "Extract Failed"), ex.Message, isError: true);
        }
    }

    public async Task ImportConvertedZipAsync(PendingModItemVm item)
    {
        var gameDir = _state.Settings.GameDirectory;
        if (string.IsNullOrWhiteSpace(gameDir))
        {
            _state.Notify(
                Loc.Pick("未配置游戏目录", "Game Folder Not Set"),
                Loc.Pick("请先在「已安装 Mod」或「设置」中选择游戏目录。", "Select the game folder in Installed Mods or Settings first."),
                isError: true);
            return;
        }

        string? zipPath = !item.IsInstalled ? item.Entry.OutputDx12ZipPath : null;
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
        {
            var dialog = new OpenFileDialog
            {
                Title = Loc.Pick($"选择「{item.Name}」转换后的 DX12 ZIP 安装包", $"Select ported DX12 ZIP for \"{item.Name}\""),
                Filter = Loc.Pick("DX12 Mod 安装包 (*.zip)|*.zip", "DX12 Mod Package (*.zip)|*.zip"),
                InitialDirectory = Directory.Exists(item.Entry.FolderPath) ? item.Entry.FolderPath : PendingDirectory
            };
            if (dialog.ShowDialog() != true) return;
            zipPath = dialog.FileName;
        }

        var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
        {
            Action = "install",
            GameDirectory = gameDir,
            Target = zipPath,
            AutoDisableConflictingMods = _state.Settings.AutoDisableConflictingMods,
            CharacterCatalogPath = _state.Settings.CharacterCatalogPath,
            SourceUrl = item.Entry.ProfileUrl,
            PreviewImagePath = item.Entry.PreviewImagePath,
            Notes = item.Entry.Notes
        });

        if (res.Success)
        {
            var extraHint = string.Empty;
            if (_state.Settings.DeletePendingAfterImport)
            {
                try
                {
                    _state.Staging.DeleteEntry(PendingDirectory, item.Entry);
                    extraHint = Loc.Pick(" 已按设置自动删除待转换原包。", " Source package auto-deleted per settings.");
                }
                catch
                {
                    if (item.Entry.HasMetadata)
                    {
                        await _state.Staging.UpdateStatusAsync(
                            PendingDirectory,
                            item.Id,
                            PendingModStatus.Installed,
                            outputDx12ZipPath: zipPath,
                            installedModId: res.InstalledModId);
                    }
                }
            }
            else if (item.Entry.HasMetadata)
            {
                await _state.Staging.UpdateStatusAsync(
                    PendingDirectory,
                    item.Id,
                    PendingModStatus.Installed,
                    outputDx12ZipPath: zipPath,
                    installedModId: res.InstalledModId);
                extraHint = Loc.Pick(" 已自动移至「已导入归档」。", " Moved to Imported Archive.");
            }

            _state.RaiseInstalledModsChanged();
            _state.RaisePendingModsChanged();
            await RefreshAsync();
            _state.Notify(Loc.Pick("导入成功", "Import Complete"), res.Message + extraHint);
            return;
        }

        _state.Notify(Loc.Pick("导入失败", "Import Failed"), res.Message, isError: true);
    }

    public async Task MarkStatusAsync(PendingModItemVm item, string status)
    {
        try
        {
            await _state.Staging.UpdateStatusAsync(PendingDirectory, item.Id, status);
            _state.RaisePendingModsChanged();
            await RefreshAsync();
            _state.Notify(
                Loc.Pick("状态已更新", "Status Updated"),
                Loc.Pick($"「{item.Name}」已标记为 {status}。", $"\"{item.Name}\" marked as {status}."));
        }
        catch (Exception ex)
        {
            _state.Notify(Loc.Pick("更新失败", "Update Failed"), ex.Message, isError: true);
        }
    }

    public void DeleteItem(PendingModItemVm item)
    {
        var confirm = MessageBox.Show(
            Loc.Pick(
                $"确定要删除「{item.Name}」在 PendingMods 中的本地原包吗？\n\n（不会影响已安装到游戏内的 DX12 Mod。）",
                $"Delete local source package \"{item.Name}\" from PendingMods?\n\n(Installed DX12 mods in your game folder are NOT affected.)"),
            Loc.Pick("确认删除", "Confirm Delete"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            _state.Staging.DeleteEntry(PendingDirectory, item.Entry);
            _state.RaisePendingModsChanged();
            _ = RefreshAsync();
            _state.Notify(
                Loc.Pick("已删除", "Deleted"),
                Loc.Pick($"已从 PendingMods 移除「{item.Name}」。", $"Removed \"{item.Name}\" from PendingMods."));
        }
        catch (Exception ex)
        {
            _state.Notify(Loc.Pick("删除失败", "Delete Failed"), ex.Message, isError: true);
        }
    }
}
