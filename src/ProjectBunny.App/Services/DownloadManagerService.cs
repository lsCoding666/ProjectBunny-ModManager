using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProjectBunny.App.Localization;
using ProjectBunny.Core.GameBanana;

namespace ProjectBunny.App.Services;

public sealed partial class DownloadTaskItem : ObservableObject
{
    private readonly CancellationTokenSource _cts = new();

    public DownloadTaskItem(long modId, string modName, string fileName, long fileSize)
    {
        ModId = modId;
        ModName = modName;
        FileName = fileName;
        FileSize = fileSize;
        StageMessage = Loc.Pick("排队中…", "Queued…");
        IsRunning = true;
    }

    public long ModId { get; }
    public string ModName { get; }
    public string FileName { get; }
    public long FileSize { get; }
    public CancellationToken Token => _cts.Token;

    [ObservableProperty] private double _percentage;
    [ObservableProperty] private string _speedText = string.Empty;
    [ObservableProperty] private string _progressDetail = string.Empty;
    [ObservableProperty] private string _stageMessage = string.Empty;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isCompleted;
    [ObservableProperty] private bool _isFailed;
    [ObservableProperty] private string? _savedPath;

    [RelayCommand]
    private void Cancel()
    {
        if (IsRunning && !_cts.IsCancellationRequested)
        {
            StageMessage = Loc.Pick("正在取消…", "Cancelling…");
            _cts.Cancel();
        }
    }

    public void UpdateProgress(DownloadProgressInfo info)
    {
        Percentage = info.Percentage;
        StageMessage = info.StageMessage;
        var total = info.TotalBytes.HasValue ? GbModFile.FormatBytes(info.TotalBytes.Value) : GbModFile.FormatBytes(FileSize);
        ProgressDetail = $"{GbModFile.FormatBytes(info.BytesReceived)} / {total}";
        SpeedText = info.BytesPerSecond > 0 ? $"{GbModFile.FormatBytes((long)info.BytesPerSecond)}/s" : string.Empty;
    }

    public void MarkCompleted(string savedPath, bool md5Verified)
    {
        IsRunning = false;
        IsCompleted = true;
        IsFailed = false;
        Percentage = 100;
        SpeedText = string.Empty;
        SavedPath = savedPath;
        StageMessage = md5Verified
            ? Loc.Pick("已完成（MD5 校验通过）", "Completed (MD5 verified)")
            : Loc.Pick("已完成", "Completed");
    }

    public void MarkFailed(string error)
    {
        IsRunning = false;
        IsCompleted = false;
        IsFailed = true;
        SpeedText = string.Empty;
        StageMessage = error;
    }
}

public sealed class DownloadManagerService
{
    public ObservableCollection<DownloadTaskItem> Tasks { get; } = [];

    public event Action<long, DownloadedPendingMod>? DownloadCompleted;

    public int ActiveCount => Tasks.Count(t => t.IsRunning);

    public DownloadTaskItem StartDownload(
        AppState state,
        GbModDetail mod,
        GbModFile file)
    {
        var taskItem = new DownloadTaskItem(mod.Id, mod.Name, file.FileName, file.FileSize);
        Application.Current.Dispatcher.Invoke(() => Tasks.Insert(0, taskItem));

        _ = Task.Run(async () =>
        {
            try
            {
                var progress = new Progress<DownloadProgressInfo>(info =>
                {
                    Application.Current.Dispatcher.BeginInvoke(() => taskItem.UpdateProgress(info));
                });

                var result = await state.ApiClient.DownloadModFileAsync(
                    mod,
                    file,
                    state.Settings.ResolvedPendingModsDirectory,
                    progress,
                    taskItem.Token);

                await Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    taskItem.MarkCompleted(result.ArchivePath, result.Md5Verified);
                    state.Notify(
                        Loc.Pick("下载完成", "Download Complete"),
                        Loc.Pick($"{mod.Name} 已保存到 PendingMods 目录。", $"{mod.Name} saved to PendingMods."),
                        isError: false);
                    DownloadCompleted?.Invoke(mod.Id, result);
                });
            }
            catch (OperationCanceledException)
            {
                await Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    taskItem.MarkFailed(Loc.Pick("已取消下载", "Cancelled"));
                    state.Notify(Loc.Pick("下载已取消", "Download Cancelled"), $"{mod.Name} ({file.FileName})", isError: false);
                });
            }
            catch (Exception ex)
            {
                await Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    taskItem.MarkFailed(Loc.Pick($"失败：{ex.Message}", $"Failed: {ex.Message}"));
                    state.Notify(Loc.Pick("下载失败", "Download Failed"), $"{mod.Name}: {ex.Message}", isError: true);
                });
            }
        });

        return taskItem;
    }

    public void ClearFinished()
    {
        for (var i = Tasks.Count - 1; i >= 0; i--)
        {
            if (!Tasks[i].IsRunning)
            {
                Tasks.RemoveAt(i);
            }
        }
    }
}
