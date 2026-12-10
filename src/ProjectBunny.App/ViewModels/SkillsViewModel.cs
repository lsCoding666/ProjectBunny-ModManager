using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using ProjectBunny.App.Services;
using ProjectBunny.Core.Services;

namespace ProjectBunny.App.ViewModels;

public sealed partial class BundledSkillItemVm : ObservableObject
{
    private readonly SkillsViewModel _parent;

    public BundledSkillItemVm(SkillsViewModel parent, BundledSkillInfo info)
    {
        _parent = parent;
        Info = info;
    }

    public BundledSkillInfo Info { get; }
    public string Name => Info.Name;
    public string Description => string.IsNullOrWhiteSpace(Info.Description) ? "Project Bunny DX12 移植与管理内置技能" : Info.Description;
    public int FileCount => Info.FileCount;
    public string TargetInstallPath => Info.TargetInstallPath;

    public string StatusBadge => !Info.IsInstalled
        ? "未安装"
        : (Info.IsUpToDate ? "已安装 · 最新版" : "已安装 · 可同步更新");

    public string InstallButtonLabel => !Info.IsInstalled
        ? "一键安装到 ~/.agents"
        : (Info.IsUpToDate ? "重新安装覆盖" : "同步更新到 ~/.agents");

    [RelayCommand]
    private Task InstallAsync() => _parent.InstallBundledAsync(Info.Name);
}

public sealed partial class InstalledSkillItemVm : ObservableObject
{
    private readonly SkillsViewModel _parent;

    public InstalledSkillItemVm(SkillsViewModel parent, InstalledSkillInfo info)
    {
        _parent = parent;
        Info = info;
    }

    public InstalledSkillInfo Info { get; }
    public string Name => Info.Name;
    public string Description => string.IsNullOrWhiteSpace(Info.Description) ? "（无说明）" : Info.Description;
    public string InstallPath => Info.InstallPath;
    public string MetaSummary => $"{Info.FileCount} 个文件 · 更新于 {Info.LastModified:yyyy-MM-dd HH:mm}" + (Info.IsSymlinkOrJunction ? " · 符号链接" : string.Empty);
    public string BundledBadge => !Info.IsBundled ? string.Empty : (Info.MatchesBundled ? "内置一致" : "内置有差异");
    public bool HasBundledBadge => Info.IsBundled;

    [RelayCommand]
    private void OpenFolder() => AppState.OpenInExplorer(Info.InstallPath);

    [RelayCommand]
    private void OpenSkillMd() => AppState.OpenFileWithDefaultApp(Path.Combine(Info.InstallPath, "SKILL.md"));

    [RelayCommand]
    private void ExportZip() => _parent.ExportInstalledSkill(Info.Name);

    [RelayCommand]
    private Task UninstallAsync() => _parent.UninstallSkillAsync(Info.Name);
}

public sealed partial class SkillsViewModel : ObservableObject
{
    private readonly AppState _state;

    public SkillsViewModel(AppState state)
    {
        _state = state;
        SkillsRootPath = state.SkillInstaller.SkillsRoot;
    }

    public ObservableCollection<BundledSkillItemVm> BundledSkills { get; } = [];
    public ObservableCollection<InstalledSkillItemVm> InstalledSkills { get; } = [];

    [ObservableProperty] private string _skillsRootPath = string.Empty;
    [ObservableProperty] private bool _isBusy;

    public bool ShowNoInstalled => !IsBusy && InstalledSkills.Count == 0;
    public bool HasBundledSkills => BundledSkills.Count > 0;

    [RelayCommand]
    public async Task RefreshAsync()
    {
        IsBusy = true;
        OnPropertyChanged(nameof(ShowNoInstalled));

        try
        {
            var (bundled, installed) = await Task.Run(() =>
                (_state.SkillInstaller.ListBundledSkills(), _state.SkillInstaller.ListInstalledSkills()));

            BundledSkills.Clear();
            foreach (var b in bundled)
            {
                BundledSkills.Add(new BundledSkillItemVm(this, b));
            }

            InstalledSkills.Clear();
            foreach (var s in installed)
            {
                InstalledSkills.Add(new InstalledSkillItemVm(this, s));
            }
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(ShowNoInstalled));
            OnPropertyChanged(nameof(HasBundledSkills));
        }
    }

    public async Task InstallBundledAsync(string skillName)
    {
        IsBusy = true;
        try
        {
            var res = await Task.Run(() => _state.SkillInstaller.InstallBundledSkill(skillName, overwrite: true));
            _state.Notify(res.Success ? "Skill 安装成功" : "Skill 安装失败", res.Message, isError: !res.Success);
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task InstallFromZipAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择包含 SKILL.md 的 Skill ZIP 压缩包",
            Filter = "Skill 压缩包 (*.zip)|*.zip"
        };

        if (dialog.ShowDialog() != true) return;
        await InstallFromPathAsync(dialog.FileName);
    }

    [RelayCommand]
    private async Task InstallFromFolderAsync()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择包含 SKILL.md 的 Skill 文件夹"
        };

        if (dialog.ShowDialog() != true) return;
        await InstallFromPathAsync(dialog.FolderName);
    }

    public async Task InstallFromPathAsync(string path)
    {
        IsBusy = true;
        try
        {
            var res = await Task.Run(() => _state.SkillInstaller.InstallSkillFromSource(path, overwrite: true));
            _state.Notify(res.Success ? "Skill 安装成功" : "Skill 安装失败", res.Message, isError: !res.Success);
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void ExportInstalledSkill(string skillName)
    {
        var dialog = new SaveFileDialog
        {
            Title = $"导出 Skill「{skillName}」为 ZIP",
            Filter = "ZIP 压缩包 (*.zip)|*.zip",
            FileName = $"{skillName}.zip"
        };

        if (dialog.ShowDialog() != true) return;

        var res = _state.SkillInstaller.ExportSkillToZip(skillName, dialog.FileName);
        _state.Notify(res.Success ? "导出成功" : "导出失败", res.Message, isError: !res.Success);
        if (res.Success && res.TargetPath is not null)
        {
            AppState.OpenInExplorer(res.TargetPath, selectFile: true);
        }
    }

    public async Task UninstallSkillAsync(string skillName)
    {
        var confirm = MessageBox.Show(
            $"确定要从 ~/.agents/skills 中移除 Skill「{skillName}」吗？",
            "确认卸载 Skill",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        IsBusy = true;
        try
        {
            var res = await Task.Run(() => _state.SkillInstaller.UninstallSkill(skillName));
            _state.Notify(res.Success ? "已卸载 Skill" : "卸载失败", res.Message, isError: !res.Success);
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void OpenSkillsDirectory()
    {
        Directory.CreateDirectory(SkillsRootPath);
        AppState.OpenInExplorer(SkillsRootPath);
    }
}
