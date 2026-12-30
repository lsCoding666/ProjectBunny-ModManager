using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ProjectBunny.Core.Models;

namespace ProjectBunny.Core.Services;

public sealed class WorkerRequest
{
    public string Action { get; set; } = string.Empty; // install | enable | disable | toggle | uninstall | repair-v3 | capture-mode-on | capture-mode-off | runtime-install | runtime-uninstall | update-meta | apply-wardrobe | save-preset | delete-preset | create-mix | migrate-mods | migrate-shaders
    public string GameDirectory { get; set; } = string.Empty;
    public string? Target { get; set; }
    public bool EnableAfterInstall { get; set; }
    public bool OverwriteExisting { get; set; }
    public bool AutoDisableConflictingMods { get; set; } = true;
    public bool KeepModsInCaptureMode { get; set; }
    public string? CharacterCatalogPath { get; set; }
    public string? ModName { get; set; }
    public string? Character { get; set; }
    public string? SourceUrl { get; set; }
    public string? Notes { get; set; }
    public string? PreviewImagePath { get; set; }
    public Dictionary<string, double>? WardrobeVariables { get; set; }
    public string? PresetName { get; set; }
    public bool? SuppressInGameMenu { get; set; }
    public bool TriggerHotReload { get; set; }
    public string? SkinId { get; set; }
    public Dictionary<string, string>? MixPartSources { get; set; }
    public string? SourceModsDirectory { get; set; }
    public string? InstalledModsDirectory { get; set; }
    public string? UserProfilesDirectory { get; set; }
    public string? RemoteProfilesDirectory { get; set; }
    public List<string>? ProbeSkipHashes { get; set; }
    public List<string>? ExtraLibraryChainPaths { get; set; }
    public List<ExtraDllEntry>? ExternalDllEntries { get; set; }
    public int? TargetPid { get; set; }
    public bool ForceElevation { get; set; }
}

public sealed class ElevationService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly Dx12ModService _modService;

    public ElevationService(Dx12ModService modService)
    {
        _modService = modService;
    }

    public async Task<ModOperationResult> ExecuteAsync(WorkerRequest request, CancellationToken ct = default)
    {
        if (request.InstalledModsDirectory is null && !string.IsNullOrWhiteSpace(_modService.ConfiguredInstalledModsDirectory))
        {
            request.InstalledModsDirectory = _modService.ConfiguredInstalledModsDirectory;
        }

        if (string.IsNullOrWhiteSpace(request.UserProfilesDirectory) || string.IsNullOrWhiteSpace(request.RemoteProfilesDirectory))
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            request.UserProfilesDirectory ??= Path.Combine(localAppData, Dx12ModService.StoreFolder, "profiles-local");
            request.RemoteProfilesDirectory ??= Path.Combine(localAppData, Dx12ModService.StoreFolder, "profiles-remote");
        }

        var needsElev = request.ForceElevation
            || _modService.NeedsElevation(request.GameDirectory)
            || (!string.IsNullOrWhiteSpace(request.InstalledModsDirectory)
                && Dx12ModService.NeedsElevationForDirectory(request.InstalledModsDirectory))
            || (request.Action.Equals("migrate-mods", StringComparison.OrdinalIgnoreCase)
                && (Dx12ModService.NeedsElevationForDirectory(request.SourceModsDirectory)
                    || Dx12ModService.NeedsElevationForDirectory(request.InstalledModsDirectory)));

        if (!needsElev)
        {
            return await Task.Run(() => ExecuteDirectly(_modService, request), ct);
        }

        return await ExecuteElevatedWorkerAsync(request, ct);
    }

    public static ModOperationResult ExecuteDirectly(Dx12ModService service, WorkerRequest request)
    {
        try
        {
            return request.Action.ToLowerInvariant() switch
            {
                "install" => service.InstallZip(request.GameDirectory, request.Target ?? string.Empty, request.EnableAfterInstall, request.SourceUrl, request.PreviewImagePath, request.Notes, request.OverwriteExisting, request.AutoDisableConflictingMods),
                "enable" => service.SetModEnabled(request.GameDirectory, request.Target ?? string.Empty, enabled: true, autoDisableConflicts: request.AutoDisableConflictingMods),
                "disable" => service.SetModEnabled(request.GameDirectory, request.Target ?? string.Empty, enabled: false),
                "toggle" => service.ToggleMod(request.GameDirectory, request.Target ?? string.Empty, autoDisableConflicts: request.AutoDisableConflictingMods),
                "uninstall" => service.UninstallMod(request.GameDirectory, request.Target ?? string.Empty),
                "repair-v3" => service.RepairV3Gates(request.GameDirectory),
                "capture-mode-on" => service.SetCaptureMode(request.GameDirectory, enable: true, keepMods: request.KeepModsInCaptureMode),
                "capture-mode-off" => service.SetCaptureMode(request.GameDirectory, enable: false),
                "mod-keys-lock-on" => service.SetModKeysLocked(request.GameDirectory, locked: true),
                "mod-keys-lock-off" => service.SetModKeysLocked(request.GameDirectory, locked: false),
                "foreground-guard-on" => service.SetForegroundWindowGuard(request.GameDirectory, enabled: true),
                "foreground-guard-off" => service.SetForegroundWindowGuard(request.GameDirectory, enabled: false),
                "dx12-logging-debug" => service.SetVerboseDx12Logging(request.GameDirectory, enableDebug: true),
                "dx12-logging-warning" => service.SetVerboseDx12Logging(request.GameDirectory, enableDebug: false),
                "runtime-install" => new ProjectBunnyRuntimeService().InstallFromLocalSource(
                    request.GameDirectory,
                    request.Target ?? string.Empty,
                    request.InstalledModsDirectory),
                "runtime-uninstall" => new ProjectBunnyRuntimeService().UninstallRuntime(request.GameDirectory),
                "runtime-prepare-mod" => new ProjectBunnyRuntimeService().PrepareModLaunchRuntime(
                    request.GameDirectory,
                    request.InstalledModsDirectory),
                "runtime-restore-vanilla" => new ProjectBunnyRuntimeService().RestoreVanillaRuntime(request.GameDirectory),
                "update-meta" => service.UpdateModMetadata(request.GameDirectory, request.Target ?? string.Empty, request.ModName, request.Character, request.SourceUrl, request.Notes, request.PreviewImagePath),
                "apply-wardrobe" => new ModWardrobeService(service).ApplyVariables(
                    request.GameDirectory,
                    request.Target ?? string.Empty,
                    request.WardrobeVariables ?? new Dictionary<string, double>(),
                    request.PresetName,
                    request.SuppressInGameMenu,
                    request.TriggerHotReload),
                "save-preset" => new ModWardrobeService(service).SavePreset(
                    request.GameDirectory,
                    request.Target ?? string.Empty,
                    request.PresetName ?? string.Empty,
                    request.WardrobeVariables),
                "delete-preset" => new ModWardrobeService(service).DeletePreset(
                    request.GameDirectory,
                    request.Target ?? string.Empty,
                    request.PresetName ?? string.Empty),
                "create-mix" => new ModMixComposerService(service).CreateMix(
                    request.GameDirectory,
                    request.Character ?? string.Empty,
                    request.SkinId ?? "default",
                    request.MixPartSources ?? new Dictionary<string, string>(),
                    request.ModName ?? string.Empty,
                    request.EnableAfterInstall),
                "probe-skip" => service.SetProbeSkipHashes(
                    request.GameDirectory,
                    request.ProbeSkipHashes ?? [],
                    request.TriggerHotReload),
                "sync-extra-dlls" => DllInjectionService.SyncExtraLibrariesToIniFile(
                    Path.Combine(Path.GetFullPath(request.GameDirectory.Trim()), "d3dx.ini"),
                    request.ExtraLibraryChainPaths ?? []),
                "inject-extra-dlls" => ToOperationResult(new DllInjectionService()
                    .InjectExternalEntriesAsync(request.TargetPid ?? 0, request.ExternalDllEntries ?? [])
                    .GetAwaiter()
                    .GetResult()),
                "migrate-mods" => ToOperationResult(service.MigrateInstalledMods(
                    request.GameDirectory,
                    request.SourceModsDirectory ?? string.Empty,
                    request.InstalledModsDirectory ?? Dx12ModService.ResolveModsRoot(request.GameDirectory))),
                "migrate-shaders" => ToOperationResult(service.MigrateInstalledModsGlobalShaderHashes(
                    request.GameDirectory,
                    hotReload: request.TriggerHotReload,
                    catalogService: BuildCatalogServiceForRequest(request))),
                _ => new ModOperationResult(false, $"未知的操作类型：{request.Action}")
            };
        }
        catch (Exception ex)
        {
            return new ModOperationResult(false, ex.Message);
        }
    }

    private static ModOperationResult ToOperationResult(ModMigrationResult result) =>
        new(result.Success, result.Message, Warnings: result.Warnings);

    private static ModOperationResult ToOperationResult(InstalledModShaderMigrationResult result) =>
        new(result.Success, result.Message);

    private static ModOperationResult ToOperationResult(ProcessInjectionResult result) =>
        new(result.Success, result.Message, Warnings: result.Details);

    private static GlobalShaderCatalogService? BuildCatalogServiceForRequest(WorkerRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.UserProfilesDirectory) && string.IsNullOrWhiteSpace(request.RemoteProfilesDirectory))
        {
            return null;
        }

        return new GlobalShaderCatalogService(
            customLocalDirectory: request.UserProfilesDirectory,
            customRemoteDirectory: request.RemoteProfilesDirectory);
    }

    private static CharacterProfileService? BuildProfileServiceForRequest(WorkerRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.UserProfilesDirectory) && string.IsNullOrWhiteSpace(request.RemoteProfilesDirectory))
        {
            return null;
        }

        return new CharacterProfileService(
            userProfilesDirectory: request.UserProfilesDirectory,
            remoteProfilesDirectory: request.RemoteProfilesDirectory);
    }

    public static int RunWorkerEntrypoint(string requestJsonPath, string resultJsonPath)
    {
        ModOperationResult outcome;
        try
        {
            var reqJson = File.ReadAllText(requestJsonPath, Encoding.UTF8);
            var req = JsonSerializer.Deserialize<WorkerRequest>(reqJson, JsonOptions)
                ?? throw new InvalidOperationException("提权任务参数无效。");
            var service = new Dx12ModService(
                characterCatalogPath: req.CharacterCatalogPath,
                profileService: BuildProfileServiceForRequest(req),
                installedModsDirectory: req.InstalledModsDirectory);
            outcome = ExecuteDirectly(service, req);
        }
        catch (Exception ex)
        {
            outcome = new ModOperationResult(false, ex.Message);
        }

        File.WriteAllText(resultJsonPath, JsonSerializer.Serialize(outcome, JsonOptions), new UTF8Encoding(false));
        return outcome.Success ? 0 : 1;
    }

    private static async Task<ModOperationResult> ExecuteElevatedWorkerAsync(WorkerRequest request, CancellationToken ct)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"pbmm-elevated-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var reqPath = Path.Combine(tempDir, "request.json");
        var resPath = Path.Combine(tempDir, "result.json");

        try
        {
            await File.WriteAllTextAsync(reqPath, JsonSerializer.Serialize(request, JsonOptions), new UTF8Encoding(false), ct);
            var exePath = Environment.ProcessPath
                ?? throw new InvalidOperationException("无法确定当前可执行文件路径。");

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"--worker \"{reqPath}\" \"{resPath}\"",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("未能启动管理员提权进程。");
            await proc.WaitForExitAsync(ct);

            if (!File.Exists(resPath))
            {
                return new ModOperationResult(false, $"管理员操作进程异常退出（退出码 {proc.ExitCode}），未产生回执。");
            }

            var resJson = await File.ReadAllTextAsync(resPath, Encoding.UTF8, ct);
            return JsonSerializer.Deserialize<ModOperationResult>(resJson, JsonOptions)
                ?? new ModOperationResult(false, "管理员操作回执内容无效。");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new ModOperationResult(false, "已取消 Windows 管理员授权。");
        }
        catch (Exception ex)
        {
            return new ModOperationResult(false, $"提权执行失败：{ex.Message}");
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch
            {
                // Ignore temp cleanup failures.
            }
        }
    }
}
