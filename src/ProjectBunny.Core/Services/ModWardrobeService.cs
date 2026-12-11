using System.Text;
using System.Text.Json;
using ProjectBunny.Core.Models;

namespace ProjectBunny.Core.Services;

public sealed class ModWardrobeService
{
    public const string StateFileName = ".pbmm-state.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly Dx12ModService _modService;

    public ModWardrobeService(Dx12ModService? modService = null)
    {
        _modService = modService ?? new Dx12ModService();
    }

    public ModWardrobeSnapshot LoadWardrobe(string gameDirectory, string modId)
    {
        var game = _modService.ValidateGameDirectory(gameDirectory);
        var mod = FindMod(game, modId);
        var iniPath = Path.GetFullPath(Path.Combine(game, mod.IncludePath));
        if (!File.Exists(iniPath))
        {
            throw new InvalidOperationException($"找不到 Mod 入口配置文件：{mod.IncludePath}");
        }

        var iniText = D3dxIniParser.DecodeUtf8(File.ReadAllBytes(iniPath));
        var specs = D3dxIniParser.ExtractVariables(iniText);

        var statePath = ResolveStateFilePath(game, mod);
        var savedState = ReadStateFile(statePath);

        var userIniPath = Path.Combine(game, "d3dx_user.ini");
        var liveUserVars = File.Exists(userIniPath)
            ? D3dxIniParser.ReadUserIniVariables(D3dxIniParser.DecodeUtf8(File.ReadAllBytes(userIniPath)), mod.IncludePath)
            : new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        var entries = new List<ModWardrobeVariableEntry>(specs.Count);
        foreach (var spec in specs)
        {
            double current;
            if (savedState?.Variables is not null && savedState.Variables.TryGetValue(spec.Name, out var savedVal))
            {
                current = savedVal;
            }
            else if (liveUserVars.TryGetValue(spec.Name, out var userVal))
            {
                current = userVal;
            }
            else
            {
                current = spec.DefaultValue;
            }

            entries.Add(new ModWardrobeVariableEntry(
                spec.Name,
                spec.DisplayName,
                current,
                spec.DefaultValue,
                spec.AllowedValues,
                spec.FormattedKey,
                spec.KeyType,
                spec.IsPersistent,
                spec.IsUiInternal));
        }

        return new ModWardrobeSnapshot(
            mod.Id,
            mod.Name,
            mod.Character,
            mod.SkinId,
            mod.SkinName,
            statePath,
            savedState?.ActivePreset,
            savedState?.SuppressInGameMenu ?? false,
            entries,
            savedState?.Presets ?? []);
    }

    public ModOperationResult ApplyVariables(
        string gameDirectory,
        string modId,
        IReadOnlyDictionary<string, double> variableUpdates,
        string? activePreset = null,
        bool? suppressInGameMenu = null,
        bool triggerHotReload = false)
    {
        var game = _modService.ValidateGameDirectory(gameDirectory);
        var mod = FindMod(game, modId);
        var current = LoadWardrobe(game, modId);

        var state = ReadStateFile(current.StateFilePath) ?? new ModStateFile { ModId = mod.Id };
        state.ModId = mod.Id;
        state.ActivePreset = activePreset;
        if (suppressInGameMenu.HasValue)
        {
            state.SuppressInGameMenu = suppressInGameMenu.Value;
        }

        // Seed state with current snapshot values first so all variables remain tracked consistently.
        foreach (var entry in current.Variables)
        {
            if (!state.Variables.ContainsKey(entry.Name))
            {
                state.Variables[entry.Name] = entry.CurrentValue;
            }
        }

        var specLookup = current.Variables.ToDictionary(v => v.Name, StringComparer.OrdinalIgnoreCase);
        var normalizedUpdates = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rawKey, val) in variableUpdates)
        {
            var key = rawKey.StartsWith('$') ? rawKey : "$" + rawKey;
            var canonicalKey = specLookup.TryGetValue(key, out var foundSpec) ? foundSpec.Name : key;
            state.Variables[canonicalKey] = val;
            normalizedUpdates[canonicalKey] = val;
        }

        if (state.SuppressInGameMenu && specLookup.TryGetValue("$menu", out var menuSpec))
        {
            state.Variables[menuSpec.Name] = 0d;
            normalizedUpdates[menuSpec.Name] = 0d;
        }

        state.UpdatedAtUtc = DateTimeOffset.UtcNow;
        WriteStateFile(current.StateFilePath, state);

        // Sync persistent variables into d3dx_user.ini without modifying the mod's original port_v2.ini.
        var persistSync = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (varName, val) in state.Variables)
        {
            if (specLookup.TryGetValue(varName, out var spec) && spec.IsPersistent)
            {
                persistSync[spec.Name] = val;
            }
            else if (normalizedUpdates.ContainsKey(varName))
            {
                persistSync[varName] = val;
            }
        }

        if (persistSync.Count > 0)
        {
            var userIniPath = Path.Combine(game, "d3dx_user.ini");
            var existingText = File.Exists(userIniPath)
                ? D3dxIniParser.DecodeUtf8(File.ReadAllBytes(userIniPath))
                : string.Empty;
            var nextText = D3dxIniParser.UpsertUserIniVariables(existingText, mod.IncludePath, persistSync);
            AtomicWriteUtf8(userIniPath, nextText);
        }

        var reloadMsg = string.Empty;
        if (triggerHotReload)
        {
            var reloadRes = _modService.TriggerHotReload(game);
            reloadMsg = " " + reloadRes.Message;
        }

        var presetHint = string.IsNullOrWhiteSpace(activePreset) ? string.Empty : $"（预设：{activePreset}）";
        return new ModOperationResult(
            true,
            $"已保存「{mod.Name}」的衣橱状态{presetHint}（共同步 {persistSync.Count} 项开关）。{reloadMsg}".Trim());
    }

    public ModOperationResult SavePreset(
        string gameDirectory,
        string modId,
        string presetName,
        IReadOnlyDictionary<string, double>? explicitVariables = null)
    {
        if (string.IsNullOrWhiteSpace(presetName))
        {
            throw new InvalidOperationException("预设名称不能为空。");
        }

        var trimmedName = presetName.Trim();
        var game = _modService.ValidateGameDirectory(gameDirectory);
        var current = LoadWardrobe(game, modId);
        var state = ReadStateFile(current.StateFilePath) ?? new ModStateFile { ModId = current.ModId };

        var vars = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in current.Variables.Where(v => !v.IsUiInternal))
        {
            vars[entry.Name] = entry.CurrentValue;
        }

        if (explicitVariables is not null)
        {
            foreach (var (k, v) in explicitVariables)
            {
                var key = k.StartsWith('$') ? k : "$" + k;
                vars[key] = v;
            }
        }

        var existingIdx = state.Presets.FindIndex(p => p.Name.Equals(trimmedName, StringComparison.OrdinalIgnoreCase));
        var preset = new ModWardrobePreset
        {
            Name = trimmedName,
            Variables = vars,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
        if (existingIdx >= 0)
        {
            state.Presets[existingIdx] = preset;
        }
        else
        {
            state.Presets.Add(preset);
        }

        state.ActivePreset = trimmedName;
        state.UpdatedAtUtc = DateTimeOffset.UtcNow;
        WriteStateFile(current.StateFilePath, state);

        return new ModOperationResult(true, $"已保存预设「{trimmedName}」（包含 {vars.Count} 项外观开关）。");
    }

    public ModOperationResult DeletePreset(string gameDirectory, string modId, string presetName)
    {
        var game = _modService.ValidateGameDirectory(gameDirectory);
        var current = LoadWardrobe(game, modId);
        var state = ReadStateFile(current.StateFilePath);
        if (state is null)
        {
            return new ModOperationResult(false, $"未找到预设「{presetName}」。");
        }

        var removed = state.Presets.RemoveAll(p => p.Name.Equals(presetName.Trim(), StringComparison.OrdinalIgnoreCase));
        if (removed == 0)
        {
            return new ModOperationResult(false, $"未找到预设「{presetName}」。");
        }

        if (string.Equals(state.ActivePreset, presetName.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            state.ActivePreset = null;
        }

        state.UpdatedAtUtc = DateTimeOffset.UtcNow;
        WriteStateFile(current.StateFilePath, state);
        return new ModOperationResult(true, $"已删除预设「{presetName.Trim()}」。");
    }

    public ModOperationResult ApplyPreset(
        string gameDirectory,
        string modId,
        string presetName,
        bool triggerHotReload = false)
    {
        var game = _modService.ValidateGameDirectory(gameDirectory);
        var current = LoadWardrobe(game, modId);
        var preset = current.Presets.FirstOrDefault(p => p.Name.Equals(presetName.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"找不到预设「{presetName}」。");

        return ApplyVariables(
            gameDirectory,
            modId,
            preset.Variables,
            activePreset: preset.Name,
            triggerHotReload: triggerHotReload);
    }

    private Dx12ModItem FindMod(string game, string modId)
    {
        var mods = _modService.ListMods(game);
        return mods.FirstOrDefault(m => m.Id.Equals(modId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"找不到 ID 为 {modId} 的 Mod。");
    }

    private static string ResolveStateFilePath(string game, Dx12ModItem mod)
    {
        if (!string.IsNullOrWhiteSpace(mod.InstalledDirectory) && Directory.Exists(mod.InstalledDirectory))
        {
            return Path.Combine(mod.InstalledDirectory, StateFileName);
        }

        var fallbackDir = Path.Combine(game, Dx12ModService.StoreFolder, "states");
        Directory.CreateDirectory(fallbackDir);
        var safeId = CharacterProfileService.NormalizeId(mod.Id);
        return Path.Combine(fallbackDir, $"{safeId}.state.json");
    }

    private static ModStateFile? ReadStateFile(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ModStateFile>(File.ReadAllText(path, Encoding.UTF8), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static void WriteStateFile(string path, ModStateFile state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicWriteUtf8(path, JsonSerializer.Serialize(state, JsonOptions));
    }

    private static void AtomicWriteUtf8(string path, string content)
    {
        var dir = Path.GetDirectoryName(path) ?? ".";
        var tmp = Path.Combine(dir, $".pbmm-tmp-{Guid.NewGuid():N}.tmp");
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        try
        {
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp))
            {
                File.Delete(tmp);
            }
        }
    }
}
