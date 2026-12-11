using System.Diagnostics;
using ProjectBunny.Core.GameBanana;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;

namespace ProjectBunny.App.Services;

public sealed class AppState : IDisposable
{
    private GameBananaApiClient _apiClient;

    public AppState(string? profileName = null, bool resetProfile = false, bool isolatedSkills = false)
    {
        RuntimeRegistryService.RegisterCurrentInstallation();
        SettingsService = new SettingsService(profileName: profileName, isolatedSkills: isolatedSkills);
        if (resetProfile)
        {
            SettingsService.ResetIsolatedProfile(SettingsService.Profile);
        }

        Settings = SettingsService.Load();
        PipeClient = new ProjectBunnyPipeClient();
        Launcher = new GameLauncherService();
        ModService = new Dx12ModService(PipeClient, Launcher, Settings.CharacterCatalogPath);
        Elevation = new ElevationService(ModService);
        Staging = new StagingQueueService();
        SkillInstaller = new SkillInstallerService(customSkillsRoot: SettingsService.Profile.IsolatedSkillsRoot);
        Runtime = new ProjectBunnyRuntimeService(Launcher);
        ImageCache = new ImageCacheService();
        Downloads = new DownloadManagerService();
        _apiClient = new GameBananaApiClient(Settings.HttpProxy);
    }

    public SettingsService SettingsService { get; }
    public AppSettings Settings { get; private set; }
    public ProjectBunnyPipeClient PipeClient { get; }
    public GameLauncherService Launcher { get; }
    public Dx12ModService ModService { get; private set; }
    public ElevationService Elevation { get; private set; }
    public StagingQueueService Staging { get; }
    public SkillInstallerService SkillInstaller { get; }
    public ProjectBunnyRuntimeService Runtime { get; }
    public ImageCacheService ImageCache { get; }
    public DownloadManagerService Downloads { get; }
    public GameBananaApiClient ApiClient => _apiClient;

    public event Action<string, string, bool>? NotificationRequested;
    public event Action? SettingsChanged;
    public event Action? InstalledModsChanged;
    public event Action? PendingModsChanged;

    public void Notify(string title, string message, bool isError = false)
    {
        NotificationRequested?.Invoke(title, message, isError);
    }

    public void SaveSettings(AppSettings updated, bool rebuildNetworkClient = false)
    {
        Settings = updated;
        SettingsService.Save(Settings);
        ModService = new Dx12ModService(PipeClient, Launcher, Settings.CharacterCatalogPath);
        Elevation = new ElevationService(ModService);

        if (rebuildNetworkClient)
        {
            var old = _apiClient;
            _apiClient = new GameBananaApiClient(Settings.HttpProxy);
            old.Dispose();
        }

        SettingsChanged?.Invoke();
    }

    public void RaiseInstalledModsChanged() => InstalledModsChanged?.Invoke();
    public void RaisePendingModsChanged() => PendingModsChanged?.Invoke();

    public static void OpenInExplorer(string path, bool selectFile = false)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (selectFile && System.IO.File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
            else
            {
                var target = System.IO.Directory.Exists(path) ? path : System.IO.Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(target) && System.IO.Directory.Exists(target))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = true });
                }
            }
        }
        catch
        {
            // Ignore shell open failure.
        }
    }

    public static void OpenFileWithDefaultApp(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !System.IO.File.Exists(filePath)) return;
        try
        {
            Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell open failure.
        }
    }

    public void Dispose()
    {
        _apiClient.Dispose();
    }
}
