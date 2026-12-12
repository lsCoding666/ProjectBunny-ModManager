using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class NetworkProxyHelperTests
{
    [Theory]
    [InlineData(null, "", "System")]
    [InlineData("", "", "System")]
    [InlineData("", "http://127.0.0.1:7890", "Custom")]
    [InlineData("System", "http://127.0.0.1:7890", "System")]
    [InlineData("Custom", "", "Custom")]
    [InlineData("Direct", "http://127.0.0.1:7890", "Direct")]
    public void NormalizeProxyMode_HandlesDefaultsAndLegacySettings(string? mode, string legacyProxy, string expected)
    {
        Assert.Equal(expected, NetworkProxyHelper.NormalizeProxyMode(mode, legacyProxy));
    }

    [Theory]
    [InlineData("127.0.0.1:7890", "http://127.0.0.1:7890/")]
    [InlineData("http://127.0.0.1:7890", "http://127.0.0.1:7890/")]
    [InlineData("socks://127.0.0.1:7891", "socks5://127.0.0.1:7891/")]
    [InlineData("socks5://127.0.0.1:10808", "socks5://127.0.0.1:10808/")]
    [InlineData("   ", null)]
    [InlineData("ftp://127.0.0.1:21", null)]
    public void NormalizeProxyAddress_NormalizesValidSchemes(string raw, string? expected)
    {
        var uri = NetworkProxyHelper.NormalizeProxyAddress(raw);
        Assert.Equal(expected, uri?.ToString());
    }

    [Fact]
    public void ParseRegistryValues_SingleHostPort_ResolvesHttpAndHttps()
    {
        var snap = NetworkProxyHelper.ParseRegistryValues(
            proxyEnable: 1,
            proxyServer: "127.0.0.1:7890",
            proxyOverride: "localhost;127.*;<local>",
            autoConfigUrl: null);

        Assert.True(snap.HasProxy);
        Assert.Equal("Windows", snap.Source);
        Assert.Equal("http://127.0.0.1:7890", snap.DisplaySummary);
        Assert.Equal(new Uri("http://127.0.0.1:7890/"), NetworkProxyHelper.ResolveProxyForUri(new Uri("https://gamebanana.com/apiv11"), snap));
        Assert.Null(NetworkProxyHelper.ResolveProxyForUri(new Uri("http://localhost:8080/test"), snap));
        Assert.Null(NetworkProxyHelper.ResolveProxyForUri(new Uri("http://127.0.0.1:9000/test"), snap));
    }

    [Fact]
    public void ParseRegistryValues_PerSchemeString_SelectsSchemeSpecificProxy()
    {
        var snap = NetworkProxyHelper.ParseRegistryValues(
            proxyEnable: 1,
            proxyServer: "http=127.0.0.1:8080;https=127.0.0.1:8443;socks=127.0.0.1:1080",
            proxyOverride: "*.internal;<local>",
            autoConfigUrl: null);

        Assert.True(snap.HasProxy);
        Assert.Equal(new Uri("http://127.0.0.1:8080/"), NetworkProxyHelper.ResolveProxyForUri(new Uri("http://example.com"), snap));
        Assert.Equal(new Uri("http://127.0.0.1:8443/"), NetworkProxyHelper.ResolveProxyForUri(new Uri("https://gamebanana.com"), snap));
        Assert.Null(NetworkProxyHelper.ResolveProxyForUri(new Uri("https://api.internal/v1"), snap));
    }

    [Fact]
    public void ParseRegistryValues_DisabledWithNoPac_ReturnsDirect()
    {
        var snap = NetworkProxyHelper.ParseRegistryValues(
            proxyEnable: 0,
            proxyServer: "127.0.0.1:7890",
            proxyOverride: null,
            autoConfigUrl: null);

        Assert.False(snap.HasProxy);
        Assert.Equal("Direct", snap.Source);
        Assert.Null(NetworkProxyHelper.ResolveProxyForUri(new Uri("https://gamebanana.com"), snap));
    }

    [Fact]
    public void DynamicSystemWebProxy_UsesLiveDetectorResult()
    {
        var snap = NetworkProxyHelper.ParseRegistryValues(1, "127.0.0.1:7897", "<local>", null);
        var proxy = new DynamicSystemWebProxy(() => snap);

        Assert.False(proxy.IsBypassed(new Uri("https://gamebanana.com")));
        Assert.Equal(new Uri("http://127.0.0.1:7897/"), proxy.GetProxy(new Uri("https://gamebanana.com")));
        Assert.True(proxy.IsBypassed(new Uri("http://127.0.0.1:5000")));
    }

    [Fact]
    public void AppSettings_ResolvedProxyMode_DefaultsToSystemAndPreservesLegacyCustom()
    {
        var fresh = new AppSettings();
        Assert.Equal(NetworkProxyHelper.ModeSystem, fresh.ResolvedProxyMode);

        var legacy = new AppSettings { HttpProxy = "http://127.0.0.1:7890" };
        Assert.Equal(NetworkProxyHelper.ModeCustom, legacy.ResolvedProxyMode);

        var explicitDirect = new AppSettings { ProxyMode = NetworkProxyHelper.ModeDirect, HttpProxy = "http://127.0.0.1:7890" };
        Assert.Equal(NetworkProxyHelper.ModeDirect, explicitDirect.ResolvedProxyMode);
    }
}
