using System.Net;
using System.Reflection;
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
    private static readonly Regex AsciiModIdCleanRegex = new(@"[^a-z0-9_-]+", RegexOptions.Compiled);

    public static string BundledProfileSyncRevision { get; } = ResolveBundledProfileSyncRevision();
    private const string SyncRevisionMarkerFileName = ".bundled-sync-rev";
    private const string BundledProfileDataEpoch = "r3";

    public static readonly IReadOnlySet<string> KnownSharedPostProcessQuadIbHashes =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "a354e7dd" };

    public static readonly IReadOnlySet<string> KnownSharedPostProcessQuadDx11IbHashes =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "2e92fc77", "a777d350", "0bfe9433" };

    public static bool IsSharedPostProcessQuadIbHash(string? dx12IbHash) =>
        !string.IsNullOrWhiteSpace(dx12IbHash) && KnownSharedPostProcessQuadIbHashes.Contains(dx12IbHash.Trim());

    public static bool IsSharedPostProcessQuadPart(CharacterPartProfile part)
    {
        var ranges = part.Ranges;
        var allTinyQuads = ranges is null || ranges.Count == 0
            || ranges.All(r => r.FirstIndex == 0 && r.IndexCount <= 6);
        if (!allTinyQuads)
        {
            return false;
        }

        if (IsSharedPostProcessQuadIbHash(part.Dx12IbHash))
        {
            return true;
        }

        if (part.KnownDx11Hashes is { Count: > 0 }
            && part.KnownDx11Hashes.All(h =>
                !string.IsNullOrWhiteSpace(h) && KnownSharedPostProcessQuadDx11IbHashes.Contains(h.Trim())))
        {
            return true;
        }

        return false;
    }

    private static string ResolveBundledProfileSyncRevision()
    {
        var asm = typeof(CharacterProfileService).Assembly;
        var infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            var plusIdx = infoVer.IndexOf('+');
            var clean = (plusIdx > 0 ? infoVer[..plusIdx] : infoVer).Trim();
            if (!string.IsNullOrWhiteSpace(clean))
            {
                return $"v{clean}-{BundledProfileDataEpoch}";
            }
        }

        var ver = asm.GetName().Version;
        return ver is not null ? $"v{ver.Major}.{ver.Minor}.{ver.Build}-{BundledProfileDataEpoch}" : $"v0.0.0-{BundledProfileDataEpoch}";
    }

    private const string LearnedDx11FileName = "learned-dx11.json";
    private const string LegacyMigrationMarkerFileName = ".migrated-layered-v1";

    private readonly IReadOnlyList<string> _bundledDirectories;
    private readonly string _remoteProfilesDirectory;
    private readonly string _userProfilesDirectory;
    private readonly string? _legacyUserProfilesDirectory;
    private readonly Func<string?, string?, HttpMessageHandler>? _httpHandlerFactory;
    private bool _legacyMigrationChecked;

    public CharacterProfileService(
        IEnumerable<string>? searchDirectories = null,
        string? userProfilesDirectory = null,
        string? remoteProfilesDirectory = null,
        Func<string?, string?, HttpMessageHandler>? httpHandlerFactory = null)
    {
        _httpHandlerFactory = httpHandlerFactory;
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(userProfilesDirectory))
        {
            _userProfilesDirectory = Path.Combine(localAppData, Dx12ModService.StoreFolder, "profiles-local");
            _remoteProfilesDirectory = string.IsNullOrWhiteSpace(remoteProfilesDirectory)
                ? Path.Combine(localAppData, Dx12ModService.StoreFolder, "profiles-remote")
                : Path.GetFullPath(remoteProfilesDirectory);
            _legacyUserProfilesDirectory = Path.Combine(localAppData, Dx12ModService.StoreFolder, "profiles");
        }
        else
        {
            _userProfilesDirectory = Path.GetFullPath(userProfilesDirectory);
            _remoteProfilesDirectory = string.IsNullOrWhiteSpace(remoteProfilesDirectory)
                ? Path.Combine(_userProfilesDirectory, ".remote-cache")
                : Path.GetFullPath(remoteProfilesDirectory);
            _legacyUserProfilesDirectory = null;
        }

        if (searchDirectories is not null)
        {
            var userFull = Path.GetFullPath(_userProfilesDirectory);
            var remoteFull = Path.GetFullPath(_remoteProfilesDirectory);
            _bundledDirectories = searchDirectories
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(Path.GetFullPath)
                .Where(d => !d.Equals(userFull, StringComparison.OrdinalIgnoreCase)
                            && !d.Equals(remoteFull, StringComparison.OrdinalIgnoreCase))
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
            else
            {
                dirs.Add(appProfiles);
            }

            // Development/test fallback: walk up to repo root `profiles/` (single source of truth).
            var probe = new DirectoryInfo(AppContext.BaseDirectory);
            for (var depth = 0; depth < 6 && probe is not null; depth++)
            {
                var candidate = Path.Combine(probe.FullName, "profiles");
                if (Directory.Exists(candidate)
                    && (File.Exists(Path.Combine(candidate, "index.json"))
                        || Directory.EnumerateFiles(candidate, "*.json", SearchOption.TopDirectoryOnly).Any()))
                {
                    dirs.Add(candidate);
                    break;
                }
                probe = probe.Parent;
            }

            _bundledDirectories = dirs.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public string UserProfilesDirectory => _userProfilesDirectory;
    public string RemoteProfilesDirectory => _remoteProfilesDirectory;
    public string LearnedDx11FilePath => Path.Combine(_userProfilesDirectory, LearnedDx11FileName);

    public IReadOnlyList<CharacterProfile> LoadAllProfiles() =>
        LoadAllProfileEntries().Select(e => e.Profile).ToList();

    public IReadOnlyList<CharacterProfileEntry> LoadAllProfileEntries()
    {
        MigrateLegacyProfilesIfNeeded();

        var byId = new Dictionary<string, CharacterProfileEntry>(StringComparer.OrdinalIgnoreCase);

        // Layer 1: Read-only bundled profiles (shipped with app or repo root profiles/).
        foreach (var dir in _bundledDirectories)
        {
            LoadProfilesFromDirectory(dir, byId, "bundled", isLocalLayer: false);
        }

        // Layer 2: Read-only remote cache (populated strictly by SyncFromRemote* into profiles-remote/).
        // Skip stale or incomplete remote caches so an older profiles-remote snapshot can never overwrite
        // or re-pollute newer bundled profiles shipped with an upgraded app.
        var (bundledUpdatedAt, bundledCount) = ResolveBundledIndexMeta();
        DateTimeOffset? authoritativeCatalogUpdatedAt = bundledUpdatedAt;
        if (ShouldLoadRemoteProfilesCache(bundledUpdatedAt, bundledCount, out var remoteUpdatedAt))
        {
            LoadProfilesFromDirectory(_remoteProfilesDirectory, byId, "remote", isLocalLayer: false);
            if (remoteUpdatedAt.HasValue && (!authoritativeCatalogUpdatedAt.HasValue || remoteUpdatedAt.Value > authoritativeCatalogUpdatedAt.Value))
            {
                authoritativeCatalogUpdatedAt = remoteUpdatedAt;
            }
        }

        // Capture authoritative hash ownership map before applying local captures / learned deltas.
        var authoritativeProfiles = byId.ToDictionary(kv => kv.Key, kv => kv.Value.Profile, StringComparer.OrdinalIgnoreCase);

        // Layer 3: Writable user-local captures (profiles-local/*.json) merged with deterministic conflict resolution.
        LoadProfilesFromDirectory(_userProfilesDirectory, byId, "user", isLocalLayer: true, authoritativeCatalogUpdatedAt);

        // Layer 4: Append-only auto-learned DX11 hash deltas (profiles-local/learned-dx11.json).
        ApplyLearnedDx11Store(byId, authoritativeProfiles);

        var list = byId.Values
            .OrderBy(e => e.Profile.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        ZzzCharacterRegistry.EnsureProfileCharactersRegistered(list.Select(e => e.Profile));
        return list;
    }

    private static bool IsProfileDataJsonFile(string filePath)
    {
        var name = Path.GetFileName(filePath);
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (name.StartsWith(".", StringComparison.Ordinal)) return false;
        if (name.Equals("index.json", StringComparison.OrdinalIgnoreCase)) return false;
        if (name.Equals(GlobalShaderCatalogService.CatalogFileName, StringComparison.OrdinalIgnoreCase)) return false;
        if (name.Equals(LearnedDx11FileName, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private static void LoadProfilesFromDirectory(
        string dir,
        Dictionary<string, CharacterProfileEntry> byId,
        string sourceLabel,
        bool isLocalLayer,
        DateTimeOffset? authoritativeCatalogUpdatedAt = null)
    {
        if (!Directory.Exists(dir))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(dir, "*.json", SearchOption.TopDirectoryOnly)
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            if (!IsProfileDataJsonFile(file))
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
                    var merged = isLocalLayer
                        ? MergeLocalCaptureWithAuthoritative(existing.Profile, profile, authoritativeCatalogUpdatedAt)
                        : (sourceLabel == "remote"
                            ? ReplaceAuthoritativeProfile(existing.Profile, profile)
                            : MergeProfiles(existing.Profile, profile));
                    var nextSource = isLocalLayer
                        ? "merged"
                        : (sourceLabel == "remote" ? "remote" : existing.Source);
                    byId[profile.Id] = new CharacterProfileEntry(merged, nextSource, file);
                }
                else
                {
                    byId[profile.Id] = new CharacterProfileEntry(profile, sourceLabel, file);
                }
            }
            catch
            {
                // Skip legacy/non-character-profile JSON files.
            }
        }
    }

    private (DateTimeOffset? LatestUpdatedAt, int MaxProfileCount) ResolveBundledIndexMeta()
    {
        DateTimeOffset? latest = null;
        var maxCount = 0;
        foreach (var dir in _bundledDirectories)
        {
            var indexPath = Path.Combine(dir, "index.json");
            if (!File.Exists(indexPath)) continue;
            try
            {
                var json = File.ReadAllText(indexPath, Encoding.UTF8);
                var (updatedAtStr, entries) = ParseRemoteProfileIndex(json);
                if (entries.Count > maxCount) maxCount = entries.Count;
                if (!string.IsNullOrWhiteSpace(updatedAtStr)
                    && DateTimeOffset.TryParse(updatedAtStr, null, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
                    && (!latest.HasValue || parsed > latest.Value))
                {
                    latest = parsed;
                }
            }
            catch
            {
                // Ignore unreadable bundled index.json.
            }
        }
        return (latest, maxCount);
    }

    private RemoteSyncState? TryReadRemoteSyncState()
    {
        var statePath = Path.Combine(_remoteProfilesDirectory, RemoteSyncStateFileName);
        if (!File.Exists(statePath)) return null;
        try
        {
            return JsonSerializer.Deserialize<RemoteSyncState>(File.ReadAllText(statePath, Encoding.UTF8), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private bool ShouldLoadRemoteProfilesCache(
        DateTimeOffset? bundledUpdatedAt,
        int bundledCount,
        out DateTimeOffset? remoteUpdatedAt)
    {
        remoteUpdatedAt = null;
        if (!Directory.Exists(_remoteProfilesDirectory))
        {
            return false;
        }

        var state = TryReadRemoteSyncState();
        if (state is not null
            && !string.IsNullOrWhiteSpace(state.UpdatedAt)
            && DateTimeOffset.TryParse(state.UpdatedAt, null, System.Globalization.DateTimeStyles.RoundtripKind, out var parsedRemote))
        {
            remoteUpdatedAt = parsedRemote;
        }

        // Preserve isolated unit tests / custom directories that have no bundled index.json.
        if (!bundledUpdatedAt.HasValue)
        {
            return state is null || state.SkippedCount == 0;
        }

        // When bundled profiles are versioned by index.json, only overlay profiles-remote if it represents
        // a complete sync strictly newer than the bundled catalog.
        if (state is null || !remoteUpdatedAt.HasValue)
        {
            return false;
        }
        if (state.SkippedCount > 0)
        {
            return false;
        }
        if (state.TotalCount > 0 && state.DownloadedCount < state.TotalCount)
        {
            return false;
        }
        if (state.TotalCount == 0 && bundledCount > 0 && state.DownloadedCount < bundledCount)
        {
            return false;
        }

        return remoteUpdatedAt.Value > bundledUpdatedAt.Value;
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

    private sealed record RemoteSyncState(
        string? UpdatedAt,
        DateTimeOffset SyncedAtUtc,
        int DownloadedCount,
        int SkippedCount = 0,
        int TotalCount = 0);

    private HttpMessageHandler CreateRemoteHttpHandler(string? proxyMode, string? httpProxy, TimeSpan? connectTimeout = null) =>
        _httpHandlerFactory is not null
            ? _httpHandlerFactory(proxyMode, httpProxy)
            : NetworkProxyHelper.CreateHttpHandler(proxyMode, httpProxy, connectTimeout: connectTimeout);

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

        var trimmed = indexUrl.Trim();
        var isDefault = string.Equals(trimmed, AppSettings.DefaultProfileIndexUrl, StringComparison.OrdinalIgnoreCase);
        try
        {
            var primary = await SyncFromRemoteIfUpdatedSingleAsync(trimmed, httpProxy, ct, proxyMode).ConfigureAwait(false);
            if (primary.Success || !isDefault)
            {
                return primary;
            }

            try
            {
                var fallback = await SyncFromRemoteIfUpdatedSingleAsync(AppSettings.FallbackProfileIndexUrl, httpProxy, ct, proxyMode).ConfigureAwait(false);
                return fallback.Success ? fallback : primary;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return primary;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && isDefault)
        {
            return await SyncFromRemoteIfUpdatedSingleAsync(AppSettings.FallbackProfileIndexUrl, httpProxy, ct, proxyMode).ConfigureAwait(false);
        }
    }

    private async Task<ProfileSyncResult> SyncFromRemoteIfUpdatedSingleAsync(
        string indexUrl,
        string? httpProxy,
        CancellationToken ct,
        string? proxyMode)
    {
        using var handler = CreateRemoteHttpHandler(proxyMode, httpProxy, connectTimeout: TimeSpan.FromSeconds(10));
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ProjectBunnyModManager/1.0");

        var indexUri = new Uri(indexUrl.Trim());
        var indexJson = await client.GetStringAsync(indexUri, ct).ConfigureAwait(false);
        var (remoteUpdatedAt, entries) = ParseRemoteProfileIndex(indexJson);
        if (entries.Count == 0)
        {
            return new ProfileSyncResult(false, "远端索引不包含任何角色指纹条目。", 0, 0, []);
        }

        var (bundledUpdatedAt, bundledCount) = ResolveBundledIndexMeta();
        if (bundledUpdatedAt.HasValue
            && bundledCount >= entries.Count
            && !string.IsNullOrWhiteSpace(remoteUpdatedAt)
            && DateTimeOffset.TryParse(remoteUpdatedAt, null, System.Globalization.DateTimeStyles.RoundtripKind, out var parsedRemote)
            && parsedRemote <= bundledUpdatedAt.Value)
        {
            return new ProfileSyncResult(true, "本地内置角色指纹库已是最新。", 0, 0, []);
        }

        var statePath = Path.Combine(_remoteProfilesDirectory, RemoteSyncStateFileName);
        if (!string.IsNullOrWhiteSpace(remoteUpdatedAt)
            && Directory.Exists(_remoteProfilesDirectory)
            && File.Exists(statePath))
        {
            try
            {
                var prev = JsonSerializer.Deserialize<RemoteSyncState>(File.ReadAllText(statePath, Encoding.UTF8), JsonOptions);
                var hasCachedProfiles = Directory.EnumerateFiles(_remoteProfilesDirectory, "*.json", SearchOption.TopDirectoryOnly)
                    .Any(IsProfileDataJsonFile);
                var isComplete = prev is not null
                    && prev.SkippedCount == 0
                    && prev.DownloadedCount >= entries.Count
                    && (prev.TotalCount == 0 || prev.TotalCount >= entries.Count);
                if (hasCachedProfiles
                    && isComplete
                    && string.Equals(prev!.UpdatedAt, remoteUpdatedAt, StringComparison.OrdinalIgnoreCase))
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

        var trimmed = indexUrl.Trim();
        var isDefault = string.Equals(trimmed, AppSettings.DefaultProfileIndexUrl, StringComparison.OrdinalIgnoreCase);
        try
        {
            var primary = await SyncFromRemoteIndexSingleAsync(trimmed, httpProxy, ct, proxyMode).ConfigureAwait(false);
            if (primary.Success || !isDefault)
            {
                return primary;
            }

            try
            {
                var fallback = await SyncFromRemoteIndexSingleAsync(AppSettings.FallbackProfileIndexUrl, httpProxy, ct, proxyMode).ConfigureAwait(false);
                return fallback.Success ? fallback : primary;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return primary;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && isDefault)
        {
            return await SyncFromRemoteIndexSingleAsync(AppSettings.FallbackProfileIndexUrl, httpProxy, ct, proxyMode).ConfigureAwait(false);
        }
    }

    private async Task<ProfileSyncResult> SyncFromRemoteIndexSingleAsync(
        string indexUrl,
        string? httpProxy,
        CancellationToken ct,
        string? proxyMode)
    {
        using var handler = CreateRemoteHttpHandler(proxyMode, httpProxy);
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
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
        Directory.CreateDirectory(_remoteProfilesDirectory);
        var updatedIds = new List<string>();
        var skipped = 0;
        var gate = new SemaphoreSlim(3, 3);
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

                string? profileJson = null;
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        using var resp = await client.GetAsync(fileUri, ct).ConfigureAwait(false);
                        if (resp.IsSuccessStatusCode)
                        {
                            profileJson = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                            break;
                        }

                        var code = (int)resp.StatusCode;
                        if (attempt < 2 && (code == 429 || code >= 500 || code == 408))
                        {
                            await Task.Delay(attempt == 0 ? 350 : 1000, ct).ConfigureAwait(false);
                            continue;
                        }
                        break;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException && attempt < 2)
                    {
                        await Task.Delay(attempt == 0 ? 350 : 1000, ct).ConfigureAwait(false);
                    }
                }

                var parsed = profileJson is not null ? TryParseCharacterProfile(profileJson) : null;
                if (parsed is null)
                {
                    Interlocked.Increment(ref skipped);
                    return;
                }

                var remoteCanon = CanonicalizeProfile(parsed);
                var id = remoteCanon.Id;
                var dest = Path.Combine(_remoteProfilesDirectory, $"{id}.json");
                var toWrite = remoteCanon with
                {
                    Skins = remoteCanon.Skins.Select(EnsureSkinDx12History).ToList()
                };

                var tmpDest = $"{dest}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(tmpDest, JsonSerializer.Serialize(toWrite, JsonOptions), new UTF8Encoding(false));
                File.Move(tmpDest, dest, overwrite: true);
                lock (lockObj)
                {
                    updatedIds.Add(id);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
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

        // Best-effort sync of global shader-catalog.json alongside index.json.
        var shaderCatalogSynced = false;
        try
        {
            var catalogUri = new Uri(indexUri, GlobalShaderCatalogService.CatalogFileName);
            using var catResp = await client.GetAsync(catalogUri, ct).ConfigureAwait(false);
            if (catResp.IsSuccessStatusCode)
            {
                var catJson = await catResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (GlobalShaderCatalogService.TryParseAndValidate(catJson, out var parsedCatalog, out _) && parsedCatalog is not null)
                {
                    var destCatalog = Path.Combine(_remoteProfilesDirectory, GlobalShaderCatalogService.CatalogFileName);
                    GlobalShaderCatalogService.SaveCatalogAtomic(destCatalog, parsedCatalog);
                    GlobalShaderCatalogService.InvalidateDefaultCache();
                    shaderCatalogSynced = true;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Older mirrors without shader-catalog.json or transient catalog failures do not fail profile sync.
        }

        var complete = updatedIds.Count > 0 && skipped == 0;
        try
        {
            var statePath = Path.Combine(_remoteProfilesDirectory, RemoteSyncStateFileName);
            var state = new RemoteSyncState(
                UpdatedAt: complete ? remoteUpdatedAt : null,
                SyncedAtUtc: DateTimeOffset.UtcNow,
                DownloadedCount: updatedIds.Count,
                SkippedCount: skipped,
                TotalCount: entries.Count);
            var tmpState = $"{statePath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmpState, JsonSerializer.Serialize(state, JsonOptions), new UTF8Encoding(false));
            File.Move(tmpState, statePath, overwrite: true);
        }
        catch
        {
            // Non-fatal state write error.
        }

        var catalogSuffix = shaderCatalogSynced ? "（含全局着色器目录）" : string.Empty;
        var msg = complete
            ? $"已从远端同步 {updatedIds.Count} 份角色皮肤指纹{catalogSuffix}（跳过 0 份）。"
            : updatedIds.Count > 0
                ? $"远端同步未完整完成：仅下载 {updatedIds.Count}/{entries.Count} 份（失败/跳过 {skipped} 份），已保留重试标记以避免旧缓存污染。"
                : $"同步失败：未能下载到有效的角色指纹（跳过 {skipped} 份）。";
        return new ProfileSyncResult(complete, msg, updatedIds.Count, skipped, updatedIds);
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

        return MatchTargets(targetHashes, allProfiles);
    }

    // One matcher per ListMods call. Profiles can change between scans.
    internal sealed class ScanMatcher(IReadOnlyList<CharacterProfile> profiles)
    {
        private Dictionary<string, List<int>>? _owners;

        public SkinMatchResult? Identify(string iniText)
        {
            if (profiles.Count == 0 || string.IsNullOrWhiteSpace(iniText))
                return null;

            var targets = D3dxIniParser.ExtractOverrideTargets(iniText);
            if (targets.Count == 0)
                return null;

            _owners ??= BuildIndex();
            var candidates = new SortedSet<int>();
            foreach (var hash in targets)
            {
                if (_owners.TryGetValue(hash, out var owners))
                    candidates.UnionWith(owners);
            }

            // Preserve declaration order for ties. Score each profile once,
            // even when a single part matches both IB and VB1.
            return MatchTargets(targets, candidates.Select(index => profiles[index]));
        }

        private Dictionary<string, List<int>> BuildIndex()
        {
            var index = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            for (var i = 0; i < profiles.Count; i++)
            {
                foreach (var skin in profiles[i].Skins)
                foreach (var part in skin.Parts)
                {
                    Add(part.Dx12IbHash, i);
                    Add(part.Dx12Vb1Hash, i);
                    Add(part.PreSkin?.T0PositionHash, i);
                }
            }
            return index;

            void Add(string? hash, int owner)
            {
                if (string.IsNullOrWhiteSpace(hash))
                    return;
                var key = hash.ToLowerInvariant();
                if (!index.TryGetValue(key, out var owners))
                    index[key] = owners = [];
                if (owners.Count == 0 || owners[^1] != owner)
                    owners.Add(owner);
            }
        }
    }

    private static SkinMatchResult? MatchTargets(HashSet<string> targetHashes, IEnumerable<CharacterProfile> allProfiles)
    {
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
                    if ((!string.IsNullOrWhiteSpace(part.Dx12IbHash)
                        && targetHashes.Contains(part.Dx12IbHash.ToLowerInvariant()))
                        || (!string.IsNullOrWhiteSpace(part.Dx12Vb1Hash)
                        && targetHashes.Contains(part.Dx12Vb1Hash.ToLowerInvariant())))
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

        var targetDir = string.IsNullOrWhiteSpace(outputDirectory) ? _userProfilesDirectory : Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(targetDir);
        var targetFile = Path.Combine(targetDir, $"{id}.json");

        // Only load existing LOCAL file (do not clone untouched bundled/remote skins into profiles-local/).
        CharacterProfile? existingLocal = null;
        if (File.Exists(targetFile))
        {
            try
            {
                var parsed = TryParseCharacterProfile(File.ReadAllText(targetFile, Encoding.UTF8));
                if (parsed is not null) existingLocal = CanonicalizeProfile(parsed);
            }
            catch
            {
                // Ignore corrupted local file and rebuild cleanly.
            }
        }

        var stampedSkin = skin.UpdatedAt.HasValue
            ? skin
            : skin with { UpdatedAt = DateTimeOffset.UtcNow };

        var skins = existingLocal?.Skins.ToList() ?? [];
        var existingSkinIdx = skins.FindIndex(s => s.SkinId.Equals(stampedSkin.SkinId, StringComparison.OrdinalIgnoreCase));
        if (existingSkinIdx >= 0)
        {
            skins[existingSkinIdx] = MergeSkinPreservingHistory(skins[existingSkinIdx], stampedSkin);
        }
        else
        {
            skins.Add(EnsureSkinDx12History(stampedSkin));
        }

        var mergedAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (existingLocal is not null)
        {
            foreach (var a in existingLocal.Aliases) mergedAliases.Add(a);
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
            ?? (string.IsNullOrWhiteSpace(characterDisplayName) ? existingLocal?.DisplayName ?? id : characterDisplayName.Trim());
        var resolvedEn = canonicalEntry?.NameEn ?? existingLocal?.DisplayNameEn ?? id;

        var updated = CanonicalizeProfile(new CharacterProfile(
            id,
            resolvedZh,
            mergedAliases.ToList(),
            skins,
            existingLocal?.SharedShaderFilters,
            resolvedEn));

        var tmpFile = $"{targetFile}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmpFile, JsonSerializer.Serialize(updated, JsonOptions), new UTF8Encoding(false));
        File.Move(tmpFile, targetFile, overwrite: true);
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
        var byPartId = new Dictionary<string, (HashSet<string> Ib, HashSet<string> Vb, Dictionary<string, HashSet<string>> Tex)>(StringComparer.OrdinalIgnoreCase);
        var byDx12Ib = new Dictionary<string, (HashSet<string> Ib, HashSet<string> Vb, Dictionary<string, HashSet<string>> Tex)>(StringComparer.OrdinalIgnoreCase);
        static void MergeIntoBucket(
            Dictionary<string, (HashSet<string> Ib, HashSet<string> Vb, Dictionary<string, HashSet<string>> Tex)> map,
            string key,
            LearnedPartDx11Mapping m)
        {
            if (!map.TryGetValue(key, out var bucket))
            {
                bucket = (
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase));
                map[key] = bucket;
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

        var targetSharedIbSet = skin.Parts
            .Where(p => !string.IsNullOrWhiteSpace(p.Dx12IbHash))
            .GroupBy(p => p.Dx12IbHash.ToLowerInvariant(), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(p => p.PartId).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var m in mappings)
        {
            if (!string.IsNullOrWhiteSpace(m.PartId))
            {
                MergeIntoBucket(byPartId, m.PartId.Trim(), m);
            }
            if (!string.IsNullOrWhiteSpace(m.Dx12IbHash))
            {
                var normIb = m.Dx12IbHash.Trim().ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(m.PartId) || !targetSharedIbSet.Contains(normIb))
                {
                    MergeIntoBucket(byDx12Ib, normIb, m);
                }
            }
        }

        var newlyAdded = 0;
        var deltasToPersist = new List<LearnedDx11PartDelta>();
        for (var i = 0; i < existing.Skins.Count; i++)
        {
            var curSkin = existing.Skins[i];
            var isTargetSkin = i == skinIdx;
            var sharedIbSet = curSkin.Parts
                .Where(p => !string.IsNullOrWhiteSpace(p.Dx12IbHash))
                .GroupBy(p => p.Dx12IbHash.ToLowerInvariant(), StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Select(p => p.PartId).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
                .Select(g => g.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var part in curSkin.Parts)
            {
                (HashSet<string> Ib, HashSet<string> Vb, Dictionary<string, HashSet<string>> Tex) learned;
                // Only match by PartId within the active target skin; across other skins of the same character,
                // propagate ONLY when the exact non-shared Dx12IbHash matches (e.g. shared Hair/Face, never distinct Body).
                if (isTargetSkin && byPartId.TryGetValue(part.PartId, out learned))
                {
                }
                else if (!string.IsNullOrWhiteSpace(part.Dx12IbHash)
                         && !sharedIbSet.Contains(part.Dx12IbHash.ToLowerInvariant())
                         && byDx12Ib.TryGetValue(part.Dx12IbHash, out learned))
                {
                }
                else
                {
                    continue;
                }

                var newIbs = new List<string>();
                var curIbSet = new HashSet<string>(part.KnownDx11Hashes ?? [], StringComparer.OrdinalIgnoreCase);
                foreach (var h in learned.Ib)
                {
                    if (curIbSet.Add(h))
                    {
                        newIbs.Add(h);
                        newlyAdded++;
                    }
                }

                var newVbs = new List<string>();
                var curVbSet = new HashSet<string>(part.KnownDx11VbHashes ?? [], StringComparer.OrdinalIgnoreCase);
                foreach (var h in learned.Vb)
                {
                    if (curVbSet.Add(h))
                    {
                        newVbs.Add(h);
                        newlyAdded++;
                    }
                }

                Dictionary<string, List<string>>? newTex = null;
                if (learned.Tex.Count > 0)
                {
                    foreach (var (s, set) in learned.Tex)
                    {
                        var existingList = part.KnownDx11TextureHashes is not null
                            && part.KnownDx11TextureHashes.TryGetValue(s, out var exList)
                            ? exList
                            : null;
                        foreach (var h in set)
                        {
                            if (existingList is null || !existingList.Contains(h, StringComparer.OrdinalIgnoreCase))
                            {
                                newTex ??= new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                                if (!newTex.TryGetValue(s, out var addedList))
                                {
                                    addedList = [];
                                    newTex[s] = addedList;
                                }
                                if (!addedList.Contains(h, StringComparer.OrdinalIgnoreCase))
                                {
                                    addedList.Add(h);
                                    newlyAdded++;
                                }
                            }
                        }
                    }
                }

                if (newIbs.Count > 0 || newVbs.Count > 0 || newTex is { Count: > 0 })
                {
                    deltasToPersist.Add(new LearnedDx11PartDelta(
                        existing.Id,
                        curSkin.SkinId,
                        part.PartId,
                        part.Dx12IbHash,
                        newIbs.Count > 0 ? newIbs : null,
                        newVbs.Count > 0 ? newVbs : null,
                        newTex));
                }
            }
        }

        if (newlyAdded == 0 || deltasToPersist.Count == 0) return 0;

        var targetDir = string.IsNullOrWhiteSpace(outputDirectory) ? _userProfilesDirectory : Path.GetFullPath(outputDirectory);
        AppendLearnedDx11Deltas(targetDir, deltasToPersist);
        return newlyAdded;
    }

    public static string NormalizeId(string raw)
    {
        var cleaned = IdCleanRegex.Replace(raw.Trim().ToLowerInvariant(), "-").Trim('-');
        return string.IsNullOrEmpty(cleaned) ? "unknown" : cleaned;
    }

    /// <summary>
    /// Normalizes a mod identifier to strictly match Dx12ModService's ASCII ModIdRegex
    /// (^[a-z0-9][a-z0-9_-]{0,63}$). When non-ASCII characters (e.g., Chinese names)
    /// are stripped, appends a short deterministic hash so distinct mods do not collide.
    /// </summary>
    public static string NormalizeAsciiModId(string raw, string? hashSeed = null, string suffix = "")
    {
        var trimmed = raw.Trim();
        var lowered = trimmed.ToLowerInvariant();
        var asciiOnly = AsciiModIdCleanRegex.Replace(lowered, "-");
        asciiOnly = Regex.Replace(asciiOnly, "-{2,}", "-").Trim('-', '_');

        var unicodeCleaned = IdCleanRegex.Replace(lowered, "-").Trim('-', '_');
        var lostNonAscii = !string.Equals(asciiOnly, asciiOnly == string.Empty ? string.Empty : unicodeCleaned, StringComparison.Ordinal)
            && trimmed.Any(c => c > 127 && (char.IsLetterOrDigit(c)));

        if (lostNonAscii || string.IsNullOrEmpty(asciiOnly))
        {
            var seedBytes = Encoding.UTF8.GetBytes(string.IsNullOrEmpty(hashSeed) ? trimmed : hashSeed);
            var hashHex = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(seedBytes)).ToLowerInvariant()[..6];
            asciiOnly = string.IsNullOrEmpty(asciiOnly) ? hashHex : $"{asciiOnly}-{hashHex}";
        }

        var cleanSuffix = AsciiModIdCleanRegex.Replace(suffix.Trim().ToLowerInvariant(), "-").Trim('-', '_');
        var combined = string.IsNullOrEmpty(cleanSuffix) ? asciiOnly : $"{asciiOnly}-{cleanSuffix}";
        if (combined.Length > 60)
        {
            combined = combined[..60].TrimEnd('-', '_');
        }

        if (string.IsNullOrEmpty(combined) || !char.IsAsciiLetterOrDigit(combined[0]))
        {
            combined = "mod-" + combined.TrimStart('-', '_');
            if (combined.Length > 60) combined = combined[..60].TrimEnd('-', '_');
        }

        return combined;
    }

    internal static CharacterProfile? TryParseCharacterProfile(string json)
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

    /// <summary>
    /// Replaces matching skins from an older official bundled snapshot with a strictly newer official
    /// remote snapshot without resurrecting deleted or de-polluted hashes via union merge.
    /// </summary>
    private static CharacterProfile ReplaceAuthoritativeProfile(CharacterProfile olderOfficial, CharacterProfile newerOfficial)
    {
        var skins = olderOfficial.Skins.ToList();
        foreach (var skin in newerOfficial.Skins)
        {
            var fresh = EnsureSkinDx12History(skin);
            var idx = skins.FindIndex(s => s.SkinId.Equals(skin.SkinId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                skins[idx] = fresh;
            }
            else
            {
                skins.Add(fresh);
            }
        }

        var aliases = newerOfficial.Aliases
            .Concat(olderOfficial.Aliases)
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return CanonicalizeProfile(olderOfficial with
        {
            DisplayName = string.IsNullOrWhiteSpace(newerOfficial.DisplayName) ? olderOfficial.DisplayName : newerOfficial.DisplayName,
            DisplayNameEn = string.IsNullOrWhiteSpace(newerOfficial.DisplayNameEn) ? olderOfficial.DisplayNameEn : newerOfficial.DisplayNameEn,
            Aliases = aliases,
            Skins = skins,
            SharedShaderFilters = newerOfficial.SharedShaderFilters ?? olderOfficial.SharedShaderFilters
        });
    }

    private static CharacterProfile MergeProfiles(CharacterProfile baseProfile, CharacterProfile overlay)
    {
        var skins = baseProfile.Skins.ToList();
        foreach (var skin in overlay.Skins)
        {
            var idx = skins.FindIndex(s => s.SkinId.Equals(skin.SkinId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                skins[idx] = MergeSkinPreservingHistory(skins[idx], skin);
            }
            else
            {
                skins.Add(EnsureSkinDx12History(skin));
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

    public static CharacterSkinProfile EnsureSkinDx12History(CharacterSkinProfile skin)
    {
        var updatedParts = skin.Parts.Select(EnsurePartDx12History).ToList();
        return skin with { Parts = updatedParts };
    }

    public static CharacterPartProfile EnsurePartDx12History(CharacterPartProfile part)
    {
        var dx12Ibs = MergeHashList(part.KnownDx12IbHashes, part.Dx12IbHash);
        var dx12T0s = MergeHashList(part.KnownDx12T0Hashes, part.PreSkin?.T0PositionHash);
        var dx12T1s = MergeHashList(part.KnownDx12T1Hashes, part.PreSkin?.T1BlendHash);
        return part with
        {
            KnownDx12IbHashes = dx12Ibs.Count > 0 ? dx12Ibs : null,
            KnownDx12T0Hashes = dx12T0s.Count > 0 ? dx12T0s : null,
            KnownDx12T1Hashes = dx12T1s.Count > 0 ? dx12T1s : null
        };
    }

    private static readonly Regex GenericAutoPartIdRegex = new(@"^Part\d+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static CharacterSkinProfile MergeSkinPreservingHistory(CharacterSkinProfile existing, CharacterSkinProfile updated)
    {
        var existingIbCounts = existing.Parts
            .Where(p => !string.IsNullOrWhiteSpace(p.Dx12IbHash))
            .GroupBy(p => p.Dx12IbHash.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var updatedIbCounts = updated.Parts
            .Where(p => !string.IsNullOrWhiteSpace(p.Dx12IbHash))
            .GroupBy(p => p.Dx12IbHash.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var sameGameVersion = !string.IsNullOrWhiteSpace(existing.GameVersion)
            && !string.IsNullOrWhiteSpace(updated.GameVersion)
            && existing.GameVersion.Trim().Equals(updated.GameVersion.Trim(), StringComparison.OrdinalIgnoreCase);

        var consumedExisting = new HashSet<int>();
        var mergedParts = new List<CharacterPartProfile>(updated.Parts.Count + existing.Parts.Count);

        foreach (var part in updated.Parts)
        {
            var matchIdx = -1;
            if (!string.IsNullOrWhiteSpace(part.Dx12IbHash))
            {
                // 1) Exact (PartId, Dx12IbHash) match.
                for (var i = 0; i < existing.Parts.Count; i++)
                {
                    if (consumedExisting.Contains(i)) continue;
                    var cand = existing.Parts[i];
                    if (cand.PartId.Equals(part.PartId, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(cand.Dx12IbHash, part.Dx12IbHash, StringComparison.OrdinalIgnoreCase))
                    {
                        matchIdx = i;
                        break;
                    }
                }

                // 2) Unique Dx12IbHash match (e.g. user probe auto-named `Part7` vs bundled `Part3` for the same IB).
                if (matchIdx < 0
                    && updatedIbCounts.TryGetValue(part.Dx12IbHash.Trim(), out var uCnt) && uCnt == 1
                    && existingIbCounts.TryGetValue(part.Dx12IbHash.Trim(), out var eCnt) && eCnt == 1)
                {
                    for (var i = 0; i < existing.Parts.Count; i++)
                    {
                        if (consumedExisting.Contains(i)) continue;
                        if (string.Equals(existing.Parts[i].Dx12IbHash, part.Dx12IbHash, StringComparison.OrdinalIgnoreCase))
                        {
                            matchIdx = i;
                            break;
                        }
                    }
                }
            }

            // 3) PartId match across game version updates (skip merging two different IBs that merely collided on auto-numbered PartN within the same GameVersion).
            if (matchIdx < 0)
            {
                for (var i = 0; i < existing.Parts.Count; i++)
                {
                    if (consumedExisting.Contains(i)) continue;
                    var cand = existing.Parts[i];
                    if (!cand.PartId.Equals(part.PartId, StringComparison.OrdinalIgnoreCase)) continue;
                    if (sameGameVersion
                        && !string.IsNullOrWhiteSpace(cand.Dx12IbHash)
                        && !string.IsNullOrWhiteSpace(part.Dx12IbHash)
                        && !cand.Dx12IbHash.Equals(part.Dx12IbHash, StringComparison.OrdinalIgnoreCase)
                        && (GenericAutoPartIdRegex.IsMatch(part.PartId)
                            || updatedIbCounts.ContainsKey(cand.Dx12IbHash.Trim())))
                    {
                        continue;
                    }
                    matchIdx = i;
                    break;
                }
            }

            if (matchIdx >= 0)
            {
                consumedExisting.Add(matchIdx);
                var existingPart = existing.Parts[matchIdx];
                var merged = MergePartPreservingHistory(existingPart, part);
                // Preserve curated semantic part names (e.g. Hair / Wings / Face / EyeBrows) when a fresh probe
                // shifts an existing IB into a generic PartN slot because newly captured combat/accessory IBs were inserted ahead of it.
                if (IsGenericAutoPartId(merged.PartId) && !IsGenericAutoPartId(existingPart.PartId))
                {
                    merged = RenamePartId(merged, existingPart.PartId, existingPart.DisplayName);
                }
                mergedParts.Add(merged);
            }
            else
            {
                mergedParts.Add(EnsurePartDx12History(part));
            }
        }

        // Resolve any PartId collision where a newly added IB took a curated semantic name (e.g. "Hair")
        // that was just restored to its original existing IB above: rename the *newly added* part to PartN.
        var existingIbSet = new HashSet<string>(
            existing.Parts.Where(p => !string.IsNullOrWhiteSpace(p.Dx12IbHash)).Select(p => p.Dx12IbHash.Trim()),
            StringComparer.OrdinalIgnoreCase);
        var reservedCuratedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mp in mergedParts)
        {
            if (!string.IsNullOrWhiteSpace(mp.Dx12IbHash) && existingIbSet.Contains(mp.Dx12IbHash.Trim()))
            {
                reservedCuratedIds.Add(mp.PartId);
            }
        }
        var allUsedIds = new HashSet<string>(reservedCuratedIds, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < mergedParts.Count; i++)
        {
            var mp = mergedParts[i];
            var isExistingIb = !string.IsNullOrWhiteSpace(mp.Dx12IbHash) && existingIbSet.Contains(mp.Dx12IbHash.Trim());
            if (isExistingIb) continue;
            if (!allUsedIds.Add(mp.PartId))
            {
                var nextNum = 3;
                while (!allUsedIds.Add($"Part{nextNum}")) nextNum++;
                var newId = $"Part{nextNum}";
                mergedParts[i] = RenamePartId(mp, newId, $"配件/部件 ({newId})");
            }
        }

        // 4) Preserve extra user-probed parts from the same game version (or unspecified version) whose Dx12IbHash is absent from updated.Parts.
        var canRetainExtraParts = string.IsNullOrWhiteSpace(existing.GameVersion)
            || string.IsNullOrWhiteSpace(updated.GameVersion)
            || sameGameVersion;
        if (canRetainExtraParts)
        {
            var coveredIbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var usedPartIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var mp in mergedParts)
            {
                usedPartIds.Add(mp.PartId);
                if (!string.IsNullOrWhiteSpace(mp.Dx12IbHash)) coveredIbs.Add(mp.Dx12IbHash.Trim());
                if (mp.KnownDx12IbHashes is not null)
                {
                    foreach (var h in mp.KnownDx12IbHashes)
                    {
                        if (!string.IsNullOrWhiteSpace(h)) coveredIbs.Add(h.Trim());
                    }
                }
            }

            for (var i = 0; i < existing.Parts.Count; i++)
            {
                if (consumedExisting.Contains(i)) continue;
                var rem = existing.Parts[i];
                if (string.IsNullOrWhiteSpace(rem.Dx12IbHash) || coveredIbs.Contains(rem.Dx12IbHash.Trim()))
                {
                    continue;
                }

                var targetPart = rem;
                if (!usedPartIds.Add(targetPart.PartId))
                {
                    var nextNum = 3;
                    while (!usedPartIds.Add($"Part{nextNum}")) nextNum++;
                    var newPartId = $"Part{nextNum}";
                    var oldPrefix = targetPart.PartId;
                    var renamedRanges = targetPart.Ranges
                        .Select((r, idx) => r.SubpartName.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase)
                            ? r with { SubpartName = newPartId + r.SubpartName[oldPrefix.Length..] }
                            : (string.IsNullOrWhiteSpace(r.SubpartName) ? r with { SubpartName = $"{newPartId}{(char)('A' + idx)}" } : r))
                        .ToList();
                    var renamedDisplay = targetPart.DisplayName.Contains(oldPrefix, StringComparison.OrdinalIgnoreCase)
                        ? targetPart.DisplayName.Replace(oldPrefix, newPartId, StringComparison.OrdinalIgnoreCase)
                        : $"{newPartId}";
                    targetPart = targetPart with
                    {
                        PartId = newPartId,
                        DisplayName = renamedDisplay,
                        Ranges = renamedRanges
                    };
                }

                coveredIbs.Add(targetPart.Dx12IbHash.Trim());
                mergedParts.Add(EnsurePartDx12History(targetPart));
            }
        }

        var mergedAliases = existing.Aliases
            .Concat(updated.Aliases)
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return updated with
        {
            Aliases = mergedAliases,
            Parts = mergedParts,
            ShaderFilters = updated.ShaderFilters ?? existing.ShaderFilters
        };
    }

    private static bool IsGenericAutoPartId(string? partId) =>
        !string.IsNullOrWhiteSpace(partId)
        && Regex.IsMatch(partId.Trim(), @"^Part\d+$", RegexOptions.IgnoreCase);

    private static CharacterPartProfile RenamePartId(CharacterPartProfile part, string newPartId, string newDisplayName)
    {
        var oldPrefix = part.PartId;
        var renamedRanges = part.Ranges
            .Select((r, idx) => r.SubpartName.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase)
                ? r with { SubpartName = newPartId + r.SubpartName[oldPrefix.Length..] }
                : (string.IsNullOrWhiteSpace(r.SubpartName) ? r with { SubpartName = $"{newPartId}{(char)('A' + idx)}" } : r))
            .ToList();
        return part with
        {
            PartId = newPartId,
            DisplayName = string.IsNullOrWhiteSpace(newDisplayName) ? newPartId : newDisplayName,
            Ranges = renamedRanges
        };
    }

    public static CharacterPartProfile MergePartPreservingHistory(CharacterPartProfile existing, CharacterPartProfile updated)
    {
        var dx12Ibs = MergeHashLists(existing.KnownDx12IbHashes, updated.KnownDx12IbHashes, existing.Dx12IbHash, updated.Dx12IbHash);
        var dx12T0s = MergeHashLists(existing.KnownDx12T0Hashes, updated.KnownDx12T0Hashes, existing.PreSkin?.T0PositionHash, updated.PreSkin?.T0PositionHash);
        var dx12T1s = MergeHashLists(existing.KnownDx12T1Hashes, updated.KnownDx12T1Hashes, existing.PreSkin?.T1BlendHash, updated.PreSkin?.T1BlendHash);
        var dx11Ibs = MergeHashLists(existing.KnownDx11Hashes, updated.KnownDx11Hashes);
        var dx11Vbs = MergeHashLists(existing.KnownDx11VbHashes, updated.KnownDx11VbHashes);

        Dictionary<string, List<string>>? mergedTex = null;
        if (existing.KnownDx11TextureHashes is not null || updated.KnownDx11TextureHashes is not null)
        {
            mergedTex = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (existing.KnownDx11TextureHashes is not null)
            {
                foreach (var (k, v) in existing.KnownDx11TextureHashes)
                {
                    mergedTex[k] = MergeHashList(v, null);
                }
            }
            if (updated.KnownDx11TextureHashes is not null)
            {
                foreach (var (k, v) in updated.KnownDx11TextureHashes)
                {
                    mergedTex[k] = mergedTex.TryGetValue(k, out var cur)
                        ? MergeHashLists(cur, v)
                        : MergeHashList(v, null);
                }
            }
        }

        if (dx11Vbs.Count > 0)
        {
            var vbLookup = new HashSet<string>(dx11Vbs, StringComparer.OrdinalIgnoreCase);
            dx11Ibs.RemoveAll(vbLookup.Contains);
        }
        if (mergedTex is not null && mergedTex.Count > 0)
        {
            var texLookup = new HashSet<string>(mergedTex.Values.SelectMany(v => v), StringComparer.OrdinalIgnoreCase);
            dx11Ibs.RemoveAll(texLookup.Contains);
        }

        var mergedPreSkin = updated.PreSkin;
        if (mergedPreSkin is not null
            && existing.PreSkin is not null
            && string.Equals(mergedPreSkin.T0PositionHash, existing.PreSkin.T0PositionHash, StringComparison.OrdinalIgnoreCase))
        {
            mergedPreSkin = mergedPreSkin with
            {
                BoneCount = mergedPreSkin.BoneCount ?? existing.PreSkin.BoneCount,
                OriginalVertexCount = mergedPreSkin.OriginalVertexCount ?? existing.PreSkin.OriginalVertexCount
            };
        }

        var mergedRanges = updated.Ranges;
        if (existing.Ranges is { Count: > 0 } && updated.Ranges is { Count: > 0 })
        {
            var hasExistingSkip = existing.Ranges.Any(r => r.SkipPbSlots is { Count: > 0 });
            if (hasExistingSkip)
            {
                mergedRanges = updated.Ranges.Select(ur =>
                {
                    if (ur.SkipPbSlots is { Count: > 0 }) return ur;
                    var match = existing.Ranges.FirstOrDefault(er =>
                        er.SkipPbSlots is { Count: > 0 }
                        && (string.Equals(er.SubpartName, ur.SubpartName, StringComparison.OrdinalIgnoreCase)
                            || (er.FirstIndex == ur.FirstIndex && er.IndexCount == ur.IndexCount)));
                    return match is not null ? ur with { SkipPbSlots = [.. match.SkipPbSlots!] } : ur;
                }).ToList();
            }
        }

        return updated with
        {
            Ranges = mergedRanges,
            PreSkin = mergedPreSkin,
            KnownDx11Hashes = dx11Ibs.Count > 0 ? dx11Ibs : null,
            KnownDx11VbHashes = dx11Vbs.Count > 0 ? dx11Vbs : null,
            KnownDx11TextureHashes = mergedTex is { Count: > 0 } ? mergedTex : null,
            KnownDx12IbHashes = dx12Ibs.Count > 0 ? dx12Ibs : null,
            KnownDx12T0Hashes = dx12T0s.Count > 0 ? dx12T0s : null,
            KnownDx12T1Hashes = dx12T1s.Count > 0 ? dx12T1s : null,
            Dx12Vb1Hash = !string.IsNullOrWhiteSpace(updated.Dx12Vb1Hash) ? updated.Dx12Vb1Hash : existing.Dx12Vb1Hash,
            HasCensorSlotOffset = updated.HasCensorSlotOffset ?? existing.HasCensorSlotOffset,
            Dx12SlotLayouts = updated.Dx12SlotLayouts is { Count: > 0 } ? updated.Dx12SlotLayouts : existing.Dx12SlotLayouts,
            PureTextureFilterIndex = updated.PureTextureFilterIndex ?? existing.PureTextureFilterIndex,
            MatchViaVb = updated.MatchViaVb ?? existing.MatchViaVb,
            Dx12PsHash = !string.IsNullOrWhiteSpace(updated.Dx12PsHash) ? updated.Dx12PsHash : existing.Dx12PsHash
        };
    }

    internal static CharacterProfile MergeAuthoritativeProfileIntoUserProfile(
        CharacterProfile userProfile,
        CharacterProfile authoritativeProfile,
        bool addMissingAuthoritativeSkins,
        out int syncedSkinsCount)
    {
        syncedSkinsCount = 0;

        // Build authoritative DX11 hash -> owning Dx12IbHash set so cross-skin/cross-part polluted hashes
        // (e.g. skin B's Body hash accidentally learned onto skin A's Body) are deterministically purged,
        // while genuine user-probed extra parts and valid learned hashes are preserved!
        var authHashOwners = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var authVbAndTexHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void RecordOwner(string? dx11Hash, string dx12Ib, bool isVbOrTex)
        {
            var clean = dx11Hash?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(clean)) return;
            if (isVbOrTex) authVbAndTexHashes.Add(clean);
            if (!authHashOwners.TryGetValue(clean, out var owners))
            {
                owners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                authHashOwners[clean] = owners;
            }
            owners.Add(dx12Ib);
        }

        foreach (var authSkin in authoritativeProfile.Skins)
        {
            foreach (var authPart in authSkin.Parts)
            {
                if (string.IsNullOrWhiteSpace(authPart.Dx12IbHash)) continue;
                var ib = authPart.Dx12IbHash.Trim().ToLowerInvariant();
                foreach (var h in authPart.KnownDx11Hashes ?? []) RecordOwner(h, ib, isVbOrTex: false);
                foreach (var h in authPart.KnownDx11VbHashes ?? []) RecordOwner(h, ib, isVbOrTex: true);
                if (authPart.KnownDx11TextureHashes is not null)
                {
                    foreach (var list in authPart.KnownDx11TextureHashes.Values)
                    {
                        foreach (var h in list) RecordOwner(h, ib, isVbOrTex: true);
                    }
                }
            }
        }

        bool IsForeignPollutedHash(string hash, string? partDx12Ib)
        {
            if (string.IsNullOrWhiteSpace(partDx12Ib)) return false;
            return authHashOwners.TryGetValue(hash.Trim(), out var owners)
                && owners.Count > 0
                && !owners.Contains(partDx12Ib.Trim());
        }

        CharacterSkinProfile SanitizeUserSkin(CharacterSkinProfile skin)
        {
            var cleanedParts = new List<CharacterPartProfile>(skin.Parts.Count);
            foreach (var p in skin.Parts)
            {
                var cleanIbs = p.KnownDx11Hashes?
                    .Where(h => !string.IsNullOrWhiteSpace(h)
                                && !authVbAndTexHashes.Contains(h.Trim())
                                && !IsForeignPollutedHash(h, p.Dx12IbHash))
                    .ToList();
                var cleanVbs = p.KnownDx11VbHashes?
                    .Where(h => !string.IsNullOrWhiteSpace(h)
                                && !IsForeignPollutedHash(h, p.Dx12IbHash))
                    .ToList();
                Dictionary<string, List<string>>? cleanTex = null;
                if (p.KnownDx11TextureHashes is not null)
                {
                    cleanTex = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (slot, list) in p.KnownDx11TextureHashes)
                    {
                        var kept = list
                            .Where(h => !string.IsNullOrWhiteSpace(h) && !IsForeignPollutedHash(h, p.Dx12IbHash))
                            .ToList();
                        if (kept.Count > 0) cleanTex[slot] = kept;
                    }
                }

                cleanedParts.Add(p with
                {
                    KnownDx11Hashes = cleanIbs is { Count: > 0 } ? cleanIbs : null,
                    KnownDx11VbHashes = cleanVbs is { Count: > 0 } ? cleanVbs : null,
                    KnownDx11TextureHashes = cleanTex is { Count: > 0 } ? cleanTex : null
                });
            }
            return skin with { Parts = cleanedParts };
        }

        var authSkinsById = authoritativeProfile.Skins.ToDictionary(s => s.SkinId, StringComparer.OrdinalIgnoreCase);
        var updatedSkins = new List<CharacterSkinProfile>(userProfile.Skins.Count + authoritativeProfile.Skins.Count);
        var seenSkinIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var userSkin in userProfile.Skins)
        {
            seenSkinIds.Add(userSkin.SkinId);
            if (authSkinsById.TryGetValue(userSkin.SkinId, out var freshSkin))
            {
                var sanitized = SanitizeUserSkin(userSkin);
                updatedSkins.Add(MergeSkinPreservingHistory(sanitized, freshSkin));
                syncedSkinsCount++;
            }
            else
            {
                updatedSkins.Add(userSkin);
            }
        }

        if (addMissingAuthoritativeSkins)
        {
            foreach (var authSkin in authoritativeProfile.Skins)
            {
                if (seenSkinIds.Add(authSkin.SkinId))
                {
                    updatedSkins.Add(EnsureSkinDx12History(authSkin));
                    syncedSkinsCount++;
                }
            }
        }

        var mergedAliases = userProfile.Aliases
            .Concat(authoritativeProfile.Aliases)
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return CanonicalizeProfile(userProfile with
        {
            DisplayName = string.IsNullOrWhiteSpace(authoritativeProfile.DisplayName) ? userProfile.DisplayName : authoritativeProfile.DisplayName,
            DisplayNameEn = string.IsNullOrWhiteSpace(authoritativeProfile.DisplayNameEn) ? userProfile.DisplayNameEn : authoritativeProfile.DisplayNameEn,
            Aliases = mergedAliases,
            Skins = updatedSkins,
            SharedShaderFilters = authoritativeProfile.SharedShaderFilters ?? userProfile.SharedShaderFilters
        });
    }

    /// <summary>
    /// One-time per-revision migration: syncs `(characterId, skinId)` entries in the user's local
    /// profiles directory against bundled profiles—purging cross-skin/VB/texture hash pollution and
    /// merging official updates while preserving user-probed extra parts, valid learned hashes,
    /// user-created characters, and custom skins.
    /// </summary>
    public int SyncBundledSkinsToUserProfiles(string? revision = null)
    {
        var effectiveRevision = string.IsNullOrWhiteSpace(revision) ? BundledProfileSyncRevision : revision;
        if (!Directory.Exists(_userProfilesDirectory))
        {
            return 0;
        }

        var markerPath = Path.Combine(_userProfilesDirectory, SyncRevisionMarkerFileName);
        if (File.Exists(markerPath))
        {
            try
            {
                var currentRev = File.ReadAllText(markerPath, Encoding.UTF8).Trim();
                if (string.Equals(currentRev, effectiveRevision, StringComparison.Ordinal))
                {
                    return 0;
                }
            }
            catch
            {
                // Re-run migration if marker cannot be read.
            }
        }

        var userDirFull = Path.GetFullPath(_userProfilesDirectory);
        var bundledById = new Dictionary<string, CharacterProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in _bundledDirectories)
        {
            if (!Directory.Exists(dir)) continue;
            if (Path.GetFullPath(dir).Equals(userDirFull, StringComparison.OrdinalIgnoreCase)) continue;

            foreach (var file in Directory.EnumerateFiles(dir, "*.json", SearchOption.TopDirectoryOnly)
                         .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                if (!IsProfileDataJsonFile(file)) continue;
                try
                {
                    var raw = TryParseCharacterProfile(File.ReadAllText(file, Encoding.UTF8));
                    if (raw is null) continue;
                    var canon = CanonicalizeProfile(raw);
                    bundledById[canon.Id] = bundledById.TryGetValue(canon.Id, out var prev)
                        ? MergeProfiles(prev, canon)
                        : canon;
                }
                catch
                {
                    // Skip invalid JSON files.
                }
            }
        }

        if (bundledById.Count == 0)
        {
            return 0;
        }

        var replacedSkinsCount = 0;
        foreach (var userFile in Directory.EnumerateFiles(_userProfilesDirectory, "*.json", SearchOption.TopDirectoryOnly)
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            if (!IsProfileDataJsonFile(userFile)) continue;
            try
            {
                var rawUser = TryParseCharacterProfile(File.ReadAllText(userFile, Encoding.UTF8));
                if (rawUser is null) continue;
                var userProfile = CanonicalizeProfile(rawUser);
                if (!bundledById.TryGetValue(userProfile.Id, out var bundledProfile))
                {
                    continue;
                }

                var updatedProfile = MergeAuthoritativeProfileIntoUserProfile(
                    userProfile,
                    bundledProfile,
                    addMissingAuthoritativeSkins: false,
                    out var syncedForChar);

                if (syncedForChar > 0)
                {
                    replacedSkinsCount += syncedForChar;
                    var tmpPath = userFile + ".tmp";
                    File.WriteAllText(tmpPath, JsonSerializer.Serialize(updatedProfile, JsonOptions), new UTF8Encoding(false));
                    File.Move(tmpPath, userFile, overwrite: true);
                }
            }
            catch
            {
                // Best-effort per-file migration; never break startup.
            }
        }

        try
        {
            File.WriteAllText(markerPath, effectiveRevision, new UTF8Encoding(false));
        }
        catch
        {
            // Ignore marker write failures on read-only paths.
        }

        return replacedSkinsCount;
    }

    internal static int CompareGameVersion(string? a, string? b)
    {
        var pa = ParseVersionTuple(a);
        var pb = ParseVersionTuple(b);
        var maxLen = Math.Max(pa.Length, pb.Length);
        for (var i = 0; i < maxLen; i++)
        {
            var va = i < pa.Length ? pa[i] : 0;
            var vb = i < pb.Length ? pb[i] : 0;
            if (va != vb) return va.CompareTo(vb);
        }
        return 0;
    }

    private static int[] ParseVersionTuple(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [0];
        var cleaned = raw.Trim().TrimStart('v', 'V');
        var parts = cleaned.Split(['.', '-', '_'], StringSplitOptions.RemoveEmptyEntries);
        var nums = new List<int>(parts.Length);
        foreach (var part in parts)
        {
            var digits = new string(part.TakeWhile(char.IsDigit).ToArray());
            if (int.TryParse(digits, out var n)) nums.Add(n);
            else break;
        }
        return nums.Count > 0 ? [.. nums] : [0];
    }

    private static (Dictionary<string, HashSet<string>> Owners, HashSet<string> VbAndTex) BuildAuthoritativeHashOwnership(CharacterProfile authProfile)
    {
        var owners = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var vbAndTex = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Record(string? dx11Hash, string dx12Ib, bool isVbOrTex)
        {
            var clean = dx11Hash?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(clean)) return;
            if (isVbOrTex) vbAndTex.Add(clean);
            if (!owners.TryGetValue(clean, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                owners[clean] = set;
            }
            set.Add(dx12Ib);
        }

        foreach (var authSkin in authProfile.Skins)
        {
            foreach (var authPart in authSkin.Parts)
            {
                if (string.IsNullOrWhiteSpace(authPart.Dx12IbHash)) continue;
                var ib = authPart.Dx12IbHash.Trim().ToLowerInvariant();
                foreach (var h in authPart.KnownDx11Hashes ?? []) Record(h, ib, isVbOrTex: false);
                foreach (var h in authPart.KnownDx11VbHashes ?? []) Record(h, ib, isVbOrTex: true);
                if (authPart.KnownDx11TextureHashes is not null)
                {
                    foreach (var list in authPart.KnownDx11TextureHashes.Values)
                    {
                        foreach (var h in list) Record(h, ib, isVbOrTex: true);
                    }
                }
            }
        }

        return (owners, vbAndTex);
    }

    private static CharacterSkinProfile SanitizeLocalSkinAgainstAuthoritative(
        CharacterSkinProfile localSkin,
        Dictionary<string, HashSet<string>> authOwners,
        HashSet<string> authVbAndTex)
    {
        bool IsForeignPolluted(string hash, string? partDx12Ib)
        {
            if (string.IsNullOrWhiteSpace(partDx12Ib)) return false;
            return authOwners.TryGetValue(hash.Trim(), out var owners)
                && owners.Count > 0
                && !owners.Contains(partDx12Ib.Trim());
        }

        var cleanedParts = new List<CharacterPartProfile>(localSkin.Parts.Count);
        foreach (var p in localSkin.Parts)
        {
            var cleanIbs = p.KnownDx11Hashes?
                .Where(h => !string.IsNullOrWhiteSpace(h)
                            && !authVbAndTex.Contains(h.Trim())
                            && !IsForeignPolluted(h, p.Dx12IbHash))
                .ToList();
            var cleanVbs = p.KnownDx11VbHashes?
                .Where(h => !string.IsNullOrWhiteSpace(h)
                            && !IsForeignPolluted(h, p.Dx12IbHash))
                .ToList();
            Dictionary<string, List<string>>? cleanTex = null;
            if (p.KnownDx11TextureHashes is not null)
            {
                cleanTex = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var (slot, list) in p.KnownDx11TextureHashes)
                {
                    var kept = list
                        .Where(h => !string.IsNullOrWhiteSpace(h) && !IsForeignPolluted(h, p.Dx12IbHash))
                        .ToList();
                    if (kept.Count > 0) cleanTex[slot] = kept;
                }
            }

            cleanedParts.Add(p with
            {
                KnownDx11Hashes = cleanIbs is { Count: > 0 } ? cleanIbs : null,
                KnownDx11VbHashes = cleanVbs is { Count: > 0 } ? cleanVbs : null,
                KnownDx11TextureHashes = cleanTex is { Count: > 0 } ? cleanTex : null
            });
        }

        return localSkin with { Parts = cleanedParts };
    }

    /// <summary>
    /// Deterministic layered conflict resolution between Authoritative (Bundled + Remote) and Local Capture:
    /// 1. Higher GameVersion wins as primary (archiving older DX12 hashes into KnownDx12*Hashes).
    /// 2. Extra skins &amp; extra parts (distinct Dx12IbHash) from both sides are preserved as union.
    /// 3. Same GameVersion conflicts: OverrideRemote -> local wins; else newer UpdatedAt wins (tie -> authoritative);
    ///    un-timestamped legacy local yields to authoritative fixes while preserving extra parts &amp; sanitized DX11 hashes.
    /// </summary>
    internal static CharacterProfile MergeLocalCaptureWithAuthoritative(
        CharacterProfile authoritativeProfile,
        CharacterProfile localProfile,
        DateTimeOffset? authoritativeCatalogUpdatedAt = null)
    {
        var (authOwners, authVbAndTex) = BuildAuthoritativeHashOwnership(authoritativeProfile);
        var localSkinsById = localProfile.Skins.ToDictionary(s => s.SkinId, StringComparer.OrdinalIgnoreCase);
        var mergedSkins = new List<CharacterSkinProfile>(authoritativeProfile.Skins.Count + localProfile.Skins.Count);
        var seenSkinIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var authSkin in authoritativeProfile.Skins)
        {
            seenSkinIds.Add(authSkin.SkinId);
            if (!localSkinsById.TryGetValue(authSkin.SkinId, out var localSkin))
            {
                mergedSkins.Add(EnsureSkinDx12History(authSkin));
                continue;
            }

            var sanitizedLocal = SanitizeLocalSkinAgainstAuthoritative(localSkin, authOwners, authVbAndTex);
            var verCmp = CompareGameVersion(sanitizedLocal.GameVersion, authSkin.GameVersion);
            var effectiveAuthUpdatedAt = authSkin.UpdatedAt ?? authoritativeCatalogUpdatedAt;
            bool localWins;
            if (verCmp != 0)
            {
                localWins = verCmp > 0;
            }
            else if (sanitizedLocal.OverrideRemote)
            {
                localWins = true;
            }
            else if (sanitizedLocal.UpdatedAt.HasValue && effectiveAuthUpdatedAt.HasValue)
            {
                localWins = sanitizedLocal.UpdatedAt.Value > effectiveAuthUpdatedAt.Value;
            }
            else if (sanitizedLocal.UpdatedAt.HasValue)
            {
                localWins = true;
            }
            else
            {
                // Un-timestamped legacy local file: authoritative wins on structural fields, preserving local extra parts & hashes.
                localWins = false;
            }

            mergedSkins.Add(localWins
                ? MergeSkinPreservingHistory(authSkin, sanitizedLocal)
                : MergeSkinPreservingHistory(sanitizedLocal, authSkin));
        }

        // Preserve any extra user-captured skins absent from authoritative.
        foreach (var localSkin in localProfile.Skins)
        {
            if (seenSkinIds.Add(localSkin.SkinId))
            {
                mergedSkins.Add(EnsureSkinDx12History(localSkin));
            }
        }

        var mergedAliases = authoritativeProfile.Aliases
            .Concat(localProfile.Aliases)
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return CanonicalizeProfile(authoritativeProfile with
        {
            Aliases = mergedAliases,
            Skins = mergedSkins,
            SharedShaderFilters = authoritativeProfile.SharedShaderFilters ?? localProfile.SharedShaderFilters
        });
    }

    private static LearnedDx11Store LoadLearnedDx11Store(string directory)
    {
        var path = Path.Combine(directory, LearnedDx11FileName);
        if (!File.Exists(path))
        {
            return new LearnedDx11Store(1, DateTimeOffset.UtcNow, []);
        }

        try
        {
            var store = JsonSerializer.Deserialize<LearnedDx11Store>(File.ReadAllText(path, Encoding.UTF8), JsonOptions);
            if (store is not null && store.Entries is not null)
            {
                return store;
            }
        }
        catch
        {
            // Ignore malformed learned store; caller will recreate on next write.
        }

        return new LearnedDx11Store(1, DateTimeOffset.UtcNow, []);
    }

    private static void AppendLearnedDx11Deltas(string directory, IReadOnlyList<LearnedDx11PartDelta> newDeltas)
    {
        Directory.CreateDirectory(directory);
        var store = LoadLearnedDx11Store(directory);
        var entries = store.Entries.ToList();

        foreach (var delta in newDeltas)
        {
            var idx = entries.FindIndex(e =>
                e.CharacterId.Equals(delta.CharacterId, StringComparison.OrdinalIgnoreCase)
                && e.SkinId.Equals(delta.SkinId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.PartId, delta.PartId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.Dx12IbHash, delta.Dx12IbHash, StringComparison.OrdinalIgnoreCase));

            if (idx < 0)
            {
                entries.Add(delta);
                continue;
            }

            var cur = entries[idx];
            var mergedIb = MergeHashLists(cur.KnownDx11Hashes, delta.KnownDx11Hashes);
            var mergedVb = MergeHashLists(cur.KnownDx11VbHashes, delta.KnownDx11VbHashes);
            Dictionary<string, List<string>>? mergedTex = null;
            if (cur.KnownDx11TextureHashes is not null || delta.KnownDx11TextureHashes is not null)
            {
                mergedTex = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                if (cur.KnownDx11TextureHashes is not null)
                {
                    foreach (var (k, v) in cur.KnownDx11TextureHashes) mergedTex[k] = MergeHashList(v, null);
                }
                if (delta.KnownDx11TextureHashes is not null)
                {
                    foreach (var (k, v) in delta.KnownDx11TextureHashes)
                    {
                        mergedTex[k] = mergedTex.TryGetValue(k, out var ex) ? MergeHashLists(ex, v) : MergeHashList(v, null);
                    }
                }
            }

            entries[idx] = cur with
            {
                KnownDx11Hashes = mergedIb.Count > 0 ? mergedIb : null,
                KnownDx11VbHashes = mergedVb.Count > 0 ? mergedVb : null,
                KnownDx11TextureHashes = mergedTex is { Count: > 0 } ? mergedTex : null
            };
        }

        var updated = new LearnedDx11Store(1, DateTimeOffset.UtcNow, entries);
        var path = Path.Combine(directory, LearnedDx11FileName);
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(updated, JsonOptions), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    private void ApplyLearnedDx11Store(
        Dictionary<string, CharacterProfileEntry> byId,
        Dictionary<string, CharacterProfile> authoritativeProfiles)
    {
        var store = LoadLearnedDx11Store(_userProfilesDirectory);
        if (store.Entries.Count == 0)
        {
            return;
        }

        foreach (var grp in store.Entries.GroupBy(e => e.CharacterId, StringComparer.OrdinalIgnoreCase))
        {
            if (!byId.TryGetValue(grp.Key, out var entry)) continue;

            Dictionary<string, HashSet<string>>? authOwners = null;
            HashSet<string>? authVbAndTex = null;
            if (authoritativeProfiles.TryGetValue(grp.Key, out var authProf))
            {
                (authOwners, authVbAndTex) = BuildAuthoritativeHashOwnership(authProf);
            }

            bool IsPolluted(string hash, string? partDx12Ib, bool isIb)
            {
                if (isIb && authVbAndTex is not null && authVbAndTex.Contains(hash)) return true;
                if (authOwners is null || string.IsNullOrWhiteSpace(partDx12Ib)) return false;
                return authOwners.TryGetValue(hash, out var owners)
                    && owners.Count > 0
                    && !owners.Contains(partDx12Ib.Trim());
            }

            var modified = false;
            var updatedSkins = new List<CharacterSkinProfile>(entry.Profile.Skins.Count);
            foreach (var skin in entry.Profile.Skins)
            {
                var skinDeltas = grp.Where(d => d.SkinId.Equals(skin.SkinId, StringComparison.OrdinalIgnoreCase)).ToList();
                if (skinDeltas.Count == 0)
                {
                    updatedSkins.Add(skin);
                    continue;
                }

                var sharedIbSet = skin.Parts
                    .Where(p => !string.IsNullOrWhiteSpace(p.Dx12IbHash))
                    .GroupBy(p => p.Dx12IbHash.ToLowerInvariant(), StringComparer.OrdinalIgnoreCase)
                    .Where(g => g.Select(p => p.PartId).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
                    .Select(g => g.Key)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var updatedParts = new List<CharacterPartProfile>(skin.Parts.Count);
                foreach (var part in skin.Parts)
                {
                    var matching = skinDeltas.Where(d =>
                        (!string.IsNullOrWhiteSpace(d.PartId) && d.PartId.Equals(part.PartId, StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrWhiteSpace(d.Dx12IbHash)
                            && !string.IsNullOrWhiteSpace(part.Dx12IbHash)
                            && !sharedIbSet.Contains(part.Dx12IbHash.ToLowerInvariant())
                            && d.Dx12IbHash.Equals(part.Dx12IbHash, StringComparison.OrdinalIgnoreCase))).ToList();

                    if (matching.Count == 0)
                    {
                        updatedParts.Add(part);
                        continue;
                    }

                    var ibs = (part.KnownDx11Hashes ?? []).ToList();
                    var ibSet = new HashSet<string>(ibs, StringComparer.OrdinalIgnoreCase);
                    var vbs = (part.KnownDx11VbHashes ?? []).ToList();
                    var vbSet = new HashSet<string>(vbs, StringComparer.OrdinalIgnoreCase);
                    Dictionary<string, List<string>>? tex = part.KnownDx11TextureHashes is not null
                        ? part.KnownDx11TextureHashes.ToDictionary(kv => kv.Key.ToLowerInvariant(), kv => kv.Value.ToList(), StringComparer.OrdinalIgnoreCase)
                        : null;

                    foreach (var d in matching)
                    {
                        foreach (var h in d.KnownDx11Hashes ?? [])
                        {
                            var clean = h.Trim().ToLowerInvariant();
                            if (!string.IsNullOrEmpty(clean) && !IsPolluted(clean, part.Dx12IbHash, isIb: true) && ibSet.Add(clean))
                            {
                                ibs.Add(clean);
                                modified = true;
                            }
                        }
                        foreach (var h in d.KnownDx11VbHashes ?? [])
                        {
                            var clean = h.Trim().ToLowerInvariant();
                            if (!string.IsNullOrEmpty(clean) && !IsPolluted(clean, part.Dx12IbHash, isIb: false) && vbSet.Add(clean))
                            {
                                vbs.Add(clean);
                                modified = true;
                            }
                        }
                        if (d.KnownDx11TextureHashes is not null)
                        {
                            foreach (var (slot, hashes) in d.KnownDx11TextureHashes)
                            {
                                var normSlot = slot.Trim().ToLowerInvariant();
                                foreach (var h in hashes)
                                {
                                    var clean = h.Trim().ToLowerInvariant();
                                    if (string.IsNullOrEmpty(clean) || IsPolluted(clean, part.Dx12IbHash, isIb: false)) continue;
                                    tex ??= new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                                    if (!tex.TryGetValue(normSlot, out var list))
                                    {
                                        list = [];
                                        tex[normSlot] = list;
                                    }
                                    if (!list.Contains(clean, StringComparer.OrdinalIgnoreCase))
                                    {
                                        list.Add(clean);
                                        modified = true;
                                    }
                                }
                            }
                        }
                    }

                    updatedParts.Add(part with
                    {
                        KnownDx11Hashes = ibs.Count > 0 ? ibs : part.KnownDx11Hashes,
                        KnownDx11VbHashes = vbs.Count > 0 ? vbs : part.KnownDx11VbHashes,
                        KnownDx11TextureHashes = tex is { Count: > 0 } ? tex : part.KnownDx11TextureHashes
                    });
                }

                updatedSkins.Add(skin with { Parts = updatedParts });
            }

            if (modified)
            {
                byId[grp.Key] = entry with { Profile = entry.Profile with { Skins = updatedSkins } };
            }
        }
    }

    /// <summary>
    /// One-time non-destructive migration from legacy `%LocalAppData%\DX12ModManager\profiles\` into
    /// layered `profiles-local\` (only genuine user-captured skins/parts) + `learned-dx11.json` (extra DX11 hashes).
    /// Legacy files are left untouched as backup.
    /// </summary>
    private void MigrateLegacyProfilesIfNeeded()
    {
        if (_legacyMigrationChecked || string.IsNullOrWhiteSpace(_legacyUserProfilesDirectory))
        {
            return;
        }
        _legacyMigrationChecked = true;

        if (!Directory.Exists(_legacyUserProfilesDirectory))
        {
            return;
        }

        var markerPath = Path.Combine(_userProfilesDirectory, LegacyMigrationMarkerFileName);
        if (File.Exists(markerPath))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(_userProfilesDirectory);

            var bundledById = new Dictionary<string, CharacterProfileEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in _bundledDirectories)
            {
                LoadProfilesFromDirectory(dir, bundledById, "bundled", isLocalLayer: false);
            }

            var learnedDeltas = new List<LearnedDx11PartDelta>();
            foreach (var file in Directory.EnumerateFiles(_legacyUserProfilesDirectory, "*.json", SearchOption.TopDirectoryOnly)
                         .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                if (!IsProfileDataJsonFile(file)) continue;
                try
                {
                    var raw = TryParseCharacterProfile(File.ReadAllText(file, Encoding.UTF8));
                    if (raw is null) continue;
                    var legacy = CanonicalizeProfile(raw);

                    if (!bundledById.TryGetValue(legacy.Id, out var bundledEntry))
                    {
                        // Character does not exist in bundled catalog: keep full local capture.
                        var dest = Path.Combine(_userProfilesDirectory, $"{legacy.Id}.json");
                        if (!File.Exists(dest))
                        {
                            File.WriteAllText(dest, JsonSerializer.Serialize(legacy, JsonOptions), new UTF8Encoding(false));
                        }
                        continue;
                    }

                    var bundled = bundledEntry.Profile;
                    var (authOwners, authVbAndTex) = BuildAuthoritativeHashOwnership(bundled);
                    var bundledSkinsById = bundled.Skins.ToDictionary(s => s.SkinId, StringComparer.OrdinalIgnoreCase);
                    var customSkinsToKeep = new List<CharacterSkinProfile>();

                    foreach (var legSkin in legacy.Skins)
                    {
                        if (!bundledSkinsById.TryGetValue(legSkin.SkinId, out var bSkin))
                        {
                            customSkinsToKeep.Add(legSkin);
                            continue;
                        }

                        var sanitized = SanitizeLocalSkinAgainstAuthoritative(legSkin, authOwners, authVbAndTex);
                        var bIbs = new HashSet<string>(
                            bSkin.Parts.Where(p => !string.IsNullOrWhiteSpace(p.Dx12IbHash)).Select(p => p.Dx12IbHash.Trim()),
                            StringComparer.OrdinalIgnoreCase);

                        var hasExtraPart = sanitized.Parts.Any(p => !string.IsNullOrWhiteSpace(p.Dx12IbHash) && !bIbs.Contains(p.Dx12IbHash.Trim()));
                        var hasNewerGameVer = CompareGameVersion(sanitized.GameVersion, bSkin.GameVersion) > 0;
                        if (hasExtraPart || hasNewerGameVer)
                        {
                            customSkinsToKeep.Add(sanitized);
                        }

                        // Extract any extra non-polluted DX11 hashes into learned-dx11.json.
                        foreach (var lPart in sanitized.Parts)
                        {
                            var bPart = bSkin.Parts.FirstOrDefault(p =>
                                p.PartId.Equals(lPart.PartId, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(p.Dx12IbHash, lPart.Dx12IbHash, StringComparison.OrdinalIgnoreCase))
                                ?? bSkin.Parts.FirstOrDefault(p =>
                                    !string.IsNullOrWhiteSpace(lPart.Dx12IbHash)
                                    && string.Equals(p.Dx12IbHash, lPart.Dx12IbHash, StringComparison.OrdinalIgnoreCase));
                            if (bPart is null) continue;

                            var bIbSet = new HashSet<string>(bPart.KnownDx11Hashes ?? [], StringComparer.OrdinalIgnoreCase);
                            var extraIb = (lPart.KnownDx11Hashes ?? []).Where(h => !bIbSet.Contains(h)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                            var bVbSet = new HashSet<string>(bPart.KnownDx11VbHashes ?? [], StringComparer.OrdinalIgnoreCase);
                            var extraVb = (lPart.KnownDx11VbHashes ?? []).Where(h => !bVbSet.Contains(h)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                            Dictionary<string, List<string>>? extraTex = null;
                            if (lPart.KnownDx11TextureHashes is not null)
                            {
                                foreach (var (slot, list) in lPart.KnownDx11TextureHashes)
                                {
                                    var bTexSet = bPart.KnownDx11TextureHashes is not null && bPart.KnownDx11TextureHashes.TryGetValue(slot, out var bl)
                                        ? new HashSet<string>(bl, StringComparer.OrdinalIgnoreCase)
                                        : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                    var diff = list.Where(h => !bTexSet.Contains(h)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                                    if (diff.Count > 0)
                                    {
                                        extraTex ??= new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                                        extraTex[slot.ToLowerInvariant()] = diff;
                                    }
                                }
                            }

                            if (extraIb.Count > 0 || extraVb.Count > 0 || extraTex is { Count: > 0 })
                            {
                                learnedDeltas.Add(new LearnedDx11PartDelta(
                                    legacy.Id,
                                    bSkin.SkinId,
                                    bPart.PartId,
                                    bPart.Dx12IbHash,
                                    extraIb.Count > 0 ? extraIb : null,
                                    extraVb.Count > 0 ? extraVb : null,
                                    extraTex));
                            }
                        }
                    }

                    if (customSkinsToKeep.Count > 0)
                    {
                        var dest = Path.Combine(_userProfilesDirectory, $"{legacy.Id}.json");
                        if (!File.Exists(dest))
                        {
                            var minimalLocal = legacy with { Skins = customSkinsToKeep };
                            File.WriteAllText(dest, JsonSerializer.Serialize(minimalLocal, JsonOptions), new UTF8Encoding(false));
                        }
                    }
                }
                catch
                {
                    // Skip unreadable legacy file.
                }
            }

            if (learnedDeltas.Count > 0)
            {
                AppendLearnedDx11Deltas(_userProfilesDirectory, learnedDeltas);
            }

            File.WriteAllText(markerPath, $"migrated:{DateTimeOffset.UtcNow:O}", new UTF8Encoding(false));
        }
        catch
        {
            // Never block profile loading on best-effort migration.
        }
    }

    /// <summary>
    /// Safely promotes genuine local captures and learned DX11 hashes from `_userProfilesDirectory` into
    /// the Git repository's `profiles/` directory, reporting SAFE_ADD vs CONFLICT items before writing.
    /// </summary>
    public ProfilePromoteResult PromoteLocalToRepo(
        string repoProfilesDirectory,
        bool dryRun = true,
        string conflictPolicy = "skip")
    {
        var repoDir = Path.GetFullPath(repoProfilesDirectory);
        if (!Directory.Exists(repoDir))
        {
            return new ProfilePromoteResult(false, dryRun, conflictPolicy, repoDir, $"找不到仓库指纹目录：{repoDir}", 0, 0, 0, []);
        }

        var policy = (conflictPolicy ?? "skip").Trim().ToLowerInvariant();
        if (policy is not ("skip" or "local" or "remote"))
        {
            return new ProfilePromoteResult(false, dryRun, policy, repoDir, $"不支持的冲突策略：{conflictPolicy}（仅支持 skip / local / remote）。", 0, 0, 0, []);
        }

        var repoById = new Dictionary<string, CharacterProfileEntry>(StringComparer.OrdinalIgnoreCase);
        LoadProfilesFromDirectory(repoDir, repoById, "bundled", isLocalLayer: false);

        var localById = new Dictionary<string, CharacterProfileEntry>(StringComparer.OrdinalIgnoreCase);
        LoadProfilesFromDirectory(_userProfilesDirectory, localById, "user", isLocalLayer: false);

        var learnedStore = LoadLearnedDx11Store(_userProfilesDirectory);
        var items = new List<ProfilePromoteItem>();
        var pendingWrites = new Dictionary<string, (CharacterProfile Profile, bool NeedsBackup)>(StringComparer.OrdinalIgnoreCase);

        // 1) Process local captured character files.
        foreach (var (charId, localEntry) in localById.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            var localProf = localEntry.Profile;
            if (!repoById.TryGetValue(charId, out var repoEntry))
            {
                items.Add(new ProfilePromoteItem(charId, "*", "SAFE_ADD_CHAR", $"新增角色：{localProf.DisplayName}（{localProf.Skins.Count} 套皮肤）", !dryRun));
                pendingWrites[charId] = (localProf with { Skins = localProf.Skins.Select(EnsureSkinDx12History).ToList() }, false);
                continue;
            }

            var repoProf = repoEntry.Profile;
            var (authOwners, authVbAndTex) = BuildAuthoritativeHashOwnership(repoProf);
            var repoSkins = repoProf.Skins.ToList();
            var charChanged = false;
            var charHasConflictOverwrite = false;

            foreach (var localSkin in localProf.Skins)
            {
                var rIdx = repoSkins.FindIndex(s => s.SkinId.Equals(localSkin.SkinId, StringComparison.OrdinalIgnoreCase));
                if (rIdx < 0)
                {
                    items.Add(new ProfilePromoteItem(charId, localSkin.SkinId, "SAFE_ADD_SKIN", $"新增皮肤：{localSkin.DisplayName}（{localSkin.Parts.Count} 部位）", !dryRun));
                    repoSkins.Add(EnsureSkinDx12History(localSkin));
                    charChanged = true;
                    continue;
                }

                var repoSkin = repoSkins[rIdx];
                var sanitizedLocal = SanitizeLocalSkinAgainstAuthoritative(localSkin, authOwners, authVbAndTex);
                var conflictReasons = DetectSkinStructuralConflicts(repoSkin, sanitizedLocal);

                if (conflictReasons.Count > 0)
                {
                    var applyConflict = !dryRun && policy == "local";
                    var summary = $"结构冲突（{string.Join("; ", conflictReasons)}）" + (policy == "local" ? " -> 按 --prefer local 覆盖" : policy == "remote" ? " -> 按 --prefer remote 保留仓库" : " -> 默认跳过");
                    items.Add(new ProfilePromoteItem(charId, localSkin.SkinId, "CONFLICT", summary, applyConflict));

                    if (policy == "local")
                    {
                        repoSkins[rIdx] = MergeSkinPreservingHistory(repoSkin, sanitizedLocal);
                        charChanged = true;
                        charHasConflictOverwrite = true;
                    }
                    else if (policy == "remote")
                    {
                        var mergedSafe = MergeSkinPreservingHistory(sanitizedLocal, repoSkin);
                        if (!JsonSerializer.Serialize(mergedSafe, JsonOptions).Equals(JsonSerializer.Serialize(repoSkin, JsonOptions), StringComparison.Ordinal))
                        {
                            repoSkins[rIdx] = mergedSafe;
                            charChanged = true;
                        }
                    }
                }
                else
                {
                    var merged = MergeSkinPreservingHistory(sanitizedLocal, repoSkin);
                    if (!JsonSerializer.Serialize(merged, JsonOptions).Equals(JsonSerializer.Serialize(repoSkin, JsonOptions), StringComparison.Ordinal))
                    {
                        var extraParts = merged.Parts.Count - repoSkin.Parts.Count;
                        var kind = extraParts > 0 ? "SAFE_ADD_PART" : "SAFE_ADD_HASHES";
                        var desc = extraParts > 0 ? $"新增 {extraParts} 个部位/哈希" : "追加新 DX11/DX12 哈希";
                        items.Add(new ProfilePromoteItem(charId, localSkin.SkinId, kind, desc, !dryRun));
                        repoSkins[rIdx] = merged;
                        charChanged = true;
                    }
                }
            }

            if (charChanged)
            {
                pendingWrites[charId] = (CanonicalizeProfile(repoProf with { Skins = repoSkins }), charHasConflictOverwrite);
            }
        }

        // 2) Process append-only learned DX11 deltas.
        foreach (var grp in learnedStore.Entries.GroupBy(e => e.CharacterId, StringComparer.OrdinalIgnoreCase))
        {
            CharacterProfile? baseProf = pendingWrites.TryGetValue(grp.Key, out var pw)
                ? pw.Profile
                : (repoById.TryGetValue(grp.Key, out var re) ? re.Profile : null);
            if (baseProf is null) continue;

            var tempMap = new Dictionary<string, CharacterProfileEntry>(StringComparer.OrdinalIgnoreCase)
            {
                [grp.Key] = new CharacterProfileEntry(baseProf, "bundled", null)
            };
            var authMap = new Dictionary<string, CharacterProfile>(StringComparer.OrdinalIgnoreCase)
            {
                [grp.Key] = baseProf
            };

            var beforeJson = JsonSerializer.Serialize(baseProf, JsonOptions);
            ApplyLearnedDx11Store(tempMap, authMap);
            var afterProf = tempMap[grp.Key].Profile;
            var afterJson = JsonSerializer.Serialize(afterProf, JsonOptions);

            if (!string.Equals(beforeJson, afterJson, StringComparison.Ordinal))
            {
                items.Add(new ProfilePromoteItem(grp.Key, "*", "SAFE_ADD_HASHES", $"合入自动学习 DX11 哈希增量（{grp.Count()} 条记录）", !dryRun));
                var needsBak = pendingWrites.TryGetValue(grp.Key, out var prev) && prev.NeedsBackup;
                pendingWrites[grp.Key] = (afterProf, needsBak);
            }
        }

        var appliedFiles = 0;
        if (!dryRun && pendingWrites.Count > 0)
        {
            foreach (var (charId, (profile, needsBackup)) in pendingWrites)
            {
                var dest = Path.Combine(repoDir, $"{charId}.json");
                if (needsBackup && File.Exists(dest))
                {
                    var bak = $"{dest}.{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.bak";
                    File.Copy(dest, bak, overwrite: true);
                }

                var tmp = $"{dest}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(profile, JsonOptions), new UTF8Encoding(false));
                File.Move(tmp, dest, overwrite: true);
                appliedFiles++;
            }

            RebuildProfileIndex(repoDir);
        }

        var safeCount = items.Count(i => i.Kind != "CONFLICT");
        var conflictCount = items.Count(i => i.Kind == "CONFLICT");
        var msg = dryRun
            ? $"[预演] 发现 {safeCount} 项安全新增、{conflictCount} 项冲突（共涉及 {pendingWrites.Count} 份仓库文件，未修改磁盘）。"
            : $"已安全回流 {appliedFiles} 份角色指纹至 {repoDir}（安全新增 {safeCount} 项，冲突 {conflictCount} 项，策略={policy}）。";
        return new ProfilePromoteResult(true, dryRun, policy, repoDir, msg, safeCount, conflictCount, appliedFiles, items);
    }

    private static List<string> DetectSkinStructuralConflicts(CharacterSkinProfile repoSkin, CharacterSkinProfile localSkin)
    {
        var reasons = new List<string>();
        if (!string.Equals(repoSkin.GameVersion?.Trim(), localSkin.GameVersion?.Trim(), StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(localSkin.GameVersion))
        {
            reasons.Add($"gameVersion: 仓库={repoSkin.GameVersion} vs 本地={localSkin.GameVersion}");
        }

        foreach (var lPart in localSkin.Parts)
        {
            var rPart = repoSkin.Parts.FirstOrDefault(p => p.PartId.Equals(lPart.PartId, StringComparison.OrdinalIgnoreCase));
            if (rPart is null) continue;

            if (!string.IsNullOrWhiteSpace(rPart.Dx12IbHash)
                && !string.IsNullOrWhiteSpace(lPart.Dx12IbHash)
                && !rPart.Dx12IbHash.Equals(lPart.Dx12IbHash, StringComparison.OrdinalIgnoreCase))
            {
                // Only a conflict if the local IB isn't just a different extra part that collided on auto-numbered PartN.
                if (!GenericAutoPartIdRegex.IsMatch(lPart.PartId))
                {
                    reasons.Add($"{lPart.PartId}.dx12IbHash: 仓库={rPart.Dx12IbHash} vs 本地={lPart.Dx12IbHash}");
                }
                continue;
            }

            if (rPart.PreSkin is not null && lPart.PreSkin is not null
                && !string.Equals(rPart.PreSkin.T0PositionHash, lPart.PreSkin.T0PositionHash, StringComparison.OrdinalIgnoreCase))
            {
                reasons.Add($"{lPart.PartId}.preSkin.t0: 仓库={rPart.PreSkin.T0PositionHash} vs 本地={lPart.PreSkin.T0PositionHash}");
            }
        }

        return reasons;
    }

    public static int RebuildProfileIndex(string repoProfilesDirectory)
    {
        var dir = Path.GetFullPath(repoProfilesDirectory);
        var entries = new List<ProfileRemoteIndexEntry>();
        foreach (var file in Directory.EnumerateFiles(dir, "*.json", SearchOption.TopDirectoryOnly)
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            if (!IsProfileDataJsonFile(file)) continue;
            try
            {
                var parsed = TryParseCharacterProfile(File.ReadAllText(file, Encoding.UTF8));
                if (parsed is null) continue;
                var canon = CanonicalizeProfile(parsed);
                var gv = canon.Skins.FirstOrDefault()?.GameVersion;
                entries.Add(new ProfileRemoteIndexEntry(canon.Id, Path.GetFileName(file), canon.DisplayName, gv));
            }
            catch
            {
                // Skip invalid files.
            }
        }

        var index = new ProfileRemoteIndex(1, DateTimeOffset.UtcNow.ToString("O"), entries);
        var indexPath = Path.Combine(dir, "index.json");
        var tmp = $"{indexPath}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(index, JsonOptions), new UTF8Encoding(false));
        File.Move(tmp, indexPath, overwrite: true);
        return entries.Count;
    }

    private static List<string> MergeHashList(IReadOnlyList<string>? list, string? single)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (list is not null)
        {
            foreach (var item in list)
            {
                var trimmed = item?.Trim().ToLowerInvariant();
                if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed)) result.Add(trimmed);
            }
        }
        var s = single?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(s) && seen.Add(s)) result.Add(s);
        return result;
    }

    private static List<string> MergeHashLists(IReadOnlyList<string>? a, IReadOnlyList<string>? b, string? extra1 = null, string? extra2 = null)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var src in new[] { a, b })
        {
            if (src is null) continue;
            foreach (var item in src)
            {
                var trimmed = item?.Trim().ToLowerInvariant();
                if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed)) result.Add(trimmed);
            }
        }
        foreach (var ex in new[] { extra1, extra2 })
        {
            var s = ex?.Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(s) && seen.Add(s)) result.Add(s);
        }
        return result;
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

        var sanitizedSkins = profile.Skins is { Count: > 0 }
            ? profile.Skins.Select(SanitizeSharedPostProcessQuadParts).ToList()
            : profile.Skins;

        return profile with
        {
            Id = canonicalId,
            DisplayName = zh,
            DisplayNameEn = en,
            Aliases = aliasSet,
            Skins = sanitizedSkins
        };
    }

    private static CharacterSkinProfile SanitizeSharedPostProcessQuadParts(CharacterSkinProfile skin)
    {
        if (skin.Parts is null || skin.Parts.Count == 0)
        {
            return skin;
        }

        var changed = false;
        var kept = new List<CharacterPartProfile>(skin.Parts.Count);
        foreach (var part in skin.Parts)
        {
            if (IsSharedPostProcessQuadPart(part))
            {
                changed = true;
                continue;
            }

            var nextPart = part;
            if (part.KnownDx12IbHashes is { Count: > 0 }
                && part.KnownDx12IbHashes.Any(IsSharedPostProcessQuadIbHash))
            {
                nextPart = nextPart with
                {
                    KnownDx12IbHashes = part.KnownDx12IbHashes
                        .Where(h => !IsSharedPostProcessQuadIbHash(h))
                        .ToList()
                };
                changed = true;
            }

            if (part.KnownDx11Hashes is { Count: > 0 }
                && part.KnownDx11Hashes.Any(h => !string.IsNullOrWhiteSpace(h) && KnownSharedPostProcessQuadDx11IbHashes.Contains(h.Trim())))
            {
                nextPart = nextPart with
                {
                    KnownDx11Hashes = part.KnownDx11Hashes
                        .Where(h => string.IsNullOrWhiteSpace(h) || !KnownSharedPostProcessQuadDx11IbHashes.Contains(h.Trim()))
                        .ToList()
                };
                changed = true;
            }

            kept.Add(nextPart);
        }

        return changed ? skin with { Parts = kept } : skin;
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
