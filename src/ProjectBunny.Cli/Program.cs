using System.Text;
using System.Text.Json;
using ProjectBunny.Core.GameBanana;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;

namespace ProjectBunny.Cli;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;

        if (args.Length == 3 && args[0] == "--worker")
        {
            return ElevationService.RunWorkerEntrypoint(args[1], args[2]);
        }

        RuntimeRegistryService.RegisterCurrentInstallation();

        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintHelp();
            return 0;
        }

        var jsonMode = args.Contains("--json", StringComparer.OrdinalIgnoreCase);
        var profileName = GetOption(args, "--profile");
        var isolatedSkills = HasFlag(args, "--isolated-skills");
        var resetProfile = HasFlag(args, "--reset-profile");

        var filteredArgs = StripGlobalOptions(args);
        if (filteredArgs.Length == 0 || filteredArgs[0] is "-h" or "--help" or "help")
        {
            PrintHelp();
            return 0;
        }

        SettingsService settingsService;
        try
        {
            settingsService = new SettingsService(profileName: profileName, isolatedSkills: isolatedSkills);
            if (resetProfile)
            {
                SettingsService.ResetIsolatedProfile(settingsService.Profile);
            }
        }
        catch (Exception ex)
        {
            return Fail(ex.Message, jsonMode);
        }

        var settings = settingsService.Load();

        try
        {
            var cmd = filteredArgs[0].ToLowerInvariant();
            var rest = filteredArgs[1..];
            return cmd switch
            {
                "status" => HandleStatus(rest, settings, jsonMode),
                "list" => HandleList(rest, settings, jsonMode),
                "install" => await HandleInstallAsync(rest, settings, jsonMode),
                "enable" => await HandleToggleStateAsync(rest, settings, "enable", jsonMode),
                "disable" => await HandleToggleStateAsync(rest, settings, "disable", jsonMode),
                "toggle" => await HandleToggleStateAsync(rest, settings, "toggle", jsonMode),
                "uninstall" => await HandleToggleStateAsync(rest, settings, "uninstall", jsonMode),
                "repair-v3" => await HandleRepairV3Async(rest, settings, jsonMode),
                "migrate-shaders" => HandleMigrateShaders(rest, settings, jsonMode),
                "capture-mode" => await HandleCaptureModeAsync(rest, settings, jsonMode),
                "lock-keys" => await HandleLockKeysAsync(rest, settings, jsonMode),
                "foreground-guard" => await HandleForegroundGuardAsync(rest, settings, jsonMode),
                "capture" => HandleCapture(rest, settings, jsonMode),
                "skin-probe" => HandleSkinProbe(rest, settings, jsonMode),
                "runtime" => await HandleRuntimeAsync(rest, settings, jsonMode),
                "install-path" => HandleInstallPath(jsonMode),
                "reload" => HandleReload(rest, settings, jsonMode),
                "launch" => HandleLaunch(rest, settings, jsonMode),
                "pending" => await HandlePendingAsync(rest, settings, jsonMode),
                "gb" => await HandleGameBananaAsync(rest, settings, jsonMode),
                "skill" => HandleSkill(rest, settingsService.Profile, jsonMode),
                "config" => HandleConfig(rest, settingsService, settings, jsonMode),
                "profile" => await HandleProfileAsync(rest, settings, jsonMode),
                "convert" => await HandleConvertAsync(rest, settings, jsonMode),
                "wardrobe" => await HandleWardrobeAsync(rest, settings, jsonMode),
                "explain" => HandleExplain(rest, settings, jsonMode),
                "diagnose" => HandleDiagnose(rest, settings, jsonMode),
                "mix" => await HandleMixAsync(rest, settings, jsonMode),
                "inject" => HandleInject(rest, settingsService, settings, jsonMode),
                "graphics" => HandleGraphics(rest, settingsService, settings, jsonMode),
                "mcp" => await McpServer.RunStdioAsync(settingsService),
                "corpus-audit" => HandleCorpusAudit(rest, settings, jsonMode),
                "v4-golden-gate" => HandleV4GoldenGate(rest, settings, jsonMode),
                _ => Fail($"未知命令：{cmd}。运行 pbmm --help 查看用法。", jsonMode)
            };
        }
        catch (Exception ex)
        {
            return Fail(ex.Message, jsonMode);
        }
    }

    private static int HandleStatus(string[] args, AppSettings settings, bool jsonMode)
    {
        var gameDir = GetOption(args, "--game") ?? settings.GameDirectory;
        var pendingDir = GetOption(args, "--pending-dir") ?? GetOption(args, "--dir") ?? settings.ResolvedPendingModsDirectory;

        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath, installedModsDirectory: settings.InstalledModsDirectory);
        var health = modService.InspectHealth(gameDir);
        var installedCount = 0;
        var enabledCount = 0;
        if (health.IsValid)
        {
            var mods = modService.ListMods(gameDir);
            installedCount = mods.Count;
            enabledCount = mods.Count(m => m.Enabled);
        }

        var staging = new StagingQueueService();
        var pendingAll = staging.ScanPendingMods(pendingDir);
        var pendingCount = pendingAll.Count(x => x.Status == PendingModStatus.Pending);

        var payload = new
        {
            success = true,
            health,
            installedCount,
            enabledCount,
            pendingDir,
            pendingTotalCount = pendingAll.Count,
            pendingWaitingCount = pendingCount
        };

        if (jsonMode)
        {
            WriteJson(payload);
        }
        else
        {
            Console.WriteLine($"游戏目录: {(string.IsNullOrEmpty(health.GameDirectory) ? "(未配置)" : health.GameDirectory)}");
            Console.WriteLine($"目录有效: {health.IsValid} | v3 门控: {health.HasNativePaletteGate} | 免重启探针: {(health.LiveSkinProbeSupported?.ToString() ?? "未知")} | 抓帧模式配置: {health.IsCaptureModeConfigured} | 运行中可抓帧: {(health.LiveFrameCaptureReady?.ToString() ?? "未知")} | 热重载就绪: {health.IsHotReloadReady}");
            Console.WriteLine($"Mod 按键锁定: {(health.LiveModKeysLocked ?? health.IsModKeysLockedConfigured)} (配置={health.IsModKeysLockedConfigured}) | 仅前台窗口响应按键: {(health.LiveCheckForegroundWindow ?? health.IsForegroundWindowGuardConfigured)} (配置={health.IsForegroundWindowGuardConfigured})");
            Console.WriteLine($"已安装 Mod: {installedCount}（已启用 {enabledCount}）");
            Console.WriteLine($"待转换目录: {pendingDir}（总计 {pendingAll.Count}，待转换 {pendingCount}）");
            if (health.Issues.Count > 0)
            {
                Console.WriteLine("诊断提示:");
                foreach (var issue in health.Issues) Console.WriteLine($"  - {issue}");
            }
        }
        return 0;
    }

    private static int HandleList(string[] args, AppSettings settings, bool jsonMode)
    {
        var gameDir = RequireGameDir(GetOption(args, "--game") ?? settings.GameDirectory);
        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath, installedModsDirectory: settings.InstalledModsDirectory);
        var mods = modService.ListMods(gameDir, settings.ResolvedPendingModsDirectory);

        if (jsonMode)
        {
            WriteJson(new { success = true, gameDirectory = gameDir, count = mods.Count, mods });
        }
        else
        {
            if (mods.Count == 0)
            {
                Console.WriteLine("当前没有已安装的 DX12 Mod。");
                return 0;
            }
            foreach (var m in mods)
            {
                var flag = m.Enabled ? "[ON ]" : "[OFF]";
                var v3 = m.IsV3PreSkin ? " [v3]" : string.Empty;
                Console.WriteLine($"{flag} {m.Character} | {m.Name}{v3} ({m.Id}) -> {m.IncludePath}");
            }
        }
        return 0;
    }

    private static async Task<int> HandleInstallAsync(string[] args, AppSettings settings, bool jsonMode)
    {
        var zipPath = GetPositional(args, 0);
        if (string.IsNullOrWhiteSpace(zipPath))
        {
            return Fail("缺少 DX12 ZIP 路径。用法：pbmm install <dx12.zip> [--game <dir>] [--enable] [--json]", jsonMode);
        }

        var gameDir = RequireGameDir(GetOption(args, "--game") ?? settings.GameDirectory);
        var enable = HasFlag(args, "--enable");
        var sourceUrl = GetOption(args, "--source-url");
        var previewPath = GetOption(args, "--preview");
        var notes = GetOption(args, "--notes");
        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath, installedModsDirectory: settings.InstalledModsDirectory);
        var elevation = new ElevationService(modService);

        var res = await elevation.ExecuteAsync(new WorkerRequest
        {
            Action = "install",
            GameDirectory = gameDir,
            Target = Path.GetFullPath(zipPath),
            EnableAfterInstall = enable,
            CharacterCatalogPath = settings.CharacterCatalogPath,
            SourceUrl = sourceUrl,
            PreviewImagePath = string.IsNullOrWhiteSpace(previewPath) ? null : Path.GetFullPath(previewPath),
            Notes = notes
        });

        OutputResult(res, jsonMode);
        return res.Success ? 0 : 1;
    }

    private static async Task<int> HandleToggleStateAsync(string[] args, AppSettings settings, string action, bool jsonMode)
    {
        var modId = GetPositional(args, 0);
        if (string.IsNullOrWhiteSpace(modId))
        {
            return Fail($"缺少 Mod ID。用法：pbmm {action} <modId> [--game <dir>] [--json]", jsonMode);
        }

        var gameDir = RequireGameDir(GetOption(args, "--game") ?? settings.GameDirectory);
        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath, installedModsDirectory: settings.InstalledModsDirectory);
        var elevation = new ElevationService(modService);

        var res = await elevation.ExecuteAsync(new WorkerRequest
        {
            Action = action,
            GameDirectory = gameDir,
            Target = modId,
            CharacterCatalogPath = settings.CharacterCatalogPath
        });

        OutputResult(res, jsonMode);
        return res.Success ? 0 : 1;
    }

    private static int HandleMigrateShaders(string[] args, AppSettings settings, bool jsonMode)
    {
        var gameDir = RequireGameDir(GetOption(args, "--game") ?? settings.GameDirectory);
        var noReload = HasFlag(args, "--no-reload");
        var modService = new Dx12ModService(
            characterCatalogPath: settings.CharacterCatalogPath,
            installedModsDirectory: settings.InstalledModsDirectory);

        var res = modService.MigrateInstalledModsGlobalShaderHashes(gameDir, hotReload: !noReload);
        if (jsonMode)
        {
            WriteJson(res);
        }
        else
        {
            Console.WriteLine(res.Message);
            foreach (var item in res.UpdatedMods)
            {
                Console.WriteLine($"  [MIGRATED] {item.ModId} ({item.ReplacedCount}处): {string.Join(", ", item.Replacements)}");
            }
        }
        return res.Success ? 0 : 1;
    }

    private static List<string> GetMultiOptions(string[] args, string name)
    {
        var values = new List<string>();
        var prefix = name + "=";
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                values.Add(args[++i]);
            }
            else if (args[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                values.Add(args[i][prefix.Length..]);
            }
        }
        return values;
    }

    private static async Task<int> HandleRepairV3Async(string[] args, AppSettings settings, bool jsonMode)
    {
        var gameDir = RequireGameDir(GetOption(args, "--game") ?? settings.GameDirectory);
        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath, installedModsDirectory: settings.InstalledModsDirectory);
        var elevation = new ElevationService(modService);

        var res = await elevation.ExecuteAsync(new WorkerRequest
        {
            Action = "repair-v3",
            GameDirectory = gameDir,
            CharacterCatalogPath = settings.CharacterCatalogPath
        });

        OutputResult(res, jsonMode);
        return res.Success ? 0 : 1;
    }

    private static async Task<int> HandleLockKeysAsync(string[] args, AppSettings settings, bool jsonMode)
    {
        var sub = (GetPositional(args, 0) ?? "status").ToLowerInvariant();
        var gameDir = RequireGameDir(GetOption(args, "--game") ?? settings.GameDirectory);
        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath, installedModsDirectory: settings.InstalledModsDirectory);

        if (sub is "status" or "get")
        {
            var health = modService.InspectHealth(gameDir);
            var effectiveLocked = health.LiveModKeysLocked ?? health.IsModKeysLockedConfigured;
            var payload = new
            {
                success = true,
                gameDirectory = health.GameDirectory,
                configuredLocked = health.IsModKeysLockedConfigured,
                liveLocked = health.LiveModKeysLocked,
                effectiveLocked,
                runningGamePids = health.RunningGamePids
            };
            if (jsonMode)
            {
                WriteJson(payload);
            }
            else
            {
                Console.WriteLine($"Mod 按键锁定状态: {(effectiveLocked ? "已锁定" : "未锁定")} (d3dx.ini={health.IsModKeysLockedConfigured}, 运行中={health.LiveModKeysLocked?.ToString() ?? "未运行/未知"})");
            }
            return 0;
        }

        var enableLock = sub switch
        {
            "on" or "enable" or "lock" or "1" or "true" => (bool?)true,
            "off" or "disable" or "unlock" or "0" or "false" => (bool?)false,
            _ => null
        };
        if (enableLock is null)
        {
            return Fail("用法：pbmm lock-keys <status|on|off> [--game <dir>] [--json]", jsonMode);
        }

        var elevation = new ElevationService(modService);
        var res = await elevation.ExecuteAsync(new WorkerRequest
        {
            Action = enableLock.Value ? "mod-keys-lock-on" : "mod-keys-lock-off",
            GameDirectory = gameDir,
            CharacterCatalogPath = settings.CharacterCatalogPath
        });
        OutputResult(res, jsonMode);
        return res.Success ? 0 : 1;
    }

    private static async Task<int> HandleForegroundGuardAsync(string[] args, AppSettings settings, bool jsonMode)
    {
        var sub = (GetPositional(args, 0) ?? "status").ToLowerInvariant();
        var gameDir = RequireGameDir(GetOption(args, "--game") ?? settings.GameDirectory);
        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath, installedModsDirectory: settings.InstalledModsDirectory);

        if (sub is "status" or "get")
        {
            var health = modService.InspectHealth(gameDir);
            var payload = new
            {
                success = true,
                gameDirectory = health.GameDirectory,
                configured = health.IsForegroundWindowGuardConfigured,
                live = health.LiveCheckForegroundWindow,
                runningGamePids = health.RunningGamePids
            };
            if (jsonMode)
            {
                WriteJson(payload);
            }
            else
            {
                Console.WriteLine($"仅前台窗口响应按键: {(health.IsForegroundWindowGuardConfigured ? "已开启" : "未开启")} (运行中={health.LiveCheckForegroundWindow?.ToString() ?? "未运行/未知"})");
            }
            return 0;
        }

        var enable = sub switch
        {
            "on" or "enable" or "1" or "true" => (bool?)true,
            "off" or "disable" or "0" or "false" => (bool?)false,
            _ => null
        };
        if (enable is null)
        {
            return Fail("用法：pbmm foreground-guard <status|on|off> [--game <dir>] [--json]", jsonMode);
        }

        var elevation = new ElevationService(modService);
        var res = await elevation.ExecuteAsync(new WorkerRequest
        {
            Action = enable.Value ? "foreground-guard-on" : "foreground-guard-off",
            GameDirectory = gameDir,
            CharacterCatalogPath = settings.CharacterCatalogPath
        });
        OutputResult(res, jsonMode);
        return res.Success ? 0 : 1;
    }

    private static async Task<int> HandleCaptureModeAsync(string[] args, AppSettings settings, bool jsonMode)
    {
        var sub = (GetPositional(args, 0) ?? "status").ToLowerInvariant();
        var gameDir = RequireGameDir(GetOption(args, "--game") ?? settings.GameDirectory);
        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath, installedModsDirectory: settings.InstalledModsDirectory);

        if (sub is "status" or "get")
        {
            var health = modService.InspectHealth(gameDir);
            var payload = new
            {
                success = true,
                gameDirectory = health.GameDirectory,
                isCaptureModeConfigured = health.IsCaptureModeConfigured,
                hasNativePaletteGate = health.HasNativePaletteGate,
                hasReserveDirectDrawSlots = health.HasReserveDirectDrawSlots,
                hasHuntingEnabled = health.HasHuntingEnabled,
                activeModCount = health.ActiveModCount,
                suspendedCaptureModCount = health.SuspendedCaptureModCount,
                runningGamePids = health.RunningGamePids,
                liveFrameCaptureReady = health.LiveFrameCaptureReady,
                liveSkinProbeSupported = health.LiveSkinProbeSupported,
                requiresRestart = health.RequiresRestartForGateChange
            };
            if (jsonMode)
            {
                WriteJson(payload);
            }
            else
            {
                Console.WriteLine($"抓帧模式配置 (d3dx.ini): {(health.IsCaptureModeConfigured ? "已开启 (NativePaletteViews=0, ReserveSlots=0)" : "已关闭 (NativePaletteViews=1, ReserveSlots=1)")}");
                Console.WriteLine($"Hunting 配置: {(health.HasHuntingEnabled ? "已启用" : "未启用")} | 当前挂载 Mod: {health.ActiveModCount} | 已暂挂待恢复 Mod: {health.SuspendedCaptureModCount}");
                if (health.RunningGamePids.Count > 0)
                {
                    var liveText = health.LiveFrameCaptureReady switch
                    {
                        true => "已生效（当前可直接抓帧）",
                        false => "未生效（当前为 v3 性能模式）",
                        null => "未知（管道未返回 STAGE_GATES）"
                    };
                    Console.WriteLine($"运行中进程 (PID {string.Join(",", health.RunningGamePids)}): {liveText} | 免重启蒙皮探针: {(health.LiveSkinProbeSupported == true ? "已就绪" : health.LiveSkinProbeSupported == false ? "不支持（旧版 DLL）" : "未知")}");
                    if (health.RequiresRestartForGateChange)
                    {
                        Console.WriteLine("提示: 配置与当前运行进程不一致，需重启游戏使新门控生效。");
                    }
                }
            }
            return 0;
        }

        if (sub is not ("on" or "off" or "enable" or "disable"))
        {
            return Fail("用法：pbmm capture-mode <status|on|off> [--game <dir>] [--json]", jsonMode);
        }

        var enable = sub is "on" or "enable";
        var keepMods = HasFlag(args, "--keep-mods");
        var elevation = new ElevationService(modService);
        var res = await elevation.ExecuteAsync(new WorkerRequest
        {
            Action = enable ? "capture-mode-on" : "capture-mode-off",
            GameDirectory = gameDir,
            KeepModsInCaptureMode = keepMods,
            CharacterCatalogPath = settings.CharacterCatalogPath
        });

        var after = modService.InspectHealth(gameDir);
        if (jsonMode)
        {
            WriteJson(new
            {
                success = res.Success,
                message = res.Message,
                warnings = res.Warnings,
                isCaptureModeConfigured = after.IsCaptureModeConfigured,
                hasNativePaletteGate = after.HasNativePaletteGate,
                hasReserveDirectDrawSlots = after.HasReserveDirectDrawSlots,
                hasHuntingEnabled = after.HasHuntingEnabled,
                activeModCount = after.ActiveModCount,
                suspendedCaptureModCount = after.SuspendedCaptureModCount,
                runningGamePids = after.RunningGamePids,
                liveFrameCaptureReady = after.LiveFrameCaptureReady,
                requiresRestart = after.RequiresRestartForGateChange || after.RunningGamePids.Count > 0
            });
        }
        else
        {
            OutputResult(res, jsonMode: false);
        }
        return res.Success ? 0 : 1;
    }

    private static int HandleReload(string[] args, AppSettings settings, bool jsonMode)
    {
        var gameDir = RequireGameDir(GetOption(args, "--game") ?? settings.GameDirectory);
        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath, installedModsDirectory: settings.InstalledModsDirectory);
        var res = modService.TriggerHotReload(gameDir);
        OutputResult(res, jsonMode);
        return res.Success ? 0 : 1;
    }

    private static int HandleCapture(string[] args, AppSettings settings, bool jsonMode)
    {
        var gameDir = RequireGameDir(GetOption(args, "--game") ?? settings.GameDirectory);
        var metadataOnly = HasFlag(args, "--metadata");
        var timeoutStr = GetOption(args, "--timeout");
        var timeoutSeconds = int.TryParse(timeoutStr, out var parsed) ? parsed : 35;

        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath, installedModsDirectory: settings.InstalledModsDirectory);
        var res = modService.CaptureFrame(gameDir, metadataOnly, timeoutSeconds);
        if (jsonMode)
        {
            WriteJson(res);
        }
        else
        {
            Console.WriteLine(res.Message);
        }
        return res.Success ? 0 : 1;
    }

    private static int HandleSkinProbe(string[] args, AppSettings settings, bool jsonMode)
    {
        var gameDir = RequireGameDir(GetOption(args, "--game") ?? settings.GameDirectory);
        var framesStr = GetOption(args, "--frames");
        var frames = int.TryParse(framesStr, out var parsedFrames) ? parsedFrames : 2;
        var timeoutStr = GetOption(args, "--timeout");
        var timeoutSeconds = int.TryParse(timeoutStr, out var parsedTimeout) ? parsedTimeout : 20;
        var outPath = GetOption(args, "--out");
        var includeRaw = HasFlag(args, "--include-raw");

        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath, installedModsDirectory: settings.InstalledModsDirectory);
        var res = modService.CaptureSkinProbe(gameDir, frames, timeoutSeconds, outPath);
        if (jsonMode)
        {
            if (includeRaw)
            {
                WriteJson(res);
            }
            else
            {
                WriteJson(new
                {
                    success = res.Success,
                    state = res.State,
                    probeId = res.ProbeId,
                    pid = res.Pid,
                    framesCaptured = res.FramesCaptured,
                    preskinCount = res.PreskinCount,
                    drawCount = res.DrawCount,
                    linkedDrawCount = res.LinkedDrawCount,
                    shaderLayoutCount = res.ShaderLayoutCount,
                    nativePaletteViews = res.NativePaletteViews,
                    savedJsonPath = res.SavedJsonPath,
                    message = res.Message
                });
            }
        }
        else
        {
            Console.WriteLine(res.Message);
            if (!string.IsNullOrWhiteSpace(res.SavedJsonPath))
            {
                Console.WriteLine($"已保存至: {res.SavedJsonPath}");
            }
        }
        return res.Success ? 0 : 1;
    }

    private static int HandleInstallPath(bool jsonMode)
    {
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var (success, alreadyPresent, message) = RuntimeRegistryService.AddDirectoryToUserPath(baseDir);
        if (jsonMode)
        {
            WriteJson(new { success, alreadyPresent, directory = baseDir, message });
        }
        else
        {
            Console.WriteLine(message);
        }
        return success ? 0 : 1;
    }

    private static async Task<int> HandleRuntimeAsync(string[] args, AppSettings settings, bool jsonMode)
    {
        var sub = (GetPositional(args, 0) ?? "status").ToLowerInvariant();
        var gameDir = RequireGameDir(GetOption(args, "--game") ?? settings.GameDirectory);
        var runtimeService = new ProjectBunnyRuntimeService();

        if (sub is "status" or "get")
        {
            var info = runtimeService.InspectStatus(gameDir, settings.ResolvedRuntimeDownloadUrl);
            if (jsonMode)
            {
                WriteJson(new { success = true, runtime = info });
            }
            else
            {
                Console.WriteLine($"游戏目录: {info.GameDirectory}");
                Console.WriteLine($"已安装 d3d12.dll: {info.IsInstalled} ({info.InstalledDllKind}) | d3dx.ini: {info.HasD3dxIni} | 需安装/替换: {info.NeedsInstallOrReplace}");
                if (info.IsInstalled && !string.IsNullOrEmpty(info.InstalledDllSha256))
                {
                    Console.WriteLine($"已装版本 SHA-256: {info.InstalledDllSha256} ({info.InstalledDllSize / 1024.0 / 1024.0:F2} MB)");
                }
                Console.WriteLine($"内置离线运行时: {(info.HasBundledRuntime ? $"可用 ({info.BundledRuntimeVersion ?? info.BundledRuntimeSha256?[..12]})" : "未内置")}");
                Console.WriteLine($"在线下载地址: {info.DownloadUrl}");
            }
            return 0;
        }

        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath, installedModsDirectory: settings.InstalledModsDirectory);
        var elevation = new ElevationService(modService);

        if (sub == "uninstall")
        {
            var res = await elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "runtime-uninstall",
                GameDirectory = gameDir,
                CharacterCatalogPath = settings.CharacterCatalogPath
            });
            OutputResult(res, jsonMode);
            return res.Success ? 0 : 1;
        }

        if (sub == "install")
        {
            var source = GetOption(args, "--source") ?? GetPositional(args, 1);
            var useBundled = HasFlag(args, "--bundled");
            var useOnline = HasFlag(args, "--online");
            string? tempFileToDelete = null;

            try
            {
                string localFile;
                if (!string.IsNullOrWhiteSpace(source))
                {
                    if (source.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                        || source.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    {
                        var (downloaded, _) = await runtimeService.DownloadRuntimeToTempAsync(source, settings.HttpProxy, proxyMode: settings.ResolvedProxyMode);
                        localFile = downloaded;
                        tempFileToDelete = downloaded;
                    }
                    else
                    {
                        localFile = Path.GetFullPath(source);
                    }
                }
                else if (useOnline)
                {
                    var (downloaded, _) = await runtimeService.DownloadRuntimeToTempAsync(settings.ResolvedRuntimeDownloadUrl, settings.HttpProxy, proxyMode: settings.ResolvedProxyMode);
                    localFile = downloaded;
                    tempFileToDelete = downloaded;
                }
                else
                {
                    var bundled = runtimeService.FindBundledRuntimeSource();
                    if (!string.IsNullOrWhiteSpace(bundled))
                    {
                        localFile = bundled;
                    }
                    else if (!useBundled)
                    {
                        var (downloaded, _) = await runtimeService.DownloadRuntimeToTempAsync(settings.ResolvedRuntimeDownloadUrl, settings.HttpProxy, proxyMode: settings.ResolvedProxyMode);
                        localFile = downloaded;
                        tempFileToDelete = downloaded;
                    }
                    else
                    {
                        return Fail("未找到内置 runtime\\d3d12.dll，请传入 --online 或 --source <dll/zip/url>。", jsonMode);
                    }
                }

                var res = await elevation.ExecuteAsync(new WorkerRequest
                {
                    Action = "runtime-install",
                    GameDirectory = gameDir,
                    Target = localFile,
                    CharacterCatalogPath = settings.CharacterCatalogPath
                });
                OutputResult(res, jsonMode);
                return res.Success ? 0 : 1;
            }
            finally
            {
                if (!string.IsNullOrEmpty(tempFileToDelete))
                {
                    try
                    {
                        var parent = Path.GetDirectoryName(tempFileToDelete);
                        if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                        {
                            Directory.Delete(parent, recursive: true);
                        }
                    }
                    catch
                    {
                        // Ignore temp cleanup.
                    }
                }
            }
        }

        return Fail("用法：pbmm runtime <status|install|uninstall> [--bundled|--online|--source <dll/zip/url>] [--game <dir>] [--json]", jsonMode);
    }

    private static int HandleLaunch(string[] args, AppSettings settings, bool jsonMode)
    {
        var gameDir = RequireGameDir(GetOption(args, "--game") ?? settings.GameDirectory);
        var launchArgs = GetOption(args, "--args") ?? settings.GameLaunchArguments;
        var asAdmin = HasFlag(args, "--admin") || settings.LaunchGameAsAdmin;
        var forceD3d12 = !HasFlag(args, "--no-d3d12") && settings.ForceD3d12Launch;
        var launcher = new GameLauncherService();
        var res = launcher.LaunchGame(gameDir, launchArgs, asAdmin, forceD3d12);

        if (jsonMode)
        {
            WriteJson(res);
        }
        else
        {
            Console.WriteLine(res.Message);
        }
        return res.Success ? 0 : 1;
    }

    private static async Task<int> HandlePendingAsync(string[] args, AppSettings settings, bool jsonMode)
    {
        if (args.Length == 0)
        {
            return Fail("缺少 pending 子命令（list / import / mark / prompt）。", jsonMode);
        }

        var sub = args[0].ToLowerInvariant();
        var rest = args[1..];
        var pendingDir = GetOption(rest, "--dir") ?? GetOption(rest, "--pending-dir") ?? settings.ResolvedPendingModsDirectory;
        var staging = new StagingQueueService();

        switch (sub)
        {
            case "list":
            {
                var status = GetOption(rest, "--status");
                var items = staging.ScanPendingMods(pendingDir, status);
                if (jsonMode)
                {
                    WriteJson(new { success = true, pendingDirectory = pendingDir, count = items.Count, items });
                }
                else
                {
                    if (items.Count == 0)
                    {
                        Console.WriteLine($"待转换目录 ({pendingDir}) 当前为空。");
                        return 0;
                    }
                    foreach (var item in items)
                    {
                        Console.WriteLine($"[{item.Status,-9}] {item.Id} | {item.Character} | {item.Name} ({item.FormattedSize})");
                        if (!string.IsNullOrEmpty(item.ArchivePath))
                        {
                            Console.WriteLine($"            Archive: {item.ArchivePath}");
                        }
                    }
                }
                return 0;
            }
            case "import":
            {
                var srcArchive = GetPositional(rest, 0);
                if (string.IsNullOrWhiteSpace(srcArchive))
                {
                    return Fail("用法：pbmm pending import <dx11.zip|7z|rar> [--name \"<name>\"] [--character <idOrName>] [--author \"<author>\"] [--source-url <url>] [--preview <imgPath>] [--notes \"<text>\"] [--dir <dir>]", jsonMode);
                }

                var inspection = new Dx11AutoConverterService().InspectPackageForStaging(srcArchive);
                var entry = await staging.ImportLocalPackageAsync(
                    pendingDir,
                    new LocalPendingImportRequest(
                        SourceArchivePath: srcArchive,
                        Name: GetOption(rest, "--name") ?? inspection.SuggestedName,
                        Character: GetOption(rest, "--character") ?? inspection.SuggestedCharacterId ?? inspection.SuggestedCharacterNameEn,
                        Submitter: GetOption(rest, "--author") ?? inspection.SuggestedAuthor,
                        ProfileUrl: GetOption(rest, "--source-url") ?? inspection.SuggestedSourceUrl,
                        Notes: GetOption(rest, "--notes") ?? inspection.SuggestedNotes,
                        PreviewImagePath: GetOption(rest, "--preview"),
                        PreviewImageBytes: inspection.EmbeddedPreviewBytes,
                        PreviewImageExtension: inspection.EmbeddedPreviewExtension));

                if (jsonMode)
                {
                    WriteJson(new
                    {
                        success = true,
                        entry,
                        autoMatchedCharacterId = inspection.SuggestedCharacterId,
                        readiness = inspection.Preflight.Readiness.ToString(),
                        matchedSkin = inspection.Preflight.MatchedSkin
                    });
                }
                else
                {
                    Console.WriteLine($"已导入待转换队列：{entry.Name} [{entry.Character}] -> {entry.FolderPath}");
                }
                return 0;
            }
            case "mark":
            {
                var target = GetPositional(rest, 0);
                var status = GetOption(rest, "--status");
                if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(status))
                {
                    return Fail("用法：pbmm pending mark <id-or-folder> --status <pending|converted|installed> [--output-zip <path>] [--installed-id <id>]", jsonMode);
                }

                var outputZip = GetOption(rest, "--output-zip");
                var installedId = GetOption(rest, "--installed-id");
                var updated = await staging.UpdateStatusAsync(pendingDir, target, status, outputZip, installedId);
                if (jsonMode)
                {
                    WriteJson(new { success = true, item = updated });
                }
                else
                {
                    Console.WriteLine($"已更新状态：{updated.Name} -> {updated.Status}");
                }
                return 0;
            }
            case "prompt":
            {
                var target = GetPositional(rest, 0);
                if (string.IsNullOrWhiteSpace(target))
                {
                    return Fail("用法：pbmm pending prompt <id-or-folder> [--dir <dir>]", jsonMode);
                }
                var entry = staging.FindEntry(pendingDir, target)
                    ?? throw new InvalidOperationException($"找不到待转换项：{target}");
                var prompt = StagingQueueService.BuildAiPortingPrompt(entry);
                if (jsonMode)
                {
                    WriteJson(new { success = true, id = entry.Id, prompt });
                }
                else
                {
                    Console.WriteLine(prompt);
                }
                return 0;
            }
            default:
                return Fail($"未知 pending 子命令：{sub}", jsonMode);
        }
    }

    private static async Task<int> HandleGameBananaAsync(string[] args, AppSettings settings, bool jsonMode)
    {
        if (args.Length == 0)
        {
            return Fail("缺少 gb 子命令（categories / list / search / detail / download）。", jsonMode);
        }

        var sub = args[0].ToLowerInvariant();
        var rest = args[1..];
        using var client = new GameBananaApiClient(settings.HttpProxy, proxyMode: settings.ResolvedProxyMode);

        switch (sub)
        {
            case "categories":
            {
                var parentStr = GetOption(rest, "--parent");
                IReadOnlyList<GbCategory> cats = int.TryParse(parentStr, out var parentId)
                    ? await client.GetSubCategoriesAsync(parentId)
                    : await client.GetRootCategoriesAsync();
                if (jsonMode)
                {
                    WriteJson(new { success = true, count = cats.Count, categories = cats });
                }
                else
                {
                    foreach (var c in cats) Console.WriteLine($"{c.Id,6} | {c.Name} ({c.ItemCount})");
                }
                return 0;
            }
            case "list":
            {
                var catId = int.TryParse(GetOption(rest, "--category"), out var c) ? c : (int?)null;
                var sort = GetOption(rest, "--sort") ?? settings.DefaultSort;
                var page = int.TryParse(GetOption(rest, "--page"), out var p) ? p : 1;
                var perPage = int.TryParse(GetOption(rest, "--per-page") ?? GetOption(rest, "--limit"), out var pp) ? pp : 15;
                var res = await client.GetModsAsync(new GbQueryOptions(CategoryId: catId, Sort: sort, Page: page, PerPage: perPage));
                OutputModList(res, jsonMode);
                return 0;
            }
            case "search":
            {
                var query = GetPositional(rest, 0);
                if (string.IsNullOrWhiteSpace(query))
                {
                    return Fail("用法：pbmm gb search <keyword> [--order best_match|popularity|date|views] [--page N] [--limit N] [--json]", jsonMode);
                }
                var order = GetOption(rest, "--order") ?? "best_match";
                var page = int.TryParse(GetOption(rest, "--page"), out var p) ? p : 1;
                var perPage = int.TryParse(GetOption(rest, "--per-page") ?? GetOption(rest, "--limit"), out var pp) ? pp : 15;
                var res = await client.GetModsAsync(new GbQueryOptions(SearchQuery: query, SearchOrder: order, Page: page, PerPage: perPage));
                OutputModList(res, jsonMode);
                return 0;
            }
            case "detail":
            {
                var idStr = GetPositional(rest, 0);
                if (!long.TryParse(idStr, out var modId))
                {
                    return Fail("用法：pbmm gb detail <modId> [--json]", jsonMode);
                }
                var detail = await client.GetModDetailAsync(modId);
                if (jsonMode)
                {
                    WriteJson(new { success = true, mod = detail });
                }
                else
                {
                    Console.WriteLine($"{detail.Name} (ID: {detail.Id})");
                    Console.WriteLine($"分类: {detail.RootCategoryName} / {detail.DisplayCategory} | 作者: {detail.SubmitterName} | 赞: {detail.LikeCount}");
                    Console.WriteLine($"链接: {detail.ProfileUrl}");
                    Console.WriteLine("文件列表:");
                    foreach (var f in detail.Files)
                    {
                        Console.WriteLine($"  - [{f.Id}] {f.FileName} ({f.FormattedSize}) {(f.IsArchived ? "[Archived]" : "")}");
                    }
                }
                return 0;
            }
            case "download":
            {
                var idStr = GetPositional(rest, 0);
                if (!long.TryParse(idStr, out var modId))
                {
                    return Fail("用法：pbmm gb download <modId> [--file-id <id>] [--dir <pendingDir>] [--json]", jsonMode);
                }
                var pendingDir = GetOption(rest, "--dir") ?? GetOption(rest, "--pending-dir") ?? settings.ResolvedPendingModsDirectory;
                var detail = await client.GetModDetailAsync(modId);
                if (detail.Files.Count == 0)
                {
                    return Fail($"Mod {modId} 没有可下载的文件。", jsonMode);
                }

                GbModFile? selectedFile = null;
                var fileIdStr = GetOption(rest, "--file-id");
                if (long.TryParse(fileIdStr, out var fileId))
                {
                    selectedFile = detail.Files.FirstOrDefault(f => f.Id == fileId)
                        ?? throw new InvalidOperationException($"Mod {modId} 中找不到文件 ID {fileId}。");
                }
                else
                {
                    selectedFile = detail.Files.FirstOrDefault(f => !f.IsArchived) ?? detail.Files[0];
                }

                var progress = jsonMode
                    ? null
                    : new Progress<DownloadProgressInfo>(info =>
                    {
                        Console.Error.Write($"\r{info.StageMessage} {info.Percentage:F1}% ({GbModFile.FormatBytes(info.BytesReceived)})    ");
                    });

                var result = await client.DownloadModFileAsync(
                    detail,
                    selectedFile,
                    pendingDir,
                    progress,
                    threadCount: settings.ResolvedDownloadThreadCount);
                if (!jsonMode) Console.Error.WriteLine();

                if (jsonMode)
                {
                    WriteJson(new { success = true, modId = detail.Id, modName = detail.Name, character = detail.DisplayCategory, file = selectedFile.FileName, download = result });
                }
                else
                {
                    Console.WriteLine($"下载完成：{result.ArchivePath}");
                    Console.WriteLine($"元数据：{result.MetaPath}");
                }
                return 0;
            }
            default:
                return Fail($"未知 gb 子命令：{sub}", jsonMode);
        }
    }

    private static int HandleSkill(string[] args, ProfilePaths profile, bool jsonMode)
    {
        if (args.Length == 0)
        {
            return Fail("缺少 skill 子命令（list / install-bundled / install / export / uninstall）。", jsonMode);
        }

        var sub = args[0].ToLowerInvariant();
        var rest = args[1..];
        var targetRoot = GetOption(rest, "--agents-dir");
        var skillsRoot = !string.IsNullOrWhiteSpace(targetRoot)
            ? Path.Combine(targetRoot, "skills")
            : profile.IsolatedSkillsRoot;
        var installer = new SkillInstallerService(customSkillsRoot: skillsRoot);

        switch (sub)
        {
            case "list":
            {
                var bundled = installer.ListBundledSkills();
                var installed = installer.ListInstalledSkills();
                if (jsonMode)
                {
                    WriteJson(new { success = true, skillsRoot = installer.SkillsRoot, bundled, installed });
                }
                else
                {
                    Console.WriteLine($"目标目录: {installer.SkillsRoot}");
                    Console.WriteLine($"内置 Skill ({bundled.Count}):");
                    foreach (var b in bundled)
                    {
                        var st = !b.IsInstalled ? "未安装" : (b.IsUpToDate ? "已安装(最新)" : "已安装(可更新)");
                        Console.WriteLine($"  - {b.Name} [{st}] ({b.FileCount} 文件)");
                    }
                    Console.WriteLine($"已安装 Skill ({installed.Count}):");
                    foreach (var s in installed)
                    {
                        Console.WriteLine($"  - {s.Name} ({s.FileCount} 文件) -> {s.InstallPath}");
                    }
                }
                return 0;
            }
            case "install-bundled":
            {
                var name = GetPositional(rest, 0) ?? SkillInstallerService.DefaultBundledSkillName;
                var res = installer.InstallBundledSkill(name, overwrite: true);
                OutputSkillResult(res, jsonMode);
                return res.Success ? 0 : 1;
            }
            case "install":
            {
                var src = GetPositional(rest, 0);
                if (string.IsNullOrWhiteSpace(src))
                {
                    return Fail("用法：pbmm skill install <skill-zip-or-dir> [--no-overwrite] [--json]", jsonMode);
                }
                var overwrite = !HasFlag(rest, "--no-overwrite");
                var res = installer.InstallSkillFromSource(src, overwrite);
                OutputSkillResult(res, jsonMode);
                return res.Success ? 0 : 1;
            }
            case "export":
            {
                var name = GetPositional(rest, 0);
                var outZip = GetPositional(rest, 1);
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(outZip))
                {
                    return Fail("用法：pbmm skill export <skillName> <output.zip> [--json]", jsonMode);
                }
                var res = installer.ExportSkillToZip(name, outZip);
                OutputSkillResult(res, jsonMode);
                return res.Success ? 0 : 1;
            }
            case "uninstall":
            {
                var name = GetPositional(rest, 0);
                if (string.IsNullOrWhiteSpace(name))
                {
                    return Fail("用法：pbmm skill uninstall <skillName> [--json]", jsonMode);
                }
                var res = installer.UninstallSkill(name);
                OutputSkillResult(res, jsonMode);
                return res.Success ? 0 : 1;
            }
            default:
                return Fail($"未知 skill 子命令：{sub}", jsonMode);
        }
    }

    private static void OutputSkillResult(SkillOperationResult res, bool jsonMode)
    {
        if (jsonMode)
        {
            WriteJson(res);
        }
        else
        {
            if (res.Success) Console.WriteLine(res.Message);
            else Console.Error.WriteLine("错误: " + res.Message);
        }
    }

    private static int HandleConfig(string[] args, SettingsService settingsService, AppSettings settings, bool jsonMode)
    {
        if (args.Length == 0 || args[0].Equals("get", StringComparison.OrdinalIgnoreCase))
        {
            if (jsonMode)
            {
                WriteJson(new { success = true, settingsPath = settingsService.SettingsPath, settings });
            }
            else
            {
                Console.WriteLine($"配置文件: {settingsService.SettingsPath}");
                Console.WriteLine($"GameDirectory: {settings.GameDirectory}");
                Console.WriteLine($"InstalledModsDirectory: {(string.IsNullOrWhiteSpace(settings.InstalledModsDirectory) ? "(default) " + settings.ResolveInstalledModsDirectory() : settings.InstalledModsDirectory)}");
                Console.WriteLine($"PendingModsDirectory: {settings.ResolvedPendingModsDirectory}");
                Console.WriteLine($"GameLaunchArguments: {settings.GameLaunchArguments}");
                Console.WriteLine($"LaunchGameAsAdmin: {settings.LaunchGameAsAdmin}");
                Console.WriteLine($"Language: {settings.Language} (resolved: {LocalizationHelper.ResolveLanguage(settings.Language)})");
                Console.WriteLine($"NsfwFilterMode: {settings.NsfwFilterMode}");
                Console.WriteLine($"ProxyMode: {settings.ResolvedProxyMode}");
                Console.WriteLine($"HttpProxy: {settings.HttpProxy}");
                Console.WriteLine($"EffectiveProxy: {NetworkProxyHelper.DescribeEffectiveProxy(settings.ResolvedProxyMode, settings.HttpProxy)}");
                Console.WriteLine($"AutoRestoreVanillaOnExit: {settings.AutoRestoreVanillaOnExit}");
                Console.WriteLine($"ForceD3d12Launch: {settings.ForceD3d12Launch}");
                Console.WriteLine($"AutoDisableConflictingMods: {settings.AutoDisableConflictingMods}");
                Console.WriteLine($"DeletePendingAfterImport: {settings.DeletePendingAfterImport}");
                Console.WriteLine($"AutoCheckV3Gate: {settings.AutoCheckV3Gate}");
                Console.WriteLine($"ConverterEngineMode: {settings.ResolvedConverterEngineMode}");
                Console.WriteLine($"TextureCompressionMode: {settings.ResolvedTextureCompressionModeKey}");
                Console.WriteLine($"Theme: {settings.Theme}");
                Console.WriteLine($"DefaultSort: {settings.DefaultSort}");
                Console.WriteLine($"ItemsPerPage: {settings.ItemsPerPage}");
                Console.WriteLine($"DownloadThreadCount: {settings.ResolvedDownloadThreadCount}");
                Console.WriteLine($"EnableCrashReportPrompt: {settings.EnableCrashReportPrompt}");
                Console.WriteLine($"ExtensionDownloadSource: {settings.ResolvedExtensionDownloadSource}");
                Console.WriteLine($"EnableExtensionOverlayChinese: {settings.EnableExtensionOverlayChinese}");
                Console.WriteLine($"ActiveGraphicsRouteId: {settings.ActiveGraphicsRouteId}");
                Console.WriteLine($"MultiFrameGen: {settings.MultiFrameGen}");
            }
            return 0;
        }

        if (args[0].Equals("set", StringComparison.OrdinalIgnoreCase))
        {
            var rest = args[1..];
            var game = GetOption(rest, "--game");
            if (game is not null) settings.GameDirectory = game;
            var modsDir = GetOption(rest, "--mods-dir");
            if (modsDir is not null) settings.InstalledModsDirectory = modsDir.Trim();
            var pending = GetOption(rest, "--pending-dir") ?? GetOption(rest, "--dir");
            if (pending is not null) settings.PendingModsDirectory = pending;
            var launchArgs = GetOption(rest, "--launch-args");
            if (launchArgs is not null) settings.GameLaunchArguments = launchArgs;
            var admin = GetOption(rest, "--launch-admin");
            if (bool.TryParse(admin, out var bAdmin)) settings.LaunchGameAsAdmin = bAdmin;
            var nsfw = GetOption(rest, "--nsfw");
            if (nsfw is not null) settings.NsfwFilterMode = nsfw;
            var lang = GetOption(rest, "--lang") ?? GetOption(rest, "--language");
            if (lang is not null) settings.Language = LocalizationHelper.NormalizeSetting(lang);
            var proxyMode = GetOption(rest, "--proxy-mode");
            if (proxyMode is not null) settings.ProxyMode = NetworkProxyHelper.NormalizeProxyMode(proxyMode);
            var proxy = GetOption(rest, "--proxy");
            if (proxy is not null)
            {
                settings.HttpProxy = proxy;
                if (proxyMode is null)
                {
                    settings.ProxyMode = string.IsNullOrWhiteSpace(proxy)
                        ? NetworkProxyHelper.ModeSystem
                        : NetworkProxyHelper.ModeCustom;
                }
            }
            var autoRestore = GetOption(rest, "--auto-restore-vanilla");
            if (bool.TryParse(autoRestore, out var bRestore)) settings.AutoRestoreVanillaOnExit = bRestore;
            var forceD3d12 = GetOption(rest, "--force-d3d12");
            if (bool.TryParse(forceD3d12, out var bForceD3d12)) settings.ForceD3d12Launch = bForceD3d12;
            var autoDisableConflicts = GetOption(rest, "--auto-disable-conflicts");
            if (bool.TryParse(autoDisableConflicts, out var bAutoDisable)) settings.AutoDisableConflictingMods = bAutoDisable;
            var deletePending = GetOption(rest, "--delete-pending-after-import");
            if (bool.TryParse(deletePending, out var bDelPending)) settings.DeletePendingAfterImport = bDelPending;
            var autoCheckV3 = GetOption(rest, "--auto-check-v3");
            if (bool.TryParse(autoCheckV3, out var bCheckV3)) settings.AutoCheckV3Gate = bCheckV3;
            var converter = GetOption(rest, "--converter");
            if (converter is not null) settings.ConverterEngineMode = AppSettings.NormalizeConverterEngineMode(converter);
            var texComp = GetOption(rest, "--texture-compression");
            if (texComp is not null) settings.TextureCompressionMode = AppSettings.NormalizeTextureCompressionMode(texComp);
            var theme = GetOption(rest, "--theme");
            if (theme is not null) settings.Theme = theme.Trim();
            var defaultSort = GetOption(rest, "--default-sort");
            if (defaultSort is not null) settings.DefaultSort = defaultSort.Trim();
            var itemsPerPage = GetOption(rest, "--items-per-page");
            if (int.TryParse(itemsPerPage, out var nItems) && nItems > 0) settings.ItemsPerPage = Math.Clamp(nItems, 6, 100);
            var dlThreads = GetOption(rest, "--download-threads");
            if (int.TryParse(dlThreads, out var nThreads)) settings.DownloadThreadCount = ParallelHttpDownloader.NormalizeThreadCount(nThreads);
            var crashReport = GetOption(rest, "--crash-report");
            if (bool.TryParse(crashReport, out var bCrashReport)) settings.EnableCrashReportPrompt = bCrashReport;
            var extSource = GetOption(rest, "--extension-source");
            if (extSource is not null)
            {
                settings.ExtensionDownloadSource = extSource.Equals("direct", StringComparison.OrdinalIgnoreCase)
                    ? AppSettings.ExtensionDownloadSourceOfficialDirect
                    : AppSettings.NormalizeExtensionDownloadSource(extSource);
            }
            var extI18n = GetOption(rest, "--extension-i18n");
            if (bool.TryParse(extI18n, out var bExtI18n)) settings.EnableExtensionOverlayChinese = bExtI18n;

            settingsService.Save(settings);
            if (jsonMode)
            {
                WriteJson(new { success = true, settings });
            }
            else
            {
                Console.WriteLine("配置已保存。");
            }
            return 0;
        }

        return Fail("用法：pbmm config get|set [--game <dir>] [--mods-dir <dir>] [--pending-dir <dir>] [--launch-args \"...\"] [--launch-admin true|false] [--force-d3d12 true|false] [--converter v4|auto|v3] [--texture-compression off|balanced|compact] [--auto-disable-conflicts true|false] [--delete-pending-after-import true|false] [--auto-check-v3 true|false] [--auto-restore-vanilla true|false] [--lang System|zh-CN|en-US] [--theme Dark|Light|System] [--nsfw blur|hide|show] [--proxy-mode system|custom|direct] [--proxy <url>] [--download-threads N] [--items-per-page N] [--default-sort <sort>] [--crash-report true|false] [--extension-source cnb|direct] [--extension-i18n true|false] [--json]", jsonMode);
    }

    private static void OutputModList(GbPagedResult<GbModSummary> res, bool jsonMode)
    {
        if (jsonMode)
        {
            WriteJson(new { success = true, res.TotalCount, res.Page, res.TotalPages, res.PerPage, records = res.Records });
        }
        else
        {
            Console.WriteLine($"第 {res.Page}/{res.TotalPages} 页（共 {res.TotalCount} 个 Mod）:");
            foreach (var r in res.Records)
            {
                var nsfw = r.IsNsfw ? " [NSFW]" : string.Empty;
                Console.WriteLine($"  [{r.Id}] {r.DisplayCategory} | {r.Name}{nsfw} (赞:{r.LikeCount}, 阅:{r.ViewCount})");
            }
        }
    }

    private static int PrintOperationResult(ModOperationResult result, bool jsonMode)
    {
        OutputResult(result, jsonMode);
        return result.Success ? 0 : 1;
    }

    private static void OutputResult(ModOperationResult result, bool jsonMode)
    {
        if (jsonMode)
        {
            WriteJson(result);
        }
        else
        {
            if (result.Success) Console.WriteLine(result.Message);
            else Console.Error.WriteLine("错误: " + result.Message);
        }
    }

    private static int Fail(string message, bool jsonMode)
    {
        if (jsonMode)
        {
            WriteJson(new { success = false, error = message });
        }
        else
        {
            Console.Error.WriteLine("错误: " + message);
        }
        return 1;
    }

    private static void WriteJson(object obj)
    {
        Console.WriteLine(JsonSerializer.Serialize(obj, JsonOptions));
    }

    private static string RequireGameDir(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
        {
            throw new InvalidOperationException("未指定游戏目录。请传入 --game <dir> 或先通过 pbmm config set --game <dir> 保存。");
        }
        return Path.GetFullPath(dir);
    }

    private static bool HasFlag(string[] args, string flag)
    {
        return args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));
    }

    private static string[] StripGlobalOptions(string[] args)
    {
        var list = new List<string>(args.Length);
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--profile", StringComparison.OrdinalIgnoreCase))
            {
                i++;
                continue;
            }
            if (args[i].StartsWith("--profile=", StringComparison.OrdinalIgnoreCase)
                || args[i].Equals("--reset-profile", StringComparison.OrdinalIgnoreCase)
                || args[i].Equals("--isolated-skills", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            list.Add(args[i]);
        }
        return list.ToArray();
    }

    private static string? GetOption(string[] args, string optionName)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].Equals(optionName, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                return args[i + 1];
            }
            if (args[i].StartsWith(optionName + "=", StringComparison.OrdinalIgnoreCase))
            {
                return args[i][(optionName.Length + 1)..];
            }
        }
        return null;
    }

    private static string? GetPositional(string[] args, int index)
    {
        var pos = 0;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal))
            {
                if (!args[i].Equals("--json", StringComparison.OrdinalIgnoreCase)
                    && !args[i].Equals("--enable", StringComparison.OrdinalIgnoreCase)
                    && !args[i].Equals("--admin", StringComparison.OrdinalIgnoreCase)
                    && !args[i].Equals("--no-d3d12", StringComparison.OrdinalIgnoreCase)
                    && !args[i].Equals("--no-overwrite", StringComparison.OrdinalIgnoreCase)
                    && !args[i].Equals("--metadata", StringComparison.OrdinalIgnoreCase)
                    && !args[i].Equals("--bundled", StringComparison.OrdinalIgnoreCase)
                    && !args[i].Equals("--online", StringComparison.OrdinalIgnoreCase)
                    && !args[i].Equals("--keep-mods", StringComparison.OrdinalIgnoreCase)
                    && !args[i].Equals("--save", StringComparison.OrdinalIgnoreCase)
                    && !args[i].Equals("--reload", StringComparison.OrdinalIgnoreCase)
                    && !args[i].Equals("--suppress-menu", StringComparison.OrdinalIgnoreCase)
                    && !args[i].Equals("--install", StringComparison.OrdinalIgnoreCase)
                    && !args[i].Equals("--include-dx12", StringComparison.OrdinalIgnoreCase)
                    && !args[i].Equals("--compare-v3-v4", StringComparison.OrdinalIgnoreCase))
                {
                    i++; // skip option value
                }
                continue;
            }

            if (pos == index) return args[i];
            pos++;
        }
        return null;
    }

    private static List<string> GetOptions(string[] args, string optionName)
    {
        var values = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].Equals(optionName, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                values.Add(args[i + 1]);
                i++;
            }
            else if (args[i].StartsWith(optionName + "=", StringComparison.OrdinalIgnoreCase))
            {
                values.Add(args[i][(optionName.Length + 1)..]);
            }
        }
        return values;
    }

    private static Dictionary<string, double> ParseVarOverrides(string[] args)
    {
        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in GetOptions(args, "--var"))
        {
            var eq = raw.IndexOf('=');
            if (eq <= 0)
            {
                throw new InvalidOperationException($"无效的 --var 参数：{raw}，应为 $Var=Value 格式。");
            }
            var name = raw[..eq].Trim();
            var valStr = raw[(eq + 1)..].Trim();
            if (!double.TryParse(valStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var val))
            {
                throw new InvalidOperationException($"无效的变量数值：{raw}");
            }
            map[name.StartsWith('$') ? name : "$" + name] = val;
        }
        return map;
    }

    private static Dictionary<string, string> ParseKeyValuePairs(string[] args, string optionName)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in GetOptions(args, optionName))
        {
            var eq = raw.IndexOf('=');
            if (eq <= 0)
            {
                throw new InvalidOperationException($"无效的 {optionName} 参数：{raw}，应为 Key=Value 格式。");
            }
            map[raw[..eq].Trim()] = raw[(eq + 1)..].Trim();
        }
        return map;
    }

    private static async Task<int> HandleProfileAsync(string[] args, AppSettings settings, bool jsonMode)
    {
        var sub = GetPositional(args, 0)?.ToLowerInvariant() ?? "list";
        var profileSvc = new CharacterProfileService();

        if (sub == "sync")
        {
            var url = GetOption(args, "--url") ?? settings.ResolvedProfileIndexUrl;
            var res = await profileSvc.SyncFromRemoteIndexAsync(url, settings.HttpProxy, proxyMode: settings.ResolvedProxyMode);
            InstalledModShaderMigrationResult? migration = null;
            var gameDir = GetOption(args, "--game") ?? settings.GameDirectory;
            if (res.Success && !string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
            {
                try
                {
                    var modSvc = new Dx12ModService(
                        characterCatalogPath: settings.CharacterCatalogPath,
                        profileService: profileSvc,
                        installedModsDirectory: settings.InstalledModsDirectory);
                    if (modSvc.InspectHealth(gameDir).IsValid)
                    {
                        migration = modSvc.MigrateInstalledModsGlobalShaderHashes(gameDir, hotReload: !HasFlag(args, "--no-reload"));
                    }
                }
                catch
                {
                    // Non-fatal migration warning after successful profile sync.
                }
            }

            if (jsonMode)
            {
                WriteJson(new { res.Success, res.Message, res.DownloadedCount, res.SkippedCount, res.UpdatedIds, shaderMigration = migration });
            }
            else
            {
                Console.WriteLine(res.Message);
                if (migration is not null)
                {
                    Console.WriteLine(migration.Message);
                }
            }
            return res.Success ? 0 : 1;
        }

        if (sub is "sync-global-shaders" or "sync-shaders")
        {
            var probes = GetMultiOptions(args, "--probe");
            if (probes.Count == 0)
            {
                var posProbe = GetPositional(args, 1);
                if (!string.IsNullOrWhiteSpace(posProbe)) probes.Add(posProbe);
            }
            if (probes.Count == 0)
            {
                return Fail("用法：pbmm profile sync-global-shaders --probe <probe.json> [--probe <probe2.json>] [--repo <profilesDir>] [--game-version <ver>] [--update-profiles] [--apply] [--json]", jsonMode);
            }

            var repoDir = GetOption(args, "--repo");
            if (string.IsNullOrWhiteSpace(repoDir))
            {
                foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
                {
                    var probe = new DirectoryInfo(start);
                    for (var depth = 0; depth < 6 && probe is not null; depth++)
                    {
                        var cand = Path.Combine(probe.FullName, "profiles");
                        if (Directory.Exists(cand) && File.Exists(Path.Combine(cand, "index.json")))
                        {
                            repoDir = cand;
                            break;
                        }
                        probe = probe.Parent;
                    }
                    if (!string.IsNullOrWhiteSpace(repoDir)) break;
                }
            }

            var catalogPath = GetOption(args, "--catalog")
                ?? (!string.IsNullOrWhiteSpace(repoDir)
                    ? Path.Combine(repoDir, GlobalShaderCatalogService.CatalogFileName)
                    : GlobalShaderCatalogService.Default.LocalCatalogFilePath);
            var apply = HasFlag(args, "--apply");
            var updateProfiles = HasFlag(args, "--update-profiles");
            var gameVer = GetOption(args, "--game-version");

            var syncRes = GlobalShaderCatalogService.SyncFromSkinProbes(
                probes,
                catalogPath,
                gameVersion: gameVer,
                profilesDirToUpdate: updateProfiles ? repoDir : null,
                dryRun: !apply);

            if (jsonMode)
            {
                WriteJson(syncRes);
            }
            else
            {
                Console.WriteLine(syncRes.Message);
                foreach (var ch in syncRes.Changes)
                {
                    Console.WriteLine($"  [{ch.Kind,-15}] {ch.Category}: {(ch.OldHash ?? "-")} -> {ch.NewHash} ({ch.Reason})");
                }
            }
            return syncRes.Success ? 0 : 1;
        }

        if (sub == "list")
        {
            var profiles = profileSvc.LoadAllProfiles();
            if (jsonMode)
            {
                WriteJson(new { success = true, count = profiles.Count, profiles });
            }
            else if (profiles.Count == 0)
            {
                Console.WriteLine("当前未加载到任何角色皮肤指纹。");
            }
            else
            {
                foreach (var p in profiles)
                {
                    var skins = string.Join(", ", p.Skins.Select(s => $"{s.SkinId}({s.DisplayName}:{s.Parts.Count}部位)"));
                    Console.WriteLine($"- {p.DisplayName} [{p.Id}] -> {skins}");
                }
            }
            return 0;
        }

        if (sub == "show")
        {
            var charArg = GetPositional(args, 1) ?? GetOption(args, "--character")
                ?? throw new InvalidOperationException("用法：pbmm profile show <characterId> [--skin <skinId>] [--json]");
            var skinArg = GetOption(args, "--skin");
            var profile = profileSvc.GetProfile(charArg)
                ?? throw new InvalidOperationException($"找不到角色指纹：{charArg}");

            if (!string.IsNullOrWhiteSpace(skinArg))
            {
                var skin = profileSvc.GetSkin(profile.Id, skinArg)
                    ?? throw new InvalidOperationException($"角色「{profile.DisplayName}」下找不到皮肤指纹：{skinArg}");
                if (jsonMode)
                {
                    WriteJson(new { success = true, characterId = profile.Id, characterName = profile.DisplayName, skin });
                }
                else
                {
                    Console.WriteLine($"{profile.DisplayName} / {skin.DisplayName} ({skin.SkinId}, v{skin.GameVersion}):");
                    foreach (var part in skin.Parts)
                    {
                        Console.WriteLine($"  - {part.PartId}: IB={part.Dx12IbHash}, PreSkin={(part.PreSkin?.T0PositionHash ?? "无")}");
                    }
                }
                return 0;
            }

            if (jsonMode)
            {
                WriteJson(new { success = true, profile });
            }
            else
            {
                Console.WriteLine($"{profile.DisplayName} [{profile.Id}]，共 {profile.Skins.Count} 套皮肤指纹：");
                foreach (var skin in profile.Skins)
                {
                    Console.WriteLine($"  * {skin.SkinId} ({skin.DisplayName}, v{skin.GameVersion}): {string.Join(", ", skin.Parts.Select(p => p.PartId))}");
                }
            }
            return 0;
        }

        if (sub == "extract")
        {
            var modId = GetPositional(args, 1)
                ?? throw new InvalidOperationException("用法：pbmm profile extract <modId> --character <id> [--skin <skinId>] [--skin-name \"<name>\"] [--version 3.4.0] [--save] [--json]");
            var gameDir = RequireGameDir(GetOption(args, "--game") ?? settings.GameDirectory);
            var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath, profileService: profileSvc, installedModsDirectory: settings.InstalledModsDirectory);
            var mod = modService.ListMods(gameDir).FirstOrDefault(m => m.Id.Equals(modId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"找不到已安装的 Mod：{modId}");

            var iniPath = D3dxIniParser.ResolveIncludePath(gameDir, mod.IncludePath);
            var iniText = D3dxIniParser.DecodeUtf8(File.ReadAllBytes(iniPath));
            var charId = GetOption(args, "--character") ?? CharacterProfileService.NormalizeId(mod.Character);
            var charName = GetOption(args, "--character-name") ?? mod.Character;
            var skinId = GetOption(args, "--skin") ?? "default";
            var skinName = GetOption(args, "--skin-name") ?? (skinId == "default" ? "默认皮肤" : skinId);
            var version = GetOption(args, "--version") ?? "3.4.0";
            var save = HasFlag(args, "--save");

            var extracted = profileSvc.ExtractSkinFromIni(iniText, skinId, skinName, version);
            CharacterProfile? savedProfile = null;
            if (save)
            {
                savedProfile = profileSvc.SaveExtractedSkin(charId, charName, extracted);
            }

            if (jsonMode)
            {
                WriteJson(new { success = true, saved = save, savedDirectory = save ? profileSvc.UserProfilesDirectory : null, characterId = charId, characterName = charName, skin = extracted, profile = savedProfile });
            }
            else
            {
                Console.WriteLine($"已从 {mod.Name} 提取皮肤指纹：{charName}/{skinName}（{extracted.Parts.Count} 个部位）" + (save ? $"，已保存至 {profileSvc.UserProfilesDirectory}" : "（加 --save 落盘）"));
            }
            return 0;
        }

        if (sub is "from-capture" or "capture" or "probe" or "from-probe")
        {
            var baselinePath = GetOption(args, "--baseline");
            var extractor = new FrameProfileExtractorService(profileSvc);
            FrameCaptureExtractionResult extraction;

            if (sub == "from-probe")
            {
                var probeFile = GetPositional(args, 1)
                    ?? throw new InvalidOperationException("用法：pbmm profile from-probe <skin_probe.json> [--baseline <base.json|Dir>] --character <id> [--skin <skinId>] [--skin-name \"<name>\"] [--save] [--json]");
                extraction = extractor.ExtractFromSkinProbeFile(probeFile, baselinePath);
            }
            else if (sub == "probe")
            {
                var gameDir = RequireGameDir(GetOption(args, "--game") ?? settings.GameDirectory);
                var frames = int.TryParse(GetOption(args, "--frames"), out var f) ? f : 2;
                var outProbe = GetOption(args, "--out-probe");
                var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath, profileService: profileSvc, installedModsDirectory: settings.InstalledModsDirectory);
                var probe = modService.CaptureSkinProbe(gameDir, frames: frames, timeoutSeconds: 20, outputJsonPath: outProbe);
                if (!probe.Success || string.IsNullOrWhiteSpace(probe.RawJson))
                {
                    return Fail($"免重启探针失败（{probe.State}）：{probe.Message}", jsonMode);
                }
                string? baseJson = null;
                string? baseCapDir = null;
                if (!string.IsNullOrWhiteSpace(baselinePath))
                {
                    var bf = Path.GetFullPath(baselinePath);
                    if (File.Exists(bf) && bf.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) baseJson = File.ReadAllText(bf);
                    else baseCapDir = bf;
                }
                extraction = extractor.ExtractFromSkinProbeJson(probe.RawJson, probe.SavedJsonPath ?? $"skin-probe#{probe.ProbeId}", baseJson, baseCapDir);
            }
            else if (sub == "capture")
            {
                var gameDir = RequireGameDir(GetOption(args, "--game") ?? settings.GameDirectory);
                var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath, profileService: profileSvc, installedModsDirectory: settings.InstalledModsDirectory);
                var forceLegacy = HasFlag(args, "--legacy") || HasFlag(args, "--with-dds");
                var health = modService.InspectHealth(gameDir);
                if (!forceLegacy && health.LiveSkinProbeSupported == true)
                {
                    var probe = modService.CaptureSkinProbe(gameDir, frames: 2, timeoutSeconds: 20, outputJsonPath: GetOption(args, "--out-probe"));
                    if (!probe.Success || string.IsNullOrWhiteSpace(probe.RawJson))
                    {
                        return Fail($"免重启探针失败（{probe.State}）：{probe.Message}", jsonMode);
                    }
                    extraction = extractor.ExtractFromSkinProbeJson(probe.RawJson, probe.SavedJsonPath ?? $"skin-probe#{probe.ProbeId}", baselineCaptureDirectory: baselinePath);
                }
                else
                {
                    var cap = modService.CaptureFrame(gameDir, metadataOnly: false, timeoutSeconds: 40);
                    if (!cap.Success || string.IsNullOrWhiteSpace(cap.Path))
                    {
                        return Fail($"实时抓帧失败（{cap.State}）：{cap.Message}", jsonMode);
                    }
                    extraction = extractor.ExtractFromCaptureDirectory(cap.Path, baselinePath);
                }
            }
            else
            {
                var captureDir = GetPositional(args, 1)
                    ?? throw new InvalidOperationException("用法：pbmm profile from-capture <FrameAnalysisDir> [--baseline <Dir2>] --character <id> [--skin <skinId>] [--skin-name \"<name>\"] [--save] [--json]");
                extraction = extractor.ExtractFromCaptureDirectory(captureDir, baselinePath);
            }

            var charId = GetOption(args, "--character");
            var charName = GetOption(args, "--character-name") ?? charId;
            var skinId = GetOption(args, "--skin") ?? "default";
            var skinName = GetOption(args, "--skin-name") ?? (skinId == "default" ? "默认皮肤" : skinId);
            var version = GetOption(args, "--version") ?? "3.4.0";
            var save = HasFlag(args, "--save");
            var replace = HasFlag(args, "--replace");

            CharacterProfile? mergedProfile = null;
            if (save)
            {
                if (string.IsNullOrWhiteSpace(charId))
                {
                    throw new InvalidOperationException("使用 --save 入库时必须指定 --character <id>。");
                }
                var partProfiles = extraction.Parts.Select(p => p.ToPartProfile()).ToList();
                mergedProfile = extractor.MergeAndSaveCapturedSkin(
                    charId,
                    charName ?? charId,
                    skinId,
                    skinName,
                    version,
                    partProfiles,
                    extraction.DetectedShaderFilters,
                    replaceExistingParts: replace);
            }

            if (jsonMode)
            {
                WriteJson(new { success = true, saved = save, extraction, profile = mergedProfile });
            }
            else
            {
                foreach (var n in extraction.Notes) Console.WriteLine(n);
                foreach (var p in extraction.Parts)
                {
                    var psTag = p.PreSkin is null ? "无PreSkin" : $"t0={p.PreSkin.T0PositionHash}/t1={p.PreSkin.T1BlendHash}({(p.PreSkin.BlendStride == 4 ? "1b" : "4b")})";
                    var ddsTag = string.IsNullOrEmpty(p.DiffuseDdsPath) ? "" : $" [DDS: {Path.GetFileName(p.DiffuseDdsPath)}]";
                    Console.WriteLine($"  - {p.SuggestedPartId,-10} IB={p.Dx12IbHash}  Indices={p.TotalIndexCount,-6}  {psTag}{ddsTag}");
                }
                if (save && mergedProfile is not null)
                {
                    Console.WriteLine($"已增量合并入库：{mergedProfile.DisplayName} / {skinName} -> {profileSvc.UserProfilesDirectory}");
                }
            }
            return 0;
        }

        if (sub == "learn")
        {
            var targetPath = GetPositional(args, 1)
                ?? throw new InvalidOperationException("用法：pbmm profile learn <DX11压缩包、解压目录或PendingMods目录> [--character <id>] [--skin <skinId>] [--json]");
            var charOpt = GetOption(args, "--character");
            var skinOpt = GetOption(args, "--skin");
            var converter = new Dx11AutoConverterService(profileSvc);
            var sources = new List<string>();
            if (File.Exists(targetPath))
            {
                sources.Add(targetPath);
            }
            else if (Directory.Exists(targetPath))
            {
                var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".zip", ".7z", ".rar" };
                foreach (var f in Directory.EnumerateFiles(targetPath, "*.*", SearchOption.AllDirectories)
                             .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    if (!exts.Contains(Path.GetExtension(f))) continue;
                    var fn = Path.GetFileName(f);
                    if (fn.Contains("-DX12-v3", StringComparison.OrdinalIgnoreCase)
                        || fn.Contains("-DX12-v4", StringComparison.OrdinalIgnoreCase)
                        || fn.Contains("_dx12", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    sources.Add(f);
                }

                if (sources.Count == 0
                    && Directory.EnumerateFiles(targetPath, "*.ini", SearchOption.AllDirectories).Any())
                {
                    sources.Add(targetPath);
                }
            }
            else
            {
                return Fail($"找不到路径：{targetPath}", jsonMode);
            }

            var results = new List<object>();
            var totalLearned = 0;
            var matchedCount = 0;
            foreach (var src in sources)
            {
                try
                {
                    var (ok, added, matched, msg) = converter.LearnDx11HashesFromSource(src, charOpt, skinOpt);
                    if (ok) matchedCount++;
                    totalLearned += added;
                    results.Add(new
                    {
                        source = src,
                        matched = ok,
                        newHashes = added,
                        character = matched?.CharacterName,
                        skin = matched?.SkinName,
                        message = msg
                    });
                    if (!jsonMode)
                    {
                        Console.WriteLine($"  [{(ok ? "OK" : "SKIP")}] {Path.GetFileName(src)} -> {msg}");
                    }
                }
                catch (Exception ex)
                {
                    results.Add(new { source = src, matched = false, newHashes = 0, message = ex.Message });
                    if (!jsonMode)
                    {
                        Console.WriteLine($"  [ERR ] {Path.GetFileName(src)} -> {ex.Message}");
                    }
                }
            }

            if (jsonMode)
            {
                WriteJson(new { success = true, scanned = sources.Count, matched = matchedCount, totalNewHashes = totalLearned, results });
            }
            else
            {
                Console.WriteLine($"扫描完成：共扫描 {sources.Count} 个 DX11 源，命中 {matchedCount} 个，累计新学习 {totalLearned} 个 DX11→DX12 哈希映射。");
            }
            return 0;
        }

        if (sub == "promote")
        {
            var repoDir = GetOption(args, "--repo") ?? GetPositional(args, 1);
            if (string.IsNullOrWhiteSpace(repoDir))
            {
                foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
                {
                    var probe = new DirectoryInfo(start);
                    for (var depth = 0; depth < 6 && probe is not null; depth++)
                    {
                        var cand = Path.Combine(probe.FullName, "profiles");
                        if (Directory.Exists(cand) && File.Exists(Path.Combine(cand, "index.json")))
                        {
                            repoDir = cand;
                            break;
                        }
                        probe = probe.Parent;
                    }
                    if (!string.IsNullOrWhiteSpace(repoDir)) break;
                }
            }

            if (string.IsNullOrWhiteSpace(repoDir) || !Directory.Exists(repoDir))
            {
                return Fail("未找到仓库 profiles 目录，请使用 --repo <path/to/profiles> 指定。", jsonMode);
            }

            var dryRun = HasFlag(args, "--dry-run");
            var prefer = GetOption(args, "--prefer") ?? "skip";
            var res = profileSvc.PromoteLocalToRepo(repoDir, dryRun: dryRun, conflictPolicy: prefer);
            if (jsonMode)
            {
                WriteJson(res);
            }
            else
            {
                Console.WriteLine(res.Message);
                foreach (var item in res.Items)
                {
                    var tag = item.Kind == "CONFLICT" ? "CONFLICT" : item.Kind;
                    Console.WriteLine($"  [{tag,-15}] {item.CharacterId}/{item.SkinId}: {item.Summary}");
                }
            }
            return res.Success ? 0 : 1;
        }

        return Fail($"未知 profile 子命令：{sub}（支持 list | show | extract | from-capture | capture | sync | sync-global-shaders | learn | promote）", jsonMode);
    }

    private static async Task<int> HandleConvertAsync(string[] args, AppSettings settings, bool jsonMode)
    {
        var sub = GetPositional(args, 0)?.ToLowerInvariant() ?? "check";
        var targetArg = GetPositional(args, 1)
            ?? throw new InvalidOperationException("用法：pbmm convert <check|run> <dx11.zip|7z|rar|dir|pendingId> [--character <id>] [--skin <skinId>] [--out <dx12.zip>] [--install] [--enable] [--json]");

        var pendingDir = GetOption(args, "--pending-dir") ?? GetOption(args, "--dir") ?? settings.ResolvedPendingModsDirectory;
        var sourcePath = targetArg;
        PendingModEntry? linkedPending = null;
        if (!File.Exists(sourcePath) && !Directory.Exists(sourcePath))
        {
            var staging = new StagingQueueService();
            linkedPending = staging.FindEntry(pendingDir, targetArg);
            if (linkedPending?.ArchivePath is not null && File.Exists(linkedPending.ArchivePath))
            {
                sourcePath = linkedPending.ArchivePath;
            }
            else if (linkedPending is not null && Directory.Exists(linkedPending.FolderPath))
            {
                sourcePath = linkedPending.FolderPath;
            }
        }

        var charOpt = GetOption(args, "--character");
        var skinOpt = GetOption(args, "--skin");
        var converterVerRaw = GetOption(args, "--converter")
            ?? (settings.ResolvedConverterEngineMode == AppSettings.EngineModeV3 ? "v3" : "v4");
        var engineVersion = converterVerRaw.Equals("v4", StringComparison.OrdinalIgnoreCase)
            ? ConverterEngineVersion.V4
            : ConverterEngineVersion.V3;
        var converter = new Dx11AutoConverterService();

        if (sub == "check")
        {
            var report = converter.AnalyzePreflight(sourcePath, charOpt, skinOpt, engineVersion);
            if (jsonMode)
            {
                WriteJson(new { success = report.Readiness is AutoConvertReadiness.Ready or AutoConvertReadiness.ReadyWithWarnings, engine = engineVersion.ToString(), preflight = report });
            }
            else
            {
                if (report.IsUiTexturePack)
                {
                    Console.WriteLine($"[{engineVersion}] 预检状态: {report.Readiness} | UI / 2D 贴图替换包 | 贴图覆盖: {report.PureTextureOverrideCount} 项 (动态 {report.DynamicUiOverrideCount} 项, 3D 角色探针重映射 {report.RemappedCharacterProbeCount} 项)");
                }
                else
                {
                    Console.WriteLine($"[{engineVersion}] 预检状态: {report.Readiness} | 命中网格: {report.MatchedMeshCount} | 未命中: {report.UnmatchedMeshCount} | 自定义HLSL: {report.HasCustomHlslShader}");
                }
                if (report.MatchedSkin is not null)
                {
                    Console.WriteLine($"命中皮肤: {report.MatchedSkin.CharacterName} / {report.MatchedSkin.SkinName} (v{report.MatchedSkin.GameVersion})");
                }
                foreach (var b in report.BlockingReasons) Console.WriteLine($"  [BLOCK] {b}");
                foreach (var w in report.Warnings) Console.WriteLine($"  [WARN] {w}");
            }
            return report.Readiness is AutoConvertReadiness.Ready or AutoConvertReadiness.ReadyWithWarnings ? 0 : 1;
        }

        if (sub == "run")
        {
            var outZip = GetOption(args, "--out");
            if (string.IsNullOrWhiteSpace(outZip))
            {
                var baseDir = linkedPending?.FolderPath ?? Path.GetDirectoryName(Path.GetFullPath(sourcePath)) ?? Environment.CurrentDirectory;
                var stem = CharacterProfileService.NormalizeId(linkedPending?.Name ?? Path.GetFileNameWithoutExtension(sourcePath));
                var suffix = engineVersion == ConverterEngineVersion.V4 ? "v4" : "v3";
                outZip = Path.Combine(baseDir, $"{stem}-DX12-{suffix}.zip");
            }

            var texCompRaw = GetOption(args, "--texture-compression");
            var texCompMode = string.IsNullOrWhiteSpace(texCompRaw)
                ? settings.ResolvedTextureCompressionMode
                : AppSettings.ParseTextureCompressionMode(texCompRaw);

            var result = converter.ConvertToDx12Zip(
                sourcePath,
                outZip,
                new AutoConvertOptions(
                    ModName: GetOption(args, "--name") ?? linkedPending?.Name,
                    CharacterOverride: charOpt,
                    SkinOverride: skinOpt,
                    SourceUrl: GetOption(args, "--source-url") ?? linkedPending?.ProfileUrl,
                    PreviewImagePath: GetOption(args, "--preview") ?? linkedPending?.PreviewImagePath,
                    Notes: GetOption(args, "--notes"),
                    EngineVersion: engineVersion,
                    TextureCompression: texCompMode));

            if (!result.Success)
            {
                if (jsonMode) WriteJson(result);
                else Console.Error.WriteLine("转换失败: " + result.Message);
                return 1;
            }

            ModOperationResult? installRes = null;
            if (HasFlag(args, "--install") || HasFlag(args, "--enable"))
            {
                var gameDir = RequireGameDir(GetOption(args, "--game") ?? settings.GameDirectory);
                var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath, installedModsDirectory: settings.InstalledModsDirectory);
                var elevation = new ElevationService(modService);
                installRes = await elevation.ExecuteAsync(new WorkerRequest
                {
                    Action = "install",
                    GameDirectory = gameDir,
                    Target = result.OutputDx12ZipPath!,
                    EnableAfterInstall = HasFlag(args, "--enable"),
                    OverwriteExisting = true,
                    CharacterCatalogPath = settings.CharacterCatalogPath,
                    SourceUrl = linkedPending?.ProfileUrl,
                    PreviewImagePath = linkedPending?.PreviewImagePath
                });

                if (installRes.Success && linkedPending is not null && linkedPending.HasMetadata)
                {
                    await new StagingQueueService().UpdateStatusAsync(
                        pendingDir,
                        linkedPending.Id,
                        PendingModStatus.Installed,
                        outputDx12ZipPath: result.OutputDx12ZipPath,
                        installedModId: installRes.InstalledModId);
                }
            }

            if (jsonMode)
            {
                WriteJson(new { success = result.Success && (installRes?.Success ?? true), convert = result, install = installRes });
            }
            else
            {
                Console.WriteLine(result.Message);
                Console.WriteLine($"输出 ZIP: {result.OutputDx12ZipPath}");
                if (result.TextureOptimization is { } texOpt && (texOpt.Tier1MipStrippedCount > 0 || texOpt.Tier2Bc7EncodedCount > 0))
                {
                    Console.WriteLine($"贴图优化 [{texOpt.Mode}]: 无损降Mip {texOpt.Tier1MipStrippedCount} / BC7重编 {texOpt.Tier2Bc7EncodedCount} / 保留 {texOpt.SkippedCount}，{texOpt.OriginalBytes / (1024.0 * 1024.0):F1} MB → {texOpt.OptimizedBytes / (1024.0 * 1024.0):F1} MB (节省 {texOpt.SavedPercent:F1}%, {texOpt.ElapsedMs}ms)");
                }
                if (installRes is not null) Console.WriteLine(installRes.Message);
            }
            return installRes is null || installRes.Success ? 0 : 1;
        }

        return Fail($"未知 convert 子命令：{sub}（支持 check | run）", jsonMode);
    }

    private static async Task<int> HandleWardrobeAsync(string[] args, AppSettings settings, bool jsonMode)
    {
        var sub = GetPositional(args, 0)?.ToLowerInvariant() ?? "show";
        var gameDir = RequireGameDir(GetOption(args, "--game") ?? settings.GameDirectory);
        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath, installedModsDirectory: settings.InstalledModsDirectory);
        var wardrobeSvc = new ModWardrobeService(modService);

        if (sub == "show")
        {
            var modId = GetPositional(args, 1)
                ?? throw new InvalidOperationException("用法：pbmm wardrobe show <modId> [--json]");
            var snap = wardrobeSvc.LoadWardrobe(gameDir, modId);
            if (jsonMode)
            {
                WriteJson(new { success = true, wardrobe = snap });
            }
            else
            {
                Console.WriteLine($"衣橱：{snap.ModName} ({snap.Character}{(string.IsNullOrEmpty(snap.SkinName) ? string.Empty : $" / {snap.SkinName}")})");
                Console.WriteLine($"状态文件：{snap.StateFilePath} | 预设数：{snap.Presets.Count}");
                foreach (var v in snap.Variables.Where(x => !x.IsUiInternal))
                {
                    var key = string.IsNullOrEmpty(v.FormattedKey) ? "" : $" [{v.FormattedKey}]";
                    Console.WriteLine($"  - {v.Name} ({v.DisplayName}){key} = {D3dxIniParser.FormatIniNumber(v.CurrentValue)} (可选: {string.Join(",", v.AllowedValues.Select(D3dxIniParser.FormatIniNumber))})");
                }
            }
            return 0;
        }

        if (sub == "set")
        {
            var modId = GetPositional(args, 1)
                ?? throw new InvalidOperationException("用法：pbmm wardrobe set <modId> --var $Skirt=0 [--var $Wings=1] [--suppress-menu] [--reload] [--json]");
            var vars = ParseVarOverrides(args);
            var reload = HasFlag(args, "--reload");
            var suppressMenu = HasFlag(args, "--suppress-menu") ? true : (bool?)null;

            var elevation = new ElevationService(modService);
            var res = await elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "apply-wardrobe",
                GameDirectory = gameDir,
                Target = modId,
                CharacterCatalogPath = settings.CharacterCatalogPath,
                WardrobeVariables = vars,
                SuppressInGameMenu = suppressMenu,
                TriggerHotReload = reload
            });
            return PrintOperationResult(res, jsonMode);
        }

        if (sub == "preset")
        {
            var presetAction = GetPositional(args, 1)?.ToLowerInvariant()
                ?? throw new InvalidOperationException("用法：pbmm wardrobe preset <list|save|apply|delete> <modId> [presetName] [--reload] [--json]");
            var modId = GetPositional(args, 2)
                ?? throw new InvalidOperationException("缺少 <modId> 参数。");

            if (presetAction == "list")
            {
                var snap = wardrobeSvc.LoadWardrobe(gameDir, modId);
                if (jsonMode)
                {
                    WriteJson(new { success = true, modId = snap.ModId, activePreset = snap.ActivePreset, presets = snap.Presets });
                }
                else
                {
                    foreach (var p in snap.Presets) Console.WriteLine($"- {p.Name} ({p.Variables.Count} 项)");
                }
                return 0;
            }

            var presetName = GetPositional(args, 3)
                ?? throw new InvalidOperationException("缺少 <presetName> 参数。");
            var elevation = new ElevationService(modService);

            if (presetAction == "save")
            {
                var explicitVars = ParseVarOverrides(args);
                var res = await elevation.ExecuteAsync(new WorkerRequest
                {
                    Action = "save-preset",
                    GameDirectory = gameDir,
                    Target = modId,
                    CharacterCatalogPath = settings.CharacterCatalogPath,
                    PresetName = presetName,
                    WardrobeVariables = explicitVars.Count > 0 ? explicitVars : null
                });
                return PrintOperationResult(res, jsonMode);
            }

            if (presetAction == "delete")
            {
                var res = await elevation.ExecuteAsync(new WorkerRequest
                {
                    Action = "delete-preset",
                    GameDirectory = gameDir,
                    Target = modId,
                    CharacterCatalogPath = settings.CharacterCatalogPath,
                    PresetName = presetName
                });
                return PrintOperationResult(res, jsonMode);
            }

            if (presetAction == "apply")
            {
                var snap = wardrobeSvc.LoadWardrobe(gameDir, modId);
                var preset = snap.Presets.FirstOrDefault(p => p.Name.Equals(presetName, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException($"找不到预设：{presetName}");
                var res = await elevation.ExecuteAsync(new WorkerRequest
                {
                    Action = "apply-wardrobe",
                    GameDirectory = gameDir,
                    Target = modId,
                    CharacterCatalogPath = settings.CharacterCatalogPath,
                    WardrobeVariables = preset.Variables,
                    PresetName = preset.Name,
                    TriggerHotReload = HasFlag(args, "--reload")
                });
                return PrintOperationResult(res, jsonMode);
            }

            return Fail($"未知 preset 操作：{presetAction}", jsonMode);
        }

        return Fail($"未知 wardrobe 子命令：{sub}（支持 show | set | preset）", jsonMode);
    }

    private static int HandleDiagnose(string[] args, AppSettings settings, bool jsonMode)
    {
        var modId = GetPositional(args, 0)
            ?? throw new InvalidOperationException("用法：pbmm diagnose <modId> [--game <dir>] [--json]");
        var gameDir = RequireGameDir(GetOption(args, "--game") ?? settings.GameDirectory);
        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath, installedModsDirectory: settings.InstalledModsDirectory);
        var diagSvc = new ModDiagnosticService(modService);
        var report = diagSvc.Diagnose(gameDir, modId);

        if (jsonMode)
        {
            WriteJson(new { success = report.ErrorCount == 0, report });
        }
        else
        {
            Console.WriteLine($"诊断：{report.ModName} ({report.ModId}) | 错误: {report.ErrorCount} | 警告: {report.WarningCount}");
            foreach (var f in report.Findings)
            {
                Console.WriteLine($"  [{f.Severity.ToUpperInvariant()}] {f.Code}: {f.Message}");
            }
        }
        return report.ErrorCount == 0 ? 0 : 1;
    }

    private static int HandleExplain(string[] args, AppSettings settings, bool jsonMode)
    {
        var modId = GetPositional(args, 0)
            ?? throw new InvalidOperationException("用法：pbmm explain <modId> [--var $Skirt=0 ...] [--game <dir>] [--json]");
        var gameDir = RequireGameDir(GetOption(args, "--game") ?? settings.GameDirectory);
        var overrides = ParseVarOverrides(args);
        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath, installedModsDirectory: settings.InstalledModsDirectory);
        var diagSvc = new ModDiagnosticService(modService);
        var report = diagSvc.Explain(gameDir, modId, overrides);

        if (jsonMode)
        {
            WriteJson(new { success = true, explain = report });
        }
        else
        {
            Console.WriteLine($"求值：{report.ModName} ({report.Character}{(report.MatchedSkin is null ? "" : $" / {report.MatchedSkin.SkinName}")})");
            foreach (var sec in report.DrawSections)
            {
                Console.WriteLine($"- [{sec.SectionName}] Part={sec.PartId ?? "?"} IB={sec.TargetHash} Draws={sec.ActiveDraws.Count} Textures={sec.BoundTextures.Count} SkippedBranches={sec.SkippedBranches.Count}");
            }
        }
        return 0;
    }

    private static async Task<int> HandleMixAsync(string[] args, AppSettings settings, bool jsonMode)
    {
        var sub = GetPositional(args, 0)?.ToLowerInvariant() ?? "create";
        if (sub != "create")
        {
            return Fail($"未知 mix 子命令：{sub}（支持 create）", jsonMode);
        }

        var gameDir = RequireGameDir(GetOption(args, "--game") ?? settings.GameDirectory);
        var character = GetOption(args, "--character")
            ?? throw new InvalidOperationException("用法：pbmm mix create --character <id> --skin <skinId> --part Hair=<modA> --part Body=<modB> [--name \"<name>\"] [--enable] [--json]");
        var skinId = GetOption(args, "--skin") ?? "default";
        var mixName = GetOption(args, "--name") ?? string.Empty;
        var partSources = ParseKeyValuePairs(args, "--part");
        var enable = HasFlag(args, "--enable");

        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath, installedModsDirectory: settings.InstalledModsDirectory);
        var elevation = new ElevationService(modService);
        var res = await elevation.ExecuteAsync(new WorkerRequest
        {
            Action = "create-mix",
            GameDirectory = gameDir,
            Character = character,
            SkinId = skinId,
            ModName = mixName,
            MixPartSources = partSources,
            EnableAfterInstall = enable,
            CharacterCatalogPath = settings.CharacterCatalogPath
        });
        return PrintOperationResult(res, jsonMode);
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
Project Bunny DX12 Mod Manager CLI (pbmm)
所有命令均支持 --json 输出结构化结果，并支持全局 --profile <name> [--reset-profile] [--isolated-skills] 隔离配置档。

用法:
  pbmm status [--game <dir>] [--dir <pendingDir>] [--json]
  pbmm list [--game <dir>] [--json]
  pbmm install <dx12.zip> [--game <dir>] [--enable] [--source-url <url>] [--preview <imgPath>] [--notes "<text>"] [--json]
  pbmm enable|disable|toggle|uninstall <modId> [--game <dir>] [--json]
  pbmm repair-v3 [--game <dir>] [--json]
  pbmm migrate-shaders [--game <dir>] [--json]
  pbmm capture-mode <status|on|off> [--keep-mods] [--game <dir>] [--json]
  pbmm lock-keys <status|on|off> [--game <dir>] [--json]
  pbmm foreground-guard <status|on|off> [--game <dir>] [--json]
  pbmm capture [--metadata] [--timeout <sec>] [--game <dir>] [--json]
  pbmm skin-probe [--frames 2] [--out <skin_probe.json>] [--timeout <sec>] [--game <dir>] [--json]
  pbmm runtime <status|install|uninstall> [--bundled|--online|--source <dll/zip/url>] [--game <dir>] [--json]
  pbmm install-path [--json]
  pbmm reload [--game <dir>] [--json]
  pbmm launch [--game <dir>] [--args "<args>"] [--admin] [--no-d3d12] [--json]
  pbmm inject <list|on|off|add|remove|enable|disable|mode|move|sync|check> [<arg1>] [<arg2>] [--mode chain|remote|cbt] [--game <dir>] [--json]
    - enable|disable <idOrFileName> | mode <idOrFileName> <chain|remote|cbt> | move <idOrFileName> <up|down|top|bottom|0..N>
  pbmm graphics <status|gpu|routes|health|activate|deactivate|clean-wild|restore-wild|diag|i18n|source|mfg> [...] [--game <dir>] [--json]
    - activate <routeId> [--mode chain|remote|cbt] | deactivate | i18n <on|off> | source <cnb|direct> | mfg <default|auto|2x|3x|4x|5x|6x> | diag [--out <diag.zip>]
  pbmm mcp [--profile <name>]   启动 stdio MCP Server（供 AI Agent 直接调用，无需开启 GUI）

待转换队列 (PendingMods):
  pbmm pending list [--dir <dir>] [--status all|pending|converted|installed] [--json]
  pbmm pending import <dx11.zip|7z|rar> [--name "<name>"] [--character <idOrName>] [--author "<author>"] [--source-url <url>] [--preview <imgPath>] [--notes "<text>"] [--dir <dir>] [--json]
  pbmm pending mark <id-or-folder> --status <pending|converted|installed> [--output-zip <zip>] [--installed-id <id>] [--dir <dir>] [--json]
  pbmm pending prompt <id-or-folder> [--dir <dir>] [--json]

GameBanana API v11 (ZZZ 19567):
  pbmm gb categories [--parent <categoryId>] [--json]
  pbmm gb list [--category <catId>] [--sort Generic_Newest|Generic_LatestUpdated|Generic_MostLiked|Generic_MostDownloaded|Generic_MostViewed] [--page N] [--limit N] [--json]
  pbmm gb search <keyword> [--order best_match|popularity|date|views] [--page N] [--limit N] [--json]
  pbmm gb detail <modId> [--json]
  pbmm gb download <modId> [--file-id <id>] [--dir <pendingDir>] [--json]

AI Skill 管理 (~/.agents/skills):
  pbmm skill list [--json]
  pbmm skill install-bundled [port-dx12-mods] [--json]
  pbmm skill install <skill-zip-or-dir> [--no-overwrite] [--json]
  pbmm skill export <skillName> <output.zip> [--json]
  pbmm skill uninstall <skillName> [--json]

配置管理:
  pbmm config get [--json]
  pbmm config set [--game <dir>] [--mods-dir <dir>] [--pending-dir <dir>] [--launch-args "<args>"] [--launch-admin true|false] [--force-d3d12 true|false] [--converter v4|auto|v3] [--texture-compression off|balanced|compact] [--auto-disable-conflicts true|false] [--delete-pending-after-import true|false] [--auto-check-v3 true|false] [--auto-restore-vanilla true|false] [--lang System|zh-CN|en-US] [--theme Dark|Light|System] [--nsfw blur|hide|show] [--proxy-mode system|custom|direct] [--proxy <url>] [--download-threads N] [--items-per-page N] [--default-sort <sort>] [--crash-report true|false] [--extension-source cnb|direct] [--extension-i18n true|false] [--json]

角色皮肤指纹 / 免 AI 自动转换 / 衣橱预设 / 诊断与混搭:
  pbmm profile list [--json]
  pbmm profile show <characterId> [--skin <skinId>] [--json]
  pbmm profile extract <modId> --character <id> [--skin <skinId>] [--skin-name "<name>"] [--save] [--json]
  pbmm profile from-capture <FrameAnalysisDir> [--baseline <Dir2>] --character <id> [--skin <skinId>] [--skin-name "<name>"] [--save] [--json]
  pbmm profile capture [--legacy] --character <id> [--character-name "<name>"] [--skin <skinId>] [--skin-name "<name>"] [--save] [--json]
  pbmm profile probe [--frames 2] [--out-probe <file.json>] [--baseline <base.json>] --character <id> [--character-name "<name>"] [--skin <skinId>] [--skin-name "<name>"] [--save] [--json]
  pbmm profile from-probe <skin_probe.json> [--baseline <base.json>] --character <id> [--skin <skinId>] [--skin-name "<name>"] [--save] [--json]
  pbmm profile sync [--url <indexUrl>] [--json]
  pbmm convert check <dx11.zip|7z|rar|dir|pendingId> [--character <id>] [--skin <skinId>] [--json]
  pbmm convert run <dx11.zip|7z|rar|dir|pendingId> [--character <id>] [--skin <skinId>] [--converter <v4|v3>] [--texture-compression <off|balanced|compact>] [--out <dx12.zip>] [--install] [--enable] [--json]
  pbmm wardrobe show <modId> [--json]
  pbmm wardrobe set <modId> --var $Skirt=0 [--var $Wings=1] [--suppress-menu] [--reload] [--json]
  pbmm wardrobe preset <list|save|apply|delete> <modId> [presetName] [--reload] [--json]
  pbmm diagnose <modId> [--json]
  pbmm explain <modId> [--var $Skirt=0 ...] [--json]
  pbmm mix create --character <id> --skin <skinId> --part Hair=<modA> --part Body=<modB> [--name "<name>"] [--enable] [--json]
  pbmm corpus-audit [dirOrArchive ...] [--out <report.json>] [--include-dx12] [--json]
  pbmm v4-golden-gate <snapshot|diff> --manifest <manifest.json> [--out <file.json>] [--baseline <baseline.json>] [--corpus-root <dir>] [--only <id1,id2>] [--strict-warnings] [--json]
""");
    }

    private static int HandleCorpusAudit(string[] args, AppSettings settings, bool jsonMode)
    {
        var includeDx12 = HasFlag(args, "--include-dx12");
        var compareV3V4 = HasFlag(args, "--compare-v3-v4");
        var outJsonPath = GetOption(args, "--out");
        var targets = new List<string>();
        for (var i = 0; ; i++)
        {
            var pos = GetPositional(args, i);
            if (pos is null) break;
            targets.Add(pos);
        }

        if (targets.Count == 0)
        {
            targets.Add(settings.ResolvedPendingModsDirectory);
        }

        if (compareV3V4)
        {
            var cmp = ProjectBunny.Core.Services.ConverterV4.V4CorpusAuditService.CompareV3AndV4Corpus(
                targets,
                includeConvertedDx12: includeDx12,
                runFullV4Conversion: true,
                progressCallback: jsonMode
                    ? null
                    : (idx, total, path) =>
                    {
                        Console.Error.Write($"\r[V3<->V4] {idx}/{total} {Path.GetFileName(path)}...            ");
                    });
            if (!jsonMode && cmp.TotalPackagesScanned > 0)
            {
                Console.Error.WriteLine();
            }

            if (!string.IsNullOrWhiteSpace(outJsonPath))
            {
                var fullOut = Path.GetFullPath(outJsonPath);
                Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
                File.WriteAllText(fullOut, JsonSerializer.Serialize(cmp, JsonOptions), new UTF8Encoding(false));
            }

            if (jsonMode)
            {
                WriteJson(new
                {
                    success = cmp.UnexpectedRegressionCount == 0 && cmp.V4FullConversionsFailed == 0,
                    comparison = cmp
                });
            }
            else
            {
                Console.WriteLine($"=== V3 <-> V4 真实语料库端到端语义对比与零错误诊断门禁报告 ({cmp.ElapsedMilliseconds} ms) ===");
                Console.WriteLine($"扫描包总数        : {cmp.TotalPackagesScanned} (已是 DX12: {cmp.AlreadyDx12Count}, 缺指纹/缺源文件预期跳过: {cmp.ExpectedBlockedCount})");
                Console.WriteLine($"常规包零回退一致  : {cmp.ParityMaintainedCount}");
                Console.WriteLine($"V4 新解锁复杂包   : {cmp.NewlyUnlockedByV4Count}");
                Console.WriteLine($"V4 网格覆盖率提升 : {cmp.ImprovedMeshCoverageByV4Count}");
                Console.WriteLine($"V4 实包转换自检   : {cmp.V4FullConversionsPassedZeroErrors}/{cmp.V4FullConversionsAttempted} 零错误通过 (失败: {cmp.V4FullConversionsFailed})");
                Console.WriteLine($"非预期回退 (GateC): {cmp.UnexpectedRegressionCount}");

                foreach (var p in cmp.Packages.Where(x => x.OutcomeKind is "NewlyUnlockedByV4" or "ImprovedMeshCoverageByV4"))
                {
                    Console.WriteLine($"  [+] [{p.OutcomeKind}] {p.DisplayName} ({p.MatchedCharacterId}/{p.MatchedSkinId}): V3={p.V3Readiness}({p.V3MatchedMeshCount}网格) -> V4={p.V4Readiness}({p.V4MatchedMeshCount}网格)");
                }

                foreach (var p in cmp.Packages.Where(x => x.OutcomeKind == "UnexpectedRegression"))
                {
                    Console.WriteLine($"  [!] [REGRESSION] {p.DisplayName}: V3={p.V3Readiness}({p.V3MatchedMeshCount}) -> V4={p.V4Readiness}({p.V4MatchedMeshCount}), ConvOk={p.V4ConversionSucceeded}, DiagErr={p.V4DiagnosticErrorCount} | {p.Detail}");
                }
            }

            return (cmp.UnexpectedRegressionCount == 0 && cmp.V4FullConversionsFailed == 0) ? 0 : 1;
        }

        var report = ProjectBunny.Core.Services.ConverterV4.V4CorpusAuditService.AuditCorpus(
            targets,
            includeConvertedDx12: includeDx12,
            progressCallback: jsonMode
                ? null
                : (idx, total, path) =>
                {
                    Console.Error.Write($"\r[CorpusAudit] {idx}/{total} {Path.GetFileName(path)}...            ");
                });
        if (!jsonMode && report.TotalPackagesScanned > 0)
        {
            Console.Error.WriteLine();
        }

        if (!string.IsNullOrWhiteSpace(outJsonPath))
        {
            var fullOut = Path.GetFullPath(outJsonPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
            File.WriteAllText(fullOut, JsonSerializer.Serialize(report, JsonOptions), new UTF8Encoding(false));
        }

        if (jsonMode)
        {
            WriteJson(new { success = report.PackagesFailedToOpen == 0 && report.PackagesRoundTripFailed == 0, report });
        }
        else
        {
            Console.WriteLine($"=== V4 真实语料库 AST + HLSL 字节码反射审计报告 ({report.ElapsedMilliseconds} ms) ===");
            Console.WriteLine($"扫描包总数  : {report.TotalPackagesScanned} (成功打开: {report.PackagesOpenedOk}, 打开失败: {report.PackagesFailedToOpen})");
            Console.WriteLine($"解析 INI 数 : {report.TotalActiveInisParsed} 份 | Section 总数: {report.TotalSectionsParsed} | 语句总数: {report.TotalStatementsParsed}");
            Console.WriteLine($"ShaderRegex : {report.TotalShaderRegexSections} 组 | 未知语法行 (UnknownStmt): {report.TotalUnknownStatements}");
            Console.WriteLine($"Round-Trip  : {report.PackagesRoundTripPassed}/{report.PackagesOpenedOk} 包 100% 语法树同构 (失败: {report.PackagesRoundTripFailed})");
            Console.WriteLine($"DXC SM6 编译: {report.PortableShadersSm6Passed}/{report.PortableShadersSm6Checked} 自闭环段通过 (已签名 DXIL: {report.PortableShadersSm6Signed}, 自动规范化: {report.PortableShadersSm6Normalized}, 失败: {report.PortableShadersSm6Failed})");

            if (report.AggregateDiagnosticCounts.Count > 0)
            {
                Console.WriteLine("\n[野生 INI 方言与容错诊断统计]:");
                foreach (var (code, cnt) in report.AggregateDiagnosticCounts.OrderByDescending(kv => kv.Value))
                {
                    Console.WriteLine($"  - {code,-38} : {cnt}");
                }
            }

            if (report.AggregateShaderCategoryCounts.Count > 0)
            {
                Console.WriteLine("\n[HLSL 字节码反射语义分类统计]:");
                foreach (var (cat, cnt) in report.AggregateShaderCategoryCounts.OrderByDescending(kv => kv.Value))
                {
                    Console.WriteLine($"  - {cat,-38} : {cnt}");
                }
            }

            foreach (var p in report.Packages.Where(x =>
                         !x.OpenSucceeded
                         || !x.RoundTripIsomorphic
                         || x.UnknownStatementCount > 0
                         || x.SampleUnknownOrErrorDiagnostics.Count > 0
                         || x.ClassifiedShaders.Any(s => s.Sm6Checked && !s.Sm6CompileSucceeded)))
            {
                Console.WriteLine($"\n* 需关注包: {p.DisplayName} ({p.SourcePath})");
                if (!p.OpenSucceeded)
                {
                    Console.WriteLine($"    [OPEN_FAIL] {p.OpenError}");
                    continue;
                }
                if (!p.RoundTripIsomorphic)
                {
                    Console.WriteLine($"    [ROUNDTRIP_MISMATCH] {p.RoundTripMismatchDetail}");
                }
                foreach (var d in p.SampleUnknownOrErrorDiagnostics)
                {
                    Console.WriteLine($"    [{d.Code}] {d.SourceIni}:{d.LineNumber} -> {d.Message}");
                }
                foreach (var s in p.ClassifiedShaders.Where(s => s.Sm6Checked && !s.Sm6CompileSucceeded))
                {
                    Console.WriteLine($"    [SM6_FAIL] [{s.SectionName}] ({s.Category}) -> {s.Sm6CompileError}");
                }
            }

            foreach (var p in report.Packages.Where(x => x.ClassifiedShaders.Any(s => s.Category == ProjectBunny.Core.Services.ConverterV4.Reflection.HlslSemanticCategory.CompileFailed)))
            {
                Console.WriteLine($"\n* HLSL 反射编译失败包: {p.DisplayName}");
                foreach (var s in p.ClassifiedShaders.Where(s => s.Category == ProjectBunny.Core.Services.ConverterV4.Reflection.HlslSemanticCategory.CompileFailed))
                {
                    Console.WriteLine($"    [{s.SectionName}] {s.SourceIniPath} -> {s.Reason}");
                }
            }
        }

        return (report.PackagesFailedToOpen == 0 && report.PackagesRoundTripFailed == 0) ? 0 : 1;
    }

    private static int HandleV4GoldenGate(string[] args, AppSettings settings, bool jsonMode)
    {
        var sub = GetPositional(args, 0)?.ToLowerInvariant();
        if (sub is not ("snapshot" or "diff"))
        {
            return Fail("用法：pbmm v4-golden-gate <snapshot|diff> --manifest <manifest.json> [--out <file.json>] [--baseline <baseline.json>] [--corpus-root <dir>] [--only <id1,id2>] [--strict-warnings] [--json]", jsonMode);
        }

        var manifestPath = GetOption(args, "--manifest")
            ?? Path.Combine(AppContext.BaseDirectory, "tests", "golden", "v4-corpus-manifest.json");
        var corpusRoot = GetOption(args, "--corpus-root")
            ?? Path.GetDirectoryName(Path.GetFullPath(settings.ResolvedPendingModsDirectory))
            ?? Environment.CurrentDirectory;
        var outPath = GetOption(args, "--out");
        var onlyRaw = GetOption(args, "--only");
        var onlyIds = string.IsNullOrWhiteSpace(onlyRaw)
            ? null
            : onlyRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var manifest = ProjectBunny.Core.Services.ConverterV4.V4GoldenGateService.LoadManifest(manifestPath);

        if (sub == "snapshot")
        {
            if (string.IsNullOrWhiteSpace(outPath))
            {
                return Fail("snapshot 子命令必须指定 --out <baseline.json>。", jsonMode);
            }

            var snapshot = ProjectBunny.Core.Services.ConverterV4.V4GoldenGateService.CaptureSnapshot(
                manifest,
                corpusRoot,
                onlyIds: onlyIds,
                progressCallback: jsonMode
                    ? null
                    : (idx, total, id) => Console.Error.Write($"\r[V4GoldenGate] {idx}/{total} {id}...            "));
            if (!jsonMode && snapshot.Packages.Count > 0)
            {
                Console.Error.WriteLine();
            }

            ProjectBunny.Core.Services.ConverterV4.V4GoldenGateService.SaveSnapshot(snapshot, outPath);

            var okCount = snapshot.Packages.Count(p => p.Success || string.Equals(p.ExpectedOutcome, "ExpectedBlocked", StringComparison.OrdinalIgnoreCase));
            var failCount = snapshot.Packages.Count - okCount;

            if (jsonMode)
            {
                WriteJson(new
                {
                    success = failCount == 0,
                    outPath = Path.GetFullPath(outPath),
                    total = snapshot.Packages.Count,
                    passed = okCount,
                    failed = failCount
                });
            }
            else
            {
                Console.WriteLine($"=== V4 Golden Corpus Gate 快照已生成 ===");
                Console.WriteLine($"输出文件: {Path.GetFullPath(outPath)}");
                Console.WriteLine($"语料数量: {snapshot.Packages.Count} (通过/预期阻断: {okCount}, 失败: {failCount})");
                foreach (var p in snapshot.Packages.Where(x => !x.Success && !string.Equals(x.ExpectedOutcome, "ExpectedBlocked", StringComparison.OrdinalIgnoreCase)))
                {
                    Console.WriteLine($"  [!] {p.Id}: {p.Message}");
                }
            }

            return failCount == 0 ? 0 : 1;
        }

        var baselinePath = GetOption(args, "--baseline");
        if (string.IsNullOrWhiteSpace(baselinePath))
        {
            return Fail("diff 子命令必须指定 --baseline <baseline.json>。", jsonMode);
        }

        var strictWarnings = HasFlag(args, "--strict-warnings");
        var baseline = ProjectBunny.Core.Services.ConverterV4.V4GoldenGateService.LoadSnapshot(baselinePath);
        var current = ProjectBunny.Core.Services.ConverterV4.V4GoldenGateService.CaptureSnapshot(
            manifest,
            corpusRoot,
            onlyIds: onlyIds,
            progressCallback: jsonMode
                ? null
                : (idx, total, id) => Console.Error.Write($"\r[V4GoldenGate] {idx}/{total} {id}...            "));
        if (!jsonMode && current.Packages.Count > 0)
        {
            Console.Error.WriteLine();
        }

        var diff = ProjectBunny.Core.Services.ConverterV4.V4GoldenGateService.CompareSnapshots(
            baseline,
            current,
            strictWarnings: strictWarnings,
            onlyIds: onlyIds);

        if (!string.IsNullOrWhiteSpace(outPath))
        {
            ProjectBunny.Core.Services.ConverterV4.V4GoldenGateService.SaveDiffReport(diff, outPath);
        }

        if (jsonMode)
        {
            WriteJson(new { success = diff.Passed, diff });
        }
        else
        {
            Console.WriteLine($"=== V4 Golden Corpus Gate 对比报告 ===");
            Console.WriteLine($"对比总数: {diff.TotalCompared} | 完全一致: {diff.ExactMatchCount} | 回归: {diff.RegressionCount} | 警告: {diff.WarningCount}");
            foreach (var r in diff.Regressions)
            {
                Console.WriteLine($"  [REGRESSION] {r.Id} [{r.Code}] {r.Message}");
                if (r.FirstDivergingEventIndex is not null)
                {
                    Console.WriteLine($"      base[{r.FirstDivergingEventIndex}]: {r.BaselineEventSummary}");
                    Console.WriteLine($"      curr[{r.FirstDivergingEventIndex}]: {r.CurrentEventSummary}");
                }
            }
            foreach (var w in diff.Warnings)
            {
                Console.WriteLine($"  [WARN] {w.Id} [{w.Code}] {w.Message}");
            }
        }

        return diff.Passed ? 0 : 1;
    }

    private static int HandleInject(string[] args, SettingsService settingsService, AppSettings settings, bool jsonMode)
    {
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
        var gameDir = GetOption(args, "--game") ?? settings.GameDirectory;
        var service = new DllInjectionService();

        switch (sub)
        {
            case "list":
            {
                if (jsonMode)
                {
                    WriteJson(new { enabled = settings.EnableExtraDllInjection, entries = settings.ExtraDllEntries.OrderBy(x => x.Order).ToList() });
                }
                else
                {
                    Console.WriteLine($"ExtraDLL 注入总开关: {(settings.EnableExtraDllInjection ? "开启" : "关闭")} ({settings.ExtraDllEntries.Count} 项)");
                    foreach (var e in settings.ExtraDllEntries.OrderBy(x => x.Order))
                    {
                        var managed = string.IsNullOrWhiteSpace(e.ManagedByExtensionId) ? string.Empty : $" [managed:{e.ManagedByExtensionId}]";
                        Console.WriteLine($"  #{e.Order} [{(e.Enabled ? "ON " : "OFF")}] {e.Id} | {e.Mode} | {e.DisplayName}{managed} -> {e.DllPath}");
                    }
                }
                return 0;
            }
            case "on":
            case "off":
            {
                settings.EnableExtraDllInjection = sub == "on";
                settingsService.Save(settings);
                if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
                {
                    _ = service.SyncToD3dxIni(gameDir, settings);
                }
                return PrintOperationResult(new ModOperationResult(true, $"附加 DLL 注入总开关已设为：{settings.EnableExtraDllInjection}"), jsonMode);
            }
            case "add":
            {
                if (args.Length < 2)
                {
                    return Fail("用法：pbmm inject add <dllPath> [--mode chain|remote|cbt]", jsonMode);
                }
                var full = DllInjectionService.ResolveEntryFullPath(args[1], gameDir);
                var check = DllInjectionService.ValidatePeFile(full, gameDir);
                if (!check.IsValid)
                {
                    return Fail(check.Message, jsonMode);
                }

                var rawMode = (GetOption(args, "--mode") ?? "chain").ToLowerInvariant();
                var mode = ParseDllInjectionMode(rawMode) ?? DllInjectionMode.RuntimeChain;

                var entry = new ExtraDllEntry
                {
                    Id = Guid.NewGuid().ToString("N"),
                    DisplayName = Path.GetFileName(full),
                    DllPath = full,
                    Enabled = true,
                    Order = settings.ExtraDllEntries.Count == 0 ? 0 : settings.ExtraDllEntries.Max(x => x.Order) + 1,
                    Mode = mode
                };
                settings.ExtraDllEntries.Add(entry);
                settings.EnableExtraDllInjection = true;
                settingsService.Save(settings);
                if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
                {
                    _ = service.SyncToD3dxIni(gameDir, settings);
                }
                return PrintOperationResult(new ModOperationResult(true, $"已添加附加 DLL：{entry.DisplayName} (ID={entry.Id}, Order=#{entry.Order}, Mode={entry.Mode})"), jsonMode);
            }
            case "enable":
            case "disable":
            {
                if (args.Length < 2)
                {
                    return Fail($"用法：pbmm inject {sub} <idOrFileName>", jsonMode);
                }
                var entry = FindExtraDllEntry(settings, args[1]);
                if (entry is null)
                {
                    return Fail($"未找到匹配的附加 DLL：{args[1]}", jsonMode);
                }
                entry.Enabled = sub == "enable";
                settingsService.Save(settings);
                if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
                {
                    _ = service.SyncToD3dxIni(gameDir, settings);
                }
                return PrintOperationResult(new ModOperationResult(true, $"已{(entry.Enabled ? "启用" : "禁用")}附加 DLL：{entry.DisplayName} (ID={entry.Id})"), jsonMode);
            }
            case "mode":
            {
                if (args.Length < 3)
                {
                    return Fail("用法：pbmm inject mode <idOrFileName> <chain|remote|cbt>", jsonMode);
                }
                var entry = FindExtraDllEntry(settings, args[1]);
                if (entry is null)
                {
                    return Fail($"未找到匹配的附加 DLL：{args[1]}", jsonMode);
                }
                var parsedMode = ParseDllInjectionMode(args[2]);
                if (parsedMode is null)
                {
                    return Fail("用法：pbmm inject mode <idOrFileName> <chain|remote|cbt>", jsonMode);
                }
                if (Dlss5OrchestratorService.IsModeLockedToRuntimeChain(entry) && parsedMode.Value != DllInjectionMode.RuntimeChain)
                {
                    return Fail($"条目 {entry.DisplayName} 为 OptiScaler / AMDNR 托管入口，已锁定为 RuntimeChain (chain) 模式，禁止切换为 {parsedMode.Value}。", jsonMode);
                }
                entry.Mode = parsedMode.Value;
                settingsService.Save(settings);
                if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
                {
                    _ = service.SyncToD3dxIni(gameDir, settings);
                }
                return PrintOperationResult(new ModOperationResult(true, $"已将 {entry.DisplayName} 的注入模式设为：{entry.Mode}"), jsonMode);
            }
            case "move":
            {
                if (args.Length < 3)
                {
                    return Fail("用法：pbmm inject move <idOrFileName> <up|down|top|bottom|0..N>", jsonMode);
                }
                var list = settings.ExtraDllEntries.OrderBy(e => e.Order).ToList();
                var idx = FindExtraDllEntryIndex(list, args[1]);
                if (idx < 0)
                {
                    return Fail($"未找到匹配的附加 DLL：{args[1]}", jsonMode);
                }
                var targetRaw = args[2].Trim().ToLowerInvariant();
                int targetIdx;
                switch (targetRaw)
                {
                    case "up":
                        targetIdx = Math.Max(0, idx - 1);
                        break;
                    case "down":
                        targetIdx = Math.Min(list.Count - 1, idx + 1);
                        break;
                    case "top":
                    case "first":
                        targetIdx = 0;
                        break;
                    case "bottom":
                    case "last":
                        targetIdx = list.Count - 1;
                        break;
                    default:
                        if (!int.TryParse(targetRaw, out targetIdx))
                        {
                            return Fail("用法：pbmm inject move <idOrFileName> <up|down|top|bottom|0..N>", jsonMode);
                        }
                        targetIdx = Math.Clamp(targetIdx, 0, list.Count - 1);
                        break;
                }

                var item = list[idx];
                list.RemoveAt(idx);
                list.Insert(targetIdx, item);
                for (var i = 0; i < list.Count; i++)
                {
                    list[i].Order = i;
                }
                settings.ExtraDllEntries = list;
                settingsService.Save(settings);
                if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
                {
                    _ = service.SyncToD3dxIni(gameDir, settings);
                }
                return PrintOperationResult(new ModOperationResult(true, $"已调整顺序：{item.DisplayName} #{idx} -> #{targetIdx}"), jsonMode);
            }
            case "remove":
            {
                if (args.Length < 2)
                {
                    return Fail("用法：pbmm inject remove <idOrFileName>", jsonMode);
                }
                var key = args[1];
                var removed = settings.ExtraDllEntries.RemoveAll(e =>
                    e.Id.Equals(key, StringComparison.OrdinalIgnoreCase)
                    || e.DisplayName.Equals(key, StringComparison.OrdinalIgnoreCase)
                    || Path.GetFileName(e.DllPath).Equals(key, StringComparison.OrdinalIgnoreCase));
                if (removed > 0)
                {
                    var ordered = settings.ExtraDllEntries.OrderBy(e => e.Order).ToList();
                    for (var i = 0; i < ordered.Count; i++) ordered[i].Order = i;
                    settings.ExtraDllEntries = ordered;
                }
                settingsService.Save(settings);
                if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
                {
                    _ = service.SyncToD3dxIni(gameDir, settings);
                }
                return PrintOperationResult(new ModOperationResult(removed > 0, removed > 0 ? $"已移除 {removed} 项附加 DLL。" : $"未找到匹配项：{key}"), jsonMode);
            }
            case "sync":
            {
                var reqDir = RequireGameDir(gameDir);
                return PrintOperationResult(service.SyncToD3dxIni(reqDir, settings), jsonMode);
            }
            case "check":
            {
                if (args.Length >= 2 && !args[1].StartsWith("--", StringComparison.Ordinal))
                {
                    var v = DllInjectionService.ValidatePeFile(args[1], gameDir);
                    if (jsonMode) WriteJson(v);
                    else Console.WriteLine($"{(v.IsValid ? "[PASS]" : "[FAIL]")} {v.Message} (Machine=0x{v.Machine:X4})");
                    return v.IsValid ? 0 : 1;
                }
                var plan = service.BuildInjectionPlan(settings, gameDir);
                if (jsonMode) WriteJson(plan);
                else Console.WriteLine($"Master={plan.MasterEnabled} | Chain={plan.RuntimeChainEntries.Count} | External={plan.ExternalEntries.Count} | Warnings={plan.Warnings.Count}");
                return 0;
            }
            default:
                return Fail($"未知 inject 子命令：{sub}", jsonMode);
        }
    }

    private static DllInjectionMode? ParseDllInjectionMode(string rawMode) =>
        rawMode.Trim().ToLowerInvariant() switch
        {
            "chain" or "runtimechain" => DllInjectionMode.RuntimeChain,
            "remote" or "externalremotethread" => DllInjectionMode.ExternalRemoteThread,
            "cbt" or "externalcbthook" => DllInjectionMode.ExternalCbtHook,
            _ => null
        };

    private static int FindExtraDllEntryIndex(IReadOnlyList<ExtraDllEntry> entries, string key)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e.Id.Equals(key, StringComparison.OrdinalIgnoreCase)
                || e.DisplayName.Equals(key, StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(e.DllPath).Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    private static ExtraDllEntry? FindExtraDllEntry(AppSettings settings, string key)
    {
        var list = settings.ExtraDllEntries;
        var idx = FindExtraDllEntryIndex(list, key);
        return idx >= 0 ? list[idx] : null;
    }

    private static int HandleGraphics(string[] args, SettingsService settingsService, AppSettings settings, bool jsonMode)
    {
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "health";
        var gameDir = GetOption(args, "--game") ?? settings.GameDirectory;
        if (!string.IsNullOrWhiteSpace(gameDir))
        {
            settings.GameDirectory = gameDir;
        }

        var gpuSvc = new GpuCapabilityService();
        var healthSvc = new GraphicsHealthCheckService(gpuSvc);

        switch (sub)
        {
            case "status":
            {
                var orchestrator = new Dlss5OrchestratorService();
                var manifest = orchestrator.LoadActiveManifest();
                if (jsonMode)
                {
                    WriteJson(new
                    {
                        activeRouteId = settings.ActiveGraphicsRouteId,
                        enableExtraDllInjection = settings.EnableExtraDllInjection,
                        enableExtensionOverlayChinese = settings.EnableExtensionOverlayChinese,
                        extensionDownloadSource = settings.ResolvedExtensionDownloadSource,
                        multiFrameGen = settings.MultiFrameGen,
                        manifest
                    });
                }
                else
                {
                    Console.WriteLine($"当前激活路线: {(string.IsNullOrWhiteSpace(settings.ActiveGraphicsRouteId) ? "(未启用)" : settings.ActiveGraphicsRouteId)}");
                    Console.WriteLine($"浮层汉化: {(settings.EnableExtensionOverlayChinese ? "开启" : "关闭")}");
                    Console.WriteLine($"组件下载源: {settings.ResolvedExtensionDownloadSource}");
                    Console.WriteLine($"多帧生成 (MFG): {settings.MultiFrameGen}");
                    if (manifest is not null)
                    {
                        Console.WriteLine($"Manifest 路线: {manifest.ActiveRouteId} (ActivatedAt: {manifest.ActivatedAt:O})");
                    }
                }
                return 0;
            }
            case "gpu":
            {
                var report = gpuSvc.DetectSystemCapabilities();
                if (jsonMode) WriteJson(report);
                else Console.WriteLine($"{report.SummaryZh}\n推荐路线: {report.RecommendedRouteId}");
                return 0;
            }
            case "routes":
            {
                var routes = GraphicsExtensionCatalogService.GetBuiltInRoutes();
                if (jsonMode) WriteJson(routes);
                else
                {
                    foreach (var r in routes)
                    {
                        Console.WriteLine($"  {r.RouteId} | {r.TitleZh} | Hotkey={r.OverlayHotkeyHint}");
                    }
                }
                return 0;
            }
            case "activate":
            {
                if (args.Length < 2)
                {
                    return Fail("用法：pbmm graphics activate <routeId> [--mode chain|remote|cbt] [--game <dir>]", jsonMode);
                }
                var routeId = args[1];
                var overrideModeRaw = GetOption(args, "--mode");
                DllInjectionMode? overrideMode = null;
                if (overrideModeRaw is not null)
                {
                    overrideMode = ParseDllInjectionMode(overrideModeRaw);
                    if (overrideMode is null)
                    {
                        return Fail("用法：pbmm graphics activate <routeId> [--mode chain|remote|cbt] [--game <dir>]", jsonMode);
                    }
                }
                var orchestrator = new Dlss5OrchestratorService();
                var missing = orchestrator.CheckMissingPrerequisites(routeId, gameDir);
                if (missing.Count > 0)
                {
                    return Fail($"路线 {routeId} 缺少前置组件：{string.Join("、", missing)}", jsonMode);
                }
                var cap = gpuSvc.DetectSystemCapabilities();
                var res = orchestrator.ActivateRoute(
                    routeId,
                    settings,
                    gameDir,
                    overrideMode,
                    cap.PrimaryAdapter?.Tier ?? GpuArchitectureTier.Unknown);
                if (res.Success)
                {
                    settingsService.Save(settings);
                }
                return PrintOperationResult(res, jsonMode);
            }
            case "deactivate":
            {
                var orchestrator = new Dlss5OrchestratorService();
                var res = orchestrator.DeactivateActiveRoute(settings, gameDir);
                if (res.Success)
                {
                    settingsService.Save(settings);
                }
                return PrintOperationResult(res, jsonMode);
            }
            case "health":
            {
                var report = healthSvc.RunHealthCheck(settings);
                if (jsonMode) WriteJson(report);
                else
                {
                    Console.WriteLine($"=== 图形与注入只读体检 ({(report.IsHealthy ? "HEALTHY" : "NEEDS ATTENTION")}) ===");
                    foreach (var item in report.Items)
                    {
                        Console.WriteLine($"  [{item.Severity}] {item.TitleZh}: {item.DetailZh}");
                    }
                }
                return report.IsHealthy ? 0 : 1;
            }
            case "clean-wild":
                return PrintOperationResult(healthSvc.ArchiveWildGameRootFiles(RequireGameDir(gameDir)), jsonMode);
            case "restore-wild":
                return PrintOperationResult(healthSvc.RestoreLatestArchivedWildFiles(RequireGameDir(gameDir)), jsonMode);
            case "diag":
            {
                var outZip = GetOption(args, "--out")
                    ?? Path.Combine(Environment.CurrentDirectory, $"pbmm-graphics-diag-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
                return PrintOperationResult(healthSvc.ExportDiagnosticBundle(outZip, settings), jsonMode);
            }
            case "i18n":
            {
                if (args.Length < 2 || args[1].ToLowerInvariant() is not ("on" or "off"))
                {
                    return Fail("用法：pbmm graphics i18n <on|off>", jsonMode);
                }
                settings.EnableExtensionOverlayChinese = args[1].Equals("on", StringComparison.OrdinalIgnoreCase);
                settingsService.Save(settings);
                var orchestrator = new Dlss5OrchestratorService();
                return PrintOperationResult(orchestrator.ApplyOverlayChinesePreferenceToActiveWorkspace(settings), jsonMode);
            }
            case "source":
            {
                if (args.Length < 2 || args[1].ToLowerInvariant() is not ("cnb" or "direct"))
                {
                    return Fail("用法：pbmm graphics source <cnb|direct>", jsonMode);
                }
                settings.ExtensionDownloadSource = args[1].Equals("direct", StringComparison.OrdinalIgnoreCase)
                    ? AppSettings.ExtensionDownloadSourceOfficialDirect
                    : AppSettings.ExtensionDownloadSourceCnbFirst;
                settingsService.Save(settings);
                return PrintOperationResult(
                    new ModOperationResult(true, $"组件下载源已切换为：{settings.ResolvedExtensionDownloadSource}"),
                    jsonMode);
            }
            case "mfg":
            {
                if (args.Length < 2)
                {
                    return Fail("用法：pbmm graphics mfg <default|auto|2x|3x|4x|5x|6x>", jsonMode);
                }
                var parsedMode = args[1].Trim().ToLowerInvariant() switch
                {
                    "default" or "off" or "game" => (MultiFrameGenMode?)MultiFrameGenMode.GameDefault,
                    "auto" or "dynamic" => MultiFrameGenMode.AutoDynamic,
                    "2x" or "2" => MultiFrameGenMode.Mfg2x,
                    "3x" or "3" => MultiFrameGenMode.Mfg3x,
                    "4x" or "4" => MultiFrameGenMode.Mfg4x,
                    "5x" or "5" => MultiFrameGenMode.Mfg5x,
                    "6x" or "6" => MultiFrameGenMode.Mfg6x,
                    _ => null
                };
                if (parsedMode is null)
                {
                    return Fail("用法：pbmm graphics mfg <default|auto|2x|3x|4x|5x|6x>", jsonMode);
                }
                settings.MultiFrameGen = parsedMode.Value;
                settingsService.Save(settings);
                var cap = gpuSvc.DetectSystemCapabilities();
                var orchestrator = new Dlss5OrchestratorService();
                return PrintOperationResult(
                    orchestrator.ApplyMultiFrameGenPreferenceToActiveWorkspace(
                        settings,
                        cap.PrimaryAdapter?.Tier ?? GpuArchitectureTier.Unknown),
                    jsonMode);
            }
            default:
                return Fail($"未知 graphics 子命令：{sub}", jsonMode);
        }
    }
}
