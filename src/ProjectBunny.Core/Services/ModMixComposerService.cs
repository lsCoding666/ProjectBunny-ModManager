using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;

namespace ProjectBunny.Core.Services;

public sealed record MixManifest(
    string CharacterId,
    string CharacterName,
    string SkinId,
    string SkinName,
    string MixName,
    Dictionary<string, string> PartSources,
    DateTimeOffset CreatedAtUtc);

public sealed class ModMixComposerService
{
    public const string MixManifestFileName = "mix-manifest.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly Regex SectionRegex = new(
        @"^\[[ \t]*([^\]\r\n]+)[ \t]*\][ \t]*\r?\n(.*?)(?=^\[|\z)",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex HashValueRegex = new(
        @"^[ \t]*(?:hash|match_cs_t0_hash)[ \t]*=[ \t]*([0-9a-f]{8,16})\b",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VarTokenRegex = new(
        @"\$([A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.Compiled);

    private static readonly Regex FileLineRegex = new(
        @"^([ \t]*(?:filename|cs|ps|vs|gs|hs|ds|include)[ \t]*=[ \t]*)([^;\r\n]+)(.*)$",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GlobalDeclLineRegex = new(
        @"^[ \t]*global[ \t]+(?:persist[ \t]+)?(\$[A-Za-z0-9_]+).*$",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly Dx12ModService _modService;
    private readonly CharacterProfileService _profileService;

    public ModMixComposerService(
        Dx12ModService? modService = null,
        CharacterProfileService? profileService = null)
    {
        _profileService = profileService ?? new CharacterProfileService();
        _modService = modService ?? new Dx12ModService(profileService: _profileService);
    }

    public ModOperationResult CreateMix(
        string gameDirectory,
        string characterIdOrAlias,
        string skinIdOrAlias,
        IReadOnlyDictionary<string, string> partSources,
        string mixName,
        bool enableAfterCreate = false)
    {
        var game = _modService.ValidateGameDirectory(gameDirectory);
        var profile = _profileService.GetProfile(characterIdOrAlias)
            ?? throw new InvalidOperationException($"找不到角色指纹：{characterIdOrAlias}。请先用 pbmm profile extract 提取该角色皮肤指纹。");

        var skin = _profileService.GetSkin(profile.Id, skinIdOrAlias)
            ?? throw new InvalidOperationException($"角色「{profile.DisplayName}」下找不到皮肤指纹：{skinIdOrAlias}。");

        var effectiveSources = partSources
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Value)
                && !kv.Value.Equals("vanilla", StringComparison.OrdinalIgnoreCase)
                && !kv.Value.Equals("none", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(kv => kv.Key.Trim(), kv => kv.Value.Trim(), StringComparer.OrdinalIgnoreCase);

        if (effectiveSources.Count == 0)
        {
            throw new InvalidOperationException("至少需要为一个部位指定来源 Mod。");
        }

        // Validate every requested PartId belongs to this skin.
        var partsById = skin.Parts.ToDictionary(p => p.PartId, StringComparer.OrdinalIgnoreCase);
        foreach (var partId in effectiveSources.Keys)
        {
            if (!partsById.ContainsKey(partId))
            {
                throw new InvalidOperationException($"皮肤「{skin.DisplayName}」不包含部位：{partId}（可用部位：{string.Join(", ", partsById.Keys)}）。");
            }
        }

        var allMods = _modService.ListMods(game);
        var modsById = allMods.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
        var loadedProfiles = _profileService.LoadAllProfiles();

        // Pre-validate all source mods exist and belong to the SAME (character, skin).
        var distinctModIds = effectiveSources.Values.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var modIniCache = new Dictionary<string, (Dx12ModItem Mod, string IniPath, string IniText)>(StringComparer.OrdinalIgnoreCase);

        foreach (var srcModId in distinctModIds)
        {
            if (!modsById.TryGetValue(srcModId, out var srcMod))
            {
                throw new InvalidOperationException($"找不到来源 Mod：{srcModId}");
            }

            var iniPath = Path.GetFullPath(Path.Combine(game, srcMod.IncludePath));
            if (!File.Exists(iniPath))
            {
                throw new InvalidOperationException($"来源 Mod「{srcMod.Name}」的入口配置不存在：{srcMod.IncludePath}");
            }

            var iniText = D3dxIniParser.DecodeUtf8(File.ReadAllBytes(iniPath));
            var matched = _profileService.IdentifyModSkin(iniText, loadedProfiles);
            if (matched is not null)
            {
                if (!matched.CharacterId.Equals(profile.Id, StringComparison.OrdinalIgnoreCase)
                    || !matched.SkinId.Equals(skin.SkinId, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"拒绝跨皮肤混搭：来源 Mod「{srcMod.Name}」匹配的是 {matched.CharacterName}/{matched.SkinName}，与目标 {profile.DisplayName}/{skin.DisplayName} 不一致。");
                }
            }

            modIniCache[srcModId] = (srcMod, iniPath, iniText);
        }

        // Build target mix folder atomically.
        var cleanName = string.IsNullOrWhiteSpace(mixName)
            ? $"{profile.DisplayName} 混搭 ({skin.DisplayName})"
            : mixName.Trim();
        var slug = CharacterProfileService.NormalizeId($"mix-{profile.Id}-{skin.SkinId}-{Guid.NewGuid().ToString("N")[..6]}");
        var storeMods = Path.Combine(game, Dx12ModService.StoreFolder, "mods");
        Directory.CreateDirectory(storeMods);
        var stageDir = Path.Combine(storeMods, ".mix-stage-" + Guid.NewGuid().ToString("N"));
        var destDir = Path.Combine(storeMods, slug);
        Directory.CreateDirectory(stageDir);

        try
        {
            var sb = new StringBuilder();
            sb.AppendLine($"; Project Bunny DX12 v3 Part-Level Mix: {cleanName}");
            sb.AppendLine($"; Character: {profile.DisplayName} ({profile.Id}) | Skin: {skin.DisplayName} ({skin.SkinId})");
            foreach (var (pid, mid) in effectiveSources.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                sb.AppendLine($";   Part {pid} <- {mid}");
            }
            sb.AppendLine();

            var mergedConstants = new List<string>();
            var mergedPresent = new List<string>();
            var mergedSections = new List<string>();
            var seenGlobalNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var modIndex = 0;
            foreach (var srcModId in distinctModIds)
            {
                modIndex++;
                var prefix = $"m{modIndex}_";
                var (srcMod, srcIniPath, srcIniText) = modIniCache[srcModId];
                var srcDir = Path.GetDirectoryName(srcIniPath) ?? game;
                var assignedParts = effectiveSources
                    .Where(kv => kv.Value.Equals(srcModId, StringComparison.OrdinalIgnoreCase))
                    .Select(kv => partsById[kv.Key])
                    .ToList();

                var targetHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var part in assignedParts)
                {
                    if (!string.IsNullOrWhiteSpace(part.Dx12IbHash))
                    {
                        targetHashes.Add(part.Dx12IbHash.ToLowerInvariant());
                    }
                    if (part.PreSkin is not null && !string.IsNullOrWhiteSpace(part.PreSkin.T0PositionHash))
                    {
                        targetHashes.Add(part.PreSkin.T0PositionHash.ToLowerInvariant());
                    }
                }

                var includeFaceFilters = assignedParts.Any(p =>
                    p.PartId.Equals("Face", StringComparison.OrdinalIgnoreCase)
                    || p.PartId.Equals("EyeBrows", StringComparison.OrdinalIgnoreCase));
                var faceFilterHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (includeFaceFilters && skin.ShaderFilters is not null)
                {
                    foreach (var sf in skin.ShaderFilters)
                    {
                        faceFilterHashes.Add(sf.ShaderHash.ToLowerInvariant());
                    }
                }

                var sections = ParseSections(srcIniText);
                var sectionsByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (sName, sBody) in sections)
                {
                    sectionsByName[sName] = sBody;
                }

                // 1. Seed sections matching this source mod's assigned parts.
                var selectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var queue = new Queue<string>();

                foreach (var (sName, sBody) in sections)
                {
                    if (sName.StartsWith("TextureOverride", StringComparison.OrdinalIgnoreCase))
                    {
                        var matchesHash = HashValueRegex.Matches(sBody)
                            .Any(m => targetHashes.Contains(m.Groups[1].Value.ToLowerInvariant()));
                        if (matchesHash && selectedNames.Add(sName))
                        {
                            queue.Enqueue(sName);
                        }
                    }
                    else if (includeFaceFilters && sName.StartsWith("ShaderOverride", StringComparison.OrdinalIgnoreCase))
                    {
                        var matchesFilter = HashValueRegex.Matches(sBody)
                            .Any(m => faceFilterHashes.Contains(m.Groups[1].Value.ToLowerInvariant()));
                        if (matchesFilter && selectedNames.Add(sName))
                        {
                            queue.Enqueue(sName);
                        }
                    }
                }

                if (selectedNames.Count == 0)
                {
                    throw new InvalidOperationException(
                        $"来源 Mod「{srcMod.Name}」中找不到分配部位（{string.Join(", ", assignedParts.Select(p => p.PartId))}）对应的 TextureOverride。");
                }

                // 2. Closure walk for referenced Resource*, CommandList*, CustomShader* sections.
                var allSectionNames = sectionsByName.Keys.ToList();
                while (queue.Count > 0)
                {
                    var cur = queue.Dequeue();
                    var body = sectionsByName[cur];
                    foreach (var candidate in allSectionNames)
                    {
                        if (selectedNames.Contains(candidate)) continue;
                        if (!(candidate.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                              || candidate.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)
                              || candidate.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }

                        if (ContainsIdentifier(body, candidate) && selectedNames.Add(candidate))
                        {
                            queue.Enqueue(candidate);
                        }
                    }
                }

                // 3. Collect all $vars used by selected sections, pull in [Constants] decls & [Key*] sections.
                var usedVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var sName in selectedNames)
                {
                    foreach (Match vm in VarTokenRegex.Matches(sectionsByName[sName]))
                    {
                        usedVars.Add("$" + vm.Groups[1].Value);
                    }
                }

                foreach (var (sName, sBody) in sections)
                {
                    if (sName.StartsWith("Key", StringComparison.OrdinalIgnoreCase))
                    {
                        var touchesUsedVar = VarTokenRegex.Matches(sBody)
                            .Any(m => usedVars.Contains("$" + m.Groups[1].Value));
                        if (touchesUsedVar)
                        {
                            selectedNames.Add(sName);
                            foreach (Match vm in VarTokenRegex.Matches(sBody))
                            {
                                usedVars.Add("$" + vm.Groups[1].Value);
                            }
                        }
                    }
                }

                // 4. Build rename map for selected sections & used variables.
                var sectionRename = selectedNames.ToDictionary(
                    n => n,
                    n => ApplySectionPrefix(n, prefix),
                    StringComparer.OrdinalIgnoreCase);

                var varRename = usedVars.ToDictionary(
                    v => v,
                    v => "$" + prefix + v.TrimStart('$'),
                    StringComparer.OrdinalIgnoreCase);

                // Extract matching [Constants] lines.
                if (sectionsByName.TryGetValue("Constants", out var constBody))
                {
                    foreach (Match gm in GlobalDeclLineRegex.Matches(constBody))
                    {
                        var origVar = gm.Groups[1].Value;
                        if (!usedVars.Contains(origVar)) continue;
                        var newVar = varRename[origVar];
                        if (seenGlobalNames.Add(newVar))
                        {
                            var rewrittenLine = RewriteIdentifiers(gm.Value.Trim(), sectionRename, varRename);
                            mergedConstants.Add(rewrittenLine);
                        }
                    }
                }

                // Ensure any used var without explicit [Constants] declaration still gets declared.
                foreach (var origVar in usedVars)
                {
                    var newVar = varRename[origVar];
                    if (seenGlobalNames.Add(newVar))
                    {
                        mergedConstants.Add($"global {newVar} = 0");
                    }
                }

                // Extract relevant [Present] post-reset lines for active flags.
                if (sectionsByName.TryGetValue("Present", out var presentBody))
                {
                    foreach (var rawLine in presentBody.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        var trimmed = rawLine.Trim();
                        if (!trimmed.StartsWith("post ", StringComparison.OrdinalIgnoreCase)) continue;
                        if (VarTokenRegex.Matches(trimmed).Any(m => usedVars.Contains("$" + m.Groups[1].Value)))
                        {
                            mergedPresent.Add(RewriteIdentifiers(trimmed, sectionRename, varRename));
                        }
                    }
                }

                // 5. Rewrite & emit selected sections in original order, copying referenced asset files.
                foreach (var (sName, sBody) in sections)
                {
                    if (!selectedNames.Contains(sName)) continue;

                    var newHeader = sectionRename[sName];
                    var rewrittenBody = RewriteIdentifiers(sBody, sectionRename, varRename);
                    rewrittenBody = CopyAndRewriteAssetPaths(rewrittenBody, srcDir, stageDir, $"assets\\m{modIndex}");

                    var blockSb = new StringBuilder();
                    blockSb.AppendLine($"[{newHeader}]");
                    blockSb.AppendLine(rewrittenBody.TrimEnd());
                    mergedSections.Add(blockSb.ToString());
                }
            }

            if (mergedConstants.Count > 0)
            {
                sb.AppendLine("[Constants]");
                foreach (var line in mergedConstants) sb.AppendLine(line);
                sb.AppendLine();
            }

            if (mergedPresent.Count > 0)
            {
                sb.AppendLine("[Present]");
                foreach (var line in mergedPresent) sb.AppendLine(line);
                sb.AppendLine();
            }

            foreach (var sec in mergedSections)
            {
                sb.AppendLine(sec);
            }

            var entryIniPath = Path.Combine(stageDir, "port_v2.ini");
            var iniBytes = new UTF8Encoding(false).GetBytes(sb.ToString());
            File.WriteAllBytes(entryIniPath, iniBytes);

            // Copy preview image from the first source mod if available.
            var firstPreview = modIniCache[distinctModIds[0]].Mod.PreviewImagePath;
            if (!string.IsNullOrWhiteSpace(firstPreview) && File.Exists(firstPreview))
            {
                var ext = Path.GetExtension(firstPreview).ToLowerInvariant();
                if (ext is not (".jpg" or ".jpeg" or ".png")) ext = ".jpg";
                File.Copy(firstPreview, Path.Combine(stageDir, "preview" + ext), overwrite: true);
            }

            // Write .package.json and mix-manifest.json.
            var entryHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(iniBytes)).ToLowerInvariant();
            var notesSummary = $"混搭来源（{skin.DisplayName}）：" + string.Join("；", effectiveSources.Select(kv => $"{kv.Key}={kv.Value}"));
            var installRecord = new
            {
                name = cleanName,
                entry = "port_v2.ini",
                entryHash,
                character = profile.DisplayName,
                notes = notesSummary
            };
            File.WriteAllText(
                Path.Combine(stageDir, Dx12ModService.InstallRecordName),
                JsonSerializer.Serialize(installRecord, JsonOptions),
                new UTF8Encoding(false));

            var mixManifest = new MixManifest(
                profile.Id,
                profile.DisplayName,
                skin.SkinId,
                skin.DisplayName,
                cleanName,
                effectiveSources,
                DateTimeOffset.UtcNow);
            File.WriteAllText(
                Path.Combine(stageDir, MixManifestFileName),
                JsonSerializer.Serialize(mixManifest, JsonOptions),
                new UTF8Encoding(false));

            Directory.Move(stageDir, destDir);

            // Post-compile self-diagnosis to enforce v3 compliance before enabling.
            var diagSvc = new ModDiagnosticService(_modService, _profileService);
            var diag = diagSvc.Diagnose(game, slug);
            if (diag.ErrorCount > 0)
            {
                var errMsgs = string.Join("；", diag.Findings.Where(f => f.Severity == "error").Select(f => f.Message));
                Directory.Delete(destDir, recursive: true);
                throw new InvalidOperationException($"混搭编译产物未通过 v3 合规自检，已自动回滚：{errMsgs}");
            }

            var warnings = diag.Findings.Where(f => f.Severity == "warning").Select(f => f.Message).ToList();
            if (enableAfterCreate)
            {
                var enableRes = _modService.SetModEnabled(game, slug, enabled: true);
                if (enableRes.Warnings is not null) warnings.AddRange(enableRes.Warnings);
                return new ModOperationResult(
                    enableRes.Success,
                    $"已生成混搭包「{cleanName}」({slug})。{enableRes.Message}",
                    enableRes.DisabledConflicts,
                    warnings.Count > 0 ? warnings : null,
                    InstalledModId: slug);
            }

            return new ModOperationResult(
                true,
                $"已生成混搭包「{cleanName}」({slug})，共合成 {effectiveSources.Count} 个部位（通过 v3 自检）。",
                Warnings: warnings.Count > 0 ? warnings : null,
                InstalledModId: slug);
        }
        finally
        {
            if (Directory.Exists(stageDir))
            {
                try { Directory.Delete(stageDir, recursive: true); } catch { }
            }
        }
    }

    private static string ApplySectionPrefix(string sectionName, string prefix)
    {
        string[] knownPrefixes =
        [
            "TextureOverride_PreSkin_",
            "TextureOverride_",
            "TextureOverride",
            "ShaderOverride_",
            "ShaderOverride",
            "CommandList_",
            "CommandList",
            "CustomShader_",
            "CustomShader",
            "Resource_",
            "Resource",
            "Key"
        ];

        foreach (var kp in knownPrefixes)
        {
            if (sectionName.StartsWith(kp, StringComparison.OrdinalIgnoreCase))
            {
                return kp + prefix + sectionName[kp.Length..];
            }
        }
        return prefix + sectionName;
    }

    private static string RewriteIdentifiers(
        string text,
        Dictionary<string, string> sectionRename,
        Dictionary<string, string> varRename)
    {
        var result = text;

        // Replace longer names first to avoid prefix clobbering.
        foreach (var (oldSec, newSec) in sectionRename.OrderByDescending(kv => kv.Key.Length))
        {
            result = Regex.Replace(
                result,
                $@"(?<![A-Za-z0-9_]){Regex.Escape(oldSec)}(?![A-Za-z0-9_])",
                newSec,
                RegexOptions.IgnoreCase);
        }

        foreach (var (oldVar, newVar) in varRename.OrderByDescending(kv => kv.Key.Length))
        {
            result = Regex.Replace(
                result,
                $@"{Regex.Escape(oldVar)}(?![A-Za-z0-9_])",
                newVar.Replace("$", "$$"),
                RegexOptions.IgnoreCase);
        }

        return result;
    }

    private static string CopyAndRewriteAssetPaths(string body, string srcModDir, string stageDir, string assetSubFolderWin)
    {
        return FileLineRegex.Replace(body, m =>
        {
            var left = m.Groups[1].Value;
            var rawPath = m.Groups[2].Value.Trim().Trim('"');
            var tail = m.Groups[3].Value;

            if (string.IsNullOrWhiteSpace(rawPath))
            {
                return m.Value;
            }

            var cmd = left.Split('=')[0].Trim();
            if (cmd.EndsWith("s", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(Path.GetExtension(rawPath)))
            {
                return m.Value;
            }

            var cleanRelPosix = D3dxIniParser.ValidateMemberPath(rawPath);
            var srcFile = Path.GetFullPath(Path.Combine(srcModDir, cleanRelPosix.Replace('/', Path.DirectorySeparatorChar)));
            var relWin = cleanRelPosix.Replace('/', '\\');
            var destRelWin = $@"{assetSubFolderWin}\{relWin}";
            var destFile = Path.GetFullPath(Path.Combine(stageDir, destRelWin));

            if (File.Exists(srcFile))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);
                if (!File.Exists(destFile))
                {
                    File.Copy(srcFile, destFile, overwrite: false);
                }
            }

            return $"{left}{destRelWin}{tail}";
        });
    }

    private static bool ContainsIdentifier(string body, string identifier) =>
        Regex.IsMatch(body, $@"(?<![A-Za-z0-9_]){Regex.Escape(identifier)}(?![A-Za-z0-9_])", RegexOptions.IgnoreCase);

    private static List<(string Name, string Body)> ParseSections(string iniText)
    {
        var list = new List<(string, string)>();
        foreach (Match m in SectionRegex.Matches(iniText))
        {
            list.Add((m.Groups[1].Value.Trim(), m.Groups[2].Value));
        }
        return list;
    }
}
