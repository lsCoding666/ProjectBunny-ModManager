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

    [Fact]
    public void ExtractFromSkinProbeJson_ExtractsSkinnedPartsFaceFiltersBaselineDiffAndPaletteProducer()
    {
        var probeJson = """
        {
          "schema": "projectbunny.dx12.skin_probe.v1",
          "probe_id": 7,
          "status": { "state": "ready", "native_palette_views": true },
          "preskins": [
            {
              "id": 0,
              "cs": "0e413398e86f7c2d",
              "uav": { "slot": 0, "hash": "uav00001", "bytes": 255960, "stride": 40, "elements": 6399 },
              "srvs": [
                { "slot": 0, "hash": "ef795d3c", "bytes": 255960, "stride": 40, "elements": 6399, "dynamic": false },
                { "slot": 1, "hash": "d78207b5", "bytes": 204768, "stride": 32, "elements": 6399, "dynamic": false },
                { "slot": 2, "hash": "a6fb1745", "bytes": 6528, "stride": 64, "elements": 102, "dynamic": true }
              ],
              "inferred": { "position_slot": 0, "blend_slot": 1, "blend_stride": 32, "palette_slot": 2, "recommended_shader": "generic_lbs_skin_dx12.cso" },
              "palette_producer": { "cs": "cafe1234567890ab", "groups": [2, 1, 1], "uav_slot": 0 },
              "dx11_hashes": { "vlr": ["93b3c078"], "blend": ["6fe5c40e"] }
            },
            {
              "id": 1,
              "cs": "0e413398e86f7c2d",
              "uav": { "slot": 0, "hash": "uav00002", "bytes": 104040, "stride": 40, "elements": 2601 },
              "srvs": [
                { "slot": 0, "hash": "9e54487d", "bytes": 104040, "stride": 40, "elements": 2601, "dynamic": false },
                { "slot": 1, "hash": "cf85dd14", "bytes": 83232, "stride": 32, "elements": 2601, "dynamic": false },
                { "slot": 2, "hash": "3d4029dd", "bytes": 1024, "stride": 64, "elements": 16, "dynamic": false }
              ],
              "inferred": { "position_slot": 0, "blend_slot": 1, "blend_stride": 32, "palette_slot": 2 }
            },
            {
              "id": 2,
              "cs": "943a90d03368f560",
              "uav": { "slot": 0, "hash": "uav00003", "bytes": 28040, "stride": 40, "elements": 701 },
              "srvs": [
                { "slot": 0, "hash": "c6b1da0b", "bytes": 28040, "stride": 40, "elements": 701, "dynamic": false },
                { "slot": 1, "hash": "412c4f1f", "bytes": 2804, "stride": 4, "elements": 701, "dynamic": false },
                { "slot": 2, "hash": "89b7b2b0", "bytes": 4352, "stride": 64, "elements": 68, "dynamic": false }
              ],
              "inferred": { "position_slot": 0, "blend_slot": 1, "blend_stride": 4, "palette_slot": 2, "recommended_shader": "generic_1bone_skin_dx12.cso" }
            },
            {
              "id": 3,
              "cs": "0e413398e86f7c2d",
              "uav": { "slot": 0, "hash": "uav00004", "bytes": 40000, "stride": 40, "elements": 1000 },
              "srvs": [
                { "slot": 0, "hash": "npct0000", "bytes": 40000, "stride": 40, "elements": 1000 },
                { "slot": 1, "hash": "npct1111", "bytes": 32000, "stride": 32, "elements": 1000 }
              ],
              "inferred": { "position_slot": 0, "blend_slot": 1, "blend_stride": 32, "palette_slot": 2 }
            }
          ],
          "draws": [
            { "ib": { "hash": "dcc95f63" }, "first": 0, "count": 1512, "instances": 1, "ps": "9f1b977b924fa1f7", "preskin_id": null },
            { "ib": { "hash": "npcib000" }, "first": 0, "count": 9000, "instances": 1, "ps": "36b2c3c37e57ca47", "preskin_id": 3 },
            { "ib": { "hash": "8ad20694" }, "first": 0, "count": 26007, "instances": 1, "ps": "bf3b7f0e7c4b31bf", "preskin_id": 0 },
            { "ib": { "hash": "8ad20694" }, "first": 0, "count": 26007, "instances": 1, "ps": "36b2c3c37e57ca47", "preskin_id": 0, "dx11_ib_hashes": ["73757570"], "dx11_vb1_hashes": ["882cf302"], "dx11_textures": [ { "slot": 3, "hashes": ["be85f061"] } ] },
            { "ib": { "hash": "3728223e" }, "first": 0, "count": 7206, "instances": 1, "ps": "2be89314d8642787", "preskin_id": 1, "dx11_textures": [ { "slot": 3, "hashes": ["d394bc13"] } ] },
            { "ib": { "hash": "3728223e" }, "first": 0, "count": 7206, "instances": 1, "ps": "cad3db915e063bfa", "preskin_id": 1 },
            { "ib": { "hash": "3728223e" }, "first": 7206, "count": 2394, "instances": 1, "ps": "2be89314d8642787", "preskin_id": 1 },
            { "ib": { "hash": "8cbed758" }, "first": 0, "count": 4104, "instances": 1, "ps": "f1daca099b1e665c", "preskin_id": 2 }
          ],
          "shader_layouts": {
            "bf3b7f0e7c4b31bf": { "source": "psv0", "srv_texture2d_slots": [] },
            "36b2c3c37e57ca47": { "source": "psv0", "srv_texture2d_slots": [0, 2, 3, 4, 5, 6, 8] },
            "2be89314d8642787": { "source": "psv0", "srv_texture2d_slots": [0, 2, 3, 4, 5] },
            "cad3db915e063bfa": { "source": "psv0", "srv_texture2d_slots": [0, 2, 3] },
            "f1daca099b1e665c": { "source": "psv0", "srv_texture2d_slots": [] }
          }
        }
        """;

        var baselineJson = """
        {
          "draws": [
            { "ib": { "hash": "npcib000" }, "first": 0, "count": 9000 }
          ]
        }
        """;

        var extractor = new FrameProfileExtractorService(new CharacterProfileService(userProfilesDirectory: Path.Combine(_tempRoot, "profiles-probe")));
        var result = extractor.ExtractFromSkinProbeJson(probeJson, "yuzuha-probe.json", baselineJson);

        Assert.Equal(8, result.TotalDrawCalls);
        Assert.Equal(1, result.FilteredOutNonSkinned);
        Assert.Equal(1, result.FilteredOutByBaselineDiff);
        Assert.Equal(3, result.Parts.Count);

        var body = result.Parts.Single(p => p.Dx12IbHash == "8ad20694");
        Assert.Equal("Body", body.SuggestedPartId);
        Assert.Equal("36b2c3c37e57ca47", body.MainPixelShader); // Phase 2 PSV0 picks rich PBR pass over empty depth pass!
        Assert.Equal("ef795d3c", body.PreSkin?.T0PositionHash);
        Assert.Equal("d78207b5", body.PreSkin?.T1BlendHash);
        Assert.Equal(32, body.PreSkin?.BlendStride);
        Assert.Contains("73757570", body.KnownDx11Hashes!);
        Assert.Contains("6fe5c40e", body.KnownDx11VbHashes!);
        Assert.Contains("93b3c078", body.KnownDx11VbHashes!);
        Assert.Contains("882cf302", body.KnownDx11VbHashes!);
        Assert.Contains("be85f061", body.KnownDx11TextureHashes!["ps-t3"]);

        var bodyProfile = body.ToPartProfile("Legs");
        Assert.Equal("Legs", bodyProfile.PartId);
        Assert.Contains("73757570", bodyProfile.KnownDx11Hashes!);
        Assert.Contains("be85f061", bodyProfile.KnownDx11TextureHashes!["ps-t3"]);

        var face = result.Parts.Single(p => p.Dx12IbHash == "3728223e");
        Assert.Equal("Face", face.SuggestedPartId);
        Assert.True(face.IsAutoClassifiedFace);
        Assert.Equal(2, face.Ranges.Count);
        Assert.Contains("d394bc13", face.KnownDx11TextureHashes!["ps-t3"]);
        // Analytical VLR fallback from OriginalVertexCount (2601 verts -> computed even without dx11_hashes.vlr in JSON!)
        Assert.NotEmpty(face.KnownDx11VbHashes!);
        Assert.Contains(result.DetectedShaderFilters, f => f.ShaderHash == "2be89314d8642787" && f.FilterIndex == 3);
        Assert.Contains(result.DetectedShaderFilters, f => f.ShaderHash == "cad3db915e063bfa" && f.FilterIndex == 4);

        var shadow = result.Parts.Single(p => p.Dx12IbHash == "8cbed758");
        Assert.Equal("FaceShadow", shadow.SuggestedPartId);
        Assert.Equal(4, shadow.PreSkin?.BlendStride);

        Assert.Contains(result.Notes, n => n.Contains("cafe1234567890ab", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ExtractFromSkinProbeJson_AutoDerivesMaterialGroupFromVanillaPsT3Hashes()
    {
        var probeJson = """
        {
          "preskins": [
            {
              "id": 0,
              "cs": "0e413398e86f7c2d",
              "uav": { "slot": 0, "hash": "uavbody1", "bytes": 40000, "stride": 40, "elements": 1000 },
              "srvs": [
                { "slot": 0, "hash": "aa112233", "bytes": 40000, "stride": 40, "elements": 1000 },
                { "slot": 1, "hash": "bb445566", "bytes": 32000, "stride": 32, "elements": 1000 },
                { "slot": 2, "hash": "cc778899", "bytes": 6400, "stride": 64, "elements": 100 }
              ],
              "inferred": { "position_slot": 0, "blend_slot": 1, "blend_stride": 32, "palette_slot": 2 }
            }
          ],
          "draws": [
            { "ib": { "hash": "99887766" }, "first": 0, "count": 1000, "instances": 1, "ps": "36b2c3c37e57ca47", "preskin_id": 0, "dx11_textures": [ { "slot": 3, "hashes": ["aaaa1111"] } ] },
            { "ib": { "hash": "99887766" }, "first": 1000, "count": 2000, "instances": 1, "ps": "36b2c3c37e57ca47", "preskin_id": 0, "dx11_textures": [ { "slot": 3, "hashes": ["bbbb2222"] } ] },
            { "ib": { "hash": "99887766" }, "first": 3000, "count": 500, "instances": 1, "ps": "36b2c3c37e57ca47", "preskin_id": 0, "dx11_textures": [ { "slot": 3, "hashes": ["bbbb2222"] } ] }
          ],
          "shader_layouts": {
            "36b2c3c37e57ca47": { "source": "psv0", "srv_texture2d_slots": [0, 2, 3, 4, 5, 6] }
          }
        }
        """;

        var extractor = new FrameProfileExtractorService(new CharacterProfileService(userProfilesDirectory: Path.Combine(_tempRoot, "profiles-matgrp")));
        var result = extractor.ExtractFromSkinProbeJson(probeJson, "matgrp-probe.json");

        var body = Assert.Single(result.Parts);
        Assert.Equal(3, body.Ranges.Count);
        Assert.Equal("BodyA", body.Ranges[0].MaterialGroup);
        Assert.Equal("BodyB", body.Ranges[1].MaterialGroup);
        Assert.Equal("BodyB", body.Ranges[2].MaterialGroup);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }
}
