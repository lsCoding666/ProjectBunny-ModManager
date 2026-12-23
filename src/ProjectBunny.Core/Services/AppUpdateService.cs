using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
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
    string? ErrorMessage,
    string? Sha256SumsUrl = null,
    string? ReleaseNotesFull = null);

public sealed record StagedUpdatePayload(
    string StagingRoot,
    string PayloadDirectory,
    string TargetVersion,
    bool Sha256Verified);

public sealed class AppUpdateService
{
    public const string DefaultCnbLatestManifestUrl =
        "https://cnb.cool/lsCoding666/ProjectBunny-ModManager/-/releases/latest/download/latest.json";

    public const string DefaultCnbReleasesPageUrl =
        "https://cnb.cool/lsCoding666/ProjectBunny-ModManager/-/releases";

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

        if (!string.IsNullOrWhiteSpace(releaseApiUrl))
        {
            return await CheckSingleEndpointAsync(
                releaseApiUrl.Trim(),
                DefaultReleasesPageUrl,
                currentVersion,
                proxyMode,
                httpProxy,
                ct).ConfigureAwait(false);
        }

        // Prefer CNB public Release manifest for domestic connectivity; automatically fall back to GitHub API on failure.
        var cnbResult = await CheckSingleEndpointAsync(
            DefaultCnbLatestManifestUrl,
            DefaultCnbReleasesPageUrl,
            currentVersion,
            proxyMode,
            httpProxy,
            ct).ConfigureAwait(false);
        if (cnbResult.Success)
        {
            return cnbResult;
        }

        return await CheckSingleEndpointAsync(
            DefaultReleaseApiUrl,
            DefaultReleasesPageUrl,
            currentVersion,
            proxyMode,
            httpProxy,
            ct).ConfigureAwait(false);
    }

    private async Task<AppUpdateCheckResult> CheckSingleEndpointAsync(
        string endpoint,
        string fallbackPageUrl,
        string currentVersion,
        string? proxyMode,
        string? httpProxy,
        CancellationToken ct)
    {
        try
        {
            var isGitHubApi = Uri.TryCreate(endpoint, UriKind.Absolute, out var endpointUri)
                && endpointUri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase);

            using var handler = _handlerFactory is not null
                ? _handlerFactory(proxyMode, httpProxy)
                : NetworkProxyHelper.CreateHttpHandler(proxyMode, httpProxy, connectTimeout: TimeSpan.FromSeconds(12));
            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(15)
            };
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ProjectBunnyModManager", currentVersion));
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue(
                isGitHubApi ? "application/vnd.github+json" : "application/json"));

            using var resp = await client.GetAsync(endpoint, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                // Shared proxy/VPN IPs frequently hit GitHub's 60 req/hr unauthenticated API limit (HTTP 403/429).
                // Fall back to regular github.com /releases/latest redirect, which has no API rate limit.
                if (isGitHubApi && (int)resp.StatusCode is 403 or 429)
                {
                    var fallback = await TryCheckViaWebReleaseRedirectAsync(client, endpoint, currentVersion, ct).ConfigureAwait(false);
                    if (fallback is not null)
                    {
                        return fallback;
                    }
                }

                return new AppUpdateCheckResult(
                    Success: false,
                    HasUpdate: false,
                    CurrentVersion: currentVersion,
                    LatestVersion: null,
                    ReleaseTitle: null,
                    ReleaseUrl: fallbackPageUrl,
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
            var htmlUrl = root.TryGetProperty("html_url", out var htmlEl) ? htmlEl.GetString()?.Trim() : fallbackPageUrl;
            var body = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString()?.Trim() : null;

            DateTimeOffset? publishedAt = null;
            if (root.TryGetProperty("published_at", out var pubEl)
                && pubEl.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(pubEl.GetString(), out var parsedDate))
            {
                publishedAt = parsedDate;
            }

            string? downloadUrl = null;
            string? sha256SumsUrl = null;
            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsEl.EnumerateArray())
                {
                    var assetName = asset.TryGetProperty("name", out var anEl) ? anEl.GetString() : null;
                    var assetUrl = asset.TryGetProperty("browser_download_url", out var auEl) ? auEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(assetName) || string.IsNullOrWhiteSpace(assetUrl)) continue;

                    if (downloadUrl is null
                        && assetName.StartsWith("ProjectBunny-ModManager-", StringComparison.OrdinalIgnoreCase)
                        && assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        downloadUrl = assetUrl;
                    }
                    else if (sha256SumsUrl is null
                             && assetName.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                    {
                        sha256SumsUrl = assetUrl;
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
            var fullNotes = string.IsNullOrWhiteSpace(body) ? null : (body.Length > 12000 ? body[..12000] + "\n..." : body);

            return new AppUpdateCheckResult(
                Success: true,
                HasUpdate: hasUpdate,
                CurrentVersion: currentVersion,
                LatestVersion: latestClean,
                ReleaseTitle: string.IsNullOrWhiteSpace(releaseName) ? $"v{latestClean}" : releaseName,
                ReleaseUrl: string.IsNullOrWhiteSpace(htmlUrl) ? fallbackPageUrl : htmlUrl,
                DownloadUrl: downloadUrl,
                PublishedAt: publishedAt,
                ReleaseNotesPreview: preview,
                ErrorMessage: null,
                Sha256SumsUrl: sha256SumsUrl,
                ReleaseNotesFull: fullNotes);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new AppUpdateCheckResult(
                Success: false,
                HasUpdate: false,
                CurrentVersion: currentVersion,
                LatestVersion: null,
                ReleaseTitle: null,
                ReleaseUrl: fallbackPageUrl,
                DownloadUrl: null,
                PublishedAt: null,
                ReleaseNotesPreview: null,
                ErrorMessage: ex.Message);
        }
    }

    public async Task<StagedUpdatePayload> DownloadAndStageUpdateAsync(
        AppUpdateCheckResult update,
        string? proxyMode = null,
        string? httpProxy = null,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(update.DownloadUrl))
        {
            throw new InvalidOperationException("当前 Release 未提供可自动下载的管理器压缩包链接。");
        }

        var stagingRoot = Path.Combine(Path.GetTempPath(), "pbmm-self-update-" + Guid.NewGuid().ToString("N"));
        var zipPath = Path.Combine(stagingRoot, "update.zip");
        var extractRoot = Path.Combine(stagingRoot, "extract");
        Directory.CreateDirectory(stagingRoot);

        try
        {
            using var handler = _handlerFactory is not null
                ? _handlerFactory(proxyMode, httpProxy)
                : NetworkProxyHelper.CreateHttpHandler(proxyMode, httpProxy, connectTimeout: TimeSpan.FromSeconds(15));
            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromMinutes(5)
            };
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ProjectBunnyModManager", GetCurrentVersion()));

            progress?.Report((2, "正在连接下载服务器…"));
            using (var resp = await client.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                var totalBytes = resp.Content.Headers.ContentLength;
                await using var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fileStream = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                var buffer = new byte[81920];
                long received = 0;
                int read;
                while ((read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;
                    if (totalBytes is > 0)
                    {
                        var pct = Math.Clamp(received * 80.0 / totalBytes.Value, 2, 82);
                        progress?.Report((pct, $"正在下载更新包… {pct:F0}%"));
                    }
                }
            }

            var shaVerified = false;
            if (!string.IsNullOrWhiteSpace(update.Sha256SumsUrl))
            {
                progress?.Report((84, "正在校验 SHA-256…"));
                try
                {
                    var sumsText = await client.GetStringAsync(update.Sha256SumsUrl, ct).ConfigureAwait(false);
                    var map = ParseSha256Sums(sumsText);
                    var assetName = Path.GetFileName(new Uri(update.DownloadUrl).AbsolutePath);
                    if (map.TryGetValue(assetName, out var expectedHash))
                    {
                        var actualHash = await ComputeFileSha256Async(zipPath, ct).ConfigureAwait(false);
                        if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new IOException($"更新包 SHA-256 校验失败（期望 {expectedHash[..12]}…，实际 {actualHash[..12]}…）。");
                        }
                        shaVerified = true;
                    }
                }
                catch (IOException)
                {
                    throw;
                }
                catch
                {
                    // Best-effort checksum fetch; fail only on actual hash mismatch.
                }
            }

            progress?.Report((90, "正在解压更新包…"));
            Directory.CreateDirectory(extractRoot);
            ZipFile.ExtractToDirectory(zipPath, extractRoot, overwriteFiles: true);

            var payloadDir = ResolveExtractedPayloadRoot(extractRoot)
                ?? throw new InvalidOperationException("更新包中未找到 ProjectBunnyModManager.exe，已中止更新。");

            progress?.Report((98, "准备重启应用更新…"));
            return new StagedUpdatePayload(
                StagingRoot: stagingRoot,
                PayloadDirectory: payloadDir,
                TargetVersion: update.LatestVersion ?? "latest",
                Sha256Verified: shaVerified);
        }
        catch
        {
            try { if (Directory.Exists(stagingRoot)) Directory.Delete(stagingRoot, recursive: true); } catch { }
            throw;
        }
    }

    public static Dictionary<string, string> ParseSha256Sums(string content)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(content)) return map;

        foreach (var rawLine in content.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var m = Regex.Match(rawLine.Trim(), @"^([0-9a-fA-F]{64})\s+\*?(.+)$");
            if (m.Success)
            {
                var hash = m.Groups[1].Value.ToLowerInvariant();
                var file = Path.GetFileName(m.Groups[2].Value.Trim());
                if (!string.IsNullOrWhiteSpace(file))
                {
                    map[file] = hash;
                }
            }
        }
        return map;
    }

    public static string? ResolveExtractedPayloadRoot(string extractRoot)
    {
        if (File.Exists(Path.Combine(extractRoot, "ProjectBunnyModManager.exe")))
        {
            return extractRoot;
        }

        foreach (var dir in Directory.EnumerateDirectories(extractRoot))
        {
            if (File.Exists(Path.Combine(dir, "ProjectBunnyModManager.exe")))
            {
                return dir;
            }
        }

        return null;
    }

    public static string BuildExternalUpdaterScript(
        string sourcePayloadDir,
        string targetInstallDir,
        int waitForPid,
        string? cleanupStagingRoot = null,
        bool restartTarget = true,
        string? restartArgs = "--post-upgrade")
    {
        static string PsQuote(string s) => "'" + s.Replace("'", "''") + "'";

        var src = PsQuote(Path.GetFullPath(sourcePayloadDir).TrimEnd('\\'));
        var dst = PsQuote(Path.GetFullPath(targetInstallDir).TrimEnd('\\'));
        var cleanup = string.IsNullOrWhiteSpace(cleanupStagingRoot)
            ? "$null"
            : PsQuote(Path.GetFullPath(cleanupStagingRoot).TrimEnd('\\'));
        var argsLit = string.IsNullOrWhiteSpace(restartArgs) ? "$null" : PsQuote(restartArgs);
        var restartBool = restartTarget ? "$true" : "$false";

        return $$"""
$ErrorActionPreference = 'Stop'
$srcDir = {{src}}
$dstDir = {{dst}}
$waitPid = {{waitForPid}}
$cleanupRoot = {{cleanup}}
$restartTarget = {{restartBool}}
$restartArgs = {{argsLit}}

function Wait-TargetProcesses {
    for ($i = 0; $i -lt 40; $i++) {
        $busy = $false
        if ($waitPid -gt 0) {
            if (Get-Process -Id $waitPid -ErrorAction SilentlyContinue) { $busy = $true }
        }
        foreach ($procName in @('ProjectBunnyModManager', 'pbmm')) {
            foreach ($p in (Get-Process -Name $procName -ErrorAction SilentlyContinue)) {
                try {
                    $pPath = $p.MainModule.FileName
                    if ($pPath -and $pPath.StartsWith($dstDir + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
                        $busy = $true
                    }
                } catch {}
            }
        }
        if (-not $busy) { break }
        Start-Sleep -Milliseconds 300
    }
}

Wait-TargetProcesses
if (-not (Test-Path -LiteralPath $dstDir)) {
    New-Item -ItemType Directory -Path $dstDir -Force | Out-Null
}

$copyFolders = @('runtime', 'bundled-skills')
foreach ($folder in $copyFolders) {
    $srcSub = Join-Path $srcDir $folder
    if (Test-Path -LiteralPath $srcSub) {
        $dstSub = Join-Path $dstDir $folder
        foreach ($file in (Get-ChildItem -LiteralPath $srcSub -Recurse -File)) {
            $rel = $file.FullName.Substring($srcSub.Length).TrimStart('\')
            $destFile = Join-Path $dstSub $rel
            $destParent = Split-Path -Parent $destFile
            if (-not (Test-Path -LiteralPath $destParent)) {
                New-Item -ItemType Directory -Path $destParent -Force | Out-Null
            }
            for ($attempt = 0; $attempt -lt 8; $attempt++) {
                try {
                    Copy-Item -LiteralPath $file.FullName -Destination $destFile -Force
                    break
                } catch {
                    if ($attempt -eq 7) { throw }
                    Start-Sleep -Milliseconds 400
                }
            }
        }
    }
}

foreach ($topFile in (Get-ChildItem -LiteralPath $srcDir -File)) {
    if ($topFile.Extension -ieq '.pdb') { continue }
    $destFile = Join-Path $dstDir $topFile.Name
    for ($attempt = 0; $attempt -lt 8; $attempt++) {
        try {
            Copy-Item -LiteralPath $topFile.FullName -Destination $destFile -Force
            break
        } catch {
            if ($attempt -eq 7) { throw }
            Start-Sleep -Milliseconds 400
        }
    }
}

if ($restartTarget) {
    $targetExe = Join-Path $dstDir 'ProjectBunnyModManager.exe'
    if (Test-Path -LiteralPath $targetExe) {
        if ($restartArgs) {
            Start-Process -FilePath $targetExe -ArgumentList $restartArgs -WorkingDirectory $dstDir
        } else {
            Start-Process -FilePath $targetExe -WorkingDirectory $dstDir
        }
    }
}

if ($cleanupRoot -and (Test-Path -LiteralPath $cleanupRoot)) {
    Start-Sleep -Milliseconds 500
    Remove-Item -LiteralPath $cleanupRoot -Recurse -Force -ErrorAction SilentlyContinue
}
Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
""";
    }

    public static void LaunchExternalUpdater(
        string sourcePayloadDir,
        string targetInstallDir,
        int waitForPid,
        string? cleanupStagingRoot = null,
        bool restartTarget = true,
        string? restartArgs = "--post-upgrade")
    {
        var scriptPath = Path.Combine(Path.GetTempPath(), $"pbmm-apply-update-{Guid.NewGuid():N}.ps1");
        var scriptContent = BuildExternalUpdaterScript(
            sourcePayloadDir,
            targetInstallDir,
            waitForPid,
            cleanupStagingRoot,
            restartTarget,
            restartArgs);
        File.WriteAllText(scriptPath, scriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var needsAdmin = !CanWriteDirectory(targetInstallDir);
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        if (needsAdmin)
        {
            psi.Verb = "runas";
        }

        Process.Start(psi);
    }

    private static bool CanWriteDirectory(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, $".pbmm-write-probe-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<AppUpdateCheckResult?> TryCheckViaWebReleaseRedirectAsync(
        HttpClient client,
        string apiEndpoint,
        string currentVersion,
        CancellationToken ct)
    {
        try
        {
            var repoMatch = Regex.Match(
                apiEndpoint,
                @"https?://api\.github\.com/repos/([^/]+/[^/]+)/releases/latest",
                RegexOptions.IgnoreCase);
            var repoSlug = repoMatch.Success ? repoMatch.Groups[1].Value : "lsCoding666/ProjectBunny-ModManager";
            var webLatestUrl = $"https://github.com/{repoSlug}/releases/latest";

            using var req = new HttpRequestMessage(HttpMethod.Get, webLatestUrl);
            req.Headers.Accept.Clear();
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
            using var webResp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!webResp.IsSuccessStatusCode && (int)webResp.StatusCode is not (301 or 302 or 303 or 307 or 308))
            {
                return null;
            }

            var finalUrl = webResp.Headers.Location?.ToString()
                           ?? webResp.RequestMessage?.RequestUri?.ToString()
                           ?? string.Empty;
            var tagMatch = Regex.Match(finalUrl, @"/releases/tag/([^/?#]+)", RegexOptions.IgnoreCase);
            if (!tagMatch.Success)
            {
                return null;
            }

            var rawTag = Uri.UnescapeDataString(tagMatch.Groups[1].Value.Trim());
            var latestClean = rawTag.TrimStart('v', 'V');
            if (!TryParseSemanticVersion(latestClean, out _))
            {
                return null;
            }

            var tagSegment = rawTag.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? rawTag : $"v{latestClean}";
            var releaseUrl = $"https://github.com/{repoSlug}/releases/tag/{tagSegment}";
            var downloadUrl = $"https://github.com/{repoSlug}/releases/download/{tagSegment}/ProjectBunny-ModManager-{tagSegment}-win-x64.zip";
            var sumsUrl = $"https://github.com/{repoSlug}/releases/download/{tagSegment}/SHA256SUMS.txt";

            return new AppUpdateCheckResult(
                Success: true,
                HasUpdate: IsNewerVersion(currentVersion, latestClean),
                CurrentVersion: currentVersion,
                LatestVersion: latestClean,
                ReleaseTitle: $"Project Bunny DX12 Mod Manager {tagSegment}",
                ReleaseUrl: releaseUrl,
                DownloadUrl: downloadUrl,
                PublishedAt: null,
                ReleaseNotesPreview: null,
                ErrorMessage: null,
                Sha256SumsUrl: sumsUrl);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken ct)
    {
        await using var fs = File.OpenRead(filePath);
        var hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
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
