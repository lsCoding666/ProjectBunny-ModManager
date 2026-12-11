using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class FrameProfileExtractorTests : IDisposable
{
    private readonly string _tempRoot;

    public FrameProfileExtractorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "pbmm-frame-extract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public void ExtractFromCapture_FiltersNonSkinnedClassifiesFaceAndAppliesBaselineDiff()
    {
        var capDir = Path.Combine(_tempRoot, "FA-target");
        var deduped = Path.Combine(capDir, "deduped");
        Directory.CreateDirectory(deduped);
        File.WriteAllText(Path.Combine(deduped, "aabb1122-BC7.dds"), "DDS");

        var logLines = new[]
        {
            // Background static draw (no producer_cs -> must be filtered out)
            """{"func":"BindIA","call_index":10,"pso":"p1","role":"IB","hash":"bg111111","start_index":0,"index_count":50000,"ps":"bgps000000000000"}""",
            """{"func":"DrawIndexedInstanced","call_index":10,"pso":"p1","instance_count":1}""",
            // Shared NPC skinned draw (will be removed by baseline diff)
            """{"func":"BindResource","call_index":15,"cs":"0e413398e86f7c2d","bind":"compute_cbv_srv_uav","dispatch_id":1,"kind":"SRV","reg":0,"hash":"npc00000"}""",
            """{"func":"BindIA","call_index":16,"pso":"p2","role":"IB","hash":"npc11111","start_index":0,"index_count":12000,"ps":"mainps0000000000"}""",
            """{"func":"BindIA","call_index":16,"pso":"p2","role":"VB","slot":0,"producer_cs":"0e413398e86f7c2d","producer_call_index":15}""",
            """{"func":"DrawIndexedInstanced","call_index":16,"pso":"p2","instance_count":1}""",
            // Character Body (4-bone, main pass + shadow pass duplicate)
            """{"func":"BindResource","call_index":20,"cs":"0e413398e86f7c2d","bind":"compute_cbv_srv_uav","dispatch_id":2,"kind":"SRV","reg":0,"hash":"bodyt000","structure_byte_stride":40}""",
            """{"func":"BindResource","call_index":20,"cs":"0e413398e86f7c2d","bind":"compute_cbv_srv_uav","dispatch_id":2,"kind":"SRV","reg":1,"hash":"bodyt111","structure_byte_stride":32}""",
            """{"func":"BindIA","call_index":21,"pso":"p3","role":"IB","hash":"bodyib00","start_index":0,"index_count":48000,"ps":"-"}""",
            """{"func":"BindIA","call_index":21,"pso":"p3","role":"VB","slot":0,"producer_cs":"0e413398e86f7c2d","producer_call_index":20}""",
            """{"func":"DrawIndexedInstanced","call_index":21,"pso":"p3","instance_count":1}""",
            """{"func":"BindIA","call_index":22,"pso":"p4","role":"IB","hash":"bodyib00","start_index":0,"index_count":48000,"ps":"36b2c3c37e57ca47"}""",
            """{"func":"BindIA","call_index":22,"pso":"p4","role":"VB","slot":0,"producer_cs":"0e413398e86f7c2d","producer_call_index":20}""",
            """{"func":"BindResource","call_index":22,"pso":"p4","draw_id":5,"kind":"SRV","reg":3,"dim":"TEXTURE2D","hash":"aabb1122"}""",
            """{"func":"DrawIndexedInstanced","call_index":22,"pso":"p4","instance_count":1}""",
            // Character Face (auto-classified by face PS)
            """{"func":"BindResource","call_index":30,"cs":"0e413398e86f7c2d","bind":"compute_cbv_srv_uav","dispatch_id":3,"kind":"SRV","reg":0,"hash":"facet000","structure_byte_stride":40}""",
            """{"func":"BindResource","call_index":30,"cs":"0e413398e86f7c2d","bind":"compute_cbv_srv_uav","dispatch_id":3,"kind":"SRV","reg":1,"hash":"facet111","structure_byte_stride":32}""",
            """{"func":"BindIA","call_index":31,"pso":"p5","role":"IB","hash":"faceib00","start_index":0,"index_count":8200,"ps":"2be89314d8642787"}""",
            """{"func":"BindIA","call_index":31,"pso":"p5","role":"VB","slot":0,"producer_cs":"0e413398e86f7c2d","producer_call_index":30}""",
            """{"func":"DrawIndexedInstanced","call_index":31,"pso":"p5","instance_count":1}"""
        };
        File.WriteAllLines(Path.Combine(capDir, "log.jsonl"), logLines);

        // Baseline capture containing shared NPC IB
        var baseDir = Path.Combine(_tempRoot, "FA-base");
        Directory.CreateDirectory(baseDir);
        File.WriteAllLines(Path.Combine(baseDir, "log.jsonl"),
        [
            """{"func":"BindIA","call_index":1,"pso":"p2","role":"IB","hash":"npc11111","start_index":0,"index_count":12000}"""
        ]);

        var extractor = new FrameProfileExtractorService(new CharacterProfileService(userProfilesDirectory: Path.Combine(_tempRoot, "profiles")));
        var result = extractor.ExtractFromCaptureDirectory(capDir, baseDir);

        Assert.Equal(5, result.TotalDrawCalls);
        Assert.Equal(1, result.FilteredOutNonSkinned);
        Assert.Equal(1, result.FilteredOutByBaselineDiff);
        Assert.Equal(2, result.Parts.Count);

        var body = result.Parts.Single(p => p.Dx12IbHash == "bodyib00");
        Assert.Equal("Body", body.SuggestedPartId);
        Assert.Equal("bodyt000", body.PreSkin?.T0PositionHash);
        Assert.Equal("bodyt111", body.PreSkin?.T1BlendHash);
        Assert.NotNull(body.DiffuseDdsPath);

        var face = result.Parts.Single(p => p.Dx12IbHash == "faceib00");
        Assert.Equal("Face", face.SuggestedPartId);
        Assert.True(face.IsAutoClassifiedFace);
        Assert.Contains(result.DetectedShaderFilters, f => f.ShaderHash == "2be89314d8642787" && f.FilterIndex == 3);
    }

    [Fact]
    public void MergeAndSaveCapturedSkin_PreservesExistingDx11HashesAndAppendsMissingParts()
    {
        var profileDir = Path.Combine(_tempRoot, "profiles");
        var profileSvc = new CharacterProfileService(searchDirectories: [profileDir], userProfilesDirectory: profileDir);

        // Seed an existing skin with curated KnownDx11Hashes for Body only
        profileSvc.SaveExtractedSkin(
            "robin",
            "Robin",
            new CharacterSkinProfile(
                "default",
                "默认皮肤",
                ["default"],
                "3.4.0",
                [
                    new CharacterPartProfile(
                        "Body", "主体 (Body)", "66dbb8d8",
                        [new PartDrawRange("BodyA", 0, 62316)],
                        new PreSkinSignature("0e413398e86f7c2d", "ae898e7b", "df93f66c"),
                        KnownDx11Hashes: ["e7d37ae7"])
                ]));

        var extractor = new FrameProfileExtractorService(profileSvc);
        var merged = extractor.MergeAndSaveCapturedSkin(
            "robin",
            "Robin",
            "default",
            "默认皮肤",
            "3.4.0",
            [
                new CharacterPartProfile("Body", "主体 (Body)", "66dbb8d8", [new PartDrawRange("BodyA", 0, 62316)], new PreSkinSignature("0e413398e86f7c2d", "ae898e7b", "df93f66c")),
                new CharacterPartProfile("Face", "面部/妆容 (Face)", "face9999", [new PartDrawRange("FaceA", 0, 8100)], null)
            ]);

        var skin = Assert.Single(merged.Skins);
        Assert.Equal(2, skin.Parts.Count);
        var body = skin.Parts.Single(p => p.Dx12IbHash == "66dbb8d8");
        Assert.Contains("e7d37ae7", body.KnownDx11Hashes!); // Preserved!
        Assert.Contains(skin.Parts, p => p.PartId == "Face" && p.Dx12IbHash == "face9999"); // Appended!
    }

    [Fact]
    public void MergeAndSaveCapturedSkin_ReplaceMode_RemovesStalePartsWhilePreservingMatchingDx11AndUnicodeSkinId()
    {
        var profileDir = Path.Combine(_tempRoot, "profiles-replace");
        var profileSvc = new CharacterProfileService(searchDirectories: [profileDir], userProfilesDirectory: profileDir);

        // Seed default skin with wrong paid-skin Body + shared Hair with curated DX11 hash
        profileSvc.SaveExtractedSkin(
            "yixuan",
            "仪玄",
            new CharacterSkinProfile(
                "default",
                "默认皮肤",
                ["default"],
                "3.4.0",
                [
                    new CharacterPartProfile("Body", "主体 (Body)", "e86cea62", [new PartDrawRange("BodyA", 0, 48399)], null),
                    new CharacterPartProfile("Hair", "头发 (Hair)", "06775445", [new PartDrawRange("HairA", 0, 21816)], null, KnownDx11Hashes: ["dx11hair"])
                ]));

        var extractor = new FrameProfileExtractorService(profileSvc);
        var replaced = extractor.MergeAndSaveCapturedSkin(
            "yixuan",
            "仪玄",
            "default",
            "默认皮肤",
            "3.4.0",
            [
                new CharacterPartProfile("Body", "主体 (Body)", "904f87bc", [new PartDrawRange("BodyA", 0, 49641)], null),
                new CharacterPartProfile("Hair", "头发 (Hair)", "06775445", [new PartDrawRange("HairA", 0, 21816)], null)
            ],
            replaceExistingParts: true);

        var defaultSkin = replaced.Skins.Single(s => s.SkinId == "default");
        Assert.Equal(2, defaultSkin.Parts.Count);
        Assert.DoesNotContain(defaultSkin.Parts, p => p.Dx12IbHash == "e86cea62");
        Assert.Contains(defaultSkin.Parts, p => p.PartId == "Body" && p.Dx12IbHash == "904f87bc");
        var hair = defaultSkin.Parts.Single(p => p.Dx12IbHash == "06775445");
        Assert.Contains("dx11hair", hair.KnownDx11Hashes!);

        // Chinese skinId must NOT collapse to "unknown"
        var paidSaved = extractor.MergeAndSaveCapturedSkin(
            "yixuan",
            "仪玄",
            "墨形影踪",
            "墨形影踪",
            "3.4.0",
            [new CharacterPartProfile("Body", "主体 (Body)", "e86cea62", [new PartDrawRange("BodyA", 0, 48399)], null)],
            replaceExistingParts: true);
        Assert.Contains(paidSaved.Skins, s => s.SkinId == "墨形影踪");
        Assert.DoesNotContain(paidSaved.Skins, s => s.SkinId == "unknown");
    }

    [Fact]
    public void SetProbeSkipHashes_MountsHiddenProbeIniAndCleansUpCompletely()
    {
        var gameDir = Path.Combine(_tempRoot, "GameProbe");
        Directory.CreateDirectory(gameDir);
        File.WriteAllText(Path.Combine(gameDir, "ZenlessZoneZero.exe"), "stub");
        File.WriteAllText(Path.Combine(gameDir, "d3d12.dll"), "stub");
        File.WriteAllText(Path.Combine(gameDir, "d3dx.ini"), "[System]\nreserve_direct_draw_slots = 1\n[DX12Gates]\ndescriptor_native_palette_views = 1\n[Include]\n");

        var svc = new Dx12ModService(characterCatalogPath: Path.Combine(_tempRoot, "no-cat.json"));
        var resOn = svc.SetProbeSkipHashes(gameDir, ["5a206ef9"], triggerHotReload: false);
        Assert.True(resOn.Success);

        var probeFile = Path.Combine(gameDir, Dx12ModService.ProbeSkipRelativePath);
        Assert.True(File.Exists(probeFile));
        var probeText = File.ReadAllText(probeFile);
        Assert.Contains("shader_model = ps_6_0", probeText);
        Assert.Contains("CheckTextureOverride = ib", probeText);
        Assert.Contains("hash = 5a206ef9", probeText);
        Assert.Contains("handling = skip", probeText);
        Assert.Contains(@"DX12ModManager\probe-skip.ini", File.ReadAllText(Path.Combine(gameDir, "d3dx.ini")));
        // Probe ini must NOT pollute the user's installed mod list!
        Assert.Empty(svc.ListMods(gameDir));

        var resOff = svc.SetProbeSkipHashes(gameDir, [], triggerHotReload: false);
        Assert.True(resOff.Success);
        Assert.False(File.Exists(probeFile));
        Assert.DoesNotContain(@"probe-skip.ini", File.ReadAllText(Path.Combine(gameDir, "d3dx.ini")));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }
}
