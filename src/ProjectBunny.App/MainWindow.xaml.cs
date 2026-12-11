using System.IO;
using System.Windows;
using ProjectBunny.App.Localization;
using ProjectBunny.App.Services;
using ProjectBunny.App.ViewModels;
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
        _skillsVm = new SkillsViewModel(state);
        _settingsVm = new SettingsViewModel(state);

        DataContext = _mainVm;
        InstalledView.DataContext = _installedVm;
        BrowseView.DataContext = _browseVm;
        StagingView.DataContext = _stagingVm;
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
        SkillsView.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = index == 4 ? Visibility.Visible : Visibility.Collapsed;

        NavInstalledBtn.Appearance = index == 0 ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        NavBrowseBtn.Appearance = index == 1 ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        NavStagingBtn.Appearance = index == 2 ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        NavSkillsBtn.Appearance = index == 3 ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        NavSettingsBtn.Appearance = index == 4 ? ControlAppearance.Secondary : ControlAppearance.Transparent;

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
            _ = _skillsVm.RefreshAsync();
        }
        else if (index == 4)
        {
            _settingsVm.LoadFromSettings();
        }
    }

    private void NavInstalled_Click(object sender, RoutedEventArgs e) => SelectTab(0);
    private void NavBrowse_Click(object sender, RoutedEventArgs e) => SelectTab(1);
    private void NavStaging_Click(object sender, RoutedEventArgs e) => SelectTab(2);
    private void NavSkills_Click(object sender, RoutedEventArgs e) => SelectTab(3);
    private void NavSettings_Click(object sender, RoutedEventArgs e) => SelectTab(4);

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            var files = (string[]?)e.Data.GetData(DataFormats.FileDrop);
            if (files is not null && files.Any(f => f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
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

        var zips = files.Where(f => File.Exists(f) && f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)).ToList();
        if (zips.Count == 0) return;

        SelectTab(0);
        foreach (var zip in zips)
        {
            await _installedVm.InstallZipFileAsync(zip);
        }
    }
}
