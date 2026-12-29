using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;

namespace ProjectBunny.Core.Services;

/// <summary>
/// Single-source-of-truth manager for global Zenless Zone Zero DX12 shader hashes
/// (3 shared skinning Compute Shaders + shared character/face Pixel Shader filter_index 1..4).
/// Supports layered resolution: built-in fallback -> bundled profiles/ -> profiles-remote/ -> profiles-local/.
/// </summary>
public sealed class GlobalShaderCatalogService
{
    public const string CatalogFileName = "shader-catalog.json";

    private static readonly Regex HexHashRegex = new(@"^[0-9a-fA-F]{8,16}$", RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly object DefaultCacheLock = new();
    private static GlobalShaderCatalogService? _defaultInstance;

    private readonly IReadOnlyList<string> _bundledDirectories;
    private readonly string _remoteDirectory;
    private readonly string _localDirectory;
    private readonly object _cacheLock = new();
    private GlobalShaderCatalog? _cachedCatalog;

    public static GlobalShaderCatalogService Default
    {
        get
        {
            lock (DefaultCacheLock)
            {
                return _defaultInstance ??= new GlobalShaderCatalogService();
            }
        }
    }

    public GlobalShaderCatalogService(
        string? customLocalDirectory = null,
        string? customRemoteDirectory = null,
        IReadOnlyList<string>? customBundledDirectories = null)
    {
        var defaultLocal = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DX12ModManager",
            "profiles-local");
        var defaultRemote = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DX12ModManager",
            "profiles-remote");

        _localDirectory = string.IsNullOrWhiteSpace(customLocalDirectory)
            ? defaultLocal
            : Path.GetFullPath(customLocalDirectory);
        _remoteDirectory = string.IsNullOrWhiteSpace(customRemoteDirectory)
            ? defaultRemote
            : Path.GetFullPath(customRemoteDirectory);

        if (customBundledDirectories is not null)
        {
            _bundledDirectories = customBundledDirectories
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        else
        {
            var dirs = new List<string>();
            var appProfiles = Path.Combine(AppContext.BaseDirectory, "profiles");
            var skillProfiles = Path.Combine(AppContext.BaseDirectory, "bundled-skills", "port-dx12-mods", "references", "profiles");
            if (Directory.Exists(appProfiles))
            {
                dirs.Add(appProfiles);
            }
            else if (Directory.Exists(skillProfiles))
            {
                dirs.Add(skillProfiles);
            }

            var probe = new DirectoryInfo(AppContext.BaseDirectory);
            for (var depth = 0; depth < 6 && probe is not null; depth++)
            {
                var candidate = Path.Combine(probe.FullName, "profiles");
                if (Directory.Exists(candidate)
                    && (File.Exists(Path.Combine(candidate, CatalogFileName))
                        || File.Exists(Path.Combine(candidate, "index.json"))))
                {
                    dirs.Add(candidate);
                    break;
                }
                probe = probe.Parent;
            }

            _bundledDirectories = dirs.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public string LocalCatalogFilePath => Path.Combine(_localDirectory, CatalogFileName);
    public string RemoteCatalogFilePath => Path.Combine(_remoteDirectory, CatalogFileName);

    public static GlobalShaderCatalog CreateBuiltInDefault() => new(
        SchemaVersion: 1,
        GameVersion: "3.4.0",
        UpdatedAt: new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero),
        SkinningComputeShaders: new Dictionary<string, SkinningCsCategoryEntry>(StringComparer.OrdinalIgnoreCase)
        {
            ["4bone"] = new("0e413398e86f7c2d", 32, []),
            ["2bone"] = new("0ddfde86216bfbee", 16, []),
            ["1bone"] = new("943a90d03368f560", 4, [])
        },
        PixelShaderFilters: new Dictionary<string, PixelShaderFilterGroup>(StringComparer.OrdinalIgnoreCase)
        {
            ["charMainColor"] = new(1, [
                "36b2c3c37e57ca47",
                "bfff786484e2c872",
                "32b7f5e35fa1f857",
                "1c472eb14974c127",
                "76cdc9a0f188b4e0"
            ]),
            ["charOutline"] = new(2, [
                "6ca74992200d35ca",
                "1535d3f1a8b3e11f",
                "fbbfc85f9f7cf461"
            ]),
            ["faceMainColor"] = new(3, [
                "075576ea576f3608",
                "2be89314d8642787",
                "6edb4566066ba8fb",
                "b3485ad316a37da4",
                "3725225f05757e50"
            ]),
            ["faceOutline"] = new(4, [
                "cad3db915e063bfa"
            ])
        });

    public void InvalidateCache()
    {
        lock (_cacheLock)
        {
            _cachedCatalog = null;
        }
    }

    public static void InvalidateDefaultCache()
    {
        lock (DefaultCacheLock)
        {
            _defaultInstance?.InvalidateCache();
        }
    }

    public GlobalShaderCatalog LoadEffectiveCatalog(bool bypassCache = false)
    {
        lock (_cacheLock)
        {
            if (!bypassCache && _cachedCatalog is not null)
            {
                return _cachedCatalog;
            }

            var effective = CreateBuiltInDefault();
            DateTimeOffset? bundledUpdatedAt = effective.UpdatedAt;

            foreach (var dir in _bundledDirectories)
            {
                var path = Path.Combine(dir, CatalogFileName);
                if (TryLoadValidatedFile(path, out var bundled) && bundled is not null)
                {
                    effective = bundled;
                    bundledUpdatedAt = bundled.UpdatedAt;
                }
            }

            if (TryLoadValidatedFile(RemoteCatalogFilePath, out var remote) && remote is not null)
            {
                var isRemoteNewer = !bundledUpdatedAt.HasValue
                    || (remote.UpdatedAt.HasValue && remote.UpdatedAt.Value > bundledUpdatedAt.Value);
                if (isRemoteNewer)
                {
                    effective = remote;
                }
            }

            if (TryLoadValidatedFile(LocalCatalogFilePath, out var local) && local is not null)
            {
                effective = local;
            }

            _cachedCatalog = effective;
            return effective;
        }
    }

    public static bool TryParseAndValidate(
        string json,
        out GlobalShaderCatalog? catalog,
        out GlobalShaderCatalogValidationResult validation)
    {
        catalog = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            validation = new(false, ["shader-catalog.json 内容为空。"], []);
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<GlobalShaderCatalog>(json, JsonOptions);
            if (parsed is null)
            {
                validation = new(false, ["shader-catalog.json 解析结果为空。"], []);
                return false;
            }

            var normalized = NormalizeCatalog(parsed);
            validation = Validate(normalized);
            if (!validation.IsValid)
            {
                return false;
            }

            catalog = normalized;
            return true;
        }
        catch (Exception ex)
        {
            validation = new(false, [$"shader-catalog.json 反序列化失败：{ex.Message}"], []);
            return false;
        }
    }

    public static bool TryLoadValidatedFile(string filePath, out GlobalShaderCatalog? catalog)
    {
        catalog = null;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return false;
        }

        try
        {
            var json = File.ReadAllText(filePath, Encoding.UTF8);
            return TryParseAndValidate(json, out catalog, out _);
        }
        catch
        {
            return false;
        }
    }

    public static GlobalShaderCatalogValidationResult Validate(GlobalShaderCatalog catalog)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        if (catalog.SchemaVersion < 1)
        {
            errors.Add($"无效的 schemaVersion：{catalog.SchemaVersion}");
        }

        if (catalog.SkinningComputeShaders is null || catalog.SkinningComputeShaders.Count == 0)
        {
            errors.Add("skinningComputeShaders 不能为空。");
        }
        else
        {
            var seenCsCategory = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (cat, entry) in catalog.SkinningComputeShaders)
            {
                if (string.IsNullOrWhiteSpace(entry.Current) || !HexHashRegex.IsMatch(entry.Current))
                {
                    errors.Add($"skinningComputeShaders.{cat}.current 不是合法的 8–16 位十六进制哈希：{entry.Current}");
                    continue;
                }

                if (seenCsCategory.TryGetValue(entry.Current, out var existingCat)
                    && !existingCat.Equals(cat, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"蒙皮 CS 哈希冲突：{entry.Current} 同时出现在 {existingCat} 与 {cat}。");
                }
                else
                {
                    seenCsCategory[entry.Current] = cat;
                }

                if (entry.Legacy is not null)
                {
                    foreach (var leg in entry.Legacy)
                    {
                        if (string.IsNullOrWhiteSpace(leg) || !HexHashRegex.IsMatch(leg))
                        {
                            errors.Add($"skinningComputeShaders.{cat}.legacy 包含非法哈希：{leg}");
                            continue;
                        }

                        if (leg.Equals(entry.Current, StringComparison.OrdinalIgnoreCase))
                        {
                            warnings.Add($"skinningComputeShaders.{cat}.legacy 包含与 current 相同的哈希：{leg}（将被忽略）。");
                            continue;
                        }

                        if (seenCsCategory.TryGetValue(leg, out var prevCat)
                            && !prevCat.Equals(cat, StringComparison.OrdinalIgnoreCase))
                        {
                            errors.Add($"历史蒙皮 CS 哈希冲突：{leg} 同时归属 {prevCat} 与 {cat}。");
                        }
                        else
                        {
                            seenCsCategory[leg] = cat;
                        }
                    }
                }
            }
        }

        if (catalog.PixelShaderFilters is null || catalog.PixelShaderFilters.Count == 0)
        {
            errors.Add("pixelShaderFilters 不能为空。");
        }
        else
        {
            var seenPsFilter = new Dictionary<string, (int FilterIndex, string Group)>(StringComparer.OrdinalIgnoreCase);
            foreach (var (groupName, grp) in catalog.PixelShaderFilters)
            {
                if (grp.FilterIndex <= 0)
                {
                    errors.Add($"pixelShaderFilters.{groupName}.filterIndex 必须大于 0：{grp.FilterIndex}");
                    continue;
                }

                if (grp.Hashes is null) continue;
                foreach (var hash in grp.Hashes)
                {
                    if (string.IsNullOrWhiteSpace(hash) || !HexHashRegex.IsMatch(hash))
                    {
                        errors.Add($"pixelShaderFilters.{groupName} 包含非法 PS 哈希：{hash}");
                        continue;
                    }

                    if (seenPsFilter.TryGetValue(hash, out var existing) && existing.FilterIndex != grp.FilterIndex)
                    {
                        errors.Add($"PS 哈希冲突：{hash} 同时被映射到 filter_index={existing.FilterIndex}({existing.Group}) 与 {grp.FilterIndex}({groupName})。");
                    }
                    else
                    {
                        seenPsFilter[hash] = (grp.FilterIndex, groupName);
                    }
                }
            }
        }

        return new GlobalShaderCatalogValidationResult(errors.Count == 0, errors, warnings);
    }

    public static GlobalShaderCatalog NormalizeCatalog(GlobalShaderCatalog catalog)
    {
        var csDict = new Dictionary<string, SkinningCsCategoryEntry>(StringComparer.OrdinalIgnoreCase);
        if (catalog.SkinningComputeShaders is not null)
        {
            foreach (var (k, v) in catalog.SkinningComputeShaders)
            {
                var cur = (v.Current ?? string.Empty).Trim().ToLowerInvariant();
                var legacy = (v.Legacy ?? [])
                    .Where(h => !string.IsNullOrWhiteSpace(h))
                    .Select(h => h.Trim().ToLowerInvariant())
                    .Where(h => !h.Equals(cur, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                csDict[k.Trim()] = new SkinningCsCategoryEntry(cur, v.BlendStride, legacy);
            }
        }

        var psDict = new Dictionary<string, PixelShaderFilterGroup>(StringComparer.OrdinalIgnoreCase);
        if (catalog.PixelShaderFilters is not null)
        {
            foreach (var (k, v) in catalog.PixelShaderFilters)
            {
                var hashes = (v.Hashes ?? [])
                    .Where(h => !string.IsNullOrWhiteSpace(h))
                    .Select(h => h.Trim().ToLowerInvariant())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                psDict[k.Trim()] = new PixelShaderFilterGroup(v.FilterIndex, hashes);
            }
        }

        return new GlobalShaderCatalog(
            catalog.SchemaVersion,
            string.IsNullOrWhiteSpace(catalog.GameVersion) ? "3.4.0" : catalog.GameVersion.Trim(),
            catalog.UpdatedAt,
            csDict,
            psDict);
    }

    public static Dictionary<string, (string Category, string CurrentHash)> BuildLegacyToCurrentCsMap(GlobalShaderCatalog catalog)
    {
        var map = new Dictionary<string, (string Category, string CurrentHash)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (category, entry) in catalog.SkinningComputeShaders)
        {
            if (string.IsNullOrWhiteSpace(entry.Current)) continue;
            var cur = entry.Current.Trim().ToLowerInvariant();
            if (entry.Legacy is null) continue;
            foreach (var oldHash in entry.Legacy)
            {
                if (string.IsNullOrWhiteSpace(oldHash)) continue;
                var normOld = oldHash.Trim().ToLowerInvariant();
                if (!normOld.Equals(cur, StringComparison.OrdinalIgnoreCase))
                {
                    map[normOld] = (category, cur);
                }
            }
        }
        return map;
    }

    public string ResolveLatestSkinningCsHash(string? csHash)
    {
        if (string.IsNullOrWhiteSpace(csHash))
        {
            return csHash ?? string.Empty;
        }

        var norm = csHash.Trim().ToLowerInvariant();
        var catalog = LoadEffectiveCatalog();
        var map = BuildLegacyToCurrentCsMap(catalog);
        return map.TryGetValue(norm, out var mapped) ? mapped.CurrentHash : norm;
    }

    public HashSet<string> GetAllKnownSkinningCsHashes()
    {
        var catalog = LoadEffectiveCatalog();
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in catalog.SkinningComputeShaders.Values)
        {
            if (!string.IsNullOrWhiteSpace(entry.Current)) set.Add(entry.Current.Trim().ToLowerInvariant());
            if (entry.Legacy is not null)
            {
                foreach (var leg in entry.Legacy)
                {
                    if (!string.IsNullOrWhiteSpace(leg)) set.Add(leg.Trim().ToLowerInvariant());
                }
            }
        }
        return set;
    }

    public HashSet<string> GetPixelShaderHashesByFilterIndex(int filterIndex)
    {
        var catalog = LoadEffectiveCatalog();
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var grp in catalog.PixelShaderFilters.Values)
        {
            if (grp.FilterIndex != filterIndex || grp.Hashes is null) continue;
            foreach (var h in grp.Hashes)
            {
                if (!string.IsNullOrWhiteSpace(h)) set.Add(h.Trim().ToLowerInvariant());
            }
        }
        return set;
    }

    public bool IsGloballyCoveredPixelShader(string? shaderHash, int filterIndex)
    {
        if (string.IsNullOrWhiteSpace(shaderHash) || filterIndex is < 1 or > 4)
        {
            return false;
        }

        var norm = shaderHash.Trim().ToLowerInvariant();
        var catalog = LoadEffectiveCatalog();
        foreach (var grp in catalog.PixelShaderFilters.Values)
        {
            if (grp.FilterIndex == filterIndex
                && grp.Hashes is not null
                && grp.Hashes.Any(h => h.Equals(norm, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Builds the conflict-free global Pixel Shader filter list (filter_index 1..4) emitted into
    /// shared <c>pb_core.ini</c>. Any hash with conflicting filter_index values across profiles
    /// is safely excluded from the global set and reported in <paramref name="conflictingHashes"/>.
    /// </summary>
    public static IReadOnlyList<GlobalPixelShaderFilterEntry> BuildGlobalPixelShaderFilters(
        GlobalShaderCatalog catalog,
        IEnumerable<CharacterProfile>? profiles,
        out IReadOnlyList<string> conflictingHashes)
    {
        var byHash = new Dictionary<string, (int FilterIndex, string GroupName)>(StringComparer.OrdinalIgnoreCase);
        var conflicts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (groupName, grp) in catalog.PixelShaderFilters.OrderBy(kv => kv.Value.FilterIndex).ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (grp.FilterIndex is < 1 or > 4 || grp.Hashes is null) continue;
            foreach (var raw in grp.Hashes)
            {
                if (string.IsNullOrWhiteSpace(raw) || !HexHashRegex.IsMatch(raw.Trim())) continue;
                var h = raw.Trim().ToLowerInvariant();
                if (byHash.TryGetValue(h, out var prev))
                {
                    if (prev.FilterIndex != grp.FilterIndex)
                    {
                        conflicts.Add(h);
                    }
                }
                else
                {
                    byHash[h] = (grp.FilterIndex, groupName);
                }
            }
        }

        if (profiles is not null)
        {
            foreach (var prof in profiles)
            {
                var allFilters = (prof.SharedShaderFilters ?? [])
                    .Concat(prof.Skins.SelectMany(s => s.ShaderFilters ?? []));
                foreach (var sf in allFilters)
                {
                    if (sf.FilterIndex is < 1 or > 4) continue;
                    if (string.IsNullOrWhiteSpace(sf.ShaderHash) || !HexHashRegex.IsMatch(sf.ShaderHash.Trim())) continue;
                    var h = sf.ShaderHash.Trim().ToLowerInvariant();
                    if (byHash.TryGetValue(h, out var prev))
                    {
                        if (prev.FilterIndex != sf.FilterIndex)
                        {
                            conflicts.Add(h);
                        }
                    }
                    else
                    {
                        byHash[h] = (sf.FilterIndex, $"profile_fi{sf.FilterIndex}");
                    }
                }
            }
        }

        conflictingHashes = conflicts.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();

        var result = new List<GlobalPixelShaderFilterEntry>();
        foreach (var (hash, (fi, grp)) in byHash
                     .Where(kv => !conflicts.Contains(kv.Key))
                     .OrderBy(kv => kv.Value.FilterIndex)
                     .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            var shortHash = hash.Length >= 6 ? hash[..6] : hash;
            result.Add(new GlobalPixelShaderFilterEntry(
                $"ShaderOverride_PB_PS_{fi}_{shortHash}",
                hash,
                fi,
                grp));
        }

        return result;
    }

    public static void SaveCatalogAtomic(string targetPath, GlobalShaderCatalog catalog)
    {
        var normalized = NormalizeCatalog(catalog);
        var validation = Validate(normalized);
        if (!validation.IsValid)
        {
            throw new InvalidOperationException($"全局着色器目录校验失败：{string.Join("；", validation.Errors)}");
        }

        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmp = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(normalized, JsonOptions), new UTF8Encoding(false));
        File.Move(tmp, targetPath, overwrite: true);
    }

    /// <summary>
    /// Maintainer workflow: inspect 1+ Ctrl+Alt+F9 live skin probe JSON files from a new game version,
    /// detect rotated global skinning CS hashes (by blendStride=32/16/4) and newly observed character PS hashes,
    /// update <paramref name="targetCatalogPath"/> (archiving replaced CS hashes into legacy[]), and optionally
    /// bulk-update preSkin.csHash / gameVersion across <paramref name="profilesDirToUpdate"/>.
    /// </summary>
    public static GlobalShaderProbeSyncResult SyncFromSkinProbes(
        IReadOnlyList<string> probeJsonPaths,
        string targetCatalogPath,
        string? gameVersion = null,
        string? profilesDirToUpdate = null,
        bool dryRun = true)
    {
        if (probeJsonPaths is null || probeJsonPaths.Count == 0)
        {
            throw new InvalidOperationException("请至少提供一份 Ctrl+Alt+F9 探针 JSON 文件（--probe <path>）。");
        }

        var baseCatalog = TryLoadValidatedFile(targetCatalogPath, out var existing) && existing is not null
            ? existing
            : CreateBuiltInDefault();

        var detectedCsByCategory = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var detectedPsCandidates = new Dictionary<string, (int? SuggestedFi, string Reason)>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawPath in probeJsonPaths)
        {
            var full = Path.GetFullPath(rawPath);
            if (!File.Exists(full))
            {
                throw new FileNotFoundException($"找不到探针 JSON 文件：{full}", full);
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(full, Encoding.UTF8));
            var root = doc.RootElement;

            var shaderTex2dSlots = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
            var shaderTex2dArraySlots = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("shader_layouts", out var layoutsProp) && layoutsProp.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in layoutsProp.EnumerateObject())
                {
                    var t2d = new HashSet<int>();
                    var t2dArr = new HashSet<int>();
                    if (prop.Value.TryGetProperty("srv_texture2d_slots", out var sProp) && sProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in sProp.EnumerateArray())
                        {
                            if (el.TryGetInt32(out var slot)) t2d.Add(slot);
                        }
                    }
                    if (prop.Value.TryGetProperty("bindings", out var bProp) && bProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var bEl in bProp.EnumerateArray())
                        {
                            var cls = bEl.TryGetProperty("class", out var cEl) ? cEl.GetString() : null;
                            var kind = bEl.TryGetProperty("kind", out var kEl) ? kEl.GetString() : null;
                            var reg = bEl.TryGetProperty("reg", out var rEl) && rEl.TryGetInt32(out var rv) ? rv : -1;
                            if (reg >= 0 && string.Equals(cls, "SRV", StringComparison.OrdinalIgnoreCase)
                                && string.Equals(kind, "Texture2DArray", StringComparison.OrdinalIgnoreCase))
                            {
                                t2dArr.Add(reg);
                            }
                        }
                    }
                    shaderTex2dSlots[prop.Name.ToLowerInvariant()] = t2d;
                    shaderTex2dArraySlots[prop.Name.ToLowerInvariant()] = t2dArr;
                }
            }

            var linkedPreskinIds = new HashSet<int>();
            var skinnedDrawPsHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("draws", out var drawsProp) && drawsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in drawsProp.EnumerateArray())
                {
                    if (d.TryGetProperty("preskin_id", out var pidEl) && pidEl.ValueKind == JsonValueKind.Number && pidEl.TryGetInt32(out var pid))
                    {
                        linkedPreskinIds.Add(pid);
                        if (d.TryGetProperty("ps", out var psEl) && psEl.ValueKind == JsonValueKind.String)
                        {
                            var psH = psEl.GetString()?.Trim().ToLowerInvariant();
                            if (!string.IsNullOrWhiteSpace(psH) && HexHashRegex.IsMatch(psH))
                            {
                                skinnedDrawPsHashes.Add(psH);
                            }
                        }
                    }
                }
            }

            if (root.TryGetProperty("preskins", out var preskinsProp) && preskinsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var psEl in preskinsProp.EnumerateArray())
                {
                    var id = psEl.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out var idv) ? idv : -1;
                    if (linkedPreskinIds.Count > 0 && !linkedPreskinIds.Contains(id)) continue;

                    var cs = psEl.TryGetProperty("cs", out var csEl) ? csEl.GetString()?.Trim().ToLowerInvariant() : null;
                    if (string.IsNullOrWhiteSpace(cs) || !HexHashRegex.IsMatch(cs)) continue;

                    var blendStride = 0;
                    var hasInferred = false;
                    if (psEl.TryGetProperty("inferred", out var inf) && inf.ValueKind == JsonValueKind.Object)
                    {
                        var hasPos = inf.TryGetProperty("position_slot", out var pEl) && pEl.ValueKind == JsonValueKind.Number;
                        var hasBlend = inf.TryGetProperty("blend_slot", out var bEl) && bEl.ValueKind == JsonValueKind.Number;
                        hasInferred = hasPos && hasBlend;
                        if (inf.TryGetProperty("blend_stride", out var bsEl) && bsEl.TryGetInt32(out var bsv))
                        {
                            blendStride = bsv;
                        }
                    }

                    if (!hasInferred || blendStride <= 0) continue;

                    var cat = blendStride switch
                    {
                        32 => "4bone",
                        16 => "2bone",
                        4 => "1bone",
                        _ => null
                    };
                    if (cat is null) continue;

                    if (!detectedCsByCategory.TryGetValue(cat, out var set))
                    {
                        set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        detectedCsByCategory[cat] = set;
                    }
                    set.Add(cs);
                }
            }

            var knownPsAll = new HashSet<string>(
                baseCatalog.PixelShaderFilters.Values.SelectMany(g => g.Hashes),
                StringComparer.OrdinalIgnoreCase);

            foreach (var psH in skinnedDrawPsHashes)
            {
                if (knownPsAll.Contains(psH) || detectedPsCandidates.ContainsKey(psH)) continue;
                shaderTex2dSlots.TryGetValue(psH, out var t2d);
                shaderTex2dArraySlots.TryGetValue(psH, out var t2dArr);

                if (t2d is not null && t2d.Contains(3) && t2d.Contains(4) && t2d.Contains(5) && t2d.Contains(6)
                    && t2dArr is not null && t2dArr.Count > 0)
                {
                    detectedPsCandidates[psH] = (1, $"蒙皮绘制新 PS（含 PBR t3..t6 + Texture2DArray MatCap 槽 [{string.Join(",", t2dArr)}]）");
                }
                else
                {
                    detectedPsCandidates[psH] = (null, $"蒙皮绘制观测到未收录新 PS（Tex2D=[{(t2d is null ? "" : string.Join(",", t2d.OrderBy(x => x)))}]），请人工核实后加入对应 filterIndex");
                }
            }
        }

        var nextCs = new Dictionary<string, SkinningCsCategoryEntry>(baseCatalog.SkinningComputeShaders, StringComparer.OrdinalIgnoreCase);
        var nextPs = baseCatalog.PixelShaderFilters.ToDictionary(
            kv => kv.Key,
            kv => new PixelShaderFilterGroup(kv.Value.FilterIndex, kv.Value.Hashes.ToList()),
            StringComparer.OrdinalIgnoreCase);

        var changes = new List<GlobalShaderProbeSyncChange>();
        var csRotationMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (cat, hashes) in detectedCsByCategory.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (hashes.Count != 1)
            {
                changes.Add(new GlobalShaderProbeSyncChange(
                    "CS_AMBIGUOUS",
                    cat,
                    nextCs.TryGetValue(cat, out var curE) ? curE.Current : null,
                    string.Join(",", hashes.OrderBy(x => x)),
                    $"探针中 {cat} 出现多个候选 CS 哈希，已跳过自动轮换"));
                continue;
            }

            var newCs = hashes.First();
            if (nextCs.TryGetValue(cat, out var existingEntry))
            {
                if (!existingEntry.Current.Equals(newCs, StringComparison.OrdinalIgnoreCase))
                {
                    var nextLegacy = existingEntry.Legacy.ToList();
                    if (!string.IsNullOrWhiteSpace(existingEntry.Current)
                        && !nextLegacy.Contains(existingEntry.Current, StringComparer.OrdinalIgnoreCase))
                    {
                        nextLegacy.Add(existingEntry.Current);
                    }
                    nextLegacy.RemoveAll(h => h.Equals(newCs, StringComparison.OrdinalIgnoreCase));
                    nextCs[cat] = new SkinningCsCategoryEntry(newCs, existingEntry.BlendStride, nextLegacy);
                    csRotationMap[existingEntry.Current] = newCs;
                    changes.Add(new GlobalShaderProbeSyncChange(
                        "CS_ROTATE",
                        cat,
                        existingEntry.Current,
                        newCs,
                        $"检测到 {cat} 蒙皮 CS 哈希更新，旧哈希将归档至 legacy"));
                }
            }
            else
            {
                var stride = cat switch { "4bone" => 32, "2bone" => 16, "1bone" => 4, _ => 32 };
                nextCs[cat] = new SkinningCsCategoryEntry(newCs, stride, []);
                changes.Add(new GlobalShaderProbeSyncChange("CS_ROTATE", cat, null, newCs, $"新增 {cat} 蒙皮 CS 类别"));
            }
        }

        var psAddCount = 0;
        foreach (var (psHash, (suggestedFi, reason)) in detectedPsCandidates.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (suggestedFi == 1 && nextPs.TryGetValue("charMainColor", out var cmg))
            {
                if (!cmg.Hashes.Contains(psHash, StringComparer.OrdinalIgnoreCase))
                {
                    var updatedHashes = cmg.Hashes.Concat([psHash]).ToList();
                    nextPs["charMainColor"] = cmg with { Hashes = updatedHashes };
                    psAddCount++;
                    changes.Add(new GlobalShaderProbeSyncChange("PS_ADD", "charMainColor(1)", null, psHash, reason));
                }
            }
            else
            {
                changes.Add(new GlobalShaderProbeSyncChange("PS_UNCLASSIFIED", "manual", null, psHash, reason));
            }
        }

        var effectiveVersion = string.IsNullOrWhiteSpace(gameVersion) ? baseCatalog.GameVersion : gameVersion.Trim();
        var updatedCatalog = new GlobalShaderCatalog(
            SchemaVersion: Math.Max(1, baseCatalog.SchemaVersion),
            GameVersion: effectiveVersion,
            UpdatedAt: DateTimeOffset.UtcNow,
            SkinningComputeShaders: nextCs,
            PixelShaderFilters: nextPs);

        var csChangeCount = changes.Count(c => c.Kind == "CS_ROTATE");
        var updatedProfileFiles = 0;

        if (!dryRun)
        {
            if (csChangeCount > 0 || psAddCount > 0 || !File.Exists(targetCatalogPath) || !string.IsNullOrWhiteSpace(gameVersion))
            {
                SaveCatalogAtomic(targetCatalogPath, updatedCatalog);
                InvalidateDefaultCache();
            }

            if (!string.IsNullOrWhiteSpace(profilesDirToUpdate) && Directory.Exists(profilesDirToUpdate))
            {
                var allLegacyMap = BuildLegacyToCurrentCsMap(updatedCatalog);
                foreach (var kv in csRotationMap)
                {
                    allLegacyMap[kv.Key] = ("rotated", kv.Value);
                }

                if (allLegacyMap.Count > 0)
                {
                    var updatedAny = false;
                    foreach (var file in Directory.EnumerateFiles(profilesDirToUpdate, "*.json", SearchOption.TopDirectoryOnly))
                    {
                        var fname = Path.GetFileName(file);
                        if (fname.Equals("index.json", StringComparison.OrdinalIgnoreCase)
                            || fname.Equals(CatalogFileName, StringComparison.OrdinalIgnoreCase)
                            || fname.Equals("learned-dx11.json", StringComparison.OrdinalIgnoreCase)
                            || fname.StartsWith(".", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        var raw = File.ReadAllText(file, Encoding.UTF8);
                        var prof = CharacterProfileService.TryParseCharacterProfile(raw);
                        if (prof is null) continue;

                        var fileDirty = false;
                        var nextSkins = new List<CharacterSkinProfile>(prof.Skins.Count);
                        foreach (var skin in prof.Skins)
                        {
                            var skinDirty = false;
                            var nextParts = new List<CharacterPartProfile>(skin.Parts.Count);
                            foreach (var part in skin.Parts)
                            {
                                if (part.PreSkin is not null
                                    && allLegacyMap.TryGetValue(part.PreSkin.CsHash, out var mapped)
                                    && !part.PreSkin.CsHash.Equals(mapped.CurrentHash, StringComparison.OrdinalIgnoreCase))
                                {
                                    nextParts.Add(part with { PreSkin = part.PreSkin with { CsHash = mapped.CurrentHash } });
                                    skinDirty = true;
                                }
                                else
                                {
                                    nextParts.Add(part);
                                }
                            }

                            var nextVer = !string.IsNullOrWhiteSpace(gameVersion) && !string.Equals(skin.GameVersion, effectiveVersion, StringComparison.OrdinalIgnoreCase)
                                ? effectiveVersion
                                : skin.GameVersion;
                            if (!string.Equals(nextVer, skin.GameVersion, StringComparison.Ordinal))
                            {
                                skinDirty = true;
                            }

                            if (skinDirty)
                            {
                                fileDirty = true;
                                nextSkins.Add(skin with { Parts = nextParts, GameVersion = nextVer });
                            }
                            else
                            {
                                nextSkins.Add(skin);
                            }
                        }

                        if (fileDirty)
                        {
                            var nextProf = prof with { Skins = nextSkins };
                            var tmp = $"{file}.{Guid.NewGuid():N}.tmp";
                            File.WriteAllText(tmp, JsonSerializer.Serialize(nextProf, JsonOptions), new UTF8Encoding(false));
                            File.Move(tmp, file, overwrite: true);
                            updatedProfileFiles++;
                            updatedAny = true;
                        }
                    }

                    if (updatedAny)
                    {
                        CharacterProfileService.RebuildProfileIndex(profilesDirToUpdate);
                    }
                }
            }
        }

        var msg = dryRun
            ? $"[干跑预检] 共分析 {probeJsonPaths.Count} 份探针：检测到 {csChangeCount} 项蒙皮 CS 轮换、{psAddCount} 项新增 PS、{changes.Count(c => c.Kind == "PS_UNCLASSIFIED")} 项待人工核实 PS。"
            : $"已更新全局着色器目录（{csChangeCount} 项 CS 轮换、{psAddCount} 项新增 PS），并同步更新 {updatedProfileFiles} 份角色指纹 JSON。";

        return new GlobalShaderProbeSyncResult(
            Success: true,
            DryRun: dryRun,
            CatalogPath: targetCatalogPath,
            GameVersion: effectiveVersion,
            CsChangeCount: csChangeCount,
            PsAddCount: psAddCount,
            UpdatedProfileFiles: updatedProfileFiles,
            Message: msg,
            Changes: changes);
    }
}
