using System.Net;
using System.Security.Cryptography;
using System.Text;
using ProjectBunny.Core.GameBanana;
using ProjectBunny.Core.Services;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class GameBananaApiTests
{
    [Fact]
    public void BuildModListUrl_HandlesGameCategoryAndSearchModes()
    {
        var gameUrl = GameBananaApiClient.BuildModListUrl(new GbQueryOptions(Sort: "Generic_MostLiked", Page: 2, PerPage: 20));
        Assert.Contains("/Mod/Index?", gameUrl);
        Assert.Contains("_aFilters[Generic_Game]=19567", gameUrl);
        Assert.Contains("_sSort=Generic_MostLiked", gameUrl);
        Assert.Contains("_nPage=2", gameUrl);

        var catUrl = GameBananaApiClient.BuildModListUrl(new GbQueryOptions(CategoryId: 30341, Sort: "Generic_Newest"));
        Assert.Contains("_aFilters[Generic_Category]=30341", catUrl);

        var searchUrl = GameBananaApiClient.BuildModListUrl(new GbQueryOptions(SearchQuery: "ellen joe", SearchOrder: "popularity"));
        Assert.Contains("/Util/Search/Results?", searchUrl);
        Assert.Contains("_sSearchString=ellen%20joe", searchUrl);
        Assert.Contains("_sOrder=popularity", searchUrl);
    }

    [Fact]
    public void ParseModListAndDetail_ParsesRealGameBananaSchema()
    {
        var sampleListJson = """
        {
          "_aMetadata": { "_nRecordCount": 153, "_nPerpage": 15, "_bIsComplete": false },
          "_aRecords": [
            {
              "_idRow": 754070,
              "_sName": "Ellen_Operation_Yum",
              "_sProfileUrl": "https://gamebanana.com/mods/754070",
              "_tsDateAdded": 1796906931,
              "_tsDateUpdated": 1796906931,
              "_bHasFiles": true,
              "_bHasContentRatings": true,
              "_sInitialVisibility": "warn",
              "_nLikeCount": 23,
              "_nViewCount": 278,
              "_aSubmitter": { "_sName": "Borgwen" },
              "_aRootCategory": { "_sName": "Character Skins" },
              "_aSubCategory": { "_sName": "Ellen Joe" },
              "_aPreviewMedia": {
                "_aImages": [
                  {
                    "_sBaseUrl": "https://images.gamebanana.com/img/ss/mods",
                    "_sFile": "abc.jpg",
                    "_sFile530": "530-90_abc.jpg"
                  }
                ]
              }
            }
          ]
        }
        """;

        var list = GameBananaApiClient.ParseModList(sampleListJson, 1, 15);
        Assert.Equal(153, list.TotalCount);
        Assert.Single(list.Records);
        var rec = list.Records[0];
        Assert.Equal(754070, rec.Id);
        Assert.Equal("Ellen Joe", rec.DisplayCategory);
        Assert.True(rec.IsNsfw);
        Assert.Equal("https://images.gamebanana.com/img/ss/mods/530-90_abc.jpg", rec.CoverThumbnailUrl);
    }

    [Fact]
    public void ParseModDetail_OrdersNewestNonArchivedFilesFirst()
    {
        var detailJson = """
        {
          "_idRow": 750612,
          "_sName": "Robin Mod Toggle GUI",
          "_sProfileUrl": "https://gamebanana.com/mods/750612",
          "_aFiles": [
            { "_idRow": 1918149, "_sFile": "base_no_toggles.zip", "_nFilesize": 100, "_sDownloadUrl": "https://gamebanana.com/dl/1918149", "_tsDateAdded": 1700000100, "_bIsArchived": false },
            { "_idRow": 1919999, "_sFile": "archived_test.zip", "_nFilesize": 120, "_sDownloadUrl": "https://gamebanana.com/dl/1919999", "_tsDateAdded": 1700000900, "_bIsArchived": true },
            { "_idRow": 1919962, "_sFile": "full_toggle_ui.zip", "_nFilesize": 200, "_sDownloadUrl": "https://gamebanana.com/dl/1919962", "_tsDateAdded": 1700000500, "_bIsArchived": false }
          ]
        }
        """;

        var detail = GameBananaApiClient.ParseModDetail(detailJson);
        Assert.Equal(3, detail.Files.Count);
        Assert.Equal(1919962, detail.Files[0].Id);
        Assert.Equal(1918149, detail.Files[1].Id);
        Assert.Equal(1919999, detail.Files[2].Id);
    }

    [Fact]
    public void HtmlToPlainText_CleansTagsAndEntities()
    {
        var html = "<p>Hello &amp; Welcome!<br/><ul><li>Toggle 1</li><li>Toggle 2</li></ul></p>";
        var plain = GameBananaApiClient.HtmlToPlainText(html);
        Assert.Contains("Hello & Welcome!", plain);
        Assert.Contains("• Toggle 1", plain);
        Assert.Contains("• Toggle 2", plain);
        Assert.DoesNotContain("<", plain);
    }

    [Fact]
    public async Task DownloadModFileAsync_VerifiesMd5AndWritesMetadata()
    {
        var payload = Encoding.UTF8.GetBytes("mock-mod-archive-bytes");
        var md5 = Convert.ToHexString(MD5.HashData(payload)).ToLowerInvariant();
        var tempPending = Path.Combine(Path.GetTempPath(), "pbmm-gb-dl-" + Guid.NewGuid().ToString("N"));

        try
        {
            using var handler = new StubHttpHandler(payload);
            using var client = new GameBananaApiClient(customHandler: handler);

            var detail = new GbModDetail(
                754070,
                "Ellen Test Mod",
                "https://gamebanana.com/mods/754070",
                "desc",
                "body",
                "Borgwen",
                null,
                "Character Skins",
                "Ellen Joe",
                "1.0",
                1796906931,
                1796906931,
                10,
                100,
                5,
                false,
                false,
                "show",
                [],
                []);

            var file = new GbModFile(1928003, "ellen_test.zip", payload.Length, "https://gamebanana.com/dl/1928003", md5, null, 1796906931, 5, "ok", "clean", false);

            var res = await client.DownloadModFileAsync(detail, file, tempPending);
            Assert.True(res.Md5Verified);
            Assert.True(File.Exists(res.ArchivePath));
            Assert.True(File.Exists(res.MetaPath));

            var staging = new StagingQueueService();
            var items = staging.ScanPendingMods(tempPending);
            Assert.Single(items);
            Assert.Equal("gb-754070", items[0].Id);
            Assert.Equal(PendingModStatus.Pending, items[0].Status);
        }
        finally
        {
            if (Directory.Exists(tempPending)) Directory.Delete(tempPending, recursive: true);
        }
    }

    private sealed class StubHttpHandler(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var msg = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(body)
            };
            msg.Content.Headers.ContentLength = body.Length;
            return Task.FromResult(msg);
        }
    }
}
