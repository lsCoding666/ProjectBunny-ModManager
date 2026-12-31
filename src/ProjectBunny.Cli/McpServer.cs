using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;

namespace ProjectBunny.Cli;

/// <summary>
/// Model Context Protocol (MCP) JSON-RPC 2.0 server over stdio.
/// Directly invokes ProjectBunny.Core services (no GUI required).
/// </summary>
public static class McpServer
{
    public const string ProtocolVersion = "2024-11-05";
    public const string ServerName = "projectbunny-mod-manager";

    private static readonly JsonSerializerOptions WireJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    private static readonly JsonSerializerOptions PrettyJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    public static async Task<int> RunStdioAsync(SettingsService settingsService, CancellationToken ct = default)
    {
        var stdin = Console.OpenStandardInput();
        var stdout = Console.OpenStandardOutput();
        using var reader = new StreamReader(stdin, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), detectEncodingFromByteOrderMarks: true);
        using var writer = new StreamWriter(stdout, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,
            NewLine = "\n"
        };

        while (!ct.IsCancellationRequested)
        {
            var (payload, useContentLengthFraming) = await ReadNextMessageAsync(reader, ct);
            if (payload is null)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(payload))
            {
                continue;
            }

            JsonNode? response;
            try
            {
                var request = JsonNode.Parse(payload);
                if (request is null)
                {
                    response = BuildError(null, -32700, "Parse error: empty JSON");
                }
                else
                {
                    response = await HandleRequestAsync(request, settingsService, ct);
                }
            }
            catch (JsonException ex)
            {
                response = BuildError(null, -32700, $"Parse error: {ex.Message}");
            }
            catch (Exception ex)
            {
                response = BuildError(null, -32603, $"Internal error: {ex.Message}");
            }

            if (response is not null)
            {
                await WriteMessageAsync(writer, response, useContentLengthFraming);
            }
        }

        return 0;
    }

    private static async Task<(string? Payload, bool UseContentLength)> ReadNextMessageAsync(StreamReader reader, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null)
            {
                return (null, false);
            }

            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (trimmed.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                var lenText = trimmed["Content-Length:".Length..].Trim();
                if (!int.TryParse(lenText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var contentLength) || contentLength < 0)
                {
                    return (string.Empty, true);
                }

                // Drain remaining headers until blank line.
                while (true)
                {
                    var header = await reader.ReadLineAsync(ct);
                    if (header is null)
                    {
                        return (null, true);
                    }
                    if (header.Length == 0)
                    {
                        break;
                    }
                }

                var buffer = new char[contentLength];
                var read = 0;
                while (read < contentLength)
                {
                    var n = await reader.ReadAsync(buffer.AsMemory(read, contentLength - read), ct);
                    if (n == 0)
                    {
                        break;
                    }
                    read += n;
                }

                return (new string(buffer, 0, read), true);
            }

            return (trimmed, false);
        }

        return (null, false);
    }

    private static async Task WriteMessageAsync(StreamWriter writer, JsonNode response, bool useContentLength)
    {
        var json = response.ToJsonString(WireJsonOptions);
        if (useContentLength)
        {
            var bytes = Encoding.UTF8.GetByteCount(json);
            await writer.WriteAsync($"Content-Length: {bytes}\r\n\r\n{json}");
        }
        else
        {
            await writer.WriteLineAsync(json);
        }
        await writer.FlushAsync();
    }

    public static async Task<JsonNode?> HandleRequestAsync(
        JsonNode requestNode,
        SettingsService settingsService,
        CancellationToken ct = default)
    {
        if (requestNode is not JsonObject req)
        {
            return BuildError(null, -32600, "Invalid Request: expected JSON object");
        }

        var hasId = req.TryGetPropertyValue("id", out var idNode);
        var idClone = idNode?.DeepClone();
        var method = req["method"]?.GetValue<string>();

        if (string.IsNullOrWhiteSpace(method))
        {
            return hasId ? BuildError(idClone, -32600, "Invalid Request: missing method") : null;
        }

        // Notifications (no id) do not receive responses.
        if (!hasId)
        {
            return null;
        }

        try
        {
            return method switch
            {
                "initialize" => BuildResult(idClone, new JsonObject
                {
                    ["protocolVersion"] = ProtocolVersion,
                    ["capabilities"] = new JsonObject
                    {
                        ["tools"] = new JsonObject { ["listChanged"] = false }
                    },
                    ["serverInfo"] = new JsonObject
                    {
                        ["name"] = ServerName,
                        ["version"] = AppUpdateService.GetCurrentVersion()
                    },
                    ["instructions"] = "Project Bunny DX12 Mod Manager MCP Server. Controls ZZZ DX12 mods, V4/V3 converter, pending queue, wardrobe presets, character profiles, extra DLL injection (order/mode/enable), DLSS5/graphics routes, settings, and live runtime controls without requiring the GUI to be open."
                }),
                "ping" => BuildResult(idClone, new JsonObject()),
                "tools/list" => BuildResult(idClone, new JsonObject
                {
                    ["tools"] = BuildToolDefinitions()
                }),
                "tools/call" => await HandleToolCallAsync(idClone, req["params"] as JsonObject, settingsService, ct),
                _ => BuildError(idClone, -32601, $"Method not found: {method}")
            };
        }
        catch (Exception ex)
        {
            return BuildError(idClone, -32603, ex.Message);
        }
    }

    private static async Task<JsonNode> HandleToolCallAsync(
        JsonNode? id,
        JsonObject? parameters,
        SettingsService settingsService,
        CancellationToken ct)
    {
        var toolName = parameters?["name"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return BuildError(id, -32602, "Missing required parameter: name");
        }

        var args = parameters?["arguments"] as JsonObject ?? new JsonObject();

        // Reload fresh settings on each call so CLI / GUI / MCP stay in sync.
        var activeSettingsService = ResolveSettingsService(args, settingsService);
        var settings = activeSettingsService.Load();

        try
        {
            var (ok, payload) = await DispatchToolAsync(toolName, args, activeSettingsService, settings, ct);
            var text = JsonSerializer.Serialize(payload, PrettyJsonOptions);
            return BuildResult(id, new JsonObject
            {
                ["content"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = text
                    }
                },
                ["isError"] = !ok
            });
        }
        catch (Exception ex)
        {
            var errText = JsonSerializer.Serialize(new { success = false, error = ex.Message }, PrettyJsonOptions);
            return BuildResult(id, new JsonObject
            {
                ["content"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = errText
                    }
                },
                ["isError"] = true
            });
        }
    }

    private static SettingsService ResolveSettingsService(JsonObject args, SettingsService defaultService)
    {
        var profile = GetString(args, "profile");
        if (string.IsNullOrWhiteSpace(profile))
        {
            return defaultService;
        }
        return new SettingsService(profileName: profile);
    }

    private static async Task<(bool Ok, object Payload)> DispatchToolAsync(
        string toolName,
        JsonObject args,
        SettingsService settingsService,
        AppSettings settings,
        CancellationToken ct)
    {
        _ = ct;
        return toolName switch
        {
            "pb_status" => ToolStatus(args, settingsService, settings),
            "pb_mod_list" => ToolModList(args, settings),
            "pb_mod_manage" => await ToolModManageAsync(args, settings),
            "pb_mod_diagnose" => ToolModDiagnose(args, settings),
            "pb_convert" => await ToolConvertAsync(args, settings),
            "pb_pending" => await ToolPendingAsync(args, settings),
            "pb_wardrobe" => await ToolWardrobeAsync(args, settings),
            "pb_profile" => await ToolProfileAsync(args, settings),
            "pb_inject_list" => ToolInjectList(args, settings),
            "pb_inject_manage" => ToolInjectManage(args, settingsService, settings),
            "pb_graphics_status" => ToolGraphicsStatus(args, settings),
            "pb_graphics_manage" => ToolGraphicsManage(args, settingsService, settings),
            "pb_config" => ToolConfig(args, settingsService, settings),
            "pb_runtime_control" => await ToolRuntimeControlAsync(args, settings),
            _ => (false, new { success = false, error = $"Unknown tool: {toolName}" })
        };
    }

    #region Tool Implementations

    private static (bool, object) ToolStatus(JsonObject args, SettingsService settingsService, AppSettings settings)
    {
        var gameDir = GetString(args, "gameDirectory") ?? settings.GameDirectory;
        var pendingDir = GetString(args, "pendingDirectory") ?? settings.ResolvedPendingModsDirectory;

        var modService = CreateModService(settings);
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
        var pendingWaiting = pendingAll.Count(x => x.Status == PendingModStatus.Pending);

        return (true, new
        {
            success = true,
            settingsPath = settingsService.SettingsPath,
            health,
            installedCount,
            enabledCount,
            pendingDirectory = pendingDir,
            pendingTotalCount = pendingAll.Count,
            pendingWaitingCount = pendingWaiting,
            converterEngineMode = settings.ResolvedConverterEngineMode,
            textureCompressionMode = settings.ResolvedTextureCompressionModeKey,
            activeGraphicsRouteId = settings.ActiveGraphicsRouteId,
            multiFrameGen = settings.MultiFrameGen.ToString(),
            extraDllInjectionEnabled = settings.EnableExtraDllInjection,
            extraDllCount = settings.ExtraDllEntries.Count
        });
    }

    private static (bool, object) ToolModList(JsonObject args, AppSettings settings)
    {
        var gameDir = RequireGameDir(GetString(args, "gameDirectory") ?? settings.GameDirectory);
        var enabledOnly = GetBool(args, "enabledOnly") == true;
        var characterFilter = GetString(args, "character");
        var search = GetString(args, "search");

        var modService = CreateModService(settings);
        IEnumerable<Dx12ModItem> mods = modService.ListMods(gameDir, settings.ResolvedPendingModsDirectory);
        if (enabledOnly)
        {
            mods = mods.Where(m => m.Enabled);
        }
        if (!string.IsNullOrWhiteSpace(characterFilter))
        {
            mods = mods.Where(m =>
                m.Character.Contains(characterFilter, StringComparison.OrdinalIgnoreCase)
                || string.Equals(m.CharacterId, characterFilter, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            mods = mods.Where(m =>
                m.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                || m.Id.Contains(search, StringComparison.OrdinalIgnoreCase)
                || m.Character.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        var list = mods.ToList();
        return (true, new { success = true, gameDirectory = gameDir, count = list.Count, mods = list });
    }

    private static async Task<(bool, object)> ToolModManageAsync(JsonObject args, AppSettings settings)
    {
        var action = (GetString(args, "action") ?? string.Empty).Trim().ToLowerInvariant();
        var gameDir = RequireGameDir(GetString(args, "gameDirectory") ?? settings.GameDirectory);
        var modService = CreateModService(settings);
        var elevation = new ElevationService(modService);

        if (action == "install")
        {
            var zipPath = RequireString(args, "zipPath");
            var res = await elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "install",
                GameDirectory = gameDir,
                Target = Path.GetFullPath(zipPath),
                EnableAfterInstall = GetBool(args, "enable") == true,
                OverwriteExisting = GetBool(args, "overwrite") ?? true,
                CharacterCatalogPath = settings.CharacterCatalogPath,
                SourceUrl = GetString(args, "sourceUrl"),
                PreviewImagePath = GetString(args, "previewImagePath") is { Length: > 0 } p ? Path.GetFullPath(p) : null,
                Notes = GetString(args, "notes")
            });
            return (res.Success, res);
        }

        if (action is "enable" or "disable" or "toggle" or "uninstall")
        {
            var modId = RequireString(args, "modId");
            var res = await elevation.ExecuteAsync(new WorkerRequest
            {
                Action = action,
                GameDirectory = gameDir,
                Target = modId,
                CharacterCatalogPath = settings.CharacterCatalogPath
            });
            return (res.Success, res);
        }

        return (false, new { success = false, error = $"Unsupported action '{action}'. Expected: enable, disable, toggle, install, uninstall." });
    }

    private static (bool, object) ToolModDiagnose(JsonObject args, AppSettings settings)
    {
        var modId = RequireString(args, "modId");
        var mode = (GetString(args, "mode") ?? "diagnose").Trim().ToLowerInvariant();
        var gameDir = RequireGameDir(GetString(args, "gameDirectory") ?? settings.GameDirectory);
        var modService = CreateModService(settings);
        var diagSvc = new ModDiagnosticService(modService);

        if (mode == "explain")
        {
            var vars = GetDoubleDictionary(args, "vars");
            var report = diagSvc.Explain(gameDir, modId, vars);
            return (true, new { success = true, explain = report });
        }

        var diag = diagSvc.Diagnose(gameDir, modId);
        return (diag.ErrorCount == 0, new { success = diag.ErrorCount == 0, report = diag });
    }

    private static async Task<(bool, object)> ToolConvertAsync(JsonObject args, AppSettings settings)
    {
        var action = (GetString(args, "action") ?? "check").Trim().ToLowerInvariant();
        var target = RequireString(args, "source");
        var pendingDir = GetString(args, "pendingDirectory") ?? settings.ResolvedPendingModsDirectory;

        var sourcePath = target;
        PendingModEntry? linkedPending = null;
        if (!File.Exists(sourcePath) && !Directory.Exists(sourcePath))
        {
            var staging = new StagingQueueService();
            linkedPending = staging.FindEntry(pendingDir, target);
            if (linkedPending?.ArchivePath is not null && File.Exists(linkedPending.ArchivePath))
            {
                sourcePath = linkedPending.ArchivePath;
            }
            else if (linkedPending is not null && Directory.Exists(linkedPending.FolderPath))
            {
                sourcePath = linkedPending.FolderPath;
            }
        }

        var charOpt = GetString(args, "character");
        var skinOpt = GetString(args, "skin");
        var converterRaw = GetString(args, "converter")
            ?? (settings.ResolvedConverterEngineMode == AppSettings.EngineModeV3 ? "v3" : "v4");
        var engineVersion = converterRaw.Equals("v3", StringComparison.OrdinalIgnoreCase)
            ? ConverterEngineVersion.V3
            : ConverterEngineVersion.V4;
        var converter = new Dx11AutoConverterService();

        if (action == "check")
        {
            var report = converter.AnalyzePreflight(sourcePath, charOpt, skinOpt, engineVersion);
            var ok = report.Readiness is AutoConvertReadiness.Ready or AutoConvertReadiness.ReadyWithWarnings;
            return (ok, new { success = ok, engine = engineVersion.ToString(), preflight = report });
        }

        if (action == "run")
        {
            var outZip = GetString(args, "outputZip");
            if (string.IsNullOrWhiteSpace(outZip))
            {
                var baseDir = linkedPending?.FolderPath ?? Path.GetDirectoryName(Path.GetFullPath(sourcePath)) ?? Environment.CurrentDirectory;
                var stem = CharacterProfileService.NormalizeId(linkedPending?.Name ?? Path.GetFileNameWithoutExtension(sourcePath));
                var suffix = engineVersion == ConverterEngineVersion.V4 ? "v4" : "v3";
                outZip = Path.Combine(baseDir, $"{stem}-DX12-{suffix}.zip");
            }

            var texCompRaw = GetString(args, "textureCompression");
            var texComp = string.IsNullOrWhiteSpace(texCompRaw)
                ? settings.ResolvedTextureCompressionMode
                : AppSettings.ParseTextureCompressionMode(texCompRaw);

            var result = converter.ConvertToDx12Zip(
                sourcePath,
                outZip,
                new AutoConvertOptions(
                    ModName: GetString(args, "modName") ?? linkedPending?.Name,
                    CharacterOverride: charOpt,
                    SkinOverride: skinOpt,
                    SourceUrl: GetString(args, "sourceUrl") ?? linkedPending?.ProfileUrl,
                    PreviewImagePath: GetString(args, "previewImagePath") ?? linkedPending?.PreviewImagePath,
                    Notes: GetString(args, "notes"),
                    EngineVersion: engineVersion,
                    TextureCompression: texComp));

            if (!result.Success)
            {
                return (false, new { success = false, convert = result });
            }

            ModOperationResult? installRes = null;
            var doInstall = GetBool(args, "install") == true || GetBool(args, "enable") == true;
            if (doInstall)
            {
                var gameDir = RequireGameDir(GetString(args, "gameDirectory") ?? settings.GameDirectory);
                var modService = CreateModService(settings);
                var elevation = new ElevationService(modService);
                installRes = await elevation.ExecuteAsync(new WorkerRequest
                {
                    Action = "install",
                    GameDirectory = gameDir,
                    Target = result.OutputDx12ZipPath!,
                    EnableAfterInstall = GetBool(args, "enable") == true,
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

            var overallOk = result.Success && (installRes?.Success ?? true);
            return (overallOk, new { success = overallOk, convert = result, install = installRes });
        }

        return (false, new { success = false, error = $"Unsupported action '{action}'. Expected: check, run." });
    }

    private static async Task<(bool, object)> ToolPendingAsync(JsonObject args, AppSettings settings)
    {
        var action = (GetString(args, "action") ?? "list").Trim().ToLowerInvariant();
        var pendingDir = GetString(args, "pendingDirectory") ?? settings.ResolvedPendingModsDirectory;
        var staging = new StagingQueueService();

        switch (action)
        {
            case "list":
            {
                var status = GetString(args, "status");
                var items = staging.ScanPendingMods(pendingDir, status);
                return (true, new { success = true, pendingDirectory = pendingDir, count = items.Count, items });
            }
            case "import":
            {
                var srcArchive = RequireString(args, "archivePath");
                var inspection = new Dx11AutoConverterService().InspectPackageForStaging(srcArchive);
                var entry = await staging.ImportLocalPackageAsync(
                    pendingDir,
                    new LocalPendingImportRequest(
                        SourceArchivePath: srcArchive,
                        Name: GetString(args, "name") ?? inspection.SuggestedName,
                        Character: GetString(args, "character") ?? inspection.SuggestedCharacterId ?? inspection.SuggestedCharacterNameEn,
                        Submitter: GetString(args, "author") ?? inspection.SuggestedAuthor,
                        ProfileUrl: GetString(args, "sourceUrl") ?? inspection.SuggestedSourceUrl,
                        Notes: GetString(args, "notes") ?? inspection.SuggestedNotes,
                        PreviewImagePath: GetString(args, "previewImagePath"),
                        PreviewImageBytes: inspection.EmbeddedPreviewBytes,
                        PreviewImageExtension: inspection.EmbeddedPreviewExtension));
                return (true, new
                {
                    success = true,
                    entry,
                    autoMatchedCharacterId = inspection.SuggestedCharacterId,
                    readiness = inspection.Preflight.Readiness.ToString(),
                    matchedSkin = inspection.Preflight.MatchedSkin
                });
            }
            case "mark":
            {
                var target = RequireString(args, "target");
                var status = RequireString(args, "status");
                var updated = await staging.UpdateStatusAsync(
                    pendingDir,
                    target,
                    status,
                    GetString(args, "outputZip"),
                    GetString(args, "installedModId"));
                return (true, new { success = true, item = updated });
            }
            case "prompt":
            {
                var target = RequireString(args, "target");
                var entry = staging.FindEntry(pendingDir, target)
                    ?? throw new InvalidOperationException($"Pending item not found: {target}");
                var prompt = StagingQueueService.BuildAiPortingPrompt(entry);
                return (true, new { success = true, id = entry.Id, prompt });
            }
            default:
                return (false, new { success = false, error = $"Unsupported action '{action}'. Expected: list, import, mark, prompt." });
        }
    }

    private static async Task<(bool, object)> ToolWardrobeAsync(JsonObject args, AppSettings settings)
    {
        var action = (GetString(args, "action") ?? "show").Trim().ToLowerInvariant();
        var modId = RequireString(args, "modId");
        var gameDir = RequireGameDir(GetString(args, "gameDirectory") ?? settings.GameDirectory);
        var modService = CreateModService(settings);
        var wardrobeSvc = new ModWardrobeService(modService);

        if (action == "show")
        {
            var snap = wardrobeSvc.LoadWardrobe(gameDir, modId);
            return (true, new { success = true, wardrobe = snap });
        }

        if (action == "preset_list")
        {
            var snap = wardrobeSvc.LoadWardrobe(gameDir, modId);
            return (true, new { success = true, modId = snap.ModId, activePreset = snap.ActivePreset, presets = snap.Presets });
        }

        var elevation = new ElevationService(modService);
        var reload = GetBool(args, "reload") == true;

        if (action == "set")
        {
            var vars = GetDoubleDictionary(args, "vars");
            var res = await elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "apply-wardrobe",
                GameDirectory = gameDir,
                Target = modId,
                CharacterCatalogPath = settings.CharacterCatalogPath,
                WardrobeVariables = vars,
                SuppressInGameMenu = GetBool(args, "suppressMenu"),
                TriggerHotReload = reload
            });
            return (res.Success, res);
        }

        var presetName = RequireString(args, "presetName");
        if (action == "preset_save")
        {
            var vars = GetDoubleDictionary(args, "vars");
            var res = await elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "save-preset",
                GameDirectory = gameDir,
                Target = modId,
                CharacterCatalogPath = settings.CharacterCatalogPath,
                PresetName = presetName,
                WardrobeVariables = vars.Count > 0 ? vars : null
            });
            return (res.Success, res);
        }

        if (action == "preset_delete")
        {
            var res = await elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "delete-preset",
                GameDirectory = gameDir,
                Target = modId,
                CharacterCatalogPath = settings.CharacterCatalogPath,
                PresetName = presetName
            });
            return (res.Success, res);
        }

        if (action == "preset_apply")
        {
            var snap = wardrobeSvc.LoadWardrobe(gameDir, modId);
            var preset = snap.Presets.FirstOrDefault(p => p.Name.Equals(presetName, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Preset not found: {presetName}");
            var res = await elevation.ExecuteAsync(new WorkerRequest
            {
                Action = "apply-wardrobe",
                GameDirectory = gameDir,
                Target = modId,
                CharacterCatalogPath = settings.CharacterCatalogPath,
                WardrobeVariables = preset.Variables,
                PresetName = preset.Name,
                TriggerHotReload = reload
            });
            return (res.Success, res);
        }

        return (false, new { success = false, error = $"Unsupported action '{action}'. Expected: show, set, preset_list, preset_save, preset_apply, preset_delete." });
    }

    private static async Task<(bool, object)> ToolProfileAsync(JsonObject args, AppSettings settings)
    {
        var action = (GetString(args, "action") ?? "list").Trim().ToLowerInvariant();
        var profileSvc = new CharacterProfileService();

        if (action == "list")
        {
            var profiles = profileSvc.LoadAllProfiles();
            var summary = profiles.Select(p => new
            {
                p.Id,
                p.DisplayName,
                skinCount = p.Skins.Count,
                skins = p.Skins.Select(s => new { s.SkinId, s.DisplayName, s.GameVersion, partCount = s.Parts.Count })
            }).ToList();
            return (true, new { success = true, count = summary.Count, profiles = summary });
        }

        if (action == "show")
        {
            var characterId = RequireString(args, "characterId");
            var skinId = GetString(args, "skinId");
            var profile = profileSvc.GetProfile(characterId)
                ?? throw new InvalidOperationException($"Character profile not found: {characterId}");
            if (!string.IsNullOrWhiteSpace(skinId))
            {
                var skin = profile.Skins.FirstOrDefault(s => s.SkinId.Equals(skinId, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException($"Skin '{skinId}' not found on '{characterId}'.");
                return (true, new { success = true, characterId = profile.Id, displayName = profile.DisplayName, skin });
            }
            return (true, new { success = true, profile });
        }

        if (action == "sync")
        {
            var url = GetString(args, "url") ?? settings.ResolvedProfileIndexUrl;
            var res = await profileSvc.SyncFromRemoteIndexAsync(url, settings.HttpProxy, proxyMode: settings.ResolvedProxyMode);
            return (res.Success, res);
        }

        return (false, new { success = false, error = $"Unsupported action '{action}'. Expected: list, show, sync." });
    }

    private static (bool, object) ToolInjectList(JsonObject args, AppSettings settings)
    {
        var gameDir = GetString(args, "gameDirectory") ?? settings.GameDirectory;
        var service = new DllInjectionService();
        var ordered = settings.ExtraDllEntries.OrderBy(e => e.Order).ToList();
        var plan = service.BuildInjectionPlan(settings, gameDir);
        return (true, new
        {
            success = true,
            masterEnabled = settings.EnableExtraDllInjection,
            count = ordered.Count,
            entries = ordered,
            plan = new
            {
                runtimeChainCount = plan.RuntimeChainEntries.Count,
                externalCount = plan.ExternalEntries.Count,
                warnings = plan.Warnings
            }
        });
    }

    private static (bool, object) ToolInjectManage(JsonObject args, SettingsService settingsService, AppSettings settings)
    {
        var action = (GetString(args, "action") ?? string.Empty).Trim().ToLowerInvariant();
        var gameDir = GetString(args, "gameDirectory") ?? settings.GameDirectory;
        var service = new DllInjectionService();

        void PersistAndSync()
        {
            settingsService.Save(settings);
            if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
            {
                _ = service.SyncToD3dxIni(gameDir, settings);
            }
        }

        switch (action)
        {
            case "set_master":
            {
                var enabled = GetBool(args, "enabled")
                    ?? throw new InvalidOperationException("Missing required boolean parameter: enabled");
                settings.EnableExtraDllInjection = enabled;
                PersistAndSync();
                return (true, new { success = true, masterEnabled = settings.EnableExtraDllInjection, message = $"附加 DLL 注入总开关已设为：{enabled}" });
            }
            case "add":
            {
                var dllPath = RequireString(args, "dllPath");
                var full = DllInjectionService.ResolveEntryFullPath(dllPath, gameDir);
                var check = DllInjectionService.ValidatePeFile(full, gameDir);
                if (!check.IsValid)
                {
                    return (false, new { success = false, validation = check, error = check.Message });
                }

                var mode = ParseDllInjectionMode(GetString(args, "mode") ?? "chain")
                    ?? throw new InvalidOperationException("Invalid mode. Expected: chain, remote, cbt.");

                var entry = new ExtraDllEntry
                {
                    Id = Guid.NewGuid().ToString("N"),
                    DisplayName = GetString(args, "displayName") ?? Path.GetFileName(full),
                    DllPath = full,
                    Enabled = GetBool(args, "enabled") ?? true,
                    Order = settings.ExtraDllEntries.Count == 0 ? 0 : settings.ExtraDllEntries.Max(x => x.Order) + 1,
                    Mode = mode,
                    Notes = GetString(args, "notes")
                };
                settings.ExtraDllEntries.Add(entry);
                settings.EnableExtraDllInjection = true;
                PersistAndSync();
                return (true, new { success = true, entry, message = $"已添加附加 DLL：{entry.DisplayName} (#{entry.Order}, {entry.Mode})" });
            }
            case "remove":
            {
                var target = RequireString(args, "target");
                var removed = settings.ExtraDllEntries.RemoveAll(e => MatchesEntry(e, target));
                if (removed > 0)
                {
                    NormalizeEntryOrder(settings);
                    PersistAndSync();
                }
                return (removed > 0, new { success = removed > 0, removedCount = removed, message = removed > 0 ? $"已移除 {removed} 项附加 DLL。" : $"未找到匹配项：{target}" });
            }
            case "enable":
            case "disable":
            {
                var target = RequireString(args, "target");
                var entry = FindEntry(settings, target)
                    ?? throw new InvalidOperationException($"Extra DLL entry not found: {target}");
                entry.Enabled = action == "enable";
                PersistAndSync();
                return (true, new { success = true, entry, message = $"已{(entry.Enabled ? "启用" : "禁用")}：{entry.DisplayName}" });
            }
            case "mode":
            {
                var target = RequireString(args, "target");
                var entry = FindEntry(settings, target)
                    ?? throw new InvalidOperationException($"Extra DLL entry not found: {target}");
                var mode = ParseDllInjectionMode(RequireString(args, "mode"))
                    ?? throw new InvalidOperationException("Invalid mode. Expected: chain, remote, cbt.");
                if (Dlss5OrchestratorService.IsModeLockedToRuntimeChain(entry) && mode != DllInjectionMode.RuntimeChain)
                {
                    return (false, new
                    {
                        success = false,
                        error = $"条目 {entry.DisplayName} 为 OptiScaler / AMDNR 托管入口，已锁定为 RuntimeChain (chain) 模式，禁止切换为 {mode}。"
                    });
                }
                entry.Mode = mode;
                PersistAndSync();
                return (true, new { success = true, entry, message = $"已将 {entry.DisplayName} 模式设为 {mode}" });
            }
            case "move":
            {
                var target = RequireString(args, "target");
                var position = RequireString(args, "position").Trim().ToLowerInvariant();
                var list = settings.ExtraDllEntries.OrderBy(e => e.Order).ToList();
                var idx = list.FindIndex(e => MatchesEntry(e, target));
                if (idx < 0)
                {
                    throw new InvalidOperationException($"Extra DLL entry not found: {target}");
                }

                var targetIdx = position switch
                {
                    "up" => Math.Max(0, idx - 1),
                    "down" => Math.Min(list.Count - 1, idx + 1),
                    "top" or "first" => 0,
                    "bottom" or "last" => list.Count - 1,
                    _ => int.TryParse(position, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                        ? Math.Clamp(parsed, 0, list.Count - 1)
                        : throw new InvalidOperationException("Invalid position. Expected: up, down, top, bottom, or 0-based index.")
                };

                var item = list[idx];
                list.RemoveAt(idx);
                list.Insert(targetIdx, item);
                for (var i = 0; i < list.Count; i++) list[i].Order = i;
                settings.ExtraDllEntries = list;
                PersistAndSync();
                return (true, new
                {
                    success = true,
                    moved = item,
                    fromIndex = idx,
                    toIndex = targetIdx,
                    entries = list,
                    message = $"已调整顺序：{item.DisplayName} #{idx} -> #{targetIdx}"
                });
            }
            case "sync":
            {
                var reqDir = RequireGameDir(gameDir);
                var res = service.SyncToD3dxIni(reqDir, settings);
                return (res.Success, res);
            }
            case "check":
            {
                var dllPath = GetString(args, "dllPath");
                if (!string.IsNullOrWhiteSpace(dllPath))
                {
                    var v = DllInjectionService.ValidatePeFile(dllPath, gameDir);
                    return (v.IsValid, new { success = v.IsValid, validation = v });
                }
                var plan = service.BuildInjectionPlan(settings, gameDir);
                return (true, new { success = true, plan });
            }
            default:
                return (false, new { success = false, error = $"Unsupported action '{action}'. Expected: set_master, add, remove, enable, disable, mode, move, sync, check." });
        }
    }

    private static (bool, object) ToolGraphicsStatus(JsonObject args, AppSettings settings)
    {
        var gameDir = GetString(args, "gameDirectory") ?? settings.GameDirectory;
        if (!string.IsNullOrWhiteSpace(gameDir))
        {
            settings.GameDirectory = gameDir;
        }

        var gpuSvc = new GpuCapabilityService();
        var healthSvc = new GraphicsHealthCheckService(gpuSvc);
        var orchestrator = new Dlss5OrchestratorService();

        var gpu = gpuSvc.DetectSystemCapabilities();
        var routes = GraphicsExtensionCatalogService.GetBuiltInRoutes();
        var manifest = orchestrator.LoadActiveManifest();
        var health = healthSvc.RunHealthCheck(settings);

        return (true, new
        {
            success = true,
            activeRouteId = settings.ActiveGraphicsRouteId,
            enableExtensionOverlayChinese = settings.EnableExtensionOverlayChinese,
            extensionDownloadSource = settings.ResolvedExtensionDownloadSource,
            multiFrameGen = settings.MultiFrameGen.ToString(),
            manifest,
            gpu,
            routes,
            health
        });
    }

    private static (bool, object) ToolGraphicsManage(JsonObject args, SettingsService settingsService, AppSettings settings)
    {
        var action = (GetString(args, "action") ?? string.Empty).Trim().ToLowerInvariant();
        var gameDir = GetString(args, "gameDirectory") ?? settings.GameDirectory;
        if (!string.IsNullOrWhiteSpace(gameDir))
        {
            settings.GameDirectory = gameDir;
        }

        var gpuSvc = new GpuCapabilityService();
        var healthSvc = new GraphicsHealthCheckService(gpuSvc);
        var orchestrator = new Dlss5OrchestratorService();

        switch (action)
        {
            case "activate":
            {
                var routeId = RequireString(args, "routeId");
                var modeRaw = GetString(args, "mode");
                DllInjectionMode? overrideMode = null;
                if (!string.IsNullOrWhiteSpace(modeRaw))
                {
                    overrideMode = ParseDllInjectionMode(modeRaw)
                        ?? throw new InvalidOperationException("Invalid mode. Expected: chain, remote, cbt.");
                }
                var missing = orchestrator.CheckMissingPrerequisites(routeId, gameDir);
                if (missing.Count > 0)
                {
                    return (false, new { success = false, missingPrerequisites = missing, error = $"路线 {routeId} 缺少前置组件：{string.Join("、", missing)}" });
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
                return (res.Success, res);
            }
            case "deactivate":
            {
                var res = orchestrator.DeactivateActiveRoute(settings, gameDir);
                if (res.Success)
                {
                    settingsService.Save(settings);
                }
                return (res.Success, res);
            }
            case "i18n":
            {
                var enabled = GetBool(args, "enabled")
                    ?? throw new InvalidOperationException("Missing required boolean parameter: enabled");
                settings.EnableExtensionOverlayChinese = enabled;
                settingsService.Save(settings);
                var res = orchestrator.ApplyOverlayChinesePreferenceToActiveWorkspace(settings);
                return (res.Success, res);
            }
            case "source":
            {
                var src = RequireString(args, "source").Trim().ToLowerInvariant();
                if (src is not ("cnb" or "direct" or "cnbfirst" or "officialdirect"))
                {
                    throw new InvalidOperationException("Invalid source. Expected: cnb or direct.");
                }
                settings.ExtensionDownloadSource = src is "direct" or "officialdirect"
                    ? AppSettings.ExtensionDownloadSourceOfficialDirect
                    : AppSettings.ExtensionDownloadSourceCnbFirst;
                settingsService.Save(settings);
                return (true, new { success = true, source = settings.ResolvedExtensionDownloadSource, message = $"组件下载源已切换为：{settings.ResolvedExtensionDownloadSource}" });
            }
            case "mfg":
            {
                var modeRaw = RequireString(args, "mfg").Trim().ToLowerInvariant();
                var parsed = modeRaw switch
                {
                    "default" or "off" or "game" or "gamedefault" => (MultiFrameGenMode?)MultiFrameGenMode.GameDefault,
                    "auto" or "dynamic" or "autodynamic" => MultiFrameGenMode.AutoDynamic,
                    "2x" or "2" or "mfg2x" => MultiFrameGenMode.Mfg2x,
                    "3x" or "3" or "mfg3x" => MultiFrameGenMode.Mfg3x,
                    "4x" or "4" or "mfg4x" => MultiFrameGenMode.Mfg4x,
                    "5x" or "5" or "mfg5x" => MultiFrameGenMode.Mfg5x,
                    "6x" or "6" or "mfg6x" => MultiFrameGenMode.Mfg6x,
                    _ => null
                } ?? throw new InvalidOperationException("Invalid mfg value. Expected: default, auto, 2x, 3x, 4x, 5x, 6x.");

                settings.MultiFrameGen = parsed;
                settingsService.Save(settings);
                var cap = gpuSvc.DetectSystemCapabilities();
                var res = orchestrator.ApplyMultiFrameGenPreferenceToActiveWorkspace(
                    settings,
                    cap.PrimaryAdapter?.Tier ?? GpuArchitectureTier.Unknown);
                return (res.Success, res);
            }
            case "clean_wild":
            {
                var res = healthSvc.ArchiveWildGameRootFiles(RequireGameDir(gameDir));
                return (res.Success, res);
            }
            case "restore_wild":
            {
                var res = healthSvc.RestoreLatestArchivedWildFiles(RequireGameDir(gameDir));
                return (res.Success, res);
            }
            case "diag":
            {
                var outZip = GetString(args, "outputZip")
                    ?? Path.Combine(Environment.CurrentDirectory, $"pbmm-graphics-diag-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
                var res = healthSvc.ExportDiagnosticBundle(outZip, settings);
                return (res.Success, new { res.Success, res.Message, outputZip = outZip });
            }
            default:
                return (false, new { success = false, error = $"Unsupported action '{action}'. Expected: activate, deactivate, i18n, source, mfg, clean_wild, restore_wild, diag." });
        }
    }

    private static (bool, object) ToolConfig(JsonObject args, SettingsService settingsService, AppSettings settings)
    {
        var action = (GetString(args, "action") ?? "get").Trim().ToLowerInvariant();
        if (action == "get")
        {
            return (true, new
            {
                success = true,
                settingsPath = settingsService.SettingsPath,
                effectiveProxy = NetworkProxyHelper.DescribeEffectiveProxy(settings.ResolvedProxyMode, settings.HttpProxy),
                settings
            });
        }

        if (action == "set")
        {
            var updates = args["values"] as JsonObject ?? args;
            if (GetString(updates, "gameDirectory") is { } game) settings.GameDirectory = game;
            if (GetString(updates, "installedModsDirectory") is { } modsDir) settings.InstalledModsDirectory = modsDir.Trim();
            if (GetString(updates, "pendingModsDirectory") is { } pendingDir) settings.PendingModsDirectory = pendingDir;
            if (GetString(updates, "gameLaunchArguments") is { } launchArgs) settings.GameLaunchArguments = launchArgs;
            if (GetBool(updates, "launchGameAsAdmin") is { } bAdmin) settings.LaunchGameAsAdmin = bAdmin;
            if (GetBool(updates, "forceD3d12Launch") is { } bD3d12) settings.ForceD3d12Launch = bD3d12;
            if (GetBool(updates, "autoRestoreVanillaOnExit") is { } bRestore) settings.AutoRestoreVanillaOnExit = bRestore;
            if (GetBool(updates, "autoDisableConflictingMods") is { } bAutoDisable) settings.AutoDisableConflictingMods = bAutoDisable;
            if (GetBool(updates, "deletePendingAfterImport") is { } bDelPending) settings.DeletePendingAfterImport = bDelPending;
            if (GetBool(updates, "autoCheckV3Gate") is { } bV3Gate) settings.AutoCheckV3Gate = bV3Gate;
            if (GetString(updates, "converterEngineMode") is { } conv) settings.ConverterEngineMode = AppSettings.NormalizeConverterEngineMode(conv);
            if (GetString(updates, "textureCompressionMode") is { } tex) settings.TextureCompressionMode = AppSettings.NormalizeTextureCompressionMode(tex);
            if (GetString(updates, "language") is { } lang) settings.Language = LocalizationHelper.NormalizeSetting(lang);
            if (GetString(updates, "theme") is { } theme) settings.Theme = theme.Trim();
            if (GetString(updates, "nsfwFilterMode") is { } nsfw) settings.NsfwFilterMode = nsfw;
            if (GetString(updates, "defaultSort") is { } sort) settings.DefaultSort = sort.Trim();
            if (GetInt(updates, "itemsPerPage") is { } nItems && nItems > 0) settings.ItemsPerPage = Math.Clamp(nItems, 6, 100);
            if (GetInt(updates, "downloadThreadCount") is { } nThreads) settings.DownloadThreadCount = ParallelHttpDownloader.NormalizeThreadCount(nThreads);
            if (GetBool(updates, "enableCrashReportPrompt") is { } bCrash) settings.EnableCrashReportPrompt = bCrash;
            if (GetString(updates, "proxyMode") is { } pMode) settings.ProxyMode = NetworkProxyHelper.NormalizeProxyMode(pMode);
            if (GetString(updates, "httpProxy") is { } proxy)
            {
                settings.HttpProxy = proxy;
                if (GetString(updates, "proxyMode") is null)
                {
                    settings.ProxyMode = string.IsNullOrWhiteSpace(proxy)
                        ? NetworkProxyHelper.ModeSystem
                        : NetworkProxyHelper.ModeCustom;
                }
            }
            if (GetString(updates, "extensionDownloadSource") is { } extSrc)
            {
                settings.ExtensionDownloadSource = extSrc.Equals("direct", StringComparison.OrdinalIgnoreCase)
                    ? AppSettings.ExtensionDownloadSourceOfficialDirect
                    : AppSettings.NormalizeExtensionDownloadSource(extSrc);
            }
            if (GetBool(updates, "enableExtensionOverlayChinese") is { } bExtI18n) settings.EnableExtensionOverlayChinese = bExtI18n;

            settingsService.Save(settings);
            return (true, new { success = true, settingsPath = settingsService.SettingsPath, settings });
        }

        return (false, new { success = false, error = $"Unsupported action '{action}'. Expected: get, set." });
    }

    private static async Task<(bool, object)> ToolRuntimeControlAsync(JsonObject args, AppSettings settings)
    {
        var action = (GetString(args, "action") ?? string.Empty).Trim().ToLowerInvariant();
        var gameDir = RequireGameDir(GetString(args, "gameDirectory") ?? settings.GameDirectory);
        var modService = CreateModService(settings);

        switch (action)
        {
            case "runtime_status":
            {
                var runtimeSvc = new ProjectBunnyRuntimeService();
                var info = runtimeSvc.InspectStatus(gameDir, settings.ResolvedRuntimeDownloadUrl);
                return (true, new { success = true, runtime = info });
            }
            case "reload":
            {
                var res = modService.TriggerHotReload(gameDir);
                return (res.Success, res);
            }
            case "launch":
            {
                var launcher = new GameLauncherService();
                var launchArgs = GetString(args, "launchArgs") ?? settings.GameLaunchArguments;
                var asAdmin = GetBool(args, "asAdmin") ?? settings.LaunchGameAsAdmin;
                var forceD3d12 = GetBool(args, "forceD3d12") ?? settings.ForceD3d12Launch;
                var res = launcher.LaunchGame(gameDir, launchArgs, asAdmin, forceD3d12);
                return (res.Success, res);
            }
            case "capture_mode":
            {
                var enabled = GetBool(args, "enabled");
                if (enabled is null)
                {
                    var health = modService.InspectHealth(gameDir);
                    return (true, new
                    {
                        success = true,
                        isCaptureModeConfigured = health.IsCaptureModeConfigured,
                        liveFrameCaptureReady = health.LiveFrameCaptureReady,
                        requiresRestart = health.RequiresRestartForGateChange
                    });
                }
                var elevation = new ElevationService(modService);
                var res = await elevation.ExecuteAsync(new WorkerRequest
                {
                    Action = enabled.Value ? "capture-mode-on" : "capture-mode-off",
                    GameDirectory = gameDir,
                    KeepModsInCaptureMode = GetBool(args, "keepMods") == true,
                    CharacterCatalogPath = settings.CharacterCatalogPath
                });
                return (res.Success, res);
            }
            case "lock_keys":
            {
                var enabled = GetBool(args, "enabled");
                if (enabled is null)
                {
                    var health = modService.InspectHealth(gameDir);
                    return (true, new { success = true, configuredLocked = health.IsModKeysLockedConfigured, liveLocked = health.LiveModKeysLocked });
                }
                var elevation = new ElevationService(modService);
                var res = await elevation.ExecuteAsync(new WorkerRequest
                {
                    Action = enabled.Value ? "mod-keys-lock-on" : "mod-keys-lock-off",
                    GameDirectory = gameDir,
                    CharacterCatalogPath = settings.CharacterCatalogPath
                });
                return (res.Success, res);
            }
            case "foreground_guard":
            {
                var enabled = GetBool(args, "enabled");
                if (enabled is null)
                {
                    var health = modService.InspectHealth(gameDir);
                    return (true, new { success = true, configured = health.IsForegroundWindowGuardConfigured, live = health.LiveCheckForegroundWindow });
                }
                var elevation = new ElevationService(modService);
                var res = await elevation.ExecuteAsync(new WorkerRequest
                {
                    Action = enabled.Value ? "foreground-guard-on" : "foreground-guard-off",
                    GameDirectory = gameDir,
                    CharacterCatalogPath = settings.CharacterCatalogPath
                });
                return (res.Success, res);
            }
            case "capture":
            {
                var metadataOnly = GetBool(args, "metadataOnly") == true;
                var timeout = GetInt(args, "timeoutSeconds") ?? 35;
                var res = modService.CaptureFrame(gameDir, metadataOnly, timeout);
                return (res.Success, res);
            }
            case "skin_probe":
            {
                var frames = GetInt(args, "frames") ?? 2;
                var timeout = GetInt(args, "timeoutSeconds") ?? 20;
                var outPath = GetString(args, "outputPath");
                var res = modService.CaptureSkinProbe(gameDir, frames, timeout, outPath);
                return (res.Success, new
                {
                    res.Success,
                    res.State,
                    res.ProbeId,
                    res.Pid,
                    res.FramesCaptured,
                    res.PreskinCount,
                    res.DrawCount,
                    res.LinkedDrawCount,
                    res.ShaderLayoutCount,
                    res.NativePaletteViews,
                    res.SavedJsonPath,
                    res.Message
                });
            }
            case "repair_v3":
            {
                var elevation = new ElevationService(modService);
                var res = await elevation.ExecuteAsync(new WorkerRequest
                {
                    Action = "repair-v3",
                    GameDirectory = gameDir,
                    CharacterCatalogPath = settings.CharacterCatalogPath
                });
                return (res.Success, res);
            }
            case "migrate_shaders":
            {
                var hotReload = GetBool(args, "hotReload") ?? true;
                var res = modService.MigrateInstalledModsGlobalShaderHashes(gameDir, hotReload: hotReload);
                return (res.Success, res);
            }
            default:
                return (false, new { success = false, error = $"Unsupported action '{action}'. Expected: runtime_status, reload, launch, capture_mode, lock_keys, foreground_guard, capture, skin_probe, repair_v3, migrate_shaders." });
        }
    }

    #endregion

    #region Tool Definitions

    private static JsonArray BuildToolDefinitions() =>
    [
        ToolDef("pb_status",
            "Inspect overall Project Bunny DX12 environment status: game directory health, v3 gate, installed/enabled mod counts, pending queue count, active graphics route, and DLL injection master state.",
            Props(
                ("gameDirectory", "string", "Optional override for ZZZ game directory."),
                ("pendingDirectory", "string", "Optional override for PendingMods directory."),
                ("profile", "string", "Optional isolated profile name.")
            )),

        ToolDef("pb_mod_list",
            "List installed DX12 mods with optional filtering by enabled status, character, or search text.",
            Props(
                ("enabledOnly", "boolean", "If true, only return enabled mods."),
                ("character", "string", "Optional character ID or name filter."),
                ("search", "string", "Optional substring filter matching mod name, ID, or character."),
                ("gameDirectory", "string", "Optional override for game directory."),
                ("profile", "string", "Optional isolated profile name.")
            )),

        ToolDef("pb_mod_manage",
            "Install, enable, disable, toggle, or uninstall a DX12 mod.",
            Props(
                ("action", "string", "Operation to perform: enable, disable, toggle, install, uninstall.", ["enable", "disable", "toggle", "install", "uninstall"]),
                ("modId", "string", "Mod ID (required for enable/disable/toggle/uninstall)."),
                ("zipPath", "string", "Path to DX12 .zip archive (required for install)."),
                ("enable", "boolean", "For install: enable immediately after installing."),
                ("overwrite", "boolean", "For install: overwrite existing mod if present (default true)."),
                ("sourceUrl", "string", "Optional source URL metadata for install."),
                ("previewImagePath", "string", "Optional preview image path for install."),
                ("notes", "string", "Optional notes for install."),
                ("gameDirectory", "string", "Optional override for game directory."),
                ("profile", "string", "Optional isolated profile name.")
            ),
            ["action"]),

        ToolDef("pb_mod_diagnose",
            "Diagnose common issues in an installed DX12 mod or explain its active draw branches under optional variable overrides.",
            Props(
                ("modId", "string", "Installed mod ID."),
                ("mode", "string", "diagnose (default) or explain.", ["diagnose", "explain"]),
                ("vars", "object", "For explain: map of INI variable name (e.g. $Skirt) to numeric value."),
                ("gameDirectory", "string", "Optional override for game directory."),
                ("profile", "string", "Optional isolated profile name.")
            ),
            ["modId"]),

        ToolDef("pb_convert",
            "Run preflight check or convert a DX11 mod archive/directory/pendingId to DX12 using Converter V4 (default) or V3, with optional auto-install and enable.",
            Props(
                ("action", "string", "check (preflight) or run (convert).", ["check", "run"]),
                ("source", "string", "Path to DX11 .zip/.7z/.rar, directory, or PendingMods item ID."),
                ("character", "string", "Optional character ID override."),
                ("skin", "string", "Optional skin ID override."),
                ("converter", "string", "Converter engine: v4 (default) or v3.", ["v4", "v3"]),
                ("textureCompression", "string", "Texture compression mode: off, balanced, compact.", ["off", "balanced", "compact"]),
                ("outputZip", "string", "Optional output DX12 .zip path."),
                ("modName", "string", "Optional display name for converted mod."),
                ("install", "boolean", "For run: install converted zip into game immediately."),
                ("enable", "boolean", "For run: install and enable immediately."),
                ("gameDirectory", "string", "Optional override for game directory."),
                ("pendingDirectory", "string", "Optional override for PendingMods directory."),
                ("profile", "string", "Optional isolated profile name.")
            ),
            ["action", "source"]),

        ToolDef("pb_pending",
            "Manage the PendingMods staging queue: list items, import a local DX11 archive, mark status, or build an AI porting prompt.",
            Props(
                ("action", "string", "list, import, mark, or prompt.", ["list", "import", "mark", "prompt"]),
                ("status", "string", "For list: filter status (all|pending|converted|installed). For mark: target status."),
                ("archivePath", "string", "For import: path to local .zip/.7z/.rar archive."),
                ("target", "string", "For mark/prompt: pending item ID or folder name."),
                ("name", "string", "Optional mod name override for import."),
                ("character", "string", "Optional character override for import."),
                ("author", "string", "Optional author for import."),
                ("sourceUrl", "string", "Optional source URL for import."),
                ("previewImagePath", "string", "Optional preview image path for import."),
                ("notes", "string", "Optional notes for import."),
                ("outputZip", "string", "For mark: path to converted DX12 zip."),
                ("installedModId", "string", "For mark: installed mod ID."),
                ("pendingDirectory", "string", "Optional override for PendingMods directory."),
                ("profile", "string", "Optional isolated profile name.")
            ),
            ["action"]),

        ToolDef("pb_wardrobe",
            "Inspect or update mod wardrobe variables and presets (supports hot reload).",
            Props(
                ("action", "string", "show, set, preset_list, preset_save, preset_apply, preset_delete.", ["show", "set", "preset_list", "preset_save", "preset_apply", "preset_delete"]),
                ("modId", "string", "Installed mod ID."),
                ("vars", "object", "Map of variable name (e.g. $Skirt) to numeric value (for set / preset_save)."),
                ("presetName", "string", "Preset name (for preset_save / preset_apply / preset_delete)."),
                ("suppressMenu", "boolean", "For set: suppress in-game menu overlay."),
                ("reload", "boolean", "Trigger hot reload after applying changes."),
                ("gameDirectory", "string", "Optional override for game directory."),
                ("profile", "string", "Optional isolated profile name.")
            ),
            ["action", "modId"]),

        ToolDef("pb_profile",
            "Query or sync character skin fingerprint profiles.",
            Props(
                ("action", "string", "list, show, or sync.", ["list", "show", "sync"]),
                ("characterId", "string", "Character ID (required for show)."),
                ("skinId", "string", "Optional skin ID filter for show."),
                ("url", "string", "Optional remote index.json URL override for sync."),
                ("profile", "string", "Optional isolated profile name.")
            ),
            ["action"]),

        ToolDef("pb_inject_list",
            "List extra DLL injection master toggle, priority-ordered DLL entries, and computed injection plan warnings.",
            Props(
                ("gameDirectory", "string", "Optional override for game directory."),
                ("profile", "string", "Optional isolated profile name.")
            )),

        ToolDef("pb_inject_manage",
            "Manage extra DLL injection entries: toggle master switch, add/remove DLLs, enable/disable individual entries, change mode (chain/remote/cbt), reorder priority (move), sync to d3dx.ini, or validate PE files.",
            Props(
                ("action", "string", "set_master, add, remove, enable, disable, mode, move, sync, check.", ["set_master", "add", "remove", "enable", "disable", "mode", "move", "sync", "check"]),
                ("target", "string", "Entry ID, display name, or DLL filename (for remove/enable/disable/mode/move)."),
                ("dllPath", "string", "Path to 64-bit DLL (for add or check)."),
                ("enabled", "boolean", "Boolean state (for set_master or optional on add)."),
                ("mode", "string", "Injection mode: chain, remote, or cbt (for add/mode).", ["chain", "remote", "cbt"]),
                ("position", "string", "For move: up, down, top, bottom, or 0-based target index."),
                ("displayName", "string", "Optional display name for add."),
                ("notes", "string", "Optional notes for add."),
                ("gameDirectory", "string", "Optional override for game directory."),
                ("profile", "string", "Optional isolated profile name.")
            ),
            ["action"]),

        ToolDef("pb_graphics_status",
            "Inspect GPU capabilities, built-in DLSS5/graphics enhancement routes, active route manifest, overlay i18n/source/MFG settings, and read-only health check.",
            Props(
                ("gameDirectory", "string", "Optional override for game directory."),
                ("profile", "string", "Optional isolated profile name.")
            )),

        ToolDef("pb_graphics_manage",
            "Manage DLSS5 / graphics enhancement routes: activate/deactivate route, toggle overlay Chinese i18n, switch download source, set Multi-Frame Gen (MFG) multiplier, archive/restore wild game-root files, or export diagnostic bundle.",
            Props(
                ("action", "string", "activate, deactivate, i18n, source, mfg, clean_wild, restore_wild, diag.", ["activate", "deactivate", "i18n", "source", "mfg", "clean_wild", "restore_wild", "diag"]),
                ("routeId", "string", "Route ID to activate (for activate)."),
                ("mode", "string", "Optional DLL injection mode override for activate: chain, remote, cbt.", ["chain", "remote", "cbt"]),
                ("enabled", "boolean", "For i18n: true to enable Chinese overlay."),
                ("source", "string", "For source: cnb or direct.", ["cnb", "direct"]),
                ("mfg", "string", "For mfg: default, auto, 2x, 3x, 4x, 5x, 6x.", ["default", "auto", "2x", "3x", "4x", "5x", "6x"]),
                ("outputZip", "string", "For diag: optional output diagnostic zip path."),
                ("gameDirectory", "string", "Optional override for game directory."),
                ("profile", "string", "Optional isolated profile name.")
            ),
            ["action"]),

        ToolDef("pb_config",
            "Get or update Project Bunny Mod Manager settings (game/mods/pending dirs, launch args/admin/D3D12, converter engine, texture compression, conflict auto-disable, proxy, theme, language, download threads, extension options).",
            Props(
                ("action", "string", "get or set.", ["get", "set"]),
                ("values", "object", "For set: partial object of AppSettings fields (camelCase, e.g. converterEngineMode, textureCompressionMode, forceD3d12Launch, autoDisableConflictingMods, downloadThreadCount, language, theme, proxyMode, httpProxy)."),
                ("profile", "string", "Optional isolated profile name.")
            ),
            ["action"]),

        ToolDef("pb_runtime_control",
            "Control live runtime and game operations: inspect runtime status, trigger hot reload, launch game, toggle capture mode / mod key lock / foreground guard, capture frame, run live skin probe, repair v3 gate, or migrate global shader hashes.",
            Props(
                ("action", "string", "runtime_status, reload, launch, capture_mode, lock_keys, foreground_guard, capture, skin_probe, repair_v3, migrate_shaders.", ["runtime_status", "reload", "launch", "capture_mode", "lock_keys", "foreground_guard", "capture", "skin_probe", "repair_v3", "migrate_shaders"]),
                ("enabled", "boolean", "Optional toggle value for capture_mode / lock_keys / foreground_guard (omit to query status)."),
                ("keepMods", "boolean", "For capture_mode=true: keep mods active."),
                ("launchArgs", "string", "For launch: custom command-line arguments."),
                ("asAdmin", "boolean", "For launch: run game elevated."),
                ("forceD3d12", "boolean", "For launch: pass -force-d3d12."),
                ("metadataOnly", "boolean", "For capture: capture metadata only."),
                ("frames", "integer", "For skin_probe: number of frames (default 2)."),
                ("timeoutSeconds", "integer", "Timeout in seconds for capture / skin_probe."),
                ("outputPath", "string", "For skin_probe: optional output JSON path."),
                ("hotReload", "boolean", "For migrate_shaders: hot reload after migrating (default true)."),
                ("gameDirectory", "string", "Optional override for game directory."),
                ("profile", "string", "Optional isolated profile name.")
            ),
            ["action"])
    ];

    private static JsonObject ToolDef(string name, string description, JsonObject properties, string[]? required = null)
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties
        };
        if (required is { Length: > 0 })
        {
            var reqArr = new JsonArray();
            foreach (var r in required) reqArr.Add(r);
            schema["required"] = reqArr;
        }
        return new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = schema
        };
    }

    private readonly record struct PropSpec(string Name, string Type, string Desc, string[]? EnumVals = null)
    {
        public static implicit operator PropSpec((string Name, string Type, string Desc) t) => new(t.Name, t.Type, t.Desc, null);
        public static implicit operator PropSpec((string Name, string Type, string Desc, string[] EnumVals) t) => new(t.Name, t.Type, t.Desc, t.EnumVals);
    }

    private static JsonObject Props(params PropSpec[] items)
    {
        var obj = new JsonObject();
        foreach (var item in items)
        {
            var prop = new JsonObject
            {
                ["type"] = item.Type,
                ["description"] = item.Desc
            };
            if (item.EnumVals is { Length: > 0 })
            {
                var arr = new JsonArray();
                foreach (var v in item.EnumVals) arr.Add(v);
                prop["enum"] = arr;
            }
            obj[item.Name] = prop;
        }
        return obj;
    }

    #endregion

    #region Helpers

    private static Dx12ModService CreateModService(AppSettings settings) =>
        new(characterCatalogPath: settings.CharacterCatalogPath, installedModsDirectory: settings.InstalledModsDirectory);

    private static string RequireGameDir(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
        {
            throw new InvalidOperationException("未指定游戏目录。请传入 gameDirectory 或先通过 pb_config(action='set') 保存 gameDirectory。");
        }
        return Path.GetFullPath(dir);
    }

    private static DllInjectionMode? ParseDllInjectionMode(string raw) =>
        raw.Trim().ToLowerInvariant() switch
        {
            "chain" or "runtimechain" => DllInjectionMode.RuntimeChain,
            "remote" or "externalremotethread" => DllInjectionMode.ExternalRemoteThread,
            "cbt" or "externalcbthook" => DllInjectionMode.ExternalCbtHook,
            _ => null
        };

    private static bool MatchesEntry(ExtraDllEntry e, string key) =>
        e.Id.Equals(key, StringComparison.OrdinalIgnoreCase)
        || e.DisplayName.Equals(key, StringComparison.OrdinalIgnoreCase)
        || Path.GetFileName(e.DllPath).Equals(key, StringComparison.OrdinalIgnoreCase);

    private static ExtraDllEntry? FindEntry(AppSettings settings, string key) =>
        settings.ExtraDllEntries.FirstOrDefault(e => MatchesEntry(e, key));

    private static void NormalizeEntryOrder(AppSettings settings)
    {
        var ordered = settings.ExtraDllEntries.OrderBy(e => e.Order).ToList();
        for (var i = 0; i < ordered.Count; i++) ordered[i].Order = i;
        settings.ExtraDllEntries = ordered;
    }

    private static string? GetString(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is null) return null;
        return node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node.ToString();
    }

    private static string RequireString(JsonObject obj, string key)
    {
        var val = GetString(obj, key);
        if (string.IsNullOrWhiteSpace(val))
        {
            throw new InvalidOperationException($"Missing required string parameter: {key}");
        }
        return val;
    }

    private static bool? GetBool(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is null) return null;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return b;
            if (v.TryGetValue<string>(out var s) && bool.TryParse(s, out var parsed)) return parsed;
        }
        return null;
    }

    private static int? GetInt(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is null) return null;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<string>(out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        }
        return null;
    }

    private static Dictionary<string, double> GetDoubleDictionary(JsonObject obj, string key)
    {
        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (!obj.TryGetPropertyValue(key, out var node) || node is not JsonObject sub) return map;
        foreach (var kv in sub)
        {
            if (kv.Value is null) continue;
            if (kv.Value is JsonValue v)
            {
                double val;
                if (v.TryGetValue<double>(out var d)) val = d;
                else if (v.TryGetValue<int>(out var i)) val = i;
                else if (v.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p)) val = p;
                else continue;

                var varName = kv.Key.StartsWith('$') ? kv.Key : "$" + kv.Key;
                map[varName] = val;
            }
        }
        return map;
    }

    private static JsonObject BuildResult(JsonNode? id, JsonNode result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result
    };

    private static JsonObject BuildError(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message
        }
    };

    #endregion
}
