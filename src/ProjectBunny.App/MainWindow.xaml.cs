using System.IO;
using System.Windows;
using ProjectBunny.App.Localization;
using ProjectBunny.App.Services;
using ProjectBunny.App.ViewModels;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace ProjectBunny.App;

public partial class MainWindow : FluentWindow
{
    private readonly AppState _state;
    private readonly MainWindowViewModel _mainVm;
    private readonly InstalledModsViewModel _installedVm;
    private readonly BrowseModsViewModel _browseVm;
    private readonly StagingQueueViewModel _stagingVm;
    private readonly ProfilesViewModel _profilesVm;
    private readonly SkillsViewModel _skillsVm;
    private readonly SettingsViewModel _settingsVm;
    private readonly SnackbarService _snackbarService;

    public MainWindow(AppState state)
    {
        InitializeComponent();
        _state = state;

        UpdateWindowTitle();
        Loc.LanguageChanged += UpdateWindowTitle;

        _mainVm = new MainWindowViewModel(state);
        _installedVm = new InstalledModsViewModel(state);
        _browseVm = new BrowseModsViewModel(state);
        _stagingVm = new StagingQueueViewModel(state);
        _profilesVm = new ProfilesViewModel(state);
        _skillsVm = new SkillsViewModel(state);
        _settingsVm = new SettingsViewModel(state);

        DataContext = _mainVm;
        InstalledView.DataContext = _installedVm;
        BrowseView.DataContext = _browseVm;
        StagingView.DataContext = _stagingVm;
        ProfilesView.DataContext = _profilesVm;
        SkillsView.DataContext = _skillsVm;
        SettingsView.DataContext = _settingsVm;

        _snackbarService = new SnackbarService();
        _snackbarService.SetSnackbarPresenter(RootSnackbarPresenter);

        _state.NotificationRequested += OnNotificationRequested;

        Loaded += async (_, _) =>
        {
            SelectTab(0);
            await _installedVm.RefreshAsync();
            await _stagingVm.RefreshAsync();
            await _installedVm.RunStartupOnboardingAsync();
        };

        Closed += (_, _) =>
        {
            Loc.LanguageChanged -= UpdateWindowTitle;
            _mainVm.Dispose();
        };
    }

    private void UpdateWindowTitle()
    {
        var baseTitle = Loc.T("Loc_AppTitle", "Project Bunny DX12 Mod Manager");
        var fullTitle = _state.SettingsService.Profile.IsIsolated
            ? $"{baseTitle} [Profile: {_state.SettingsService.Profile.ProfileName}]"
            : baseTitle;
        Title = fullTitle;
        MainTitleBar.Title = fullTitle;
    }

    private void OnNotificationRequested(string title, string message, bool isError)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _snackbarService.Show(
                title,
                message,
                isError ? ControlAppearance.Danger : ControlAppearance.Success,
                new SymbolIcon(isError ? SymbolRegular.Warning24 : SymbolRegular.CheckmarkCircle24),
                TimeSpan.FromSeconds(isError ? 5 : 3.5));
        });
    }

    private void SelectTab(int index)
    {
        InstalledView.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        BrowseView.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        StagingView.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        ProfilesView.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;
        SkillsView.Visibility = index == 4 ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = index == 5 ? Visibility.Visible : Visibility.Collapsed;

        NavInstalledBtn.Appearance = index == 0 ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        NavBrowseBtn.Appearance = index == 1 ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        NavStagingBtn.Appearance = index == 2 ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        NavProfilesBtn.Appearance = index == 3 ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        NavSkillsBtn.Appearance = index == 4 ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        NavSettingsBtn.Appearance = index == 5 ? ControlAppearance.Secondary : ControlAppearance.Transparent;

        if (index == 1)
        {
            _ = _browseVm.EnsureInitializedAsync();
        }
        else if (index == 2)
        {
            _ = _stagingVm.RefreshAsync();
        }
        else if (index == 3)
        {
            _profilesVm.Refresh();
        }
        else if (index == 4)
        {
            _ = _skillsVm.RefreshAsync();
        }
        else if (index == 5)
        {
            _settingsVm.LoadFromSettings();
        }
    }

    private void NavInstalled_Click(object sender, RoutedEventArgs e) => SelectTab(0);
    private void NavBrowse_Click(object sender, RoutedEventArgs e) => SelectTab(1);
    private void NavStaging_Click(object sender, RoutedEventArgs e) => SelectTab(2);
    private void NavProfiles_Click(object sender, RoutedEventArgs e) => SelectTab(3);
    private void NavSkills_Click(object sender, RoutedEventArgs e) => SelectTab(4);
    private void NavSettings_Click(object sender, RoutedEventArgs e) => SelectTab(5);

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            var files = (string[]?)e.Data.GetData(DataFormats.FileDrop);
            if (files is not null && files.Any(f =>
                f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                || f.EndsWith(".7z", StringComparison.OrdinalIgnoreCase)
                || f.EndsWith(".rar", StringComparison.OrdinalIgnoreCase)))
            {
                e.Effects = DragDropEffects.Copy;
                e.Handled = true;
                return;
            }
        }
        e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var files = (string[]?)e.Data.GetData(DataFormats.FileDrop);
        if (files is null) return;

        var archives = files.Where(f => File.Exists(f) && (
            f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            || f.EndsWith(".7z", StringComparison.OrdinalIgnoreCase)
            || f.EndsWith(".rar", StringComparison.OrdinalIgnoreCase))).ToList();
        if (archives.Count == 0) return;

        SelectTab(0);
        var converter = new Dx11AutoConverterService();
        foreach (var file in archives)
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
                if (file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    await _installedVm.InstallZipFileAsync(file);
                }
                continue;
            }

            if (preflight.Readiness is AutoConvertReadiness.Ready or AutoConvertReadiness.ReadyWithWarnings && preflight.MatchedSkin is not null)
            {
                var preflightWarnBlock = preflight.Warnings.Count > 0
                    ? $"\n\n⚠ {string.Join("\n⚠ ", preflight.Warnings)}"
                    : string.Empty;
                var ask = System.Windows.MessageBox.Show(
                    Loc.Pick(
                        $"检测到 DX11 Mod「{Path.GetFileName(file)}」命中内置皮肤指纹：\n\n  角色：{preflight.MatchedSkin.CharacterName}\n  皮肤：{preflight.MatchedSkin.SkinName}\n  命中网格：{preflight.MatchedMeshCount} 个{preflightWarnBlock}\n\n是否免 AI 一键自动转换为 DX12 v3 并安装？",
                        $"DX11 Mod \"{Path.GetFileName(file)}\" matched skin profile:\n\n  Character: {preflight.MatchedSkin.CharacterName}\n  Skin: {preflight.MatchedSkin.SkinName}\n  Matched Meshes: {preflight.MatchedMeshCount}{preflightWarnBlock}\n\nAuto-convert to DX12 v3 and install now?"),
                    Loc.Pick("免 AI 自动转换 DX12 v3", "Auto-Convert to DX12 v3"),
                    System.Windows.MessageBoxButton.YesNo,
                    System.Windows.MessageBoxImage.Question);

                if (ask != System.Windows.MessageBoxResult.Yes) continue;

                var outDir = Path.Combine(Path.GetTempPath(), "pbmm-drop-convert");
                Directory.CreateDirectory(outDir);
                var outZip = Path.Combine(outDir, $"{CharacterProfileService.NormalizeId(Path.GetFileNameWithoutExtension(file))}-DX12-v3.zip");
                var conv = await Task.Run(() => converter.ConvertToDx12Zip(file, outZip));
                if (conv.Success && !string.IsNullOrWhiteSpace(conv.OutputDx12ZipPath))
                {
                    await _installedVm.InstallZipFileAsync(conv.OutputDx12ZipPath);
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
