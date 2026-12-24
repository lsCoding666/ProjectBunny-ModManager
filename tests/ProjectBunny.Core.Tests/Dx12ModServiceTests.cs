using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class Dx12ModServiceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _gameDir;
    private readonly Dx12ModService _service;

    public Dx12ModServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "pbmm-tests-" + Guid.NewGuid().ToString("N"));
        _gameDir = Path.Combine(_tempRoot, "Game");
        Directory.CreateDirectory(_gameDir);
        File.WriteAllText(Path.Combine(_gameDir, "ZenlessZoneZero.exe"), "stub");
        File.WriteAllText(Path.Combine(_gameDir, "d3d12.dll"), "stub");
        File.WriteAllText(Path.Combine(_gameDir, "d3dx.ini"), """
        [Loader]
        target = ZenlessZoneZero.exe
        [System]
        reserve_direct_draw_slots = 1
        [DX12Gates]
        descriptor_native_palette_views = 1
        [Include]
        """);

        _service = new Dx12ModService(characterCatalogPath: Path.Combine(_tempRoot, "no-catalog.json"));
    }

    [Fact]
    public void InstallEnableConflictAndUninstall_FullLifecycleWorks()
    {
        var zipA = CreateDx12Zip("mod-a.zip", "ellen-skin-a", "Ellen Skin A", "Ellen Joe", "aabb1122");
        var zipB = CreateDx12Zip("mod-b.zip", "ellen-skin-b", "Ellen Skin B", "Ellen Joe", "ccdd3344");
        var zipC = CreateDx12Zip("mod-c.zip", "other-shared-hash", "Shared Hash Mod", "UnknownChar", "ccdd3344");

        var resA = _service.InstallZip(_gameDir, zipA, enableAfterInstall: true);
        Assert.True(resA.Success);
        Assert.Equal("ellen-skin-a", resA.InstalledModId);

        var resB = _service.InstallZip(_gameDir, zipB, enableAfterInstall: true);
        Assert.True(resB.Success);
        Assert.NotNull(resB.DisabledConflicts);
        Assert.Single(resB.DisabledConflicts!); // Same character Ellen Skin A auto-disabled

        var modsAfterB = _service.ListMods(_gameDir);
        Assert.False(modsAfterB.Single(m => m.Id == "ellen-skin-a").Enabled);
        Assert.True(modsAfterB.Single(m => m.Id == "ellen-skin-b").Enabled);

        // Enable mod C with different character but same TextureOverride hash -> must auto-disable mod B!
        var resC = _service.InstallZip(_gameDir, zipC, enableAfterInstall: true);
        Assert.True(resC.Success);
        Assert.NotNull(resC.DisabledConflicts);
        Assert.Single(resC.DisabledConflicts!);

        var modsAfterC = _service.ListMods(_gameDir);
        Assert.False(modsAfterC.Single(m => m.Id == "ellen-skin-b").Enabled);
        Assert.True(modsAfterC.Single(m => m.Id == "other-shared-hash").Enabled);

        // Uninstall mod C removes include and folder.
        var unC = _service.UninstallMod(_gameDir, "other-shared-hash");
        Assert.True(unC.Success);
        Assert.DoesNotContain(_service.ListMods(_gameDir), m => m.Id == "other-shared-hash");
        Assert.False(Directory.Exists(Path.Combine(_gameDir, "DX12ModManager", "mods", "other-shared-hash")));
    }

    [Fact]
    public void UninstallLegacyPortIni_RemovesOnlyPortIniFile()
    {
        var legacyPath = Path.Combine(_gameDir, "port.ini");
        File.WriteAllText(legacyPath, "[TextureOverride_PreSkin_Legacy]\ncs_palette_srv_slot = 2\n");
        Assert.Contains(_service.ListMods(_gameDir), m => m.IsLegacy);

        var res = _service.UninstallMod(_gameDir, "port.ini");
        Assert.True(res.Success);
        Assert.False(File.Exists(legacyPath));
        Assert.True(File.Exists(Path.Combine(_gameDir, "ZenlessZoneZero.exe")));
    }

    [Fact]
    public void UpdateModMetadata_PersistsSourceUrlNotesAndPreview()
    {
        var zipA = CreateDx12Zip("meta-a.zip", "meta-mod-a", "Meta Mod", "Ellen Joe", "aa11bb22");
        _service.InstallZip(_gameDir, zipA, sourceUrl: "https://gamebanana.com/mods/12345");

        var fakeImg = Path.Combine(_tempRoot, "cover.png");
        File.WriteAllBytes(fakeImg, [0x89, 0x50, 0x4E, 0x47]);

        var upd = _service.UpdateModMetadata(_gameDir, "meta-mod-a", name: "Meta Renamed", character: "Ellen Joe", sourceUrl: "https://gamebanana.com/mods/99999", notes: "测试备注", newPreviewImagePath: fakeImg);
        Assert.True(upd.Success);

        var mod = _service.ListMods(_gameDir).Single(m => m.Id == "meta-mod-a");
        Assert.Equal("Meta Renamed", mod.Name);
        Assert.Equal("https://gamebanana.com/mods/99999", mod.SourceUrl);
        Assert.Equal("测试备注", mod.Notes);
        Assert.NotNull(mod.PreviewImagePath);
        Assert.True(File.Exists(mod.PreviewImagePath));
    }

    [Fact]
    public void InstallZip_RejectsPlainDx11Zip()
    {
        var dx11Zip = Path.Combine(_tempRoot, "dx11.zip");
        using (var archive = ZipFile.Open(dx11Zip, ZipArchiveMode.Create))
        {
            AddEntry(archive, "Ellen.ini", "[TextureOverrideBody]\nhash = 11223344\nvb0 = ResourceBody\n");
        }

        Assert.Throws<InvalidOperationException>(() => _service.InstallZip(_gameDir, dx11Zip));
    }

    [Fact]
    public void InstallZip_RejectsMissingReferencedFile()
    {
        var brokenZip = Path.Combine(_tempRoot, "broken.zip");
        using (var archive = ZipFile.Open(brokenZip, ZipArchiveMode.Create))
        {
            var manifest = JsonSerializer.Serialize(new
            {
                format = "project-bunny-dx12",
                id = "broken-mod",
                name = "Broken Mod",
                entry = "port_v2.ini",
                character = "Ellen Joe"
            });
            AddEntry(archive, "dx12-mod.json", manifest);
            AddEntry(archive, "port_v2.ini", "[ResourceTex]\nfilename = missing.dds\n[TextureOverride_PreSkin_A]\ncs_palette_srv_slot = 2\n");
        }

        Assert.Throws<InvalidOperationException>(() => _service.InstallZip(_gameDir, brokenZip));
    }

    [Fact]
    public void SetCaptureMode_AutoSuspendsActiveModsAndSmartRestoresOnExit()
    {
        var zipEllenA = CreateDx12Zip("cap-ellen-a.zip", "cap-ellen-a", "Ellen Old", "Ellen Joe", "aa110001");
        var zipMiyabi = CreateDx12Zip("cap-miyabi.zip", "cap-miyabi", "Miyabi Skin", "Miyabi", "bb220002");
        var zipEllenNew = CreateDx12Zip("cap-ellen-new.zip", "cap-ellen-new", "Ellen New", "Ellen Joe", "aa110099");

        _service.InstallZip(_gameDir, zipEllenA, enableAfterInstall: true);
        _service.InstallZip(_gameDir, zipMiyabi, enableAfterInstall: true);

        // Turn ON capture mode -> suspends both active mods, sets NativePaletteViews=0 and ReserveSlots=0.
        var onRes = _service.SetCaptureMode(_gameDir, enable: true);
        Assert.True(onRes.Success);
        var healthOn = _service.InspectHealth(_gameDir);
        Assert.True(healthOn.IsCaptureModeConfigured);
        Assert.False(healthOn.HasNativePaletteGate);
        Assert.False(healthOn.HasReserveDirectDrawSlots);
        Assert.True(healthOn.HasHuntingEnabled);
        Assert.Equal(0, healthOn.ActiveModCount);
        Assert.Equal(2, healthOn.SuspendedCaptureModCount);
        Assert.All(_service.ListMods(_gameDir), m => Assert.False(m.Enabled));

        // During capture mode, user installs & enables a brand-new Ellen skin to preview.
        _service.InstallZip(_gameDir, zipEllenNew, enableAfterInstall: true);
        Assert.True(_service.ListMods(_gameDir).Single(m => m.Id == "cap-ellen-new").Enabled);

        // Turn OFF capture mode -> restores non-conflicting Miyabi, keeps new Ellen enabled, skips conflicting old Ellen!
        var offRes = _service.SetCaptureMode(_gameDir, enable: false);
        Assert.True(offRes.Success);
        var healthOff = _service.InspectHealth(_gameDir);
        Assert.False(healthOff.IsCaptureModeConfigured);
        Assert.True(healthOff.HasNativePaletteGate);
        Assert.True(healthOff.HasReserveDirectDrawSlots);
        Assert.False(healthOff.HasHuntingEnabled);
        Assert.Equal(0, healthOff.SuspendedCaptureModCount);

        var finalMods = _service.ListMods(_gameDir);
        Assert.True(finalMods.Single(m => m.Id == "cap-miyabi").Enabled);
        Assert.True(finalMods.Single(m => m.Id == "cap-ellen-new").Enabled);
        Assert.False(finalMods.Single(m => m.Id == "cap-ellen-a").Enabled);
    }

    [Fact]
    public void InstallZip_OverwriteExisting_UpdatesAssetsAndPreservesEnabledAndWardrobeState()
    {
        var zipV1 = CreateDx12Zip("astra-v1.zip", "astra-overwrite-v3", "Astra Overwrite Test", "耀嘉音", "1111aaaa");
        var first = _service.InstallZip(_gameDir, zipV1, enableAfterInstall: true);
        Assert.True(first.Success);

        var modDir = Path.Combine(_gameDir, Dx12ModService.StoreFolder, "mods", "astra-overwrite-v3");
        var wardrobePath = Path.Combine(modDir, ".wardrobe.json");
        File.WriteAllText(wardrobePath, """{"variables":{"$Skirt":1}}""");

        var zipV2 = CreateDx12Zip("astra-v2.zip", "astra-overwrite-v3", "Astra Overwrite Test", "耀嘉音", "2222bbbb");

        // Without overwriteExisting, duplicate ID is still rejected.
        Assert.Throws<InvalidOperationException>(() => _service.InstallZip(_gameDir, zipV2, overwriteExisting: false));

        // With overwriteExisting: true, files update in place while preserving enabled status and .wardrobe.json.
        var updated = _service.InstallZip(_gameDir, zipV2, enableAfterInstall: false, overwriteExisting: true);
        Assert.True(updated.Success);
        Assert.Contains("已覆盖更新", updated.Message);
        Assert.True(_service.ListMods(_gameDir).Single(m => m.Id == "astra-overwrite-v3").Enabled);
        Assert.Contains("2222bbbb", File.ReadAllText(Path.Combine(modDir, "port_v2.ini")));
        Assert.True(File.Exists(wardrobePath));
        Assert.Contains("$Skirt", File.ReadAllText(wardrobePath));
    }

    private string CreateDx12Zip(string fileName, string id, string name, string character, string targetHash)
    {
        var zipPath = Path.Combine(_tempRoot, fileName);
        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        var manifest = JsonSerializer.Serialize(new
        {
            format = "project-bunny-dx12",
            id,
            name,
            entry = "port_v2.ini",
            character
        });
        AddEntry(archive, "dx12-mod.json", manifest);
        AddEntry(archive, "port_v2.ini", $"""
        [TextureOverride_PreSkin_Body]
        hash = {targetHash}
        cs_palette_srv_slot = 2
        cs_preskin_command_list = CommandListSkin
        [ResourceBodyTex]
        filename = tex.dds
        """);
        AddEntry(archive, "tex.dds", "DDS ");
        return zipPath;
    }

    [Fact]
    public void CanonicalizeProfile_StripsSharedPostProcessQuadPart_PreservesRealOneBoneQuad()
    {
        var realBody = new CharacterPartProfile(
            "Body",
            "主体 (Body)",
            "d2e39bd7",
            [new PartDrawRange("BodyA", 0, 64986, 1)],
            new PreSkinSignature("0e413398e86f7c2d", "6eba7275", "c5f31d7d", 2, 32, 64));
        var pollutedQuad = new CharacterPartProfile(
            "Part6",
            "配件/部件 (Part6)",
            "a354e7dd",
            [new PartDrawRange("Part6A", 0, 6, 1)],
            new PreSkinSignature("0e413398e86f7c2d", "6eba7275", "c5f31d7d", 2, 32, 64),
            KnownDx11Hashes: ["2e92fc77", "a777d350", "0bfe9433"]);
        var realOneBoneQuad = new CharacterPartProfile(
            "Part8",
            "1-bone 配件 (Part8)",
            "7070e9fb",
            [new PartDrawRange("Part8A", 0, 6, 1)],
            new PreSkinSignature("943a90d03368f560", "9b70df64", "27e4fee7", 2, 4, 64, BoneCount: 1, OriginalVertexCount: 4),
            KnownDx11Hashes: ["0b9bd38f"]);

        var profile = new CharacterProfile(
            "lindverne",
            "林德薇恩",
            ["Lindverne"],
            [new CharacterSkinProfile("default", "默认皮肤", ["default"], "3.4.0", [realBody, pollutedQuad, realOneBoneQuad])]);

        var canonical = CharacterProfileService.CanonicalizeProfile(profile);
        var partIds = canonical.Skins[0].Parts.Select(p => p.PartId).ToList();

        Assert.Contains("Body", partIds);
        Assert.Contains("Part8", partIds);
        Assert.DoesNotContain("Part6", partIds);
        Assert.DoesNotContain(canonical.Skins[0].Parts, p => p.Dx12IbHash == "a354e7dd");
    }

    [Fact]
    public void ExtractFromSkinProbeJson_FiltersSharedPostProcessQuadDraws()
    {
        const string probeJson = """
        {
          "preskins": [
            {
              "id": 0,
              "cs": "0e413398e86f7c2d",
              "position_slot": 0,
              "blend_slot": 1,
              "palette_slot": 2,
              "blend_stride": 32,
              "srvs": [
                { "slot": 0, "hash": "6eba7275", "stride": 40, "elements": 12000 },
                { "slot": 1, "hash": "c5f31d7d", "stride": 32, "elements": 12000 }
              ]
            }
          ],
          "draws": [
            {
              "ib": { "hash": "d2e39bd7", "view_bytes": 130000 },
              "first": 0, "count": 64986, "instances": 1,
              "ps": "1111111111111111", "preskin_id": 0
            },
            {
              "ib": { "hash": "a354e7dd", "view_bytes": 196608 },
              "first": 0, "count": 6, "instances": 1,
              "ps": "2222222222222222", "preskin_id": 0
            },
            {
              "ib": { "hash": "deadbeef", "view_bytes": 196608 },
              "first": 0, "count": 6, "instances": 1,
              "ps": "3333333333333333", "preskin_id": 0
            }
          ],
          "shaders": []
        }
        """;

        var extractor = new FrameProfileExtractorService();
        var result = extractor.ExtractFromSkinProbeJson(probeJson, "test-probe");

        Assert.Single(result.Parts);
        Assert.Equal("d2e39bd7", result.Parts[0].Dx12IbHash);
    }

    [Fact]
    public void SanitizeSharedQuadUncoveredSkipInIni_RemovesPollutedBlockAndPreservesValidOverrides()
    {
        var iniPath = Path.Combine(_tempRoot, "port_v2.ini");
        const string pollutedIni = """
        [TextureOverride_Body_BodyA_3Draw]
        hash = d2e39bd7
        match_indexed_draw = 1
        match_first_index = 0
        match_index_count = 64986
        match_instance_count = 1
        handling = skip
        drawindexed = 64986, 0, 0

        [TextureOverride_Part6_Part6A_UncoveredSkip]
        hash = a354e7dd
        match_indexed_draw = 1
        match_first_index = 0
        match_index_count = 6
        match_instance_count = 1
        handling = skip

        [TextureOverride_Body_BodyB_UncoveredSkip]
        hash = d2e39bd7
        match_indexed_draw = 1
        match_first_index = 64986
        match_index_count = 5760
        match_instance_count = 1
        handling = skip
        """;
        File.WriteAllText(iniPath, pollutedIni, new UTF8Encoding(false));

        var findingsBefore = PortIniValidator.Validate(iniPath);
        Assert.Contains(findingsBefore, f => f.Code == "v3-global-quad-skip");

        var modified = Dx12ModService.SanitizeSharedQuadUncoveredSkipInIni(iniPath);
        Assert.True(modified);
        Assert.False(Dx12ModService.SanitizeSharedQuadUncoveredSkipInIni(iniPath));

        var afterText = File.ReadAllText(iniPath, Encoding.UTF8);
        Assert.DoesNotContain("a354e7dd", afterText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TextureOverride_Part6_Part6A_UncoveredSkip", afterText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("TextureOverride_Body_BodyA_3Draw", afterText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("TextureOverride_Body_BodyB_UncoveredSkip", afterText, StringComparison.OrdinalIgnoreCase);

        var findingsAfter = PortIniValidator.Validate(iniPath);
        Assert.DoesNotContain(findingsAfter, f => f.Code == "v3-global-quad-skip");
    }

    [Fact]
    public void BundledProfiles_ContainZeroPollutedSharedQuadParts()
    {
        var probe = new DirectoryInfo(AppContext.BaseDirectory);
        string? repoProfiles = null;
        for (var i = 0; i < 8 && probe is not null; i++)
        {
            var candidate = Path.Combine(probe.FullName, "profiles");
            if (File.Exists(Path.Combine(candidate, "index.json")))
            {
                repoProfiles = candidate;
                break;
            }
            probe = probe.Parent;
        }

        Assert.NotNull(repoProfiles);
        foreach (var file in Directory.EnumerateFiles(repoProfiles!, "*.json"))
        {
            var name = Path.GetFileName(file);
            if (name.Equals("index.json", StringComparison.OrdinalIgnoreCase)) continue;
            var raw = File.ReadAllText(file, Encoding.UTF8);
            Assert.DoesNotContain("\"a354e7dd\"", raw, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void TranslateDrawBody_Xxmi188PsFilterSlots_RoutesToPbSetTexturesBeforeConditionalDraws()
    {
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pbSlotCmds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CommandListBodyDiffuse",
            "CommandListBodyLightMap",
            "CommandListBodyMaterialMap"
        };

        const string helperCmdBody = """
        if $skintone == 0
            ps-t[FilterDracaeneBodyADiffuse] = ref ResourceBody.Tan
        elif $skintone == 1
            ps-t[FilterDracaeneBodyADiffuse] = ref ResourceBody.Fair
        endif
        """;

        var translatedHelper = ProjectBunny.Core.Services.Converter.V3ScheduleEmitter.TranslateDrawBody(
            helperCmdBody,
            slotMap: null,
            drawRemap: null,
            referenced,
            is3dDrawSection: false,
            useSharedCoreFallbackResources: true,
            pbSlotSettingCmdLists: pbSlotCmds);

        Assert.DoesNotContain("ps-t[", translatedHelper, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"Resource\PB\Diffuse = ref ResourceBody.Tan", translatedHelper);
        Assert.Contains(@"Resource\PB\Diffuse = ref ResourceBody.Fair", translatedHelper);

        const string drawBody = """
        DrawIndexed = 1500, 0, 0
        run = CommandListBodyDiffuse
        ps-t[FilterDracaeneBodyANormalMap] = ref ResourceDracaeneBodyANormalMap
        run = CommandListBodyLightMap
        run = CommandListBodyMaterialMap
        if $dracaeneshoes == 0
        DrawIndexed = 5706, 1500, 0
        endif
        if $sweat == 1
        DrawIndexed = 39573, 7206, 0
        endif
        """;

        var translatedDraw = ProjectBunny.Core.Services.Converter.V3ScheduleEmitter.TranslateDrawBody(
            drawBody,
            slotMap: null,
            drawRemap: null,
            referenced,
            is3dDrawSection: true,
            useSharedCoreFallbackResources: true,
            pbSlotSettingCmdLists: pbSlotCmds);

        Assert.DoesNotContain("ps-t[", translatedDraw, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"Resource\PB\NormalMap = ref ResourceDracaeneBodyANormalMap", translatedDraw);
        var setTexIdx = translatedDraw.IndexOf(@"run = CommandList\PB\SetTextures", StringComparison.Ordinal);
        var firstIfIdx = translatedDraw.IndexOf("if $dracaeneshoes == 0", StringComparison.Ordinal);
        Assert.True(setTexIdx > 0 && setTexIdx < firstIfIdx, "CommandList\\PB\\SetTextures must flush at top-level before conditional DrawIndexed branches.");
        Assert.Contains("ResourceDracaeneBodyANormalMap", referenced);
        Assert.Contains("ResourceBody.Fair", referenced);
        Assert.Contains("ResourceBody.Tan", referenced);
    }

    [Fact]
    public void TranslateDrawBody_PreservesMappedPerSubdrawVb1TexcoordSwaps()
    {
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var vb1Map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ResourceEidredaBodyTexcoord"] = "Resource_Body_Texcoord",
            ["ResourceEidredaChestUVTexcoord"] = "ResourceEidredaChestUVTexcoord",
            ["ResourceEidredaZipUVTexcoord"] = "ResourceEidredaZipUVTexcoord"
        };

        const string drawBody = """
        vb1 = ResourceEidredaBodyTexcoord
        Resource\ZZMI\Diffuse = ref ResourceEidredaBodyADiffuse
        run = CommandList\ZZMI\SetTextures
        drawindexed = 31983, 102714, 0
        if $EidChestPrecision == 1
            vb1 = ResourceEidredaChestUVTexcoord
            Resource\ZZMI\Diffuse = ref ResourceEidredaChestUVDiffuse
            run = CommandList\ZZMI\SetTextures
        else
            vb1 = ResourceEidredaBodyTexcoord
            Resource\ZZMI\Diffuse = ref ResourceEidredaBodyADiffuse
            run = CommandList\ZZMI\SetTextures
        endif
        drawindexed = 345, 134697, 0
        vb1 = ResourceEidredaZipUVTexcoord
        vb1 = ResourceUnknownMissing
        drawindexed = 6261, 546858, 0
        """;

        var translated = ProjectBunny.Core.Services.Converter.V3ScheduleEmitter.TranslateDrawBody(
            drawBody,
            slotMap: null,
            drawRemap: null,
            referenced,
            is3dDrawSection: true,
            useSharedCoreFallbackResources: true,
            vb1RenameMap: vb1Map);

        Assert.Contains("vb1 = Resource_Body_Texcoord", translated);
        Assert.Contains("    vb1 = ResourceEidredaChestUVTexcoord", translated);
        Assert.Contains("    vb1 = Resource_Body_Texcoord", translated);
        Assert.Contains("vb1 = ResourceEidredaZipUVTexcoord", translated);
        Assert.DoesNotContain("ResourceUnknownMissing", translated);
        Assert.DoesNotContain("ResourceEidredaBodyTexcoord", translated);
    }

    [Fact]
    public void TranslateDrawBody_TopLevelDrawOverride_PrunesDuplicateAndEmptySetTextures()
    {
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        const string dupBody = """
        Resource\ZZMI\Diffuse = ref ResourceHairDiffuse
        run = CommandList\ZZMI\SetTextures
        ib = ResourceHairIB
        run = CommandList\ZZMI\SetTextures
        drawindexed = 1200, 0, 0
        """;
        var ibMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ResourceHairIB"] = "Resource_Hair_Index"
        };

        var translatedDup = ProjectBunny.Core.Services.Converter.V3ScheduleEmitter.TranslateDrawBody(
            dupBody,
            slotMap: null,
            drawRemap: null,
            referenced,
            ibRenameMap: ibMap,
            is3dDrawSection: true,
            useSharedCoreFallbackResources: true,
            isTopLevelDrawOverride: true);

        var firstIdx = translatedDup.IndexOf(@"run = CommandList\PB\SetTextures", StringComparison.OrdinalIgnoreCase);
        Assert.True(firstIdx >= 0);
        Assert.Equal(firstIdx, translatedDup.LastIndexOf(@"run = CommandList\PB\SetTextures", StringComparison.OrdinalIgnoreCase));

        const string emptyBody = """
        ib = ResourceHairIB
        run = CommandList\ZZMI\SetTextures
        drawindexed = 1200, 0, 0
        """;
        var translatedEmpty = ProjectBunny.Core.Services.Converter.V3ScheduleEmitter.TranslateDrawBody(
            emptyBody,
            slotMap: null,
            drawRemap: null,
            referenced,
            ibRenameMap: ibMap,
            is3dDrawSection: true,
            useSharedCoreFallbackResources: true,
            isTopLevelDrawOverride: true);

        Assert.DoesNotContain(@"run = CommandList\PB\SetTextures", translatedEmpty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void QuarantineF9ShaderDumpResidue_ArchivesRawF9PairsAndPreservesAuthoredShaderFixes()
    {
        var gameDir = Path.Combine(_tempRoot, "f9-game");
        var sfDir = Path.Combine(gameDir, "ShaderFixes");
        Directory.CreateDirectory(sfDir);

        // 1. Raw F9 dump pairs (.bin + .asm.txt, no .txt / _replace.txt) -> must be quarantined
        File.WriteAllBytes(Path.Combine(sfDir, "001daab473321d6e-ps.bin"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(sfDir, "001daab473321d6e-ps.asm.txt"), "; disasm");
        File.WriteAllBytes(Path.Combine(sfDir, "0348309b4577c6b5-vs.bin"), [4, 5, 6]);
        File.WriteAllText(Path.Combine(sfDir, "0348309b4577c6b5-vs.asm.txt"), "; disasm");
        File.WriteAllText(Path.Combine(sfDir, "PsoResourceSummaryDX12.txt"), "summary");
        File.WriteAllText(Path.Combine(sfDir, "ShaderAnalysis.txt"), "analysis");

        // 2. Authored ASM ShaderFix (.txt + cached .bin + .asm.txt) -> must NOT be quarantined
        File.WriteAllText(Path.Combine(sfDir, "1111222233334444-ps.txt"), "; edited asm");
        File.WriteAllBytes(Path.Combine(sfDir, "1111222233334444-ps.bin"), [7, 8]);
        File.WriteAllText(Path.Combine(sfDir, "1111222233334444-ps.asm.txt"), "; disasm");

        // 3. Authored HLSL ShaderFix (_replace.txt) & standalone precompiled .bin (no .asm.txt) -> must NOT be quarantined
        File.WriteAllText(Path.Combine(sfDir, "5555666677778888-vs_replace.txt"), "// hlsl");
        File.WriteAllBytes(Path.Combine(sfDir, "5555666677778888-vs.bin"), [9]);
        File.WriteAllText(Path.Combine(sfDir, "5555666677778888-vs.asm.txt"), "; disasm");
        File.WriteAllBytes(Path.Combine(sfDir, "9999aaaabbbbcccc-cs.bin"), [10, 11]);

        Assert.Equal(2, Dx12ModService.CountF9ShaderDumpResidue(gameDir));

        var archived = Dx12ModService.QuarantineF9ShaderDumpResidue(gameDir);
        Assert.Equal(2, archived);
        Assert.Equal(0, Dx12ModService.CountF9ShaderDumpResidue(gameDir));

        Assert.False(File.Exists(Path.Combine(sfDir, "001daab473321d6e-ps.bin")));
        Assert.False(File.Exists(Path.Combine(sfDir, "001daab473321d6e-ps.asm.txt")));
        Assert.False(File.Exists(Path.Combine(sfDir, "0348309b4577c6b5-vs.bin")));
        Assert.False(File.Exists(Path.Combine(sfDir, "PsoResourceSummaryDX12.txt")));

        // Authored fixes remain untouched in ShaderFixes
        Assert.True(File.Exists(Path.Combine(sfDir, "1111222233334444-ps.txt")));
        Assert.True(File.Exists(Path.Combine(sfDir, "1111222233334444-ps.bin")));
        Assert.True(File.Exists(Path.Combine(sfDir, "5555666677778888-vs_replace.txt")));
        Assert.True(File.Exists(Path.Combine(sfDir, "5555666677778888-vs.bin")));
        Assert.True(File.Exists(Path.Combine(sfDir, "9999aaaabbbbcccc-cs.bin")));

        var quarantineRoot = Path.Combine(gameDir, Dx12ModService.StoreFolder, "quarantine", "f9-shader-dumps");
        Assert.True(Directory.Exists(quarantineRoot));
        var archiveFolders = Directory.GetDirectories(quarantineRoot);
        Assert.Single(archiveFolders);
        Assert.True(File.Exists(Path.Combine(archiveFolders[0], "001daab473321d6e-ps.bin")));
        Assert.True(File.Exists(Path.Combine(archiveFolders[0], "001daab473321d6e-ps.asm.txt")));
        Assert.True(File.Exists(Path.Combine(archiveFolders[0], "PsoResourceSummaryDX12.txt")));
    }

    [Fact]
    public void SetModKeysLocked_AndForegroundGuard_PersistInD3dxIniAndInspectHealth()
    {
        var gameDir = Path.Combine(_tempRoot, "lock-game");
        Directory.CreateDirectory(gameDir);
        File.WriteAllBytes(Path.Combine(gameDir, GameLauncherService.GameExeName), [0x4D, 0x5A]);
        var fakeV3Dll = new byte[70000];
        fakeV3Dll[0] = (byte)'M';
        fakeV3Dll[1] = (byte)'Z';
        Encoding.Unicode.GetBytes("ProjectBunny-DX12-").CopyTo(fakeV3Dll, 1024);
        Encoding.ASCII.GetBytes("descriptor_native_palette_views").CopyTo(fakeV3Dll, 2048);
        Encoding.Unicode.GetBytes("cs_preskin_command_list").CopyTo(fakeV3Dll, 4096);
        File.WriteAllBytes(Path.Combine(gameDir, "d3d12.dll"), fakeV3Dll);
        File.WriteAllText(
            Path.Combine(gameDir, "d3dx.ini"),
            "[Loader]\r\ntarget = ZenlessZoneZero.exe\r\n[System]\r\nmcp_enabled = 1\r\nreserve_direct_draw_slots = 1\r\n[DX12Gates]\r\ndescriptor_native_palette_views = 1\r\n[Include]\r\n",
            new UTF8Encoding(false));

        var svc = new Dx12ModService();
        var initial = svc.InspectHealth(gameDir);
        Assert.True(initial.IsValid);
        Assert.False(initial.IsModKeysLockedConfigured);
        Assert.False(initial.IsForegroundWindowGuardConfigured);

        var lockRes = svc.SetModKeysLocked(gameDir, locked: true, applyLive: false);
        Assert.True(lockRes.Success);
        var afterLock = svc.InspectHealth(gameDir);
        Assert.True(afterLock.IsModKeysLockedConfigured);
        Assert.True(afterLock.HasNativePaletteGate);

        var fgRes = svc.SetForegroundWindowGuard(gameDir, enabled: true, triggerHotReload: false);
        Assert.True(fgRes.Success);
        var afterFg = svc.InspectHealth(gameDir);
        Assert.True(afterFg.IsForegroundWindowGuardConfigured);
        Assert.True(afterFg.IsModKeysLockedConfigured);

        var unlockRes = svc.SetModKeysLocked(gameDir, locked: false, applyLive: false);
        Assert.True(unlockRes.Success);
        var afterUnlock = svc.InspectHealth(gameDir);
        Assert.False(afterUnlock.IsModKeysLockedConfigured);
        Assert.True(afterUnlock.IsForegroundWindowGuardConfigured);
    }

    [Fact]
    public void SetModEnabled_WhenAutoDisableConflictsDisabled_KeepsConflictingModEnabledAndWarns()
    {
        var gameDir = Path.Combine(_tempRoot, "conflict-toggle-game");
        Directory.CreateDirectory(gameDir);
        File.WriteAllText(Path.Combine(gameDir, GameLauncherService.GameExeName), string.Empty);
        File.WriteAllText(Path.Combine(gameDir, "d3d12.dll"), string.Empty);
        File.WriteAllText(
            Path.Combine(gameDir, "d3dx.ini"),
            "[DX12Gates]\ndescriptor_native_palette_views = 1\n[System]\nreserve_direct_draw_slots = 1\n[Include]\n",
            new UTF8Encoding(false));

        var modA = Path.Combine(gameDir, "DX12ModManager", "mods", "ellen-outfit-a");
        var modB = Path.Combine(gameDir, "DX12ModManager", "mods", "ellen-outfit-b");
        Directory.CreateDirectory(modA);
        Directory.CreateDirectory(modB);
        var sharedBodyIni = "[TextureOverrideBodyA]\nhash = d2e39bd7\nmatch_first_index = 0\nmatch_index_count = 1200\nib = ResourceBodyA\n";
        File.WriteAllText(Path.Combine(modA, "port_v2.ini"), sharedBodyIni);
        File.WriteAllText(Path.Combine(modA, ".package.json"), """{"Name":"Ellen Outfit A","Entry":"port_v2.ini","Character":"艾莲"}""");
        File.WriteAllText(Path.Combine(modB, "port_v2.ini"), sharedBodyIni);
        File.WriteAllText(Path.Combine(modB, ".package.json"), """{"Name":"Ellen Outfit B","Entry":"port_v2.ini","Character":"艾莲"}""");

        var svc = new Dx12ModService();
        Assert.True(svc.SetModEnabled(gameDir, "ellen-outfit-a", enabled: true).Success);

        // With autoDisableConflicts = false, both conflicting mods stay enabled and a warning is surfaced.
        var keepBoth = svc.SetModEnabled(gameDir, "ellen-outfit-b", enabled: true, autoDisableConflicts: false);
        Assert.True(keepBoth.Success);
        Assert.True(keepBoth.DisabledConflicts is null || keepBoth.DisabledConflicts.Count == 0);
        Assert.NotNull(keepBoth.Warnings);
        Assert.Contains(keepBoth.Warnings!, w => w.Contains("潜在冲突", StringComparison.Ordinal));

        var listedAfterKeep = svc.ListMods(gameDir);
        Assert.Equal(2, listedAfterKeep.Count);
        Assert.All(listedAfterKeep, m => Assert.True(m.Enabled));

        // With autoDisableConflicts = true (default), enabling A disables conflicting B.
        Assert.True(svc.SetModEnabled(gameDir, "ellen-outfit-a", enabled: false).Success);
        var autoDisable = svc.SetModEnabled(gameDir, "ellen-outfit-a", enabled: true, autoDisableConflicts: true);
        Assert.True(autoDisable.Success);
        Assert.NotNull(autoDisable.DisabledConflicts);
        Assert.Single(autoDisable.DisabledConflicts!);

        var listedAfterAuto = svc.ListMods(gameDir);
        Assert.True(listedAfterAuto.Single(m => m.Id == "ellen-outfit-a").Enabled);
        Assert.False(listedAfterAuto.Single(m => m.Id == "ellen-outfit-b").Enabled);
    }

    [Fact]
    public void FindConflictingMods_SameCharacterDisjointPartTargets_DoNotConflict()
    {
        var gameDir = Path.Combine(_tempRoot, "disjoint-parts-game");
        Directory.CreateDirectory(gameDir);
        File.WriteAllText(Path.Combine(gameDir, GameLauncherService.GameExeName), string.Empty);
        File.WriteAllText(Path.Combine(gameDir, "d3d12.dll"), string.Empty);
        File.WriteAllText(
            Path.Combine(gameDir, "d3dx.ini"),
            "[DX12Gates]\ndescriptor_native_palette_views = 1\n[System]\nreserve_direct_draw_slots = 1\n[Include]\n",
            new UTF8Encoding(false));

        var bodyMod = Path.Combine(gameDir, "DX12ModManager", "mods", "lindverne-body-only");
        var hairMod = Path.Combine(gameDir, "DX12ModManager", "mods", "lindverne-hair-only");
        Directory.CreateDirectory(bodyMod);
        Directory.CreateDirectory(hairMod);
        File.WriteAllText(Path.Combine(bodyMod, "port_v2.ini"), "[TextureOverrideBodyA]\nhash = d2e39bd7\nmatch_first_index = 0\nib = ResourceBodyA\n");
        File.WriteAllText(Path.Combine(bodyMod, ".package.json"), """{"Name":"Lindverne Body","Entry":"port_v2.ini","Character":"林德薇恩"}""");
        File.WriteAllText(Path.Combine(hairMod, "port_v2.ini"), "[TextureOverrideHairA]\nhash = 951fc08a\nmatch_first_index = 0\nib = ResourceHairA\n");
        File.WriteAllText(Path.Combine(hairMod, ".package.json"), """{"Name":"Lindverne Hair","Entry":"port_v2.ini","Character":"林德薇恩"}""");

        var profilesDir = FindRepoProfilesDirectory();
        var svc = new Dx12ModService(profileService: new CharacterProfileService([profilesDir]));
        Assert.True(svc.SetModEnabled(gameDir, "lindverne-body-only", enabled: true).Success);
        var enableHair = svc.SetModEnabled(gameDir, "lindverne-hair-only", enabled: true, autoDisableConflicts: true);

        Assert.True(enableHair.Success);
        Assert.True(enableHair.DisabledConflicts is null || enableHair.DisabledConflicts.Count == 0);
        var listed = svc.ListMods(gameDir);
        Assert.All(listed, m => Assert.True(m.Enabled));
    }

    [Fact]
    public void FindConflictingMods_SameCharacterWithoutExtractableTargets_FallsBackToConflict()
    {
        var gameDir = Path.Combine(_tempRoot, "fallback-samechar-game");
        Directory.CreateDirectory(gameDir);
        File.WriteAllText(Path.Combine(gameDir, GameLauncherService.GameExeName), string.Empty);
        File.WriteAllText(Path.Combine(gameDir, "d3d12.dll"), string.Empty);
        File.WriteAllText(
            Path.Combine(gameDir, "d3dx.ini"),
            "[DX12Gates]\ndescriptor_native_palette_views = 1\n[System]\nreserve_direct_draw_slots = 1\n[Include]\n",
            new UTF8Encoding(false));

        var modA = Path.Combine(gameDir, "DX12ModManager", "mods", "ellen-opaque-a");
        var modB = Path.Combine(gameDir, "DX12ModManager", "mods", "ellen-opaque-b");
        Directory.CreateDirectory(modA);
        Directory.CreateDirectory(modB);
        File.WriteAllText(Path.Combine(modA, "port_v2.ini"), "[Constants]\nglobal $x = 1\n");
        File.WriteAllText(Path.Combine(modA, ".package.json"), """{"Name":"Ellen Opaque A","Entry":"port_v2.ini","Character":"艾莲"}""");
        File.WriteAllText(Path.Combine(modB, "port_v2.ini"), "[TextureOverrideBodyA]\nhash = d2e39bd7\nib = ResourceBodyA\n");
        File.WriteAllText(Path.Combine(modB, ".package.json"), """{"Name":"Ellen Opaque B","Entry":"port_v2.ini","Character":"艾莲"}""");

        var svc = new Dx12ModService();
        Assert.True(svc.SetModEnabled(gameDir, "ellen-opaque-a", enabled: true).Success);
        var enableB = svc.SetModEnabled(gameDir, "ellen-opaque-b", enabled: true, autoDisableConflicts: true);

        Assert.True(enableB.Success);
        Assert.NotNull(enableB.DisabledConflicts);
        Assert.Single(enableB.DisabledConflicts!);
        var listed = svc.ListMods(gameDir);
        Assert.False(listed.Single(m => m.Id == "ellen-opaque-a").Enabled);
        Assert.True(listed.Single(m => m.Id == "ellen-opaque-b").Enabled);
    }

    [Fact]
    public void EnsureSharedCoreFiles_PbCensorFormat99RequiresSquareLinearMaterialMapOnPsT7()
    {
        var gameDir = Path.Combine(_tempRoot, "censor-core-game");
        Directory.CreateDirectory(gameDir);

        Dx12ModService.EnsureSharedCoreFiles(gameDir);

        var coreIniPath = Path.Combine(gameDir, Dx12ModService.CoreIniRelativePath);
        Assert.True(File.Exists(coreIniPath));
        var coreIni = File.ReadAllText(coreIniPath);

        var format99BranchIdx = coreIni.IndexOf("elif ps-t5->format == 99", StringComparison.OrdinalIgnoreCase);
        Assert.True(format99BranchIdx >= 0, "pb_core.ini must contain the ps-t5->format == 99 censor branch.");

        var nextEndifIdx = coreIni.IndexOf("endif", format99BranchIdx, StringComparison.OrdinalIgnoreCase);
        Assert.True(nextEndifIdx > format99BranchIdx);
        var branchSlice = coreIni[format99BranchIdx..nextEndifIdx];

        Assert.Contains("ps-t7->width >= 64", branchSlice, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ps-t7->width == ps-t7->height", branchSlice, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ps-t7->array == 1", branchSlice, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ps-t7->format == 98", branchSlice, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("$pb_censor = 1", branchSlice, StringComparison.OrdinalIgnoreCase);
    }

    private static string FindRepoProfilesDirectory()
    {
        foreach (var seed in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrWhiteSpace(seed) || !Directory.Exists(seed)) continue;
            var cur = new DirectoryInfo(seed);
            while (cur is not null)
            {
                var candidate = Path.Combine(cur.FullName, "profiles");
                if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "lindverne.json")))
                {
                    return candidate;
                }
                cur = cur.Parent;
            }
        }
        throw new DirectoryNotFoundException("Could not locate repo profiles/ directory.");
    }

    private static void AddEntry(ZipArchive archive, string path, string content)
    {
        var entry = archive.CreateEntry(path);
        using var sw = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        sw.Write(content);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
