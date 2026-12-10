using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using ProjectBunny.App.Services;
using ProjectBunny.Core.Services;

namespace ProjectBunny.App.ViewModels;

public sealed partial class PendingModItemVm : ObservableObject
{
    private readonly StagingQueueViewModel _parent;

    public PendingModItemVm(StagingQueueViewModel parent, PendingModEntry entry, BitmapImage? preview)
    {
        _parent = parent;
        Entry = entry;
        PreviewImage = preview;
    }

    public PendingModEntry Entry { get; }
    public BitmapImage? PreviewImage { get; }
    public string Id => Entry.Id;
    public string Name => Entry.Name;
    public string Character => Entry.Character;
    public string Status => Entry.Status;
    public string StatusLabel => Entry.StatusLabel;
    public bool IsInstalled => Entry.Status == PendingModStatus.Installed;
    public bool IsActiveQueueItem => !IsInstalled;
    public string FileName => Entry.ArchivePath is not null ? Path.GetFileName(Entry.ArchivePath) : "(无压缩包)";
    public string FormattedSize => Entry.FormattedSize;
    public string DownloadedAtText => Entry.DownloadedAt.ToString("yyyy-MM-dd HH:mm");
    public bool CanExtractZip => !IsInstalled && Entry.ArchivePath is not null && Entry.ArchivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
    public bool HasDetectedOutputZip => !string.IsNullOrWhiteSpace(Entry.OutputDx12ZipPath);
    public string ImportButtonText => IsInstalled
        ? "重新导入 ZIP…"
        : (HasDetectedOutputZip ? "一键导入 DX12 ZIP" : "选择已转换 ZIP 导入…");

    [RelayCommand]
    private void CopyAiPrompt() => _parent.CopyAiPrompt(this);

    [RelayCommand]
    private void OpenFolder() => AppState.OpenInExplorer(Entry.ArchivePath ?? Entry.FolderPath, selectFile: Entry.ArchivePath is not null);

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
    private readonly AppState _state;
    private IReadOnlyList<PendingModEntry> _allEntries = [];

    public StagingQueueViewModel(AppState state)
    {
        _state = state;
        _state.Downloads.DownloadCompleted += (_, _) => _ = RefreshAsync();
        _state.SettingsChanged += () => _ = RefreshAsync();
    }

    public ObservableCollection<DownloadTaskItem> DownloadTasks => _state.Downloads.Tasks;
    public ObservableCollection<PendingModItemVm> Items { get; } = [];

    [ObservableProperty] private string _pendingDirectory = string.Empty;
    [ObservableProperty] private bool _isViewingArchived;
    [ObservableProperty] private int _pendingCount;
    [ObservableProperty] private int _archivedCount;
    [ObservableProperty] private bool _isLoading;

    public bool IsViewingPending => !IsViewingArchived;
    public string PendingTabLabel => $"待转换队列 ({PendingCount})";
    public string ArchivedTabLabel => $"已导入归档 ({ArchivedCount})";
    public bool ShowEmptyState => !IsLoading && Items.Count == 0;
    public bool HasDownloads => DownloadTasks.Count > 0;
    public bool CanClearArchive => IsViewingArchived && ArchivedCount > 0;

    public string EmptyHintText => IsViewingArchived
        ? "暂无已导入归档记录。转换并导入游戏的皮肤会自动移到这里（或在设置中开启导入后自动删除原包）。"
        : "待转换队列已清空！可前往「GameBanana 浏览」下载需要转换的 Mod。";

    partial void OnIsViewingArchivedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsViewingPending));
        OnPropertyChanged(nameof(CanClearArchive));
        OnPropertyChanged(nameof(EmptyHintText));
        RebuildVisibleList();
    }

    [RelayCommand]
    private void ShowPendingTab() => IsViewingArchived = false;

    [RelayCommand]
    private void ShowArchivedTab() => IsViewingArchived = true;

    [RelayCommand]
    public async Task RefreshAsync()
    {
        PendingDirectory = _state.Settings.ResolvedPendingModsDirectory;
        IsLoading = true;
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(HasDownloads));

        try
        {
            var scanned = await Task.Run(() => _state.Staging.ScanPendingMods(PendingDirectory));
            _allEntries = scanned;
            PendingCount = scanned.Count(e => e.Status != PendingModStatus.Installed);
            ArchivedCount = scanned.Count(e => e.Status == PendingModStatus.Installed);
            OnPropertyChanged(nameof(PendingTabLabel));
            OnPropertyChanged(nameof(ArchivedTabLabel));
            OnPropertyChanged(nameof(CanClearArchive));
            RebuildVisibleList();
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(HasDownloads));
        }
    }

    private void RebuildVisibleList()
    {
        Items.Clear();
        var filtered = IsViewingArchived
            ? _allEntries.Where(e => e.Status == PendingModStatus.Installed)
            : _allEntries.Where(e => e.Status != PendingModStatus.Installed);

        foreach (var entry in filtered)
        {
            var bmp = _state.ImageCache.LoadLocalImage(entry.PreviewImagePath, 240);
            Items.Add(new PendingModItemVm(this, entry, bmp));
        }

        OnPropertyChanged(nameof(ShowEmptyState));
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
            $"确定要删除全部 {archived.Count} 个「已导入归档」的原版待转换目录吗？\n\n（不会影响已安装到游戏目录内的 DX12 Mod。）",
            "清空已导入归档",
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
        _state.Notify("已清空归档", $"已清理 {removed} 个已导入的原版下载目录。");
    }

    public void CopyAiPrompt(PendingModItemVm item)
    {
        var prompt = StagingQueueService.BuildAiPortingPrompt(item.Entry);
        Clipboard.SetText(prompt);
        _state.Notify("已复制 AI 移植指令", $"可直接粘贴给 AI 转换「{item.Name}」。");
    }

    public void ExtractZip(PendingModItemVm item)
    {
        try
        {
            var dir = _state.Staging.ExtractZipInPlace(item.Entry);
            _state.Notify("解压完成", $"已解压到：{dir}");
            AppState.OpenInExplorer(dir);
        }
        catch (Exception ex)
        {
            _state.Notify("解压失败", ex.Message, isError: true);
        }
    }

    public async Task ImportConvertedZipAsync(PendingModItemVm item)
    {
        var gameDir = _state.Settings.GameDirectory;
        if (string.IsNullOrWhiteSpace(gameDir))
        {
            _state.Notify("未配置游戏目录", "请先在「已安装 Mod」或「设置」中选择游戏目录。", isError: true);
            return;
        }

        string? zipPath = !item.IsInstalled ? item.Entry.OutputDx12ZipPath : null;
        if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
        {
            var dialog = new OpenFileDialog
            {
                Title = $"选择「{item.Name}」转换后的 DX12 ZIP 安装包",
                Filter = "DX12 Mod 安装包 (*.zip)|*.zip",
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
            CharacterCatalogPath = _state.Settings.CharacterCatalogPath,
            SourceUrl = item.Entry.ProfileUrl,
            PreviewImagePath = item.Entry.PreviewImagePath
        });

        if (res.Success)
        {
            var extraHint = string.Empty;
            if (_state.Settings.DeletePendingAfterImport)
            {
                try
                {
                    _state.Staging.DeleteEntry(PendingDirectory, item.Entry);
                    extraHint = " 已按设置自动删除待转换原包。";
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
                extraHint = " 已自动移至「已导入归档」。";
            }

            _state.RaiseInstalledModsChanged();
            _state.RaisePendingModsChanged();
            await RefreshAsync();
            _state.Notify("导入成功", res.Message + extraHint);
            return;
        }

        _state.Notify("导入失败", res.Message, isError: true);
    }

    public async Task MarkStatusAsync(PendingModItemVm item, string status)
    {
        try
        {
            await _state.Staging.UpdateStatusAsync(PendingDirectory, item.Id, status);
            _state.RaisePendingModsChanged();
            await RefreshAsync();
            _state.Notify("状态已更新", $"「{item.Name}」已标记为 {status}。");
        }
        catch (Exception ex)
        {
            _state.Notify("更新失败", ex.Message, isError: true);
        }
    }

    public void DeleteItem(PendingModItemVm item)
    {
        var confirm = MessageBox.Show(
            $"确定要删除「{item.Name}」在 PendingMods 中的本地原包吗？\n\n（不会影响已安装到游戏内的 DX12 Mod。）",
            "确认删除",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            _state.Staging.DeleteEntry(PendingDirectory, item.Entry);
            _state.RaisePendingModsChanged();
            _ = RefreshAsync();
            _state.Notify("已删除", $"已从 PendingMods 移除「{item.Name}」。");
        }
        catch (Exception ex)
        {
            _state.Notify("删除失败", ex.Message, isError: true);
        }
    }
}
