using System.Net;
using System.Text;
using ProjectBunny.Core.Services;
using Xunit;

namespace ProjectBunny.Core.Tests;

public class AppUpdateServiceTests
{
    [Theory]
    [InlineData("1.4.0", "1.5.0", true)]
    [InlineData("v1.4.0", "v1.5.0", true)]
    [InlineData("1.5.0", "v1.5.1", true)]
    [InlineData("1.5.0", "v1.5.0", false)]
    [InlineData("1.5.0", "v1.4.9", false)]
    [InlineData("1.5", "1.5.0", false)]
    [InlineData("invalid", "1.5.0", false)]
    public void IsNewerVersion_ComparesSemanticVersions(string current, string latest, bool expected)
    {
        Assert.Equal(expected, AppUpdateService.IsNewerVersion(current, latest));
    }

    [Fact]
    public async Task CheckForUpdatesAsync_DetectsNewReleaseAndDownloadAsset()
    {
        const string payload = """
            {
              "tag_name": "v1.6.0",
              "name": "Project Bunny DX12 Mod Manager v1.6.0",
              "html_url": "https://github.com/lsCoding666/ProjectBunny-ModManager/releases/tag/v1.6.0",
              "published_at": "2026-12-20T10:00:00Z",
              "body": "## Highlights\n- Faster conversion\n- Auto update checker",
              "assets": [
                {
                  "name": "d3d12.dll",
                  "browser_download_url": "https://example.com/d3d12.dll"
                },
                {
                  "name": "ProjectBunny-ModManager-v1.6.0-win-x64.zip",
                  "browser_download_url": "https://example.com/ProjectBunny-ModManager-v1.6.0-win-x64.zip"
                }
              ]
            }
            """;

        var service = new AppUpdateService((_, _) => new StubHttpMessageHandler(HttpStatusCode.OK, payload));
        var result = await service.CheckForUpdatesAsync(currentVersionOverride: "1.5.0");

        Assert.True(result.Success);
        Assert.True(result.HasUpdate);
        Assert.Equal("1.5.0", result.CurrentVersion);
        Assert.Equal("1.6.0", result.LatestVersion);
        Assert.Equal("https://github.com/lsCoding666/ProjectBunny-ModManager/releases/tag/v1.6.0", result.ReleaseUrl);
        Assert.Equal("https://example.com/ProjectBunny-ModManager-v1.6.0-win-x64.zip", result.DownloadUrl);
        Assert.NotNull(result.PublishedAt);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_ReportsUpToDateWhenSameVersion()
    {
        const string payload = """
            {
              "tag_name": "v1.5.0",
              "name": "Project Bunny DX12 Mod Manager v1.5.0",
              "html_url": "https://github.com/lsCoding666/ProjectBunny-ModManager/releases/tag/v1.5.0",
              "assets": []
            }
            """;

        var service = new AppUpdateService((_, _) => new StubHttpMessageHandler(HttpStatusCode.OK, payload));
        var result = await service.CheckForUpdatesAsync(currentVersionOverride: "1.5.0");

        Assert.True(result.Success);
        Assert.False(result.HasUpdate);
        Assert.Equal("1.5.0", result.LatestVersion);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_HandlesHttpErrorGracefully()
    {
        var service = new AppUpdateService((_, _) => new StubHttpMessageHandler(HttpStatusCode.Forbidden, "{}"));
        var result = await service.CheckForUpdatesAsync(currentVersionOverride: "1.5.0");

        Assert.False(result.Success);
        Assert.False(result.HasUpdate);
        Assert.Contains("403", result.ErrorMessage);
    }

    [Fact]
    public void ParseSha256Sums_And_BuildExternalUpdaterScript_WorkAsExpected()
    {
        var sums = AppUpdateService.ParseSha256Sums(
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa  ProjectBunny-ModManager-v1.6.0-win-x64.zip\n" +
            "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb *d3d12.dll\n");
        Assert.Equal(2, sums.Count);
        Assert.Equal("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", sums["ProjectBunny-ModManager-v1.6.0-win-x64.zip"]);
        Assert.Equal("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", sums["d3d12.dll"]);

        var script = AppUpdateService.BuildExternalUpdaterScript(
            @"C:\Temp\new's\payload",
            @"D:\Games\Mod Manager",
            waitForPid: 1234,
            cleanupStagingRoot: @"C:\Temp\new's",
            restartTarget: true,
            restartArgs: "--post-upgrade");

        Assert.Contains("'C:\\Temp\\new''s\\payload'", script);
        Assert.Contains("'D:\\Games\\Mod Manager'", script);
        Assert.Contains("$waitPid = 1234", script);
        Assert.Contains("--post-upgrade", script);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_FallsBackToWebRedirectWhenGitHubApiRateLimited()
    {
        var service = new AppUpdateService((_, _) => new RateLimitedFallbackHandler());
        var result = await service.CheckForUpdatesAsync(currentVersionOverride: "1.5.0");

        Assert.True(result.Success);
        Assert.True(result.HasUpdate);
        Assert.Equal("1.6.0", result.LatestVersion);
        Assert.Equal("https://github.com/lsCoding666/ProjectBunny-ModManager/releases/tag/v1.6.0", result.ReleaseUrl);
        Assert.Equal("https://github.com/lsCoding666/ProjectBunny-ModManager/releases/download/v1.6.0/ProjectBunny-ModManager-v1.6.0-win-x64.zip", result.DownloadUrl);
        Assert.Equal("https://github.com/lsCoding666/ProjectBunny-ModManager/releases/download/v1.6.0/SHA256SUMS.txt", result.Sha256SumsUrl);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_PrefersCnbManifestWhenAvailable()
    {
        const string cnbPayload = """
            {
              "tag_name": "v2.3.0",
              "name": "Project Bunny DX12 Mod Manager v2.3.0",
              "html_url": "https://cnb.cool/lsCoding666/ProjectBunny-ModManager/-/releases/tag/v2.3.0",
              "published_at": "2026-12-23T12:00:00Z",
              "body": "## Highlights\n- CNB mirror",
              "assets": [
                {
                  "name": "ProjectBunny-ModManager-v2.3.0-win-x64.zip",
                  "browser_download_url": "https://cnb.cool/lsCoding666/ProjectBunny-ModManager/-/releases/download/v2.3.0/ProjectBunny-ModManager-v2.3.0-win-x64.zip"
                },
                {
                  "name": "SHA256SUMS.txt",
                  "browser_download_url": "https://cnb.cool/lsCoding666/ProjectBunny-ModManager/-/releases/download/v2.3.0/SHA256SUMS.txt"
                }
              ]
            }
            """;

        var requestedHosts = new List<string>();
        var service = new AppUpdateService((_, _) => new CallbackHttpMessageHandler(req =>
        {
            requestedHosts.Add(req.RequestUri?.Host ?? string.Empty);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(cnbPayload, Encoding.UTF8, "application/json")
            };
        }));

        var result = await service.CheckForUpdatesAsync(currentVersionOverride: "2.2.1");

        Assert.True(result.Success);
        Assert.True(result.HasUpdate);
        Assert.Equal("2.3.0", result.LatestVersion);
        Assert.Equal("https://cnb.cool/lsCoding666/ProjectBunny-ModManager/-/releases/tag/v2.3.0", result.ReleaseUrl);
        Assert.Equal("https://cnb.cool/lsCoding666/ProjectBunny-ModManager/-/releases/download/v2.3.0/ProjectBunny-ModManager-v2.3.0-win-x64.zip", result.DownloadUrl);
        Assert.Equal("https://cnb.cool/lsCoding666/ProjectBunny-ModManager/-/releases/download/v2.3.0/SHA256SUMS.txt", result.Sha256SumsUrl);
        Assert.Equal(["cnb.cool"], requestedHosts);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_FallsBackToGitHubWhenCnbManifestUnavailable()
    {
        const string githubPayload = """
            {
              "tag_name": "v2.3.0",
              "name": "Project Bunny DX12 Mod Manager v2.3.0",
              "html_url": "https://github.com/lsCoding666/ProjectBunny-ModManager/releases/tag/v2.3.0",
              "assets": [
                {
                  "name": "ProjectBunny-ModManager-v2.3.0-win-x64.zip",
                  "browser_download_url": "https://github.com/lsCoding666/ProjectBunny-ModManager/releases/download/v2.3.0/ProjectBunny-ModManager-v2.3.0-win-x64.zip"
                }
              ]
            }
            """;

        var requestedHosts = new List<string>();
        var service = new AppUpdateService((_, _) => new CallbackHttpMessageHandler(req =>
        {
            var host = req.RequestUri?.Host ?? string.Empty;
            requestedHosts.Add(host);
            if (host.Equals("cnb.cool", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    ReasonPhrase = "Not Found",
                    Content = new StringContent("not found", Encoding.UTF8, "text/plain")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(githubPayload, Encoding.UTF8, "application/json")
            };
        }));

        var result = await service.CheckForUpdatesAsync(currentVersionOverride: "2.2.1");

        Assert.True(result.Success);
        Assert.True(result.HasUpdate);
        Assert.Equal("2.3.0", result.LatestVersion);
        Assert.Equal("https://github.com/lsCoding666/ProjectBunny-ModManager/releases/tag/v2.3.0", result.ReleaseUrl);
        Assert.Equal(["cnb.cool", "api.github.com"], requestedHosts);
    }

    private sealed class CallbackHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class RateLimitedFallbackHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase) == true)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    ReasonPhrase = "rate limit exceeded",
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                });
            }

            var redirectedReq = new HttpRequestMessage(HttpMethod.Get, "https://github.com/lsCoding666/ProjectBunny-ModManager/releases/tag/v1.6.0");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = redirectedReq,
                Content = new StringContent("<html></html>", Encoding.UTF8, "text/html")
            });
        }
    }

    private sealed class StubHttpMessageHandler(HttpStatusCode statusCode, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
