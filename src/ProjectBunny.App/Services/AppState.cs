using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using ProjectBunny.Core.GameBanana;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;

namespace ProjectBunny.App.Services;

public sealed class AppState : IDisposable
{
    private GameBananaApiClient _apiClient;
    private FileSystemWatcher? _settingsWatcher;
    private Timer? _settingsReloadDebounceTimer;
    private readonly object _settingsWatcherGate = new();
    private string? _lastObservedSettingsJson;
    private DateTime _suppressExternalReloadUntilUtc = DateTime.MinValue;
    private bool _disposed;

    public DiscoveredInstallation? PendingUpgradeTarget { get; private set; }

    public AppState(string? profileName = null, bool resetProfile = false, bool isolatedSkills = false)
    {
        SettingsService = new SettingsService(profileName: profileName, isolatedSkills: isolatedSkills);
        var currentDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!SettingsService.Profile.IsIsolated
            && !RuntimeRegistryService.IsDevelopmentBuildDirectory(currentDir)
            && File.Exists(Path.Combine(currentDir, "ProjectBunnyModManager.exe")))
        {
            var curVer = AppUpdateService.GetCurrentVersion();
            var others = RuntimeRegistryService.DiscoverOtherInstallations(currentDir);
            PendingUpgradeTarget = others.FirstOrDefault(o =>
                string.IsNullOrWhiteSpace(o.DetectedVersion)
                || AppUpdateService.IsNewerVersion(o.DetectedVersion, curVer));
        }

        if (PendingUpgradeTarget is null)
        {
            RuntimeRegistryService.RegisterCurrentInstallation();
        }
        if (resetProfile)
        {
            SettingsService.ResetIsolatedProfile(SettingsService.Profile);
        }

        Settings = SettingsService.Load();
        PipeClient = new ProjectBunnyPipeClient();
        Launcher = new GameLauncherService();
        ModService = new Dx12ModService(
            PipeClient,
            Launcher,
            Settings.CharacterCatalogPath,
            installedModsDirectory: Settings.InstalledModsDirectory);
        Elevation = new ElevationService(ModService);
        Staging = new StagingQueueService();
        SkillInstaller = new SkillInstallerService(customSkillsRoot: SettingsService.Profile.IsolatedSkillsRoot);
        Runtime = new ProjectBunnyRuntimeService(Launcher);
        ImageCache = new ImageCacheService();
        Downloads = new DownloadManagerService();
        AppUpdate = new AppUpdateService();
        CrashReports = new CrashReportService();
        CrashReportHistory = new CrashReportHistoryService(
            SettingsService.Profile.IsIsolated
                ? Path.Combine(
                    Path.GetDirectoryName(SettingsService.Profile.SettingsPath)!,
                    "crash-report-history.json")
                : null);
        var isolatedRoot = SettingsService.Profile.IsIsolated
            ? Path.GetDirectoryName(SettingsService.Profile.SettingsPath)!
            : null;
        DllInjection = new DllInjectionService();
        GpuCapability = new GpuCapabilityService();
        ExtensionCatalog = new GraphicsExtensionCatalogService(
            isolatedRoot is not null ? Path.Combine(isolatedRoot, "extensions") : null);
        Dlss5Orchestrator = new Dlss5OrchestratorService(ExtensionCatalog, DllInjection);
        GraphicsHealthCheck = new GraphicsHealthCheckService(
            GpuCapability,
            ExtensionCatalog,
            Dlss5Orchestrator,
            DllInjection,
            Runtime,
            isolatedRoot is not null ? Path.Combine(isolatedRoot, "legacy-cleanups") : null);
        _apiClient = new GameBananaApiClient(Settings.HttpProxy, proxyMode: Settings.ResolvedProxyMode);
        _lastObservedSettingsJson = TryReadFileText(SettingsService.SettingsPath);
        SettingsService.Saved += OnLocalSettingsSaved;
        StartSettingsWatcher();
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
    public AppUpdateService AppUpdate { get; }
    public CrashReportService CrashReports { get; }
    public CrashReportHistoryService CrashReportHistory { get; }
    public DllInjectionService DllInjection { get; }
    public GpuCapabilityService GpuCapability { get; }
    public GraphicsExtensionCatalogService ExtensionCatalog { get; }
    public Dlss5OrchestratorService Dlss5Orchestrator { get; }
    public GraphicsHealthCheckService GraphicsHealthCheck { get; }
    public GameBananaApiClient ApiClient => _apiClient;

    public event Action<string, string, bool>? NotificationRequested;
    public event Action? SettingsChanged;
    public event Action? ExternalSettingsReloaded;
    public event Action? InstalledModsChanged;
    public event Action? PendingModsChanged;
    public event Action? ProfilesChanged;
    public event Action? InputProtectionChanged;

    public void Notify(string title, string message, bool isError = false)
    {
        NotificationRequested?.Invoke(title, message, isError);
    }

    public void SaveSettings(AppSettings updated, bool rebuildNetworkClient = false)
    {
        Settings = updated;
        _suppressExternalReloadUntilUtc = DateTime.UtcNow.AddMilliseconds(800);
        SettingsService.Save(Settings);
        _lastObservedSettingsJson = TryReadFileText(SettingsService.SettingsPath);
        ModService = new Dx12ModService(
            PipeClient,
            Launcher,
            Settings.CharacterCatalogPath,
            installedModsDirectory: Settings.InstalledModsDirectory);
        Elevation = new ElevationService(ModService);

        if (rebuildNetworkClient)
        {
            var old = _apiClient;
            _apiClient = new GameBananaApiClient(Settings.HttpProxy, proxyMode: Settings.ResolvedProxyMode);
            old.Dispose();
        }

        SettingsChanged?.Invoke();
    }

    public void ReloadSettingsFromDisk(bool notifyExternal = true)
    {
        if (_disposed) return;
        var currentText = TryReadFileText(SettingsService.SettingsPath);
        if (currentText is null) return;

        var reloaded = SettingsService.Load();
        var oldProxyMode = Settings.ResolvedProxyMode;
        var oldHttpProxy = Settings.HttpProxy;

        Settings = reloaded;
        _lastObservedSettingsJson = currentText;
        ModService = new Dx12ModService(
            PipeClient,
            Launcher,
            Settings.CharacterCatalogPath,
            installedModsDirectory: Settings.InstalledModsDirectory);
        Elevation = new ElevationService(ModService);

        if (!string.Equals(oldProxyMode, Settings.ResolvedProxyMode, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(oldHttpProxy, Settings.HttpProxy, StringComparison.Ordinal))
        {
            var old = _apiClient;
            _apiClient = new GameBananaApiClient(Settings.HttpProxy, proxyMode: Settings.ResolvedProxyMode);
            old.Dispose();
        }

        SettingsChanged?.Invoke();
        if (notifyExternal)
        {
            ExternalSettingsReloaded?.Invoke();
        }
    }

    private void OnLocalSettingsSaved(string savedJson)
    {
        _suppressExternalReloadUntilUtc = DateTime.UtcNow.AddMilliseconds(800);
        _lastObservedSettingsJson = savedJson;
    }

    private void StartSettingsWatcher()
    {
        try
        {
            var settingsPath = SettingsService.SettingsPath;
            var dir = Path.GetDirectoryName(settingsPath);
            var fileName = Path.GetFileName(settingsPath);
            if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(fileName)) return;

            Directory.CreateDirectory(dir);
            _settingsReloadDebounceTimer = new Timer(OnSettingsReloadDebounceElapsed, null, Timeout.Infinite, Timeout.Infinite);
            var watcher = new FileSystemWatcher(dir, fileName)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                IncludeSubdirectories = false,
                EnableRaisingEvents = true
            };
            watcher.Changed += OnSettingsFileEvent;
            watcher.Created += OnSettingsFileEvent;
            watcher.Renamed += OnSettingsFileEvent;
            _settingsWatcher = watcher;
        }
        catch
        {
            // Non-fatal: GUI continues working without external hot-refresh.
        }
    }

    private void OnSettingsFileEvent(object sender, FileSystemEventArgs e)
    {
        if (_disposed) return;
        if (DateTime.UtcNow < _suppressExternalReloadUntilUtc) return;

        lock (_settingsWatcherGate)
        {
            if (_disposed) return;
            _settingsReloadDebounceTimer?.Change(300, Timeout.Infinite);
        }
    }

    private void OnSettingsReloadDebounceElapsed(object? state)
    {
        if (_disposed) return;
        if (DateTime.UtcNow < _suppressExternalReloadUntilUtc) return;

        var currentText = TryReadFileText(SettingsService.SettingsPath);
        if (string.IsNullOrWhiteSpace(currentText)
            || string.Equals(currentText, _lastObservedSettingsJson, StringComparison.Ordinal))
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null)
        {
            _ = dispatcher.BeginInvoke(() => ReloadSettingsFromDisk(notifyExternal: true));
        }
        else
        {
            ReloadSettingsFromDisk(notifyExternal: true);
        }
    }

    private static string? TryReadFileText(string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return null;
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                return sr.ReadToEnd();
            }
            catch (IOException)
            {
                Thread.Sleep(50);
            }
            catch
            {
                return null;
            }
        }
        return null;
    }

    public void ClearPendingUpgradeTarget() => PendingUpgradeTarget = null;

    public void RaiseInstalledModsChanged() => InstalledModsChanged?.Invoke();
    public void RaisePendingModsChanged() => PendingModsChanged?.Invoke();
    public void RaiseProfilesChanged() => ProfilesChanged?.Invoke();
    public void RaiseInputProtectionChanged() => InputProtectionChanged?.Invoke();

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

    public static void OpenUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            Process.Start(new ProcessStartInfo(url.Trim()) { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell open failure.
        }
    }

    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    /// <summary>
    /// Copies text to Windows clipboard reliably without triggering WPF's OleFlushClipboard
    /// CLIPBRD_E_CANT_OPEN (0x800401D0) race when clipboard monitors or games lock the clipboard.
    /// </summary>
    public static bool TryCopyToClipboard(string text, out string? error)
    {
        error = null;
        var payload = text ?? string.Empty;
        var bytes = Encoding.Unicode.GetBytes(payload + "\0");

        for (var attempt = 0; attempt < 15; attempt++)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                IntPtr hGlobal = IntPtr.Zero;
                try
                {
                    EmptyClipboard();
                    hGlobal = GlobalAlloc(GmemMoveable, (UIntPtr)bytes.Length);
                    if (hGlobal != IntPtr.Zero)
                    {
                        var target = GlobalLock(hGlobal);
                        if (target != IntPtr.Zero)
                        {
                            try
                            {
                                Marshal.Copy(bytes, 0, target, bytes.Length);
                            }
                            finally
                            {
                                GlobalUnlock(hGlobal);
                            }

                            if (SetClipboardData(CfUnicodeText, hGlobal) != IntPtr.Zero)
                            {
                                hGlobal = IntPtr.Zero; // Ownership transferred to OS clipboard.
                                return true;
                            }
                        }
                    }
                }
                finally
                {
                    if (hGlobal != IntPtr.Zero)
                    {
                        GlobalFree(hGlobal);
                    }
                    CloseClipboard();
                }
            }

            Thread.Sleep(20);
        }

        // Fallback: WPF SetDataObject with copy=false (skips OleFlushClipboard).
        try
        {
            Clipboard.SetDataObject(payload, false);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        SettingsService.Saved -= OnLocalSettingsSaved;
        lock (_settingsWatcherGate)
        {
            _settingsReloadDebounceTimer?.Dispose();
            _settingsReloadDebounceTimer = null;
        }
        if (_settingsWatcher is not null)
        {
            _settingsWatcher.EnableRaisingEvents = false;
            _settingsWatcher.Dispose();
            _settingsWatcher = null;
        }
        _apiClient.Dispose();
    }
}
