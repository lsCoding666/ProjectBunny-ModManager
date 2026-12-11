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
                "capture-mode" => await HandleCaptureModeAsync(rest, settings, jsonMode),
                "capture" => HandleCapture(rest, settings, jsonMode),
                "runtime" => await HandleRuntimeAsync(rest, settings, jsonMode),
                "install-path" => HandleInstallPath(jsonMode),
                "reload" => HandleReload(rest, settings, jsonMode),
                "launch" => HandleLaunch(rest, settings, jsonMode),
                "pending" => await HandlePendingAsync(rest, settings, jsonMode),
                "gb" => await HandleGameBananaAsync(rest, settings, jsonMode),
                "skill" => HandleSkill(rest, settingsService.Profile, jsonMode),
                "config" => HandleConfig(rest, settingsService, settings, jsonMode),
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

        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath);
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
            Console.WriteLine($"目录有效: {health.IsValid} | v3 门控: {health.HasNativePaletteGate} | 抓帧模式配置: {health.IsCaptureModeConfigured} | 运行中可抓帧: {(health.LiveFrameCaptureReady?.ToString() ?? "未知")} | 热重载就绪: {health.IsHotReloadReady}");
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
        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath);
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
        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath);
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
        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath);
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

    private static async Task<int> HandleRepairV3Async(string[] args, AppSettings settings, bool jsonMode)
    {
        var gameDir = RequireGameDir(GetOption(args, "--game") ?? settings.GameDirectory);
        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath);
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

    private static async Task<int> HandleCaptureModeAsync(string[] args, AppSettings settings, bool jsonMode)
    {
        var sub = (GetPositional(args, 0) ?? "status").ToLowerInvariant();
        var gameDir = RequireGameDir(GetOption(args, "--game") ?? settings.GameDirectory);
        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath);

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
                    Console.WriteLine($"运行中进程 (PID {string.Join(",", health.RunningGamePids)}): {liveText}");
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
        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath);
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

        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath);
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

        var modService = new Dx12ModService(characterCatalogPath: settings.CharacterCatalogPath);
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
                        var (downloaded, _) = await runtimeService.DownloadRuntimeToTempAsync(source, settings.HttpProxy);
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
                    var (downloaded, _) = await runtimeService.DownloadRuntimeToTempAsync(settings.ResolvedRuntimeDownloadUrl, settings.HttpProxy);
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
                        var (downloaded, _) = await runtimeService.DownloadRuntimeToTempAsync(settings.ResolvedRuntimeDownloadUrl, settings.HttpProxy);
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
            return Fail("缺少 pending 子命令（list / mark / prompt）。", jsonMode);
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
        using var client = new GameBananaApiClient(settings.HttpProxy);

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

                var result = await client.DownloadModFileAsync(detail, selectedFile, pendingDir, progress);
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
                Console.WriteLine($"PendingModsDirectory: {settings.ResolvedPendingModsDirectory}");
                Console.WriteLine($"GameLaunchArguments: {settings.GameLaunchArguments}");
                Console.WriteLine($"LaunchGameAsAdmin: {settings.LaunchGameAsAdmin}");
                Console.WriteLine($"Language: {settings.Language} (resolved: {LocalizationHelper.ResolveLanguage(settings.Language)})");
                Console.WriteLine($"NsfwFilterMode: {settings.NsfwFilterMode}");
                Console.WriteLine($"HttpProxy: {settings.HttpProxy}");
            }
            return 0;
        }

        if (args[0].Equals("set", StringComparison.OrdinalIgnoreCase))
        {
            var rest = args[1..];
            var game = GetOption(rest, "--game");
            if (game is not null) settings.GameDirectory = game;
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
            var proxy = GetOption(rest, "--proxy");
            if (proxy is not null) settings.HttpProxy = proxy;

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

        return Fail("用法：pbmm config get|set [--game <dir>] [--pending-dir <dir>] [--launch-args \"...\"] [--json]", jsonMode);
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
                    && !args[i].Equals("--keep-mods", StringComparison.OrdinalIgnoreCase))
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
  pbmm capture-mode <status|on|off> [--keep-mods] [--game <dir>] [--json]
  pbmm capture [--metadata] [--timeout <sec>] [--game <dir>] [--json]
  pbmm runtime <status|install|uninstall> [--bundled|--online|--source <dll/zip/url>] [--game <dir>] [--json]
  pbmm install-path [--json]
  pbmm reload [--game <dir>] [--json]
  pbmm launch [--game <dir>] [--args "<args>"] [--admin] [--no-d3d12] [--json]

待转换队列 (PendingMods):
  pbmm pending list [--dir <dir>] [--status all|pending|converted|installed] [--json]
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
  pbmm config set [--game <dir>] [--pending-dir <dir>] [--launch-args "<args>"] [--launch-admin true|false] [--lang System|zh-CN|en-US] [--nsfw blur|hide|show] [--proxy <url>] [--json]
""");
    }
}
