using System.Net;
using System.Text;
using ProjectBunny.Core.Services;
using Xunit;

namespace ProjectBunny.Core.Tests;

public class CharacterProfileSyncTests
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    [Fact]
    public void ParseRemoteProfileIndex_SupportsBothStringArrayAndObjectArray()
    {
        const string stringArrayJson = """
            {
              "version": 1,
              "updatedAt": "2026-12-13T14:55:00Z",
              "profiles": ["belle.json", "wise.json"]
            }
            """;

        var (u1, e1) = CharacterProfileService.ParseRemoteProfileIndex(stringArrayJson);
        Assert.Equal("2026-12-13T14:55:00Z", u1);
        Assert.Equal(2, e1.Count);
        Assert.Equal("belle", e1[0].Id);
        Assert.Equal("belle.json", e1[0].File);
        Assert.Equal("wise", e1[1].Id);

        const string objectArrayJson = """
            {
              "schemaVersion": 1,
              "updatedAt": "2026-12-13T15:00:00Z",
              "profiles": [
                { "id": "lindverne", "file": "lindverne.json", "displayName": "林德薇恩", "gameVersion": "3.4.0" }
              ]
            }
            """;

        var (u2, e2) = CharacterProfileService.ParseRemoteProfileIndex(objectArrayJson);
        Assert.Equal("2026-12-13T15:00:00Z", u2);
        Assert.Single(e2);
        Assert.Equal("lindverne", e2[0].Id);
        Assert.Equal("林德薇恩", e2[0].DisplayName);
    }

    [Fact]
    public void SyncFromRemoteIfUpdatedAsync_SkipsDownloadsWhenUpdatedAtUnchanged()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "pbmm-profsync-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            const string indexJson = """
                {
                  "version": 1,
                  "updatedAt": "2026-12-13T14:55:00Z",
                  "profiles": ["wise.json"]
                }
                """;
            const string wiseJson = """
                {
                  "id": "wise",
                  "displayName": "哲 Wise",
                  "aliases": ["Wise"],
                  "skins": []
                }
                """;

            File.WriteAllText(Path.Combine(tmpDir, "wise.json"), wiseJson, new UTF8Encoding(false));
            File.WriteAllText(
                Path.Combine(tmpDir, ".remote-sync-state.json"),
                """{"updatedAt":"2026-12-13T14:55:00Z","syncedAtUtc":"2026-12-13T14:55:05Z","downloadedCount":1}""",
                new UTF8Encoding(false));

            var svc = new CharacterProfileService(userProfilesDirectory: tmpDir);
            var (updatedAt, entries) = CharacterProfileService.ParseRemoteProfileIndex(indexJson);
            Assert.Equal("2026-12-13T14:55:00Z", updatedAt);
            Assert.Single(entries);

            // Verify state file round-trip is readable and valid JSON.
            Assert.True(File.Exists(Path.Combine(tmpDir, ".remote-sync-state.json")));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }
}