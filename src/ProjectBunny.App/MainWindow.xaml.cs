using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ProjectBunny.App.Localization;
using ProjectBunny.App.Services;
using ProjectBunny.App.ViewModels;
using ProjectBunny.App.Views;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using Wpf.Ui.Controls;

namespace ProjectBunny.App;

public partial class MainWindow : FluentWindow
{
    private static readonly Brush ToastSuccessBg = CreateFrozenBrush(0xF2, 0x16, 0x29, 0x20);
    private static readonly Brush ToastSuccessBorder = CreateFrozenBrush(0x88, 0x4C, 0xC3, 0x8A);
    private static readonly Brush ToastSuccessIcon = CreateFrozenBrush(0xFF, 0x4C, 0xC3, 0x8A);
    private static readonly Brush ToastErrorBg = CreateFrozenBrush(0xF2, 0x2D, 0x17, 0x1B);
    private static readonly Brush ToastErrorBorder = CreateFrozenBrush(0x99, 0xF1, 0x70, 0x7A);
    private static readonly Brush ToastErrorIcon = CreateFrozenBrush(0xFF, 0xF1, 0x70, 0x7A);

    private readonly AppState _state;
    private readonly MainWindowViewModel _mainVm;
    private readonly InstalledModsViewModel _installedVm;
    private readonly BrowseModsViewModel _browseVm;
    private readonly StagingQueueViewModel _stagingVm;
    private readonly ProfilesViewModel _profilesVm;
    private readonly SkillsViewModel _skillsVm;
    private readonly ExtensionsViewModel _extensionsVm;
    private readonly SettingsViewModel _settingsVm;
    private readonly DispatcherTimer _toastTimer;
    private int _toastSeq;

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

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
        _extensionsVm = new ExtensionsViewModel(state);
        _settingsVm = new SettingsViewModel(state);

        DataContext = _mainVm;
        InstalledView.DataContext = _installedVm;
        BrowseView.DataContext = _browseVm;
        StagingView.DataContext = _stagingVm;
        ProfilesView.DataContext = _profilesVm;
        SkillsView.DataContext = _skillsVm;
        ExtensionsView.DataContext = _extensionsVm;
        SettingsView.DataContext = _settingsVm;

        _toastTimer = new DispatcherTimer();
        _toastTimer.Tick += (_, _) => HideToast();

        _state.NotificationRequested += OnNotificationRequested;

        Loaded += async (_, _) =>
        {
            SelectTab(0);
            if (await HandleStartupUpgradeFlowAsync())
            {
                return;
            }
            await _installedVm.RefreshAsync();
            await _stagingVm.RefreshAsync();
            await _installedVm.RunStartupOnboardingAsync();
            await ForceSyncBundledRuntimeOnStartupAsync();
            await AutoMigrateInstalledModsOnStartupAsync();
            await HandlePostUpgradeCompanionSyncAsync();
        };

        Closed += (_, _) =>
        {
            _toastTimer.Stop();
            Loc.LanguageChanged -= UpdateWindowTitle;
            _mainVm.Dispose();
        };
    }

    private async Task<bool> HandleStartupUpgradeFlowAsync()
    {
        var oldInstall = _state.PendingUpgradeTarget;
        if (oldInstall is null) return false;

        _state.ClearPendingUpgradeTarget();
        var currentDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var currentVer = AppUpdateService.GetCurrentVersion();

        var dlg = new UpgradeInstallDialog(oldInstall, currentDir, currentVer)
        {
            Owner = this
        };
        dlg.ShowDialog();

        if (dlg.Choice == UpgradeInstallChoice.OverwriteOldAndRestart)
        {
            try
            {
                RuntimeRegistryService.RegisterCurrentInstallation(customBaseDir: oldInstall.InstallDirectory);
                AppUpdateService.LaunchExternalUpdater(
                    sourcePayloadDir: currentDir,
                    targetInstallDir: oldInstall.InstallDirectory,
                    waitForPid: Environment.ProcessId,
                    cleanupStagingRoot: null,
                    restartTarget: true,
                    restartArgs: "--post-upgrade");
                Application.Current.Shutdown(0);
                return true;
            }
            catch (Exception ex)
            {
                _state.Notify(
                    Loc.Pick("启动升级程序失败", "Failed to Start Updater"),
                    ex.Message,
                    isError: true);
            }
        }
        else if (dlg.Choice == UpgradeInstallChoice.UseCurrentAndMigratePath)
        {
            RuntimeRegistryService.RegisterCurrentInstallation();
            if (oldInstall.IsOnUserPath)
            {
                var (_, msg) = RuntimeRegistryService.MigrateUserPath(currentDir, [oldInstall.InstallDirectory]);
                _state.Notify(Loc.Pick("已切换到当前目录", "Switched Install Folder"), msg);
            }
            else
            {
                _state.Notify(
                    Loc.Pick("已切换到当前目录", "Switched Install Folder"),
                    Loc.Pick($"已将 {currentDir} 设为当前正式安装目录。", $"Registered {currentDir} as the active installation."));
            }
            await Task.CompletedTask;
        }

        return false;
    }

    private async Task ForceSyncBundledRuntimeOnStartupAsync()
    {
        var gameDir = _state.Settings.GameDirectory;
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return;

        var gameDll = Path.Combine(gameDir, ProjectBunnyRuntimeService.DllFileName);
        var bundledDll = Path.Combine(AppContext.BaseDirectory, ProjectBunnyRuntimeService.RuntimeFolderName, ProjectBunnyRuntimeService.DllFileName);
        if (!File.Exists(gameDll) || !File.Exists(bundledDll)) return;

        var (gameHash, bundledHash) = await Task.Run(() => (ComputeQuickSha256(gameDll), ComputeQuickSha256(bundledDll)));
        if (string.IsNullOrEmpty(gameHash) || string.IsNullOrEmpty(bundledHash)
            || string.Equals(gameHash, bundledHash, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (_state.Launcher.GetRunningGamePids().Count > 0)
        {
            _state.Notify(
                Loc.Pick("需要更新 d3d12.dll 运行时", "d3d12.dll Runtime Update Required"),
                Loc.Pick(
                    "检测到游戏目录中的 d3d12.dll 为旧版，因游戏正在运行无法替换；请退出游戏后重新启动游戏或重启管理器自动完成强制更新。",
                    "An outdated d3d12.dll was detected in your game folder while the game is running. Close the game and relaunch to auto-update."),
                isError: true);
            return;
        }

        var res = await _state.Elevation.ExecuteAsync(new WorkerRequest
        {
            Action = "runtime-install",
            GameDirectory = gameDir,
            Target = bundledDll,
            CharacterCatalogPath = _state.Settings.CharacterCatalogPath,
            InstalledModsDirectory = _state.Settings.InstalledModsDirectory
        });

        _state.Notify(
            res.Success
                ? Loc.Pick("已自动更新 d3d12.dll 运行时", "Auto-Updated d3d12.dll Runtime")
                : Loc.Pick("自动更新 d3d12.dll 失败", "Auto-Update d3d12.dll Failed"),
            res.Message,
            isError: !res.Success);
        await _mainVm.RefreshStatusAsync();
        await _installedVm.RefreshAsync();
    }

    private async Task AutoMigrateInstalledModsOnStartupAsync()
    {
        var gameDir = _state.Settings.GameDirectory;
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return;
        if (!_state.ModService.InspectHealth(gameDir).IsValid) return;

        var customModsDir = _state.Settings.InstalledModsDirectory;
        if (!_state.ModService.NeedsElevation(gameDir))
        {
            await Task.Run(() => Dx12ModService.SanitizeInstalledModsSharedQuadSkips(gameDir, customModsDir));
        }

        InstalledModShaderMigrationResult preview;
        try
        {
            preview = await Task.Run(() => Dx12ModService.MigrateInstalledModsGlobalShaderHashes(
                gameDir,
                GlobalShaderCatalogService.Default,
                new CharacterProfileService(),
                customModsDir,
                dryRun: true));
        }
        catch
        {
            return;
        }

        if (!preview.Success || (!preview.CoreIniUpdated && preview.TotalCsHashReplacements == 0))
        {
            return;
        }

        var migRes = await _state.Elevation.ExecuteAsync(new WorkerRequest
        {
            Action = "migrate-shaders",
            GameDirectory = gameDir,
            TriggerHotReload = true,
            CharacterCatalogPath = _state.Settings.CharacterCatalogPath,
            InstalledModsDirectory = customModsDir
        });

        if (migRes.Success && preview.TotalCsHashReplacements > 0)
        {
            _state.Notify(
                Loc.Pick("已自动迁移旧版 Mod 着色器哈希", "Auto-Migrated Installed Mod Shaders"),
                migRes.Message);
        }
    }

    private async Task HandlePostUpgradeCompanionSyncAsync()
    {
        if (!Program.LaunchOptions.PostUpgrade) return;

        var curVer = AppUpdateService.GetCurrentVersion();
        _state.Notify(
            Loc.Pick($"已升级到 v{curVer}", $"Upgraded to v{curVer}"),
            Loc.Pick("新版 Project Bunny Mod 管理器已就绪。", "The updated Project Bunny Mod Manager is ready."));

        var installedSkill = _state.SkillInstaller.ListInstalledSkills()
            .Any(s => s.Name.Equals("port-dx12-mods", StringComparison.OrdinalIgnoreCase));

        if (!installedSkill) return;

        var ask = System.Windows.MessageBox.Show(
            Loc.Pick(
                $"管理器已成功升级至 v{curVer}！\n\n是否顺便将 ~/.agents/skills 中的 port-dx12-mods 技能与角色指纹同步到最新版本？",
                $"Upgraded to v{curVer}!\n\nSync port-dx12-mods skill & profiles in ~/.agents/skills to the latest bundled version?"),
            Loc.Pick("同步配套组件", "Sync Companion Components"),
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Question);

        if (ask != System.Windows.MessageBoxResult.Yes) return;

        var sr = _state.SkillInstaller.InstallBundledSkill(SkillInstallerService.DefaultBundledSkillName, overwrite: true);
        _state.Notify(
            sr.Success
                ? Loc.Pick("配套组件同步完成", "Companion Sync Complete")
                : Loc.Pick("配套组件同步失败", "Companion Sync Failed"),
            sr.Message,
            isError: !sr.Success);
        await _mainVm.RefreshStatusAsync();
    }

    private static string? ComputeQuickSha256(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs)).ToLowerInvariant();
        }
        catch
        {
            return null;
        }
    }

    private void UpdateWindowTitle()
    {
        var baseTitle = Loc.T("Loc_AppTitle", "Project Bunny DX12 Mod Manager");
        var titleWithVersion = $"{baseTitle} v{AppUpdateService.GetCurrentVersion()}";
        var fullTitle = _state.SettingsService.Profile.IsIsolated
            ? $"{titleWithVersion} [Profile: {_state.SettingsService.Profile.ProfileName}]"
            : titleWithVersion;
        Title = fullTitle;
        MainTitleBar.Title = fullTitle;
    }

    private void OnNotificationRequested(string title, string message, bool isError)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ShowToast(title, message, isError));
    }

    private void ShowToast(string title, string message, bool isError)
    {
        _toastSeq++;
        _toastTimer.Stop();

        ToastTitle.Text = title;
        ToastMessage.Text = message;
        ToastMessage.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
        ToastBanner.Background = isError ? ToastErrorBg : ToastSuccessBg;
        ToastBanner.BorderBrush = isError ? ToastErrorBorder : ToastSuccessBorder;
        ToastIcon.Symbol = isError ? SymbolRegular.Warning24 : SymbolRegular.CheckmarkCircle24;
        ToastIcon.Foreground = isError ? ToastErrorIcon : ToastSuccessIcon;

        ToastBanner.Visibility = Visibility.Visible;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease };
        var slideIn = new DoubleAnimation(12.0, 0.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease };
        ToastBanner.BeginAnimation(OpacityProperty, fadeIn);
        ToastTranslate.BeginAnimation(TranslateTransform.YProperty, slideIn);

        _toastTimer.Interval = TimeSpan.FromSeconds(isError ? 5.0 : 3.5);
        _toastTimer.Start();
    }

    private void HideToast()
    {
        _toastTimer.Stop();
        var seq = _toastSeq;
        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(140));
        fadeOut.Completed += (_, _) =>
        {
            if (seq == _toastSeq)
            {
                ToastBanner.Visibility = Visibility.Collapsed;
            }
        };
        ToastBanner.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void ToastClose_Click(object sender, RoutedEventArgs e) => HideToast();

    private void SelectTab(int index)
    {
        InstalledView.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        BrowseView.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        StagingView.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        ProfilesView.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;
        SkillsView.Visibility = index == 4 ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = index == 5 ? Visibility.Visible : Visibility.Collapsed;
        ExtensionsView.Visibility = index == 6 ? Visibility.Visible : Visibility.Collapsed;

        _installedVm.SetViewActive(index == 0);
        _stagingVm.SetViewActive(index == 2, refreshIfDirty: false);

        NavInstalledBtn.Appearance = index == 0 ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        NavBrowseBtn.Appearance = index == 1 ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        NavStagingBtn.Appearance = index == 2 ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        NavProfilesBtn.Appearance = index == 3 ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        NavSkillsBtn.Appearance = index == 4 ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        NavSettingsBtn.Appearance = index == 5 ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        NavExtensionsBtn.Appearance = index == 6 ? ControlAppearance.Secondary : ControlAppearance.Transparent;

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
        else if (index == 6)
        {
            _extensionsVm.LoadFromState();
        }
    }

    private void NavInstalled_Click(object sender, RoutedEventArgs e) => SelectTab(0);
    private void NavBrowse_Click(object sender, RoutedEventArgs e) => SelectTab(1);
    private void NavStaging_Click(object sender, RoutedEventArgs e) => SelectTab(2);
    private void NavProfiles_Click(object sender, RoutedEventArgs e) => SelectTab(3);
    private void NavSkills_Click(object sender, RoutedEventArgs e) => SelectTab(4);
    private void NavSettings_Click(object sender, RoutedEventArgs e) => SelectTab(5);
    private void NavExtensions_Click(object sender, RoutedEventArgs e) => SelectTab(6);

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            var files = (string[]?)e.Data.GetData(DataFormats.FileDrop);
            if (files is not null && files.Any(f =>
                Directory.Exists(f)
                || f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                || f.EndsWith(".7z", StringComparison.OrdinalIgnoreCase)
                || f.EndsWith(".rar", StringComparison.OrdinalIgnoreCase)
                || f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                || f.EndsWith(".asi", StringComparison.OrdinalIgnoreCase)
                || f.EndsWith(".addon64", StringComparison.OrdinalIgnoreCase)))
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

        var dllPlugins = files.Where(f => File.Exists(f) && (
            f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            || f.EndsWith(".asi", StringComparison.OrdinalIgnoreCase)
            || f.EndsWith(".addon64", StringComparison.OrdinalIgnoreCase))).ToList();
        if (dllPlugins.Count > 0)
        {
            SelectTab(6);
            await _extensionsVm.ImportDroppedDllFilesAsync(dllPlugins);
            return;
        }

        var archives = files.Where(f => Directory.Exists(f) || (File.Exists(f) && (
            f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            || f.EndsWith(".7z", StringComparison.OrdinalIgnoreCase)
            || f.EndsWith(".rar", StringComparison.OrdinalIgnoreCase)))).ToList();
        if (archives.Count == 0) return;

        if (StagingView.Visibility == Visibility.Visible)
        {
            await _stagingVm.ImportLocalPackagesWithDialogAsync(archives);
            return;
        }

        // Route multi-mod collection folders directly to the staging queue to avoid
        // scanning or installing an entire 50GB+ collection as a single mod.
        if (archives.Any(p => Directory.Exists(p) && StagingQueueService.DiscoverDx11ModFolders(p).Count > 1))
        {
            SelectTab(2);
            await _stagingVm.ImportLocalPackagesWithDialogAsync(archives);
            return;
        }

        SelectTab(0);
        var converter = new Dx11AutoConverterService();
        var engineMode = _state.Settings.ResolvedConverterEngineMode;
        foreach (var file in archives)
        {
            ResolvedAutoConvertPreflight? resolved = null;
            try
            {
                resolved = await Task.Run(() => converter.AnalyzePreflightWithMode(file, engineMode));
            }
            catch
            {
                // Fall back to standard ZIP installer if preflight fails.
            }

            var preflight = resolved?.Report;
            if (preflight is null || preflight.Readiness == AutoConvertReadiness.AlreadyDx12)
            {
                await _installedVm.InstallZipFileAsync(file);
                continue;
            }

            var selectedEngine = resolved!.SelectedEngine;
            var engineLabelZh = selectedEngine == ConverterEngineVersion.V4 ? "DX12 V4 图编译" : "DX12 V3";
            var engineLabelEn = selectedEngine == ConverterEngineVersion.V4 ? "DX12 V4 Graph Compiler" : "DX12 V3";

            if (preflight.Readiness is AutoConvertReadiness.Ready or AutoConvertReadiness.ReadyWithWarnings
                && (preflight.MatchedSkin is not null || preflight.IsUiTexturePack))
            {
                var preflightWarnBlock = preflight.Warnings.Count > 0
                    ? $"\n\n⚠ {string.Join("\n⚠ ", preflight.Warnings.Take(5))}"
                      + (preflight.Warnings.Count > 5 ? $"\n⚠ …(+{preflight.Warnings.Count - 5})" : string.Empty)
                    : string.Empty;
                var promptText = preflight.IsUiTexturePack
                    ? Loc.Pick(
                        $"检测到 DX11 UI / 2D 贴图包「{Path.GetFileName(file)}」：\n\n  类型：通用 UI / 2D 贴图替换（功能工具）\n  覆盖贴图：{preflight.PureTextureOverrideCount} 项（动态 {preflight.DynamicUiOverrideCount} 项）\n  转换引擎：{engineLabelZh}{preflightWarnBlock}\n\n是否免 AI 一键自动转换为 {engineLabelZh} 并安装？",
                        $"Detected DX11 UI / 2D Texture Pack \"{Path.GetFileName(file)}\":\n\n  Type: Global UI / 2D Texture Pack\n  Texture Overrides: {preflight.PureTextureOverrideCount} ({preflight.DynamicUiOverrideCount} dynamic)\n  Engine: {engineLabelEn}{preflightWarnBlock}\n\nAuto-convert via {engineLabelEn} and install now?")
                    : Loc.Pick(
                        $"检测到 DX11 Mod「{Path.GetFileName(file)}」命中内置皮肤指纹：\n\n  角色：{preflight.MatchedSkin!.CharacterName}\n  皮肤：{preflight.MatchedSkin.SkinName}\n  命中网格：{preflight.MatchedMeshCount} 个\n  转换引擎：{engineLabelZh}{preflightWarnBlock}\n\n是否免 AI 一键自动转换为 {engineLabelZh} 并安装？",
                        $"DX11 Mod \"{Path.GetFileName(file)}\" matched skin profile:\n\n  Character: {preflight.MatchedSkin.CharacterName}\n  Skin: {preflight.MatchedSkin.SkinName}\n  Matched Meshes: {preflight.MatchedMeshCount}\n  Engine: {engineLabelEn}{preflightWarnBlock}\n\nAuto-convert via {engineLabelEn} and install now?");
                var ask = System.Windows.MessageBox.Show(
                    promptText,
                    Loc.Pick($"免 AI 自动转换 ({engineLabelZh})", $"Auto-Convert ({engineLabelEn})"),
                    System.Windows.MessageBoxButton.YesNo,
                    System.Windows.MessageBoxImage.Question);

                if (ask != System.Windows.MessageBoxResult.Yes) continue;

                var outDir = Path.Combine(Path.GetTempPath(), "pbmm-drop-convert");
                Directory.CreateDirectory(outDir);
                var outZip = Path.Combine(
                    outDir,
                    Dx11AutoConverterService.BuildOutputZipFileName(Path.GetFileNameWithoutExtension(file), selectedEngine));
                var texCompMode = _state.Settings.ResolvedTextureCompressionMode;
                var conv = await Task.Run(() => converter.ConvertToDx12Zip(
                    file,
                    outZip,
                    new AutoConvertOptions(
                        EngineVersion: selectedEngine,
                        TextureCompression: texCompMode)));
                if (conv.Success && !string.IsNullOrWhiteSpace(conv.OutputDx12ZipPath))
                {
                    await _installedVm.InstallZipFileAsync(conv.OutputDx12ZipPath, overwriteExisting: true);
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
                var stageAsk = System.Windows.MessageBox.Show(
                    Loc.Pick(
                        $"检测到 DX11 Mod「{Path.GetFileName(file)}」暂无法直接免 AI 转换：\n{reason}\n\n是否将其导入「待转换队列」并确认角色/封面等信息？",
                        $"DX11 Mod \"{Path.GetFileName(file)}\" cannot be auto-converted directly:\n{reason}\n\nImport it into the Pending Queue and confirm character/cover metadata?"),
                    Loc.Pick("导入待转换队列", "Import to Pending Queue"),
                    System.Windows.MessageBoxButton.YesNo,
                    System.Windows.MessageBoxImage.Question);
                if (stageAsk == System.Windows.MessageBoxResult.Yes)
                {
                    SelectTab(2);
                    await _stagingVm.ImportLocalPackagesWithDialogAsync([file]);
                }
            }
        }
    }
}
