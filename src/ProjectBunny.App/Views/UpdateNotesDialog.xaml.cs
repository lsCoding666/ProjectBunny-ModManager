using System.Windows;
using ProjectBunny.App.Localization;
using ProjectBunny.App.Services;
using ProjectBunny.Core.Services;
using Wpf.Ui.Controls;

namespace ProjectBunny.App.Views;

public partial class UpdateNotesDialog : FluentWindow
{
    private readonly string _releaseUrl;

    public bool RequestAutoUpdate { get; private set; }
    public string WindowTitleText { get; }

    public UpdateNotesDialog(AppUpdateCheckResult update)
    {
        var ver = string.IsNullOrWhiteSpace(update.LatestVersion) ? string.Empty : $"v{update.LatestVersion}";
        WindowTitleText = Loc.Pick($"更新内容 · {ver}", $"Release Notes · {ver}");
        _releaseUrl = string.IsNullOrWhiteSpace(update.ReleaseUrl)
            ? AppUpdateService.DefaultReleasesPageUrl
            : update.ReleaseUrl;

        DataContext = this;
        InitializeComponent();

        HeaderTextBlock.Text = string.IsNullOrWhiteSpace(update.ReleaseTitle)
            ? Loc.Pick($"Project Bunny DX12 Mod 管理器 {ver}", $"Project Bunny DX12 Mod Manager {ver}")
            : update.ReleaseTitle;

        var datePart = update.PublishedAt.HasValue
            ? update.PublishedAt.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
            : Loc.Pick("最新发布", "Latest Release");
        SubHeaderTextBlock.Text = Loc.Pick(
            $"当前版本：v{update.CurrentVersion}  ·  最新版本：{ver}  ·  发布时间：{datePart}",
            $"Current: v{update.CurrentVersion}  ·  Latest: {ver}  ·  Published: {datePart}");

        var notes = !string.IsNullOrWhiteSpace(update.ReleaseNotesFull)
            ? update.ReleaseNotesFull
            : update.ReleaseNotesPreview;

        var markdown = string.IsNullOrWhiteSpace(notes)
            ? Loc.Pick(
                "> 当前受 GitHub API 匿名限流限制，未能直接拉取完整更新说明文本。\n\n你可以点击左下角 **「在浏览器中打开 GitHub」** 查看完整更新日志，或直接点击右侧 **「一键自动更新」** 升级至最新版本。",
                "> Release notes text could not be fetched directly due to GitHub API rate limiting.\n\nClick **Open on GitHub** below to view the full changelog in your browser, or click **Update Now** to upgrade automatically.")
            : notes;

        NotesViewer.Document = MarkdownFlowDocumentBuilder.Build(markdown, AppState.OpenUrl, this);

        OpenBrowserButton.Content = Loc.Pick("在浏览器中打开 GitHub", "Open on GitHub");
        AutoUpdateButton.Content = Loc.Pick("一键自动更新", "Update Now");
        AutoUpdateButton.Visibility = !string.IsNullOrWhiteSpace(update.DownloadUrl)
            ? Visibility.Visible
            : Visibility.Collapsed;
        CloseButton.Content = Loc.Pick("关闭", "Close");
    }

    private void OnOpenBrowserClick(object sender, RoutedEventArgs e)
    {
        AppState.OpenUrl(_releaseUrl);
    }

    private void OnAutoUpdateClick(object sender, RoutedEventArgs e)
    {
        RequestAutoUpdate = true;
        DialogResult = true;
        Close();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
