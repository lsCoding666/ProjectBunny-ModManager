using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ProjectBunny.Core.Services;

public sealed record SystemProxySnapshot(
    bool HasProxy,
    Uri? HttpProxy,
    Uri? HttpsProxy,
    Uri? FallbackProxy,
    string? AutoConfigUrl,
    IReadOnlyList<string> BypassList,
    bool BypassOnLocal,
    string Source,
    string DisplaySummary);

public static class NetworkProxyHelper
{
    public const string ModeSystem = "System";
    public const string ModeCustom = "Custom";
    public const string ModeDirect = "Direct";

    private const string InternetSettingsSubKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    public static string NormalizeProxyMode(string? mode, string? legacyHttpProxy = null)
    {
        if (!string.IsNullOrWhiteSpace(mode))
        {
            var trimmed = mode.Trim();
            if (trimmed.Equals(ModeSystem, StringComparison.OrdinalIgnoreCase)) return ModeSystem;
            if (trimmed.Equals(ModeCustom, StringComparison.OrdinalIgnoreCase)) return ModeCustom;
            if (trimmed.Equals(ModeDirect, StringComparison.OrdinalIgnoreCase)) return ModeDirect;
        }

        return !string.IsNullOrWhiteSpace(legacyHttpProxy) ? ModeCustom : ModeSystem;
    }

    public static Uri? NormalizeProxyAddress(string? raw, string defaultScheme = "http")
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var value = raw.Trim();
        if (value.StartsWith("socks://", StringComparison.OrdinalIgnoreCase))
        {
            value = "socks5://" + value["socks://".Length..];
        }
        else if (!value.Contains("://", StringComparison.Ordinal))
        {
            value = $"{defaultScheme}://{value}";
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is not ("http" or "https" or "socks4" or "socks4a" or "socks5"))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(uri.Host) ? null : uri;
    }

    public static SystemProxySnapshot DetectSystemProxy()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsSubKey, writable: false);
            if (key is not null)
            {
                var enableRaw = key.GetValue("ProxyEnable");
                var proxyEnable = enableRaw switch
                {
                    int i => i,
                    long l => (int)l,
                    string s when int.TryParse(s, out var parsed) => parsed,
                    _ => 0
                };
                var proxyServer = key.GetValue("ProxyServer") as string;
                var proxyOverride = key.GetValue("ProxyOverride") as string;
                var autoConfigUrl = key.GetValue("AutoConfigURL") as string;

                var regSnapshot = ParseRegistryValues(proxyEnable, proxyServer, proxyOverride, autoConfigUrl);
                if (regSnapshot.HasProxy)
                {
                    return regSnapshot;
                }
            }
        }
        catch
        {
            // Ignore registry access errors and fall back to environment variables.
        }

        var envSnapshot = ParseEnvironmentVariables(
            Environment.GetEnvironmentVariable("HTTPS_PROXY") ?? Environment.GetEnvironmentVariable("https_proxy"),
            Environment.GetEnvironmentVariable("HTTP_PROXY") ?? Environment.GetEnvironmentVariable("http_proxy"),
            Environment.GetEnvironmentVariable("ALL_PROXY") ?? Environment.GetEnvironmentVariable("all_proxy"),
            Environment.GetEnvironmentVariable("NO_PROXY") ?? Environment.GetEnvironmentVariable("no_proxy"));
        if (envSnapshot.HasProxy)
        {
            return envSnapshot;
        }

        return new SystemProxySnapshot(
            HasProxy: false,
            HttpProxy: null,
            HttpsProxy: null,
            FallbackProxy: null,
            AutoConfigUrl: null,
            BypassList: [],
            BypassOnLocal: true,
            Source: "Direct",
            DisplaySummary: string.Empty);
    }

    internal static SystemProxySnapshot ParseRegistryValues(
        int proxyEnable,
        string? proxyServer,
        string? proxyOverride,
        string? autoConfigUrl)
    {
        var (bypassList, bypassOnLocal) = ParseBypassList(proxyOverride, ';');

        if (proxyEnable != 0 && !string.IsNullOrWhiteSpace(proxyServer))
        {
            Uri? httpProxy = null;
            Uri? httpsProxy = null;
            Uri? fallbackProxy = null;

            var trimmed = proxyServer.Trim();
            if (trimmed.Contains('=', StringComparison.Ordinal))
            {
                foreach (var segment in trimmed.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var eq = segment.IndexOf('=');
                    if (eq <= 0 || eq >= segment.Length - 1)
                    {
                        continue;
                    }

                    var key = segment[..eq].Trim().ToLowerInvariant();
                    var addr = segment[(eq + 1)..].Trim();
                    switch (key)
                    {
                        case "http":
                            httpProxy ??= NormalizeProxyAddress(addr, "http");
                            break;
                        case "https":
                            httpsProxy ??= NormalizeProxyAddress(addr, "http");
                            break;
                        case "socks":
                        case "socks5":
                            fallbackProxy ??= NormalizeProxyAddress(addr, "socks5");
                            break;
                        case "socks4":
                            fallbackProxy ??= NormalizeProxyAddress(addr, "socks4");
                            break;
                        default:
                            fallbackProxy ??= NormalizeProxyAddress(addr, "http");
                            break;
                    }
                }
            }
            else
            {
                fallbackProxy = NormalizeProxyAddress(trimmed, "http");
            }

            if (httpProxy is not null || httpsProxy is not null || fallbackProxy is not null)
            {
                var summary = BuildProxySummary(httpsProxy, httpProxy, fallbackProxy);
                return new SystemProxySnapshot(
                    HasProxy: true,
                    HttpProxy: httpProxy,
                    HttpsProxy: httpsProxy,
                    FallbackProxy: fallbackProxy,
                    AutoConfigUrl: null,
                    BypassList: bypassList,
                    BypassOnLocal: bypassOnLocal,
                    Source: "Windows",
                    DisplaySummary: summary);
            }
        }

        if (!string.IsNullOrWhiteSpace(autoConfigUrl))
        {
            var pac = autoConfigUrl.Trim();
            return new SystemProxySnapshot(
                HasProxy: true,
                HttpProxy: null,
                HttpsProxy: null,
                FallbackProxy: null,
                AutoConfigUrl: pac,
                BypassList: bypassList,
                BypassOnLocal: bypassOnLocal,
                Source: "Windows PAC",
                DisplaySummary: $"PAC ({pac})");
        }

        return new SystemProxySnapshot(
            HasProxy: false,
            HttpProxy: null,
            HttpsProxy: null,
            FallbackProxy: null,
            AutoConfigUrl: null,
            BypassList: bypassList,
            BypassOnLocal: bypassOnLocal,
            Source: "Direct",
            DisplaySummary: string.Empty);
    }

    internal static SystemProxySnapshot ParseEnvironmentVariables(
        string? httpsProxyRaw,
        string? httpProxyRaw,
        string? allProxyRaw,
        string? noProxyRaw)
    {
        var httpsProxy = NormalizeProxyAddress(httpsProxyRaw, "http");
        var httpProxy = NormalizeProxyAddress(httpProxyRaw, "http");
        var fallbackProxy = NormalizeProxyAddress(allProxyRaw, "http");

        if (httpsProxy is null && httpProxy is null && fallbackProxy is null)
        {
            return new SystemProxySnapshot(
                HasProxy: false,
                HttpProxy: null,
                HttpsProxy: null,
                FallbackProxy: null,
                AutoConfigUrl: null,
                BypassList: [],
                BypassOnLocal: true,
                Source: "Direct",
                DisplaySummary: string.Empty);
        }

        var (bypassList, bypassOnLocal) = ParseBypassList(noProxyRaw, ',');
        var summary = BuildProxySummary(httpsProxy, httpProxy, fallbackProxy);
        return new SystemProxySnapshot(
            HasProxy: true,
            HttpProxy: httpProxy,
            HttpsProxy: httpsProxy,
            FallbackProxy: fallbackProxy,
            AutoConfigUrl: null,
            BypassList: bypassList,
            BypassOnLocal: bypassOnLocal,
            Source: "Environment",
            DisplaySummary: summary);
    }

    internal static Uri? ResolveProxyForUri(Uri destination, SystemProxySnapshot snapshot)
    {
        if (!snapshot.HasProxy || ShouldBypass(destination, snapshot))
        {
            return null;
        }

        if (destination.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return snapshot.HttpsProxy ?? snapshot.HttpProxy ?? snapshot.FallbackProxy;
        }

        if (destination.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return snapshot.HttpProxy ?? snapshot.FallbackProxy ?? snapshot.HttpsProxy;
        }

        return snapshot.FallbackProxy ?? snapshot.HttpsProxy ?? snapshot.HttpProxy;
    }

    internal static bool ShouldBypass(Uri destination, SystemProxySnapshot snapshot)
    {
        if (snapshot.BypassOnLocal && (destination.IsLoopback || !destination.Host.Contains('.', StringComparison.Ordinal)))
        {
            return true;
        }

        if (snapshot.BypassList.Count == 0)
        {
            return false;
        }

        var host = destination.Host;
        var hostAndPort = destination.IsDefaultPort ? host : $"{host}:{destination.Port}";

        foreach (var rawPattern in snapshot.BypassList)
        {
            var pattern = rawPattern.Trim();
            if (string.IsNullOrEmpty(pattern))
            {
                continue;
            }

            if (pattern == "*")
            {
                return true;
            }

            if (pattern.StartsWith(".", StringComparison.Ordinal))
            {
                if (host.EndsWith(pattern, StringComparison.OrdinalIgnoreCase)
                    || host.Equals(pattern[1..], StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                continue;
            }

            var target = pattern.Contains(':', StringComparison.Ordinal) ? hostAndPort : host;
            var regexPattern = "^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$";
            if (Regex.IsMatch(target, regexPattern, RegexOptions.IgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static SocketsHttpHandler CreateHttpHandler(
        string? proxyMode = null,
        string? customProxyUrl = null,
        bool allowAutoRedirect = true,
        int maxAutomaticRedirections = 10,
        TimeSpan? connectTimeout = null)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = allowAutoRedirect,
            MaxAutomaticRedirections = maxAutomaticRedirections,
            ConnectTimeout = connectTimeout ?? TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };

        var effectiveMode = NormalizeProxyMode(proxyMode, customProxyUrl);
        switch (effectiveMode)
        {
            case ModeDirect:
                handler.UseProxy = false;
                handler.Proxy = null;
                break;

            case ModeCustom:
                var customUri = NormalizeProxyAddress(customProxyUrl, "http");
                if (customUri is not null)
                {
                    handler.UseProxy = true;
                    handler.Proxy = new WebProxy(customUri) { BypassProxyOnLocal = true };
                }
                else
                {
                    handler.UseProxy = true;
                    handler.Proxy = new DynamicSystemWebProxy();
                }
                break;

            default:
                handler.UseProxy = true;
                handler.Proxy = new DynamicSystemWebProxy();
                break;
        }

        return handler;
    }

    public static string DescribeEffectiveProxy(string? proxyMode, string? customProxyUrl)
    {
        var effectiveMode = NormalizeProxyMode(proxyMode, customProxyUrl);
        return effectiveMode switch
        {
            ModeDirect => "Direct",
            ModeCustom => NormalizeProxyAddress(customProxyUrl, "http")?.ToString().TrimEnd('/') ?? "Direct",
            _ => DetectSystemProxy() is { HasProxy: true } snap ? snap.DisplaySummary : "Direct"
        };
    }

    public static async Task<(bool Success, long ElapsedMs, string EffectiveProxySummary, string Message)> TestConnectivityAsync(
        string? proxyMode,
        string? customProxyUrl,
        string? probeUrl = null,
        CancellationToken ct = default)
    {
        var targetUrl = string.IsNullOrWhiteSpace(probeUrl)
            ? "https://gamebanana.com/apiv11/Mod/Categories?_idGameRow=19567&_sSort=a_to_z&_bShowEmpty=false"
            : probeUrl.Trim();
        var proxySummary = DescribeEffectiveProxy(proxyMode, customProxyUrl);
        var sw = Stopwatch.StartNew();
        try
        {
            using var handler = CreateHttpHandler(proxyMode, customProxyUrl, connectTimeout: TimeSpan.FromSeconds(10));
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("ProjectBunnyModManager/1.0");
            using var resp = await client.GetAsync(targetUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            sw.Stop();
            var ok = resp.IsSuccessStatusCode;
            return (
                ok,
                sw.ElapsedMilliseconds,
                proxySummary,
                ok
                    ? $"HTTP {(int)resp.StatusCode} ({sw.ElapsedMilliseconds} ms)"
                    : $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase} ({sw.ElapsedMilliseconds} ms)");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return (false, sw.ElapsedMilliseconds, proxySummary, ex.Message);
        }
    }

    private static (IReadOnlyList<string> List, bool BypassOnLocal) ParseBypassList(string? raw, char separator)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return ([], true);
        }

        var items = new List<string>();
        var bypassOnLocal = false;
        foreach (var entry in raw.Split(new[] { separator, ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (entry.Equals("<local>", StringComparison.OrdinalIgnoreCase))
            {
                bypassOnLocal = true;
            }
            else
            {
                items.Add(entry);
            }
        }

        return (items, bypassOnLocal);
    }

    private static string BuildProxySummary(Uri? httpsProxy, Uri? httpProxy, Uri? fallbackProxy)
    {
        var primary = httpsProxy ?? httpProxy ?? fallbackProxy;
        return primary is null ? string.Empty : primary.ToString().TrimEnd('/');
    }
}

public sealed class DynamicSystemWebProxy : IWebProxy
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(2);
    private readonly Func<SystemProxySnapshot> _detector;
    private readonly object _gate = new();
    private SystemProxySnapshot? _cached;
    private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;

    public DynamicSystemWebProxy(Func<SystemProxySnapshot>? detector = null)
    {
        _detector = detector ?? NetworkProxyHelper.DetectSystemProxy;
    }

    public ICredentials? Credentials { get; set; }

    public Uri? GetProxy(Uri destination)
    {
        var snap = GetSnapshot();
        if (!snap.HasProxy)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(snap.AutoConfigUrl)
            && snap.HttpProxy is null
            && snap.HttpsProxy is null
            && snap.FallbackProxy is null)
        {
            return HttpClient.DefaultProxy.GetProxy(destination);
        }

        return NetworkProxyHelper.ResolveProxyForUri(destination, snap);
    }

    public bool IsBypassed(Uri host)
    {
        var snap = GetSnapshot();
        if (!snap.HasProxy)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(snap.AutoConfigUrl)
            && snap.HttpProxy is null
            && snap.HttpsProxy is null
            && snap.FallbackProxy is null)
        {
            return HttpClient.DefaultProxy.IsBypassed(host);
        }

        return NetworkProxyHelper.ResolveProxyForUri(host, snap) is null;
    }

    private SystemProxySnapshot GetSnapshot()
    {
        var now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            if (_cached is not null && now - _cachedAt < CacheTtl)
            {
                return _cached;
            }

            _cached = _detector();
            _cachedAt = now;
            return _cached;
        }
    }
}
