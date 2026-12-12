using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ProjectBunny.Core.Services;

public sealed record AppUpdateCheckResult(
    bool Success,
    bool HasUpdate,
    string CurrentVersion,
    string? LatestVersion,
    string? ReleaseTitle,
    string? ReleaseUrl,
    string? DownloadUrl,
    DateTimeOffset? PublishedAt,
    string? ReleaseNotesPreview,
    string? ErrorMessage);

public sealed class AppUpdateService
{
    public const string DefaultReleaseApiUrl =
        "https://api.github.com/repos/lsCoding666/ProjectBunny-ModManager/releases/latest";

    public const string DefaultReleasesPageUrl =
        "https://github.com/lsCoding666/ProjectBunny-ModManager/releases/latest";

    private readonly Func<string?, string?, HttpMessageHandler>? _handlerFactory;

    public AppUpdateService(Func<string?, string?, HttpMessageHandler>? handlerFactory = null)
    {
        _handlerFactory = handlerFactory;
    }

    public static string GetCurrentVersion(Assembly? assembly = null)
    {
        var asm = assembly ?? Assembly.GetEntryAssembly() ?? typeof(AppUpdateService).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plusIdx = info.IndexOf('+');
            var clean = (plusIdx > 0 ? info[..plusIdx] : info).Trim();
            if (!string.IsNullOrWhiteSpace(clean))
            {
                return clean.TrimStart('v', 'V');
            }
        }

        var ver = asm.GetName().Version;
        if (ver is not null)
        {
            var build = ver.Build >= 0 ? ver.Build : 0;
            return $"{ver.Major}.{ver.Minor}.{build}";
        }

        return "1.5.0";
    }

    public static bool TryParseSemanticVersion(string? raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var match = Regex.Match(raw.Trim(), @"(?:^|[^0-9])v?(\d+)\.(\d+)(?:\.(\d+))?(?:\.(\d+))?", RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return false;
        }

        if (!int.TryParse(match.Groups[1].Value, out var major)
            || !int.TryParse(match.Groups[2].Value, out var minor))
        {
            return false;
        }

        var patch = match.Groups[3].Success && int.TryParse(match.Groups[3].Value, out var p) ? p : 0;
        var rev = match.Groups[4].Success && int.TryParse(match.Groups[4].Value, out var r) ? r : 0;
        version = new Version(major, minor, patch, rev);
        return true;
    }

    public static bool IsNewerVersion(string? current, string? latest)
    {
        if (!TryParseSemanticVersion(current, out var curVer)
            || !TryParseSemanticVersion(latest, out var latVer))
        {
            return false;
        }

        return latVer > curVer;
    }

    public async Task<AppUpdateCheckResult> CheckForUpdatesAsync(
        string? proxyMode = null,
        string? httpProxy = null,
        string? currentVersionOverride = null,
        string? releaseApiUrl = null,
        CancellationToken ct = default)
    {
        var currentVersion = string.IsNullOrWhiteSpace(currentVersionOverride)
            ? GetCurrentVersion()
            : currentVersionOverride.Trim().TrimStart('v', 'V');

        var endpoint = string.IsNullOrWhiteSpace(releaseApiUrl)
            ? DefaultReleaseApiUrl
            : releaseApiUrl.Trim();

        try
        {
            using var handler = _handlerFactory is not null
                ? _handlerFactory(proxyMode, httpProxy)
                : NetworkProxyHelper.CreateHttpHandler(proxyMode, httpProxy, connectTimeout: TimeSpan.FromSeconds(12));
            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(15)
            };
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ProjectBunnyModManager", currentVersion));
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var resp = await client.GetAsync(endpoint, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new AppUpdateCheckResult(
                    Success: false,
                    HasUpdate: false,
                    CurrentVersion: currentVersion,
                    LatestVersion: null,
                    ReleaseTitle: null,
                    ReleaseUrl: DefaultReleasesPageUrl,
                    DownloadUrl: null,
                    PublishedAt: null,
                    ReleaseNotesPreview: null,
                    ErrorMessage: $"HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})");
            }

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var tagName = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString()?.Trim() : null;
            var releaseName = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString()?.Trim() : null;
            var htmlUrl = root.TryGetProperty("html_url", out var htmlEl) ? htmlEl.GetString()?.Trim() : DefaultReleasesPageUrl;
            var body = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString()?.Trim() : null;

            DateTimeOffset? publishedAt = null;
            if (root.TryGetProperty("published_at", out var pubEl)
                && pubEl.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(pubEl.GetString(), out var parsedDate))
            {
                publishedAt = parsedDate;
            }

            string? downloadUrl = null;
            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsEl.EnumerateArray())
                {
                    var assetName = asset.TryGetProperty("name", out var anEl) ? anEl.GetString() : null;
                    var assetUrl = asset.TryGetProperty("browser_download_url", out var auEl) ? auEl.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(assetName)
                        && !string.IsNullOrWhiteSpace(assetUrl)
                        && assetName.StartsWith("ProjectBunny-ModManager-", StringComparison.OrdinalIgnoreCase)
                        && assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        downloadUrl = assetUrl;
                        break;
                    }
                }
            }

            var latestClean = !string.IsNullOrWhiteSpace(tagName) ? tagName.TrimStart('v', 'V') : null;
            if (string.IsNullOrWhiteSpace(latestClean))
            {
                return new AppUpdateCheckResult(
                    Success: false,
                    HasUpdate: false,
                    CurrentVersion: currentVersion,
                    LatestVersion: null,
                    ReleaseTitle: releaseName,
                    ReleaseUrl: htmlUrl,
                    DownloadUrl: downloadUrl,
                    PublishedAt: publishedAt,
                    ReleaseNotesPreview: null,
                    ErrorMessage: "Release payload missing tag_name.");
            }

            var hasUpdate = IsNewerVersion(currentVersion, latestClean);
            var preview = BuildNotesPreview(body);

            return new AppUpdateCheckResult(
                Success: true,
                HasUpdate: hasUpdate,
                CurrentVersion: currentVersion,
                LatestVersion: latestClean,
                ReleaseTitle: string.IsNullOrWhiteSpace(releaseName) ? $"v{latestClean}" : releaseName,
                ReleaseUrl: string.IsNullOrWhiteSpace(htmlUrl) ? DefaultReleasesPageUrl : htmlUrl,
                DownloadUrl: downloadUrl,
                PublishedAt: publishedAt,
                ReleaseNotesPreview: preview,
                ErrorMessage: null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new AppUpdateCheckResult(
                Success: false,
                HasUpdate: false,
                CurrentVersion: currentVersion,
                LatestVersion: null,
                ReleaseTitle: null,
                ReleaseUrl: DefaultReleasesPageUrl,
                DownloadUrl: null,
                PublishedAt: null,
                ReleaseNotesPreview: null,
                ErrorMessage: ex.Message);
        }
    }

    private static string? BuildNotesPreview(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        var lines = body
            .Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.StartsWith("---", StringComparison.Ordinal))
            .Take(4)
            .ToArray();

        if (lines.Length == 0)
        {
            return null;
        }

        var joined = string.Join(" ", lines);
        return joined.Length > 220 ? joined[..220] + "…" : joined;
    }
}
