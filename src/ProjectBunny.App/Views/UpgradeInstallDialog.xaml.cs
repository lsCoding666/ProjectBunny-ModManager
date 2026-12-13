using System.Windows;
using ProjectBunny.App.Localization;
using ProjectBunny.Core.Services;
using Wpf.Ui.Controls;

namespace ProjectBunny.App.Views;

public enum UpgradeInstallChoice
{
    Ignore,
    OverwriteOldAndRestart,
    UseCurrentAndMigratePath
}

public partial class UpgradeInstallDialog : FluentWindow
{
    public UpgradeInstallDialog(DiscoveredInstallation oldInstall, string currentDir, string currentVersion)
    {
        InitializeComponent();

        var oldVerText = string.IsNullOrWhiteSpace(oldInstall.DetectedVersion)
            ? Loc.Pick("旧版", "Older")
            : $"v{oldInstall.DetectedVersion}";

        var title = Loc.Pick("检测到旧版 Project Bunny 管理器", "Previous Project Bunny Installation Found");
        Title = title;
        DialogTitleBar.Title = title;

        IntroText.Text = Loc.Pick(
            $"检测到你的电脑上已有旧版管理器（{oldVerText}），当前正在从新目录运行 v{currentVersion}。",
            $"An older installation ({oldVerText}) was found on this PC while running v{currentVersion} from a new folder.");

        OldDirLabel.Text = Loc.Pick(
            $"旧版目录（来源：{oldInstall.Source} · {oldVerText}）",
            $"Previous folder (via {oldInstall.Source} · {oldVerText})");
        OldDirText.Text = oldInstall.InstallDirectory;

        NewDirLabel.Text = Loc.Pick(
            $"当前新版目录（v{currentVersion}）",
            $"Current new folder (v{currentVersion})");
        NewDirText.Text = currentDir;

        DetailHintText.Text = Loc.Pick(
            "• 覆盖升级旧目录（推荐）：自动把新版文件覆盖到旧目录并从旧目录重启，桌面快捷方式、任务栏固定与 PATH 全部无缝保留。\n• 改用当前目录：把当前新目录设为正式路径，并自动把用户 PATH 里的旧目录替换为新目录。\n（所有配置与角色指纹库位于 AppData，不会丢失。）",
            "• Overwrite & Restart (Recommended): Copies new files into the previous folder and relaunches it, keeping existing shortcuts and PATH.\n• Use Current Folder: Switches runtime registration and migrates user PATH to this folder.\n(Your settings and character profiles in AppData are always preserved.)");

        IgnoreBtn.Content = Loc.Pick("暂不处理", "Ignore for Now");
        UseCurrentBtn.Content = Loc.Pick("改用当前目录并迁移 PATH", "Use Current & Migrate PATH");
        OverwriteOldBtn.Content = Loc.Pick("覆盖升级旧目录并重启（推荐）", "Overwrite Previous & Restart (Recommended)");
    }

    public UpgradeInstallChoice Choice { get; private set; } = UpgradeInstallChoice.Ignore;

    private void OverwriteOld_Click(object sender, RoutedEventArgs e)
    {
        Choice = UpgradeInstallChoice.OverwriteOldAndRestart;
        DialogResult = true;
        Close();
    }

    private void UseCurrent_Click(object sender, RoutedEventArgs e)
    {
        Choice = UpgradeInstallChoice.UseCurrentAndMigratePath;
        DialogResult = true;
        Close();
    }

    private void Ignore_Click(object sender, RoutedEventArgs e)
    {
        Choice = UpgradeInstallChoice.Ignore;
        DialogResult = false;
        Close();
    }
}
