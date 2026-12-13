using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;

namespace ProjectBunny.Core.Services;

public sealed class CharacterProfileService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly Regex SectionRegex = new(
        @"^\[[ \t]*([^\]\r\n]+)[ \t]*\][ \t]*\r?\n(.*?)(?=^\[|\z)",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex AssignmentRegex = new(
        @"^[ \t]*([\w.\-]+)[ \t]*=[ \t]*([^;\r\n]+)",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex IdCleanRegex = new(@"[^\p{L}\p{Nd}_-]+", RegexOptions.Compiled);

    private readonly IReadOnlyList<string> _searchDirectories;
    private readonly string _userProfilesDirectory;

    public CharacterProfileService(
        IEnumerable<string>? searchDirectories = null,
        string? userProfilesDirectory = null)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _userProfilesDirectory = string.IsNullOrWhiteSpace(userProfilesDirectory)
            ? Path.Combine(localAppData, Dx12ModService.StoreFolder, "profiles")
            : Path.GetFullPath(userProfilesDirectory);

        if (searchDirectories is not null)
        {
            _searchDirectories = searchDirectories
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        else
        {
            var dirs = new List<string>();
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home))
            {
                dirs.Add(Path.Combine(home, ".agents", "skills", "port-dx12-mods", "references", "profiles"));
            }

            dirs.Add(Path.Combine(AppContext.BaseDirectory, "bundled-skills", "port-dx12-mods", "references", "profiles"));

            // Also support running directly from repo/bin directories during development/testing.
            var probe = new DirectoryInfo(AppContext.BaseDirectory);
            for (var depth = 0; depth < 6 && probe is not null; depth++)
            {
                var candidate = Path.Combine(probe.FullName, "bundled-skills", "port-dx12-mods", "references", "profiles");
                if (Directory.Exists(candidate))
                {
                    dirs.Add(candidate);
                    break;
                }
                probe = probe.Parent;
            }

            dirs.Add(_userProfilesDirectory);
            _searchDirectories = dirs.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public string UserProfilesDirectory => _userProfilesDirectory;

    public IReadOnlyList<CharacterProfile> LoadAllProfiles() =>
        LoadAllProfileEntries().Select(e => e.Profile).ToList();

    public IReadOnlyList<CharacterProfileEntry> LoadAllProfileEntries()
    {
        var byId = new Dictionary<string, CharacterProfileEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in _searchDirectories)
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            var isUserDir = Path.GetFullPath(dir).Equals(Path.GetFullPath(_userProfilesDirectory), StringComparison.OrdinalIgnoreCase);
            var sourceLabel = isUserDir ? "user" : "bundled";

            foreach (var file in Directory.EnumerateFiles(dir, "*.json", SearchOption.TopDirectoryOnly)
                         .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                if (Path.GetFileName(file).Equals("index.json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    var text = File.ReadAllText(file, Encoding.UTF8);
                    var rawProfile = TryParseCharacterProfile(text);
                    if (rawProfile is null)
                    {
                        continue;
                    }

                    var profile = CanonicalizeProfile(rawProfile);
                    if (byId.TryGetValue(profile.Id, out var existing))
                    {
                        var merged = MergeProfiles(existing.Profile, profile);
                        var nextSource = existing.Source == sourceLabel ? sourceLabel : "merged";
                        byId[profile.Id] = new CharacterProfileEntry(merged, nextSource, file);
                    }
                    else
                    {
                        byId[profile.Id] = new CharacterProfileEntry(profile, sourceLabel, file);
                    }
                }
                catch
                {
                    // Skip legacy/non-character-profile JSON files (e.g. eldreda-body.json).
                }
            }
        }

        var list = byId.Values
            .OrderBy(e => e.Profile.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        ZzzCharacterRegistry.EnsureProfileCharactersRegistered(list.Select(e => e.Profile));
        return list;
    }

    public CharacterProfile ImportProfileJson(string jsonPath, string? outputDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(jsonPath) || !File.Exists(jsonPath))
        {
            throw new InvalidOperationException($"找不到指纹 JSON 文件：{jsonPath}");
        }

        var text = File.ReadAllText(jsonPath, Encoding.UTF8);
        var parsed = TryParseCharacterProfile(text)
            ?? throw new InvalidOperationException("所选 JSON 不是有效的角色皮肤指纹文件（缺少 id 或 skins 数组）。");

        var targetDir = string.IsNullOrWhiteSpace(outputDirectory) ? _userProfilesDirectory : Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(targetDir);
        var normalized = CanonicalizeProfile(parsed);
        var dest = Path.Combine(targetDir, $"{normalized.Id}.json");
        File.WriteAllText(dest, JsonSerializer.Serialize(normalized, JsonOptions), new UTF8Encoding(false));
        return normalized;
    }

    public string ExportProfileJson(string characterIdOrAlias, string outputFilePath)
    {
        var profile = GetProfile(characterIdOrAlias)
            ?? throw new InvalidOperationException($"找不到角色指纹：{characterIdOrAlias}");
        var full = Path.GetFullPath(outputFilePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, JsonSerializer.Serialize(profile, JsonOptions), new UTF8Encoding(false));
        return full;
    }

    private const string RemoteSyncStateFileName = ".remote-sync-state.json";

    private sealed record RemoteSyncState(string? UpdatedAt, DateTimeOffset SyncedAtUtc, int DownloadedCount);

    public async Task<ProfileSyncResult> SyncFromRemoteIfUpdatedAsync(
        string indexUrl,
        string? httpProxy = null,
        CancellationToken ct = default,
        string? proxyMode = null)
    {
        if (string.IsNullOrWhiteSpace(indexUrl))
        {
            return new ProfileSyncResult(false, "未配置在线指纹库索引 URL。", 0, 0, []);
        }

        using var handler = NetworkProxyHelper.CreateHttpHandler(proxyMode, httpProxy, connectTimeout: TimeSpan.FromSeconds(10));
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ProjectBunnyModManager/1.0");

        var indexUri = new Uri(indexUrl.Trim());
        var indexJson = await client.GetStringAsync(indexUri, ct).ConfigureAwait(false);
        var (remoteUpdatedAt, entries) = ParseRemoteProfileIndex(indexJson);
        if (entries.Count == 0)
        {
            return new ProfileSyncResult(false, "远端索引不包含任何角色指纹条目。", 0, 0, []);
        }

        var statePath = Path.Combine(_userProfilesDirectory, RemoteSyncStateFileName);
        if (!string.IsNullOrWhiteSpace(remoteUpdatedAt)
            && Directory.Exists(_userProfilesDirectory)
            && File.Exists(statePath))
        {
            try
            {
                var prev = JsonSerializer.Deserialize<RemoteSyncState>(File.ReadAllText(statePath, Encoding.UTF8), JsonOptions);
                var hasCachedProfiles = Directory.EnumerateFiles(_userProfilesDirectory, "*.json", SearchOption.TopDirectoryOnly)
                    .Any(f => !Path.GetFileName(f).StartsWith(".", StringComparison.Ordinal)
                              && !Path.GetFileName(f).Equals("index.json", StringComparison.OrdinalIgnoreCase));
                if (hasCachedProfiles
                    && prev is not null
                    && string.Equals(prev.UpdatedAt, remoteUpdatedAt, StringComparison.OrdinalIgnoreCase))
                {
                    return new ProfileSyncResult(true, "本地角色指纹库已是最新。", 0, 0, []);
                }
            }
            catch
            {
                // Ignore corrupted state file and proceed with sync.
            }
        }

        return await DownloadRemoteProfileEntriesAsync(client, indexUri, remoteUpdatedAt, entries, ct).ConfigureAwait(false);
    }

    public async Task<ProfileSyncResult> SyncFromRemoteIndexAsync(
        string indexUrl,
        string? httpProxy = null,
        CancellationToken ct = default,
        string? proxyMode = null)
    {
        if (string.IsNullOrWhiteSpace(indexUrl))
        {
            throw new InvalidOperationException("未配置在线指纹库索引 URL。");
        }

        using var handler = NetworkProxyHelper.CreateHttpHandler(proxyMode, httpProxy);
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ProjectBunnyModManager/1.0");

        var indexUri = new Uri(indexUrl.Trim());
        var indexJson = await client.GetStringAsync(indexUri, ct).ConfigureAwait(false);
        var (remoteUpdatedAt, entries) = ParseRemoteProfileIndex(indexJson);
        if (entries.Count == 0)
        {
            return new ProfileSyncResult(false, "远端索引不包含任何角色指纹条目。", 0, 0, []);
        }

        return await DownloadRemoteProfileEntriesAsync(client, indexUri, remoteUpdatedAt, entries, ct).ConfigureAwait(false);
    }

    internal static (string? UpdatedAt, IReadOnlyList<ProfileRemoteIndexEntry> Entries) ParseRemoteProfileIndex(string indexJson)
    {
        using var doc = JsonDocument.Parse(indexJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return (null, []);
        }

        string? updatedAt = null;
        if (root.TryGetProperty("updatedAt", out var upEl) && upEl.ValueKind == JsonValueKind.String)
        {
            updatedAt = upEl.GetString()?.Trim();
        }

        if (!root.TryGetProperty("profiles", out var profEl) || profEl.ValueKind != JsonValueKind.Array)
        {
            return (updatedAt, []);
        }

        var entries = new List<ProfileRemoteIndexEntry>();
        foreach (var item in profEl.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var file = item.GetString()?.Trim();
                if (string.IsNullOrWhiteSpace(file)) continue;
                var id = Path.GetFileNameWithoutExtension(file);
                entries.Add(new ProfileRemoteIndexEntry(id, file));
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                var file = item.TryGetProperty("file", out var fEl) ? fEl.GetString()?.Trim() : null;
                var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(file)) continue;
                if (string.IsNullOrWhiteSpace(id)) id = Path.GetFileNameWithoutExtension(file);
                var displayName = item.TryGetProperty("displayName", out var dnEl) ? dnEl.GetString() : null;
                var gameVersion = item.TryGetProperty("gameVersion", out var gvEl) ? gvEl.GetString() : null;
                entries.Add(new ProfileRemoteIndexEntry(id!, file, displayName, gameVersion));
            }
        }

        return (updatedAt, entries);
    }

    private async Task<ProfileSyncResult> DownloadRemoteProfileEntriesAsync(
        HttpClient client,
        Uri indexUri,
        string? remoteUpdatedAt,
        IReadOnlyList<ProfileRemoteIndexEntry> entries,
        CancellationToken ct)
    {
        Directory.CreateDirectory(_userProfilesDirectory);
        var updatedIds = new List<string>();
        var skipped = 0;
        var gate = new SemaphoreSlim(4, 4);
        var lockObj = new object();

        var tasks = entries.Select(async entry =>
        {
            if (string.IsNullOrWhiteSpace(entry.File))
            {
                Interlocked.Increment(ref skipped);
                return;
            }

            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var fileUri = Uri.TryCreate(entry.File, UriKind.Absolute, out var abs)
                    ? abs
                    : new Uri(indexUri, entry.File);
                var profileJson = await client.GetStringAsync(fileUri, ct).ConfigureAwait(false);
                var parsed = TryParseCharacterProfile(profileJson);
                if (parsed is null)
                {
                    Interlocked.Increment(ref skipped);
                    return;
                }

                var id = NormalizeId(parsed.Id);
                var dest = Path.Combine(_userProfilesDirectory, $"{id}.json");
                File.WriteAllText(dest, JsonSerializer.Serialize(parsed with { Id = id }, JsonOptions), new UTF8Encoding(false));
                lock (lockObj)
                {
                    updatedIds.Add(id);
                }
            }
            catch
            {
                Interlocked.Increment(ref skipped);
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(false);

        var ok = updatedIds.Count > 0;
        if (ok)
        {
            try
            {
                var statePath = Path.Combine(_userProfilesDirectory, RemoteSyncStateFileName);
                var state = new RemoteSyncState(remoteUpdatedAt, DateTimeOffset.UtcNow, updatedIds.Count);
                File.WriteAllText(statePath, JsonSerializer.Serialize(state, JsonOptions), new UTF8Encoding(false));
            }
            catch
            {
                // Non-fatal state write error.
            }
        }

        var msg = ok
            ? $"已从远端同步 {updatedIds.Count} 份角色皮肤指纹（跳过 {skipped} 份）。"
            : $"同步失败：未能下载到有效的角色指纹（跳过 {skipped} 份）。";
        return new ProfileSyncResult(ok, msg, updatedIds.Count, skipped, updatedIds);
    }

    public CharacterProfile? GetProfile(string characterIdOrAlias)
    {
        if (string.IsNullOrWhiteSpace(characterIdOrAlias))
        {
            return null;
        }

        var query = characterIdOrAlias.Trim();
        var profiles = LoadAllProfiles();
        return profiles.FirstOrDefault(p =>
            p.Id.Equals(query, StringComparison.OrdinalIgnoreCase)
            || p.DisplayName.Equals(query, StringComparison.OrdinalIgnoreCase)
            || p.Aliases.Any(a => a.Equals(query, StringComparison.OrdinalIgnoreCase)));
    }

    public CharacterSkinProfile? GetSkin(string characterIdOrAlias, string? skinIdOrAlias = null)
    {
        var profile = GetProfile(characterIdOrAlias);
        if (profile is null || profile.Skins.Count == 0)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(skinIdOrAlias))
        {
            return profile.Skins.FirstOrDefault(s => s.SkinId.Equals("default", StringComparison.OrdinalIgnoreCase))
                ?? profile.Skins[0];
        }

        var q = skinIdOrAlias.Trim();
        return profile.Skins.FirstOrDefault(s =>
            s.SkinId.Equals(q, StringComparison.OrdinalIgnoreCase)
            || s.DisplayName.Equals(q, StringComparison.OrdinalIgnoreCase)
            || s.Aliases.Any(a => a.Equals(q, StringComparison.OrdinalIgnoreCase)));
    }

    public SkinMatchResult? IdentifyModSkin(string iniText, IReadOnlyList<CharacterProfile>? profiles = null)
    {
        var allProfiles = profiles ?? LoadAllProfiles();
        if (allProfiles.Count == 0 || string.IsNullOrWhiteSpace(iniText))
        {
            return null;
        }

        var targetHashes = D3dxIniParser.ExtractOverrideTargets(iniText);
        if (targetHashes.Count == 0)
        {
            return null;
        }

        SkinMatchResult? best = null;
        foreach (var profile in allProfiles)
        {
            foreach (var skin in profile.Skins)
            {
                var matchedParts = new List<string>();
                var score = 0;

                foreach (var part in skin.Parts)
                {
                    var matched = false;
                    if (!string.IsNullOrWhiteSpace(part.Dx12IbHash)
                        && targetHashes.Contains(part.Dx12IbHash.ToLowerInvariant()))
                    {
                        matched = true;
                        score += 3;
                    }

                    if (part.PreSkin is not null)
                    {
                        if (!string.IsNullOrWhiteSpace(part.PreSkin.T0PositionHash)
                            && targetHashes.Contains(part.PreSkin.T0PositionHash.ToLowerInvariant()))
                        {
                            matched = true;
                            score += 4;
                        }
                    }

                    if (matched)
                    {
                        matchedParts.Add(part.PartId);
                    }
                }

                if (score <= 0)
                {
                    continue;
                }

                var candidate = new SkinMatchResult(
                    profile.Id,
                    profile.DisplayName,
                    skin.SkinId,
                    skin.DisplayName,
                    skin.GameVersion,
                    matchedParts.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    score,
                    IsExactSkinMatch: matchedParts.Count > 0);

                if (best is null || candidate.MatchScore > best.MatchScore)
                {
                    best = candidate;
                }
            }
        }

        return best;
    }

    public CharacterSkinProfile ExtractSkinFromIni(
        string iniText,
        string skinId,
        string skinDisplayName,
        string gameVersion = "3.4.0",
        IReadOnlyList<string>? aliases = null)
    {
        var sections = ParseSections(iniText);

        var preskinByOutRes = new Dictionary<string, (string SectionName, PreSkinSignature Signature)>(StringComparer.OrdinalIgnoreCase);
        var preskinByName = new Dictionary<string, PreSkinSignature>(StringComparer.OrdinalIgnoreCase);
        var shaderFilters = new List<CharacterShaderFilterProfile>();
        var rawDraws = new List<(string SectionName, string IbHash, int FirstIndex, int IndexCount, int Instances, string? Vb0Resource)>();

        foreach (var (name, body) in sections)
        {
            var kv = ParseAssignments(body);
            if (name.StartsWith("ShaderOverride", StringComparison.OrdinalIgnoreCase))
            {
                if (kv.TryGetValue("hash", out var shHash)
                    && kv.TryGetValue("filter_index", out var fiStr)
                    && int.TryParse(fiStr, out var fi))
                {
                    shaderFilters.Add(new CharacterShaderFilterProfile(name, shHash.ToLowerInvariant(), fi));
                }
                continue;
            }

            if (!name.StartsWith("TextureOverride", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (kv.TryGetValue("cs_hash", out var csHash)
                && kv.TryGetValue("match_cs_t0_hash", out var t0Hash))
            {
                kv.TryGetValue("match_cs_t1_hash", out var t1Hash);
                var paletteSlot = kv.TryGetValue("cs_palette_srv_slot", out var slotStr) && int.TryParse(slotStr, out var ps) ? ps : 2;
                var sig = new PreSkinSignature(
                    csHash.ToLowerInvariant(),
                    t0Hash.ToLowerInvariant(),
                    (t1Hash ?? string.Empty).ToLowerInvariant(),
                    paletteSlot);

                preskinByName[InferPartId(name)] = sig;
                if (kv.TryGetValue("cs_preskin_output_resource", out var outRes))
                {
                    preskinByOutRes[outRes.Trim()] = (name, sig);
                }
                continue;
            }

            if (kv.TryGetValue("hash", out var ibHash) && !ibHash.Equals("deadbeef", StringComparison.OrdinalIgnoreCase))
            {
                var first = kv.TryGetValue("match_first_index", out var fStr) && int.TryParse(fStr, out var f) ? f : 0;
                var count = kv.TryGetValue("match_index_count", out var cStr) && int.TryParse(cStr, out var c) ? c : 0;
                var inst = kv.TryGetValue("match_instance_count", out var iStr) && int.TryParse(iStr, out var ins) ? ins : 1;
                string? vb0Res = null;
                if (kv.TryGetValue("vb0", out var vb0Val))
                {
                    vb0Res = vb0Val.StartsWith("ref ", StringComparison.OrdinalIgnoreCase)
                        ? vb0Val[4..].Trim()
                        : vb0Val.Trim();
                }

                rawDraws.Add((name, ibHash.ToLowerInvariant(), first, count, inst, vb0Res));
            }
        }

        // Group draws by IB hash so BodyA + BodyB share one Part entry.
        var parts = new List<CharacterPartProfile>();
        foreach (var grp in rawDraws.GroupBy(d => d.IbHash, StringComparer.OrdinalIgnoreCase))
        {
            var firstDraw = grp.First();
            var partId = InferPartId(firstDraw.SectionName);
            var ranges = grp
                .Where(d => d.IndexCount > 0)
                .OrderBy(d => d.FirstIndex)
                .Select((d, idx) => new PartDrawRange(
                    InferSubpartName(d.SectionName, partId, idx),
                    d.FirstIndex,
                    d.IndexCount,
                    d.Instances))
                .DistinctBy(r => (r.FirstIndex, r.IndexCount))
                .ToList();

            PreSkinSignature? linkedPreSkin = null;
            foreach (var d in grp)
            {
                if (!string.IsNullOrWhiteSpace(d.Vb0Resource)
                    && preskinByOutRes.TryGetValue(d.Vb0Resource, out var found))
                {
                    linkedPreSkin = found.Signature;
                    break;
                }
            }

            if (linkedPreSkin is null && preskinByName.TryGetValue(partId, out var byNameSig))
            {
                linkedPreSkin = byNameSig;
            }

            parts.Add(new CharacterPartProfile(
                partId,
                FriendlyPartDisplayName(partId),
                grp.Key.ToLowerInvariant(),
                ranges,
                linkedPreSkin));
        }

        return new CharacterSkinProfile(
            NormalizeId(skinId),
            string.IsNullOrWhiteSpace(skinDisplayName) ? skinId : skinDisplayName.Trim(),
            aliases ?? [skinId, skinDisplayName],
            string.IsNullOrWhiteSpace(gameVersion) ? "3.4.0" : gameVersion.Trim(),
            parts,
            shaderFilters.Count > 0 ? shaderFilters : null);
    }

    public CharacterProfile SaveExtractedSkin(
        string characterId,
        string characterDisplayName,
        CharacterSkinProfile skin,
        IReadOnlyList<string>? characterAliases = null,
        string? outputDirectory = null)
    {
        var canonicalEntry = ZzzCharacterRegistry.Resolve(characterId) ?? ZzzCharacterRegistry.Resolve(characterDisplayName);
        var id = canonicalEntry?.Id ?? NormalizeId(characterId);
        var existing = GetProfile(id);

        var skins = existing?.Skins.ToList() ?? [];
        var existingSkinIdx = skins.FindIndex(s => s.SkinId.Equals(skin.SkinId, StringComparison.OrdinalIgnoreCase));
        if (existingSkinIdx >= 0)
        {
            skins[existingSkinIdx] = skin;
        }
        else
        {
            skins.Add(skin);
        }

        var mergedAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (existing is not null)
        {
            foreach (var a in existing.Aliases) mergedAliases.Add(a);
        }
        if (characterAliases is not null)
        {
            foreach (var a in characterAliases)
            {
                if (!string.IsNullOrWhiteSpace(a)) mergedAliases.Add(a.Trim());
            }
        }
        if (canonicalEntry is not null)
        {
            mergedAliases.Add(canonicalEntry.NameZh);
            mergedAliases.Add(canonicalEntry.NameEn);
            foreach (var a in canonicalEntry.Aliases) mergedAliases.Add(a);
        }
        if (!string.IsNullOrWhiteSpace(characterDisplayName))
        {
            mergedAliases.Add(characterDisplayName.Trim());
        }
        mergedAliases.Add(id);

        var resolvedZh = canonicalEntry?.NameZh
            ?? (string.IsNullOrWhiteSpace(characterDisplayName) ? existing?.DisplayName ?? id : characterDisplayName.Trim());
        var resolvedEn = canonicalEntry?.NameEn ?? existing?.DisplayNameEn ?? id;

        var updated = CanonicalizeProfile(new CharacterProfile(
            id,
            resolvedZh,
            mergedAliases.ToList(),
            skins,
            existing?.SharedShaderFilters,
            resolvedEn));

        var targetDir = string.IsNullOrWhiteSpace(outputDirectory) ? _userProfilesDirectory : Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(targetDir);
        var targetFile = Path.Combine(targetDir, $"{updated.Id}.json");
        File.WriteAllText(targetFile, JsonSerializer.Serialize(updated, JsonOptions), new UTF8Encoding(false));
        return updated;
    }

    private static readonly Regex EightHexRegex = new(@"^[0-9a-f]{8}$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Auto-learns verified DX11 IB/VB hashes into a (Character, Skin) profile keyed by DX12 IB hash.
    /// Returns the count of newly learned hashes (0 if all mappings were already known).
    /// </summary>
    public int LearnDx11Mappings(
        string characterId,
        string skinId,
        IReadOnlyList<LearnedPartDx11Mapping> mappings,
        string? outputDirectory = null)
    {
        if (mappings.Count == 0) return 0;

        var canonicalId = ZzzCharacterRegistry.Resolve(characterId)?.Id ?? NormalizeId(characterId);
        var existing = GetProfile(canonicalId);
        if (existing is null) return 0;

        var normSkinId = NormalizeId(skinId);
        var skinIdx = existing.Skins.ToList().FindIndex(s =>
            s.SkinId.Equals(normSkinId, StringComparison.OrdinalIgnoreCase)
            || s.SkinId.Equals(skinId, StringComparison.OrdinalIgnoreCase));
        if (skinIdx < 0) return 0;

        var skin = existing.Skins[skinIdx];
        var byDx12Ib = new Dictionary<string, (HashSet<string> Ib, HashSet<string> Vb, Dictionary<string, HashSet<string>> Tex)>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in mappings)
        {
            if (string.IsNullOrWhiteSpace(m.Dx12IbHash)) continue;
            var key = m.Dx12IbHash.Trim().ToLowerInvariant();
            if (!byDx12Ib.TryGetValue(key, out var bucket))
            {
                bucket = (
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase));
                byDx12Ib[key] = bucket;
            }
            foreach (var h in m.Dx11IbHashes ?? [])
            {
                var clean = h?.Trim().ToLowerInvariant();
                if (!string.IsNullOrEmpty(clean) && EightHexRegex.IsMatch(clean)) bucket.Ib.Add(clean);
            }
            foreach (var h in m.Dx11VbHashes ?? [])
            {
                var clean = h?.Trim().ToLowerInvariant();
                if (!string.IsNullOrEmpty(clean) && EightHexRegex.IsMatch(clean)) bucket.Vb.Add(clean);
            }
            if (m.Dx11TextureHashes is not null)
            {
                foreach (var (slot, hashes) in m.Dx11TextureHashes)
                {
                    var normSlot = slot.Trim().ToLowerInvariant();
                    if (!bucket.Tex.TryGetValue(normSlot, out var set))
                    {
                        set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        bucket.Tex[normSlot] = set;
                    }
                    foreach (var h in hashes ?? [])
                    {
                        var clean = h?.Trim().ToLowerInvariant();
                        if (!string.IsNullOrEmpty(clean) && EightHexRegex.IsMatch(clean)) set.Add(clean);
                    }
                }
            }
        }

        var newlyAdded = 0;
        var updatedSkins = new List<CharacterSkinProfile>(existing.Skins.Count);
        for (var i = 0; i < existing.Skins.Count; i++)
        {
            var curSkin = existing.Skins[i];
            var updatedParts = new List<CharacterPartProfile>(curSkin.Parts.Count);
            foreach (var part in curSkin.Parts)
            {
                if (!byDx12Ib.TryGetValue(part.Dx12IbHash, out var learned))
                {
                    updatedParts.Add(part);
                    continue;
                }

                var curIb = (part.KnownDx11Hashes ?? []).ToList();
                var curIbSet = new HashSet<string>(curIb, StringComparer.OrdinalIgnoreCase);
                foreach (var h in learned.Ib)
                {
                    if (curIbSet.Add(h))
                    {
                        curIb.Add(h);
                        newlyAdded++;
                    }
                }

                var curVb = (part.KnownDx11VbHashes ?? []).ToList();
                var curVbSet = new HashSet<string>(curVb, StringComparer.OrdinalIgnoreCase);
                foreach (var h in learned.Vb)
                {
                    if (curVbSet.Add(h))
                    {
                        curVb.Add(h);
                        newlyAdded++;
                    }
                }

                Dictionary<string, List<string>>? curTex = null;
                if (part.KnownDx11TextureHashes is { Count: > 0 } || learned.Tex.Count > 0)
                {
                    curTex = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                    if (part.KnownDx11TextureHashes is not null)
                    {
                        foreach (var (s, list) in part.KnownDx11TextureHashes)
                        {
                            curTex[s.ToLowerInvariant()] = list.ToList();
                        }
                    }
                    foreach (var (s, set) in learned.Tex)
                    {
                        if (!curTex.TryGetValue(s, out var list))
                        {
                            list = [];
                            curTex[s] = list;
                        }
                        foreach (var h in set)
                        {
                            if (!list.Contains(h, StringComparer.OrdinalIgnoreCase))
                            {
                                list.Add(h);
                                newlyAdded++;
                            }
                        }
                    }
                }

                updatedParts.Add(part with
                {
                    KnownDx11Hashes = curIb.Count > 0 ? curIb : part.KnownDx11Hashes,
                    KnownDx11VbHashes = curVb.Count > 0 ? curVb : part.KnownDx11VbHashes,
                    KnownDx11TextureHashes = curTex is { Count: > 0 } ? curTex : part.KnownDx11TextureHashes
                });
            }

            updatedSkins.Add(curSkin with { Parts = updatedParts });
        }

        if (newlyAdded == 0) return 0;

        var updatedProfile = CanonicalizeProfile(existing with { Skins = updatedSkins });

        var targetDir = string.IsNullOrWhiteSpace(outputDirectory) ? _userProfilesDirectory : Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(targetDir);
        var targetFile = Path.Combine(targetDir, $"{updatedProfile.Id}.json");
        File.WriteAllText(targetFile, JsonSerializer.Serialize(updatedProfile, JsonOptions), new UTF8Encoding(false));
        return newlyAdded;
    }

    public static string NormalizeId(string raw)
    {
        var cleaned = IdCleanRegex.Replace(raw.Trim().ToLowerInvariant(), "-").Trim('-');
        return string.IsNullOrEmpty(cleaned) ? "unknown" : cleaned;
    }

    private static CharacterProfile? TryParseCharacterProfile(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("id", out _)
            || !root.TryGetProperty("skins", out var skinsProp)
            || skinsProp.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var profile = JsonSerializer.Deserialize<CharacterProfile>(json, JsonOptions);
        if (profile is null || string.IsNullOrWhiteSpace(profile.Id) || profile.Skins is null)
        {
            return null;
        }
        return profile;
    }

    private static CharacterProfile MergeProfiles(CharacterProfile baseProfile, CharacterProfile overlay)
    {
        var skins = baseProfile.Skins.ToList();
        foreach (var skin in overlay.Skins)
        {
            var idx = skins.FindIndex(s => s.SkinId.Equals(skin.SkinId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                skins[idx] = skin;
            }
            else
            {
                skins.Add(skin);
            }
        }

        var aliases = baseProfile.Aliases
            .Concat(overlay.Aliases)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return CanonicalizeProfile(baseProfile with
        {
            DisplayName = string.IsNullOrWhiteSpace(overlay.DisplayName) ? baseProfile.DisplayName : overlay.DisplayName,
            DisplayNameEn = string.IsNullOrWhiteSpace(overlay.DisplayNameEn) ? baseProfile.DisplayNameEn : overlay.DisplayNameEn,
            Aliases = aliases,
            Skins = skins,
            SharedShaderFilters = overlay.SharedShaderFilters ?? baseProfile.SharedShaderFilters
        });
    }

    public static CharacterProfile CanonicalizeProfile(CharacterProfile profile)
    {
        var reg = ZzzCharacterRegistry.Resolve(profile.Id)
            ?? ZzzCharacterRegistry.Resolve(profile.DisplayName)
            ?? ZzzCharacterRegistry.Resolve(profile.DisplayNameEn)
            ?? profile.Aliases?.Select(ZzzCharacterRegistry.Resolve).FirstOrDefault(x => x is not null);

        var canonicalId = reg?.Id ?? NormalizeId(profile.Id);
        var zh = reg?.NameZh ?? (string.IsNullOrWhiteSpace(profile.DisplayName) ? canonicalId : profile.DisplayName.Trim());
        var en = reg?.NameEn ?? (string.IsNullOrWhiteSpace(profile.DisplayNameEn) ? canonicalId : profile.DisplayNameEn.Trim());

        var aliasSet = new List<string>();
        void AddAlias(string? a)
        {
            if (string.IsNullOrWhiteSpace(a)) return;
            var t = a.Trim();
            if (!aliasSet.Contains(t, StringComparer.OrdinalIgnoreCase))
            {
                aliasSet.Add(t);
            }
        }

        AddAlias(zh);
        AddAlias(en);
        if (reg is not null)
        {
            foreach (var a in reg.Aliases) AddAlias(a);
        }
        if (profile.Aliases is not null)
        {
            foreach (var a in profile.Aliases) AddAlias(a);
        }
        AddAlias(canonicalId);

        return profile with
        {
            Id = canonicalId,
            DisplayName = zh,
            DisplayNameEn = en,
            Aliases = aliasSet
        };
    }

    private static List<(string Name, string Body)> ParseSections(string iniText)
    {
        var result = new List<(string, string)>();
        foreach (Match m in SectionRegex.Matches(iniText))
        {
            result.Add((m.Groups[1].Value.Trim(), m.Groups[2].Value));
        }
        return result;
    }

    private static Dictionary<string, string> ParseAssignments(string body)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in AssignmentRegex.Matches(body))
        {
            map[m.Groups[1].Value.Trim()] = m.Groups[2].Value.Trim();
        }
        return map;
    }

    private static string InferPartId(string sectionName)
    {
        var lower = sectionName.ToLowerInvariant();
        if (lower.Contains("eyebrow")) return "EyeBrows";
        if (lower.Contains("face") || lower.Contains("head") || lower.Contains("makeup")) return "Face";
        if (lower.Contains("hair")) return "Hair";
        if (lower.Contains("wing")) return "Wings";
        if (lower.Contains("leg") || lower.Contains("skirt") || lower.Contains("shoe")) return "Legs";
        if (lower.Contains("cloak") || lower.Contains("cape")) return "Cloak";
        if (lower.Contains("horn")) return "Horns";
        if (lower.Contains("tail")) return "Tail";
        if (lower.Contains("weapon") || lower.Contains("sword") || lower.Contains("gun")) return "Weapon";
        if (lower.Contains("body")) return "Body";

        var stripped = Regex.Replace(sectionName, @"^TextureOverride_(?:PreSkin_)?", string.Empty, RegexOptions.IgnoreCase);
        stripped = Regex.Replace(stripped, @"Draw$", string.Empty, RegexOptions.IgnoreCase);
        return string.IsNullOrWhiteSpace(stripped) ? sectionName : stripped;
    }

    private static string InferSubpartName(string sectionName, string partId, int index)
    {
        var m = Regex.Match(sectionName, $@"{Regex.Escape(partId)}([A-Z0-9])\b", RegexOptions.IgnoreCase);
        if (m.Success)
        {
            return $"{partId}{m.Groups[1].Value.ToUpperInvariant()}";
        }
        return index == 0 ? $"{partId}A" : $"{partId}{(char)('A' + index)}";
    }

    private static string FriendlyPartDisplayName(string partId) => partId.ToLowerInvariant() switch
    {
        "hair" => "头发 (Hair)",
        "body" => "主体 (Body)",
        "legs" => "腿部/下装 (Legs)",
        "wings" => "翅膀 (Wings)",
        "face" => "面部/妆容 (Face)",
        "eyebrows" => "眉毛 (EyeBrows)",
        "cloak" => "披风 (Cloak)",
        "horns" => "角饰 (Horns)",
        "tail" => "尾巴 (Tail)",
        "weapon" => "武器 (Weapon)",
        _ => partId
    };
}
