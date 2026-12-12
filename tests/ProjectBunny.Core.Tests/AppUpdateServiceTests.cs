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
