using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Services;

namespace ProjectBunny.Core.GameBanana;

public sealed class GameBananaApiClient : IDisposable
{
    private const string UserAgent = "ProjectBunnyModManager/1.0 (+https://gamebanana.com/games/19567)";

    private static readonly Regex BlockBreakRegex = new(@"(?i)<(?:br\s*/?|/p|/div|/li|/h[1-6]|/tr)>", RegexOptions.Compiled);
    private static readonly Regex ListItemRegex = new(@"(?i)<li[^>]*>", RegexOptions.Compiled);
    private static readonly Regex TagStripRegex = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex MultiNewlineRegex = new(@"\n{3,}", RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly ConcurrentDictionary<string, (DateTimeOffset CachedAt, IReadOnlyList<GbCategory> Data)> _categoryCache = new();

    public GameBananaApiClient(string? proxyUrl = null, HttpMessageHandler? customHandler = null, string? proxyMode = null)
    {
        if (customHandler is not null)
        {
            _http = new HttpClient(customHandler, disposeHandler: false);
            _ownsHttp = true;
        }
        else
        {
            var handler = NetworkProxyHelper.CreateHttpHandler(
                proxyMode: proxyMode,
                customProxyUrl: proxyUrl,
                allowAutoRedirect: true,
                maxAutomaticRedirections: 10);
            _http = new HttpClient(handler, disposeHandler: true);
            _ownsHttp = true;
        }

        _http.Timeout = TimeSpan.FromMinutes(10);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public static string BuildModListUrl(GbQueryOptions options)
    {
        var page = Math.Max(1, options.Page);
        var perPage = Math.Clamp(options.PerPage, 1, 50);

        if (!string.IsNullOrWhiteSpace(options.SearchQuery))
        {
            var q = Uri.EscapeDataString(options.SearchQuery.Trim());
            var order = Uri.EscapeDataString(string.IsNullOrWhiteSpace(options.SearchOrder) ? "best_match" : options.SearchOrder);
            return $"{GameBananaConstants.ApiBaseUrl}/Util/Search/Results?_sModelName=Mod&_idGameRow={options.GameId}&_sSearchString={q}&_nPage={page}&_nPerpage={perPage}&_sOrder={order}";
        }

        var sort = Uri.EscapeDataString(string.IsNullOrWhiteSpace(options.Sort) ? "Generic_Newest" : options.Sort);
        var filter = options.CategoryId is > 0
            ? $"_aFilters[Generic_Category]={options.CategoryId.Value}"
            : $"_aFilters[Generic_Game]={options.GameId}";
        return $"{GameBananaConstants.ApiBaseUrl}/Mod/Index?_nPerpage={perPage}&_nPage={page}&{filter}&_sSort={sort}";
    }

    public async Task<IReadOnlyList<GbCategory>> GetRootCategoriesAsync(int gameId = GameBananaConstants.ZzzGameId, CancellationToken ct = default)
    {
        var cacheKey = $"root:{gameId}";
        if (_categoryCache.TryGetValue(cacheKey, out var cached) && DateTimeOffset.UtcNow - cached.CachedAt < TimeSpan.FromMinutes(30))
        {
            return cached.Data;
        }

        var url = $"{GameBananaConstants.ApiBaseUrl}/Mod/Categories?_idGameRow={gameId}&_sSort=a_to_z&_bShowEmpty=false";
        var json = await GetJsonStringAsync(url, ct);
        var list = ParseCategories(json);
        _categoryCache[cacheKey] = (DateTimeOffset.UtcNow, list);
        return list;
    }

    public async Task<IReadOnlyList<GbCategory>> GetSubCategoriesAsync(int rootCategoryId, CancellationToken ct = default)
    {
        var cacheKey = $"sub:{rootCategoryId}";
        if (_categoryCache.TryGetValue(cacheKey, out var cached) && DateTimeOffset.UtcNow - cached.CachedAt < TimeSpan.FromMinutes(30))
        {
            return cached.Data;
        }

        var url = $"{GameBananaConstants.ApiBaseUrl}/Mod/Categories?_idCategoryRow={rootCategoryId}&_sSort=a_to_z&_bShowEmpty=false";
        var json = await GetJsonStringAsync(url, ct);
        var list = ParseCategories(json);
        _categoryCache[cacheKey] = (DateTimeOffset.UtcNow, list);
        return list;
    }

    public async Task<GbPagedResult<GbModSummary>> GetModsAsync(GbQueryOptions options, CancellationToken ct = default)
    {
        var url = BuildModListUrl(options);
        var json = await GetJsonStringAsync(url, ct);
        return ParseModList(json, Math.Max(1, options.Page), Math.Clamp(options.PerPage, 1, 50));
    }

    public async Task<GbModDetail> GetModDetailAsync(long modId, CancellationToken ct = default)
    {
        var url = $"{GameBananaConstants.ApiBaseUrl}/Mod/{modId}/ProfilePage";
        var json = await GetJsonStringAsync(url, ct);
        return ParseModDetail(json);
    }

    public async Task<DownloadedPendingMod> DownloadModFileAsync(
        GbModDetail mod,
        GbModFile file,
        string pendingModsRoot,
        IProgress<DownloadProgressInfo>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(file.DownloadUrl))
        {
            throw new InvalidOperationException("该文件没有可用的下载链接。");
        }

        var categoryFolder = SanitizePathSegment(mod.DisplayCategory, "General");
        var modFolderName = $"{mod.Id}-{SanitizePathSegment(mod.Name, $"mod-{mod.Id}", 64)}";
        var targetDir = Path.Combine(Path.GetFullPath(pendingModsRoot), categoryFolder, modFolderName);
        Directory.CreateDirectory(targetDir);

        var safeFileName = SanitizeFileName(file.FileName, $"mod-{mod.Id}-{file.Id}.zip");
        var finalArchivePath = Path.Combine(targetDir, safeFileName);
        var partPath = finalArchivePath + ".part";

        progress?.Report(new DownloadProgressInfo(0, file.FileSize > 0 ? file.FileSize : null, 0, "正在连接下载服务器…"));

        using var response = await _http.GetAsync(file.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        var totalBytes = response.Content.Headers.ContentLength ?? (file.FileSize > 0 ? file.FileSize : null);
        long received = 0;
        var sw = Stopwatch.StartNew();
        var lastReportMs = 0L;

        using (var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5))
        {
            await using (var remoteStream = await response.Content.ReadAsStreamAsync(ct))
            await using (var localStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await remoteStream.ReadAsync(buffer, ct)) > 0)
                {
                    await localStream.WriteAsync(buffer.AsMemory(0, read), ct);
                    md5.AppendData(buffer, 0, read);
                    received += read;

                    var elapsedMs = sw.ElapsedMilliseconds;
                    if (elapsedMs - lastReportMs >= 120 || (totalBytes is > 0 && received >= totalBytes))
                    {
                        lastReportMs = elapsedMs;
                        var speed = elapsedMs > 0 ? received / (elapsedMs / 1000.0) : 0;
                        progress?.Report(new DownloadProgressInfo(received, totalBytes, speed, "正在下载…"));
                    }
                }
            }

            var actualMd5 = Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant();
            var md5Verified = false;
            if (!string.IsNullOrWhiteSpace(file.Md5Checksum))
            {
                if (!actualMd5.Equals(file.Md5Checksum.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    if (File.Exists(partPath)) File.Delete(partPath);
                    throw new IOException($"文件 MD5 校验失败（期望 {file.Md5Checksum}，实际 {actualMd5}）。");
                }
                md5Verified = true;
            }

            File.Move(partPath, finalArchivePath, overwrite: true);

            // Best-effort download cover thumbnail for offline display in PendingMods queue.
            string? previewPath = null;
            var coverUrl = mod.Images.FirstOrDefault()?.ThumbnailUrl;
            if (!string.IsNullOrWhiteSpace(coverUrl))
            {
                progress?.Report(new DownloadProgressInfo(received, totalBytes ?? received, 0, "正在缓存封面预览图…"));
                try
                {
                    var ext = Path.GetExtension(new Uri(coverUrl).AbsolutePath);
                    if (string.IsNullOrWhiteSpace(ext) || ext.Length > 5) ext = ".jpg";
                    previewPath = Path.Combine(targetDir, "preview" + ext.ToLowerInvariant());
                    var imgBytes = await _http.GetByteArrayAsync(coverUrl, ct);
                    await File.WriteAllBytesAsync(previewPath, imgBytes, ct);
                }
                catch
                {
                    previewPath = null;
                }
            }

            var meta = new PendingModMetadata
            {
                SchemaVersion = 1,
                Source = "gamebanana",
                GameId = GameBananaConstants.ZzzGameId,
                ModId = mod.Id,
                Name = mod.Name,
                Character = mod.DisplayCategory,
                RootCategory = mod.RootCategoryName,
                Submitter = mod.SubmitterName,
                Version = mod.Version,
                ProfileUrl = mod.ProfileUrl,
                FileId = file.Id,
                FileName = safeFileName,
                FileSize = received,
                Md5 = actualMd5,
                DownloadedAtUtc = DateTimeOffset.UtcNow,
                Status = PendingModStatus.Pending,
                PreviewImage = previewPath is not null ? Path.GetFileName(previewPath) : null
            };

            var metaPath = Path.Combine(targetDir, StagingQueueService.MetaFileName);
            await StagingQueueService.WriteMetadataAsync(metaPath, meta, ct);

            progress?.Report(new DownloadProgressInfo(received, totalBytes ?? received, 0, "下载完成"));
            return new DownloadedPendingMod(targetDir, finalArchivePath, metaPath, previewPath, md5Verified, received);
        }
    }

    public async Task<byte[]> DownloadImageBytesAsync(string url, CancellationToken ct = default)
    {
        return await _http.GetByteArrayAsync(url, ct);
    }

    public static IReadOnlyList<GbCategory> ParseCategories(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<GbCategory>();
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var id = GetInt(el, "_idRow");
            var name = GetString(el, "_sName");
            if (id <= 0 || string.IsNullOrWhiteSpace(name)) continue;

            result.Add(new GbCategory(
                id,
                name,
                GetInt(el, "_nItemCount"),
                GetInt(el, "_nCategoryCount"),
                GetStringOrNull(el, "_sIconUrl"),
                GetStringOrNull(el, "_sUrl")));
        }

        return result;
    }

    public static GbPagedResult<GbModSummary> ParseModList(string json, int page, int perPage)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var totalCount = 0;
        var isComplete = true;
        var actualPerPage = perPage;
        if (root.TryGetProperty("_aMetadata", out var meta) && meta.ValueKind == JsonValueKind.Object)
        {
            totalCount = GetInt(meta, "_nRecordCount");
            isComplete = GetBool(meta, "_bIsComplete");
            var metaPer = GetInt(meta, "_nPerpage");
            if (metaPer > 0) actualPerPage = metaPer;
        }

        var records = new List<GbModSummary>();
        if (root.TryGetProperty("_aRecords", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var rec in arr.EnumerateArray())
            {
                if (rec.ValueKind != JsonValueKind.Object) continue;
                var id = GetLong(rec, "_idRow");
                if (id <= 0) continue;

                var submitterName = string.Empty;
                string? submitterAvatar = null;
                if (rec.TryGetProperty("_aSubmitter", out var sub) && sub.ValueKind == JsonValueKind.Object)
                {
                    submitterName = GetString(sub, "_sName");
                    submitterAvatar = GetStringOrNull(sub, "_sAvatarUrl");
                }

                var rootCat = string.Empty;
                string? catIcon = null;
                if (rec.TryGetProperty("_aRootCategory", out var rc) && rc.ValueKind == JsonValueKind.Object)
                {
                    rootCat = GetString(rc, "_sName");
                    catIcon = GetStringOrNull(rc, "_sIconUrl");
                }

                string? subCat = null;
                if (rec.TryGetProperty("_aSubCategory", out var sc) && sc.ValueKind == JsonValueKind.Object)
                {
                    subCat = GetStringOrNull(sc, "_sName");
                    catIcon = GetStringOrNull(sc, "_sIconUrl") ?? catIcon;
                }

                var images = ParsePreviewImages(rec);
                records.Add(new GbModSummary(
                    id,
                    GetString(rec, "_sName"),
                    GetString(rec, "_sProfileUrl"),
                    submitterName,
                    submitterAvatar,
                    rootCat,
                    subCat,
                    catIcon,
                    GetString(rec, "_sVersion"),
                    GetLong(rec, "_tsDateAdded"),
                    GetLong(rec, "_tsDateUpdated", GetLong(rec, "_tsDateModified")),
                    GetInt(rec, "_nLikeCount"),
                    GetInt(rec, "_nViewCount"),
                    GetInt(rec, "_nPostCount"),
                    GetBool(rec, "_bHasFiles", true),
                    GetBool(rec, "_bIsObsolete"),
                    GetBool(rec, "_bHasContentRatings"),
                    GetString(rec, "_sInitialVisibility", "show"),
                    images));
            }
        }

        return new GbPagedResult<GbModSummary>(records, totalCount, page, actualPerPage, isComplete);
    }

    public static GbModDetail ParseModDetail(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var submitterName = string.Empty;
        string? submitterAvatar = null;
        if (root.TryGetProperty("_aSubmitter", out var sub) && sub.ValueKind == JsonValueKind.Object)
        {
            submitterName = GetString(sub, "_sName");
            submitterAvatar = GetStringOrNull(sub, "_sAvatarUrl");
        }

        var rootCat = string.Empty;
        string? subCat = null;
        if (root.TryGetProperty("_aSuperCategory", out var superCat) && superCat.ValueKind == JsonValueKind.Object)
        {
            rootCat = GetString(superCat, "_sName");
        }
        if (root.TryGetProperty("_aCategory", out var cat) && cat.ValueKind == JsonValueKind.Object)
        {
            if (string.IsNullOrEmpty(rootCat))
            {
                rootCat = GetString(cat, "_sName");
            }
            else
            {
                subCat = GetStringOrNull(cat, "_sName");
            }
        }

        var files = new List<GbModFile>();
        if (root.TryGetProperty("_aFiles", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in filesEl.EnumerateArray())
            {
                if (f.ValueKind != JsonValueKind.Object) continue;
                var fid = GetLong(f, "_idRow");
                var dlUrl = GetString(f, "_sDownloadUrl");
                if (fid <= 0 || string.IsNullOrWhiteSpace(dlUrl)) continue;

                files.Add(new GbModFile(
                    fid,
                    GetString(f, "_sFile", $"file-{fid}.zip"),
                    GetLong(f, "_nFilesize"),
                    dlUrl,
                    GetStringOrNull(f, "_sMd5Checksum"),
                    GetStringOrNull(f, "_sDescription"),
                    GetLong(f, "_tsDateAdded"),
                    GetInt(f, "_nDownloadCount"),
                    GetStringOrNull(f, "_sAnalysisResult"),
                    GetStringOrNull(f, "_sAvResult"),
                    GetBool(f, "_bIsArchived")));
            }

            // GameBanana returns _aFiles oldest-first. Surface non-archived, newest uploads first so
            // multi-stage releases (e.g. initial base upload -> Full Version) default to the latest file.
            files = files
                .OrderBy(f => f.IsArchived ? 1 : 0)
                .ThenByDescending(f => f.DateAddedUnix)
                .ThenByDescending(f => f.Id)
                .ToList();
        }

        var rawHtml = GetString(root, "_sText");
        var plainBody = HtmlToPlainText(rawHtml);
        var hasContentRatings = GetBool(root, "_bHasContentRatings")
            || (root.TryGetProperty("_aContentRatings", out var cr) && cr.ValueKind == JsonValueKind.Object && cr.EnumerateObject().Any());

        return new GbModDetail(
            GetLong(root, "_idRow"),
            GetString(root, "_sName"),
            GetString(root, "_sProfileUrl"),
            GetString(root, "_sDescription"),
            plainBody,
            submitterName,
            submitterAvatar,
            rootCat,
            subCat,
            GetString(root, "_sVersion"),
            GetLong(root, "_tsDateAdded"),
            GetLong(root, "_tsDateModified"),
            GetInt(root, "_nLikeCount"),
            GetInt(root, "_nViewCount"),
            GetInt(root, "_nDownloadCount"),
            GetBool(root, "_bIsObsolete"),
            hasContentRatings,
            GetString(root, "_sInitialVisibility", "show"),
            ParsePreviewImages(root),
            files);
    }

    public static string HtmlToPlainText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        var text = html.Replace("\r\n", "\n").Replace("\r", "\n");
        text = ListItemRegex.Replace(text, "\n• ");
        text = BlockBreakRegex.Replace(text, "\n");
        text = TagStripRegex.Replace(text, string.Empty);
        text = WebUtility.HtmlDecode(text);
        var lines = text.Split('\n').Select(l => l.Trim());
        var joined = string.Join('\n', lines);
        return MultiNewlineRegex.Replace(joined, "\n\n").Trim();
    }

    private async Task<string> GetJsonStringAsync(string url, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private static IReadOnlyList<GbPreviewImage> ParsePreviewImages(JsonElement parent)
    {
        var images = new List<GbPreviewImage>();
        if (!parent.TryGetProperty("_aPreviewMedia", out var media) || media.ValueKind != JsonValueKind.Object)
        {
            return images;
        }
        if (!media.TryGetProperty("_aImages", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return images;
        }

        foreach (var img in arr.EnumerateArray())
        {
            if (img.ValueKind != JsonValueKind.Object) continue;
            var baseUrl = GetString(img, "_sBaseUrl");
            var file = GetString(img, "_sFile");
            if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(file)) continue;

            images.Add(new GbPreviewImage(
                baseUrl,
                file,
                GetStringOrNull(img, "_sFile220"),
                GetStringOrNull(img, "_sFile530"),
                GetStringOrNull(img, "_sFile800"),
                GetStringOrNull(img, "_sCaption")));
        }

        return images;
    }

    public static string SanitizePathSegment(string? input, string fallback, int maxLength = 48)
    {
        if (string.IsNullOrWhiteSpace(input)) return fallback;
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input.Trim())
        {
            sb.Append(invalid.Contains(ch) || ch < 32 ? '_' : ch);
        }

        var cleaned = Regex.Replace(sb.ToString(), @"\s+", " ").Trim(' ', '.');
        if (cleaned.Length > maxLength)
        {
            cleaned = cleaned[..maxLength].Trim(' ', '.');
        }
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    private static string SanitizeFileName(string? fileName, string fallback)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return fallback;
        var nameOnly = Path.GetFileName(fileName.Replace('\\', '/'));
        return SanitizePathSegment(nameOnly, fallback, 120);
    }

    private static string GetString(JsonElement el, string prop, string fallback = "")
    {
        if (!el.TryGetProperty(prop, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? fallback,
            JsonValueKind.Number => v.GetRawText(),
            _ => fallback
        };
    }

    private static string? GetStringOrNull(JsonElement el, string prop)
    {
        var s = GetString(el, prop, string.Empty);
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static int GetInt(JsonElement el, string prop, int fallback = 0)
    {
        if (!el.TryGetProperty(prop, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)) return i;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var parsed)) return parsed;
        return fallback;
    }

    private static long GetLong(JsonElement el, string prop, long fallback = 0)
    {
        if (!el.TryGetProperty(prop, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l)) return l;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var parsed)) return parsed;
        return fallback;
    }

    private static bool GetBool(JsonElement el, string prop, bool fallback = false)
    {
        if (!el.TryGetProperty(prop, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => v.TryGetInt32(out var n) && n != 0,
            JsonValueKind.String => bool.TryParse(v.GetString(), out var b) ? b : fallback,
            _ => fallback
        };
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
