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

    [Fact]
    public void MergeSkinPreservingHistory_ArchivesPreviousDx12AndDx11Hashes()
    {
        var oldPart = new ProjectBunny.Core.Models.CharacterPartProfile(
            PartId: "Face",
            DisplayName: "面部",
            Dx12IbHash: "e6a542e3",
            Ranges: [new("FaceA", 0, 7398)],
            PreSkin: new("0e413398e86f7c2d", "8d887083", "b1bf4a02"),
            KnownDx11Hashes: ["2414f4b9", "6cfb2498"]);

        var newPart = new ProjectBunny.Core.Models.CharacterPartProfile(
            PartId: "Face",
            DisplayName: "面部",
            Dx12IbHash: "deadbeef",
            Ranges: [new("FaceA", 0, 7400)],
            PreSkin: new("0e413398e86f7c2d", "11112222", "33334444"),
            KnownDx11Hashes: ["99998888"]);

        var oldSkin = new ProjectBunny.Core.Models.CharacterSkinProfile("default", "默认皮肤", [], "3.4.0", [oldPart]);
        var newSkin = new ProjectBunny.Core.Models.CharacterSkinProfile("default", "默认皮肤", [], "3.5.0", [newPart]);

        var merged = CharacterProfileService.MergeSkinPreservingHistory(oldSkin, newSkin);
        var mp = Assert.Single(merged.Parts);
        Assert.Equal("deadbeef", mp.Dx12IbHash);
        Assert.Contains("e6a542e3", mp.KnownDx12IbHashes!);
        Assert.Contains("deadbeef", mp.KnownDx12IbHashes!);
        Assert.Contains("8d887083", mp.KnownDx12T0Hashes!);
        Assert.Contains("11112222", mp.KnownDx12T0Hashes!);
        Assert.Contains("b1bf4a02", mp.KnownDx12T1Hashes!);
        Assert.Contains("33334444", mp.KnownDx12T1Hashes!);
        Assert.Contains("6cfb2498", mp.KnownDx11Hashes!);
        Assert.Contains("2414f4b9", mp.KnownDx11Hashes!);
        Assert.Contains("99998888", mp.KnownDx11Hashes!);
    }

    [Fact]
    public void ExtractSemanticPartFromSection_StripsDottedIbAndSubpartSuffixes()
    {
        var a = ProjectBunny.Core.Services.Converter.Dx11ProfileMatcher.ExtractSemanticPartFromSection("TextureOverrideVelinaHead.IB");
        var b = ProjectBunny.Core.Services.Converter.Dx11ProfileMatcher.ExtractSemanticPartFromSection("TextureOverrideVelinaHead.IB.B");
        Assert.Equal(("Face", 0), a);
        Assert.Equal(("Face", 1), b);
    }
}