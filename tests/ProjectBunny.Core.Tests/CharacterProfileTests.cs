using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class CharacterProfileTests : IDisposable
{
    private readonly string _tempRoot;

    public CharacterProfileTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "pbmm-profile-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public void ScanMatcher_UsesProfileOrderAndOriginalPartScoring()
    {
        var svc = new CharacterProfileService(userProfilesDirectory: Path.Combine(_tempRoot, "profiles"));
        var body = new CharacterPartProfile("Body", "Body", "AAAABBBB", [],
            new PreSkinSignature("", "CCCCDDDD", ""), Dx12Vb1Hash: "11112222");
        var skin = new CharacterSkinProfile("default", "Default", [], "1", [body]);
        var first = new CharacterProfile("first", "First", [], [skin]);
        var second = first with
        {
            Id = "second",
            Skins = [skin with { Parts = [body with { Dx12IbHash = "33334444" }] }]
        };
        CharacterProfile[] profiles = [first, second];
        var matcher = new CharacterProfileService.ScanMatcher(profiles);
        var ini = "[TextureOverrideA]\nhash = 33334444\n[TextureOverrideB]\nhash = aaaabbbb";
        Assert.Equal("first", matcher.Identify(ini)?.CharacterId);
        Assert.Equal("second", matcher.Identify("[TextureOverrideA]\nhash = 33334444")?.CharacterId);
        Assert.Null(matcher.Identify("[TextureOverrideA]\nhash = abcdef12"));
        Assert.Null(matcher.Identify(string.Empty));

        ini += "\n[TextureOverrideC]\nhash = 11112222\nmatch_cs_t0_hash = ccccdddd";
        var result = matcher.Identify(ini);
        Assert.NotNull(result);
        Assert.Equal(7, result.MatchScore);
        Assert.Equal("first", result.CharacterId);
        Assert.Equal(new[] { "Body" }, result.MatchedPartIds);
        Assert.Equal(JsonSerializer.Serialize(svc.IdentifyModSkin(ini, profiles)), JsonSerializer.Serialize(result));
        Assert.Equal("second", new CharacterProfileService.ScanMatcher([second]).Identify(ini)?.CharacterId);
    }

    [Fact]
    public void ScanMatcher_ScoresEveryOwnerOfASharedHashAndKeepsSkinOrder()
    {
        var part = new CharacterPartProfile("Body", "Body", "1234abcd", []);
        var skin = new CharacterSkinProfile("default", "Default", [], "1", [part]);
        var hair = part with { PartId = "Hair", Dx12IbHash = "", Dx12Vb1Hash = "1234ABCD" };
        var stronger = skin with { SkinId = "alt", Parts = [part, hair] };
        CharacterProfile[] profiles =
        [
            new("first", "First", [], [skin]),
            new("second", "Second", [], [skin, stronger, stronger with { SkinId = "tie" }])
        ];

        var matcher = new CharacterProfileService.ScanMatcher(profiles);
        const string ini = "[TextureOverrideBody]\nhash = 1234abcd";
        var result = matcher.Identify(ini);
        Assert.NotNull(result);
        Assert.Equal("second", result.CharacterId);
        Assert.Equal("alt", result.SkinId);
        Assert.Equal(6, result.MatchScore);
        Assert.Equal(new[] { "Body", "Hair" }, result.MatchedPartIds);
        Assert.Null(matcher.Identify("[TextureOverrideBody_UncoveredSkip]\nhash = 1234abcd"));
    }

    [Theory]
    [InlineData("hash = 1234ABCD")]
    [InlineData("match_cs_t0_hash = 0123456789abcdef")]
    public void ScanMatcher_FindsVb1AndPreSkinWithoutIb(string target)
    {
        var part = new CharacterPartProfile("Hair", "Hair", "", [],
            new PreSkinSignature("", "0123456789ABCDEF", ""), Dx12Vb1Hash: "1234abcd");
        var skin = new CharacterSkinProfile("alt", "Alt", [], "1", [part]);
        var profile = new CharacterProfile("test", "Test", [], [skin]);
        var matcher = new CharacterProfileService.ScanMatcher([profile]);
        Assert.Equal("alt", matcher.Identify("[TextureOverrideA]\n" + target)?.SkinId);
    }

    [Fact]
    public void BundledRemielleProfile_LoadsDefaultSkinAndIdentifiesRemielleMod()
    {
        var svc = new CharacterProfileService(userProfilesDirectory: Path.Combine(_tempRoot, "user-profiles"));
        var remielle = svc.GetProfile("remielle");
        Assert.NotNull(remielle);
        Assert.Equal("蕾米埃尔", remielle!.DisplayName);

        var defaultSkin = svc.GetSkin("蕾米埃尔", "default");
        Assert.NotNull(defaultSkin);
        Assert.Equal("空羽呢喃（默认皮肤）", defaultSkin!.DisplayName);
        Assert.Contains(defaultSkin.Parts, p => p.PartId == "Hair" && p.Dx12IbHash == "06cbb285");
        Assert.Contains(defaultSkin.Parts, p => p.PartId == "Body" && p.Dx12IbHash == "8d2e74dd");
        Assert.Contains(defaultSkin.Parts, p => p.PartId == "Legs" && p.Dx12IbHash == "232c24fa");
        Assert.Contains(defaultSkin.Parts, p => p.PartId == "Wings" && p.Dx12IbHash == "b37e3b59");

        var sampleIni = """
        [TextureOverride_PreSkin_RemielleBody]
        hash = 58dc44f8
        cs_hash = 0e413398e86f7c2d
        match_cs_t0_hash = 58dc44f8
        match_cs_t1_hash = 28cc3003
        cs_palette_srv_slot = 2
        [TextureOverride_RemielleBodyDraw]
        hash = 8d2e74dd
        match_first_index = 0
        match_index_count = 59094
        """;

        var match = svc.IdentifyModSkin(sampleIni);
        Assert.NotNull(match);
        Assert.Equal("remielle", match!.CharacterId);
        Assert.Equal("default", match.SkinId);
        Assert.Contains("Body", match.MatchedPartIds);
    }

    [Fact]
    public void AllEightBuiltInProfiles_LoadCleanlyAndRoundTripImportExport()
    {
        var userDir = Path.Combine(_tempRoot, "user-profiles");
        var svc = new CharacterProfileService(userProfilesDirectory: userDir);
        var entries = svc.LoadAllProfileEntries();

        string[] expectedIds = ["remielle", "hoshimi-miyabi", "belle", "ellen-joe", "eldreda", "lindverne", "yixuan", "robin"];
        foreach (var id in expectedIds)
        {
            var found = entries.FirstOrDefault(e => e.Profile.Id == id);
            Assert.NotNull(found);
            Assert.NotEmpty(found!.Profile.Skins);
            Assert.All(found.Profile.Skins, s => Assert.NotEmpty(s.Parts));
        }

        var exported = svc.ExportProfileJson("remielle", Path.Combine(_tempRoot, "remielle-export.json"));
        Assert.True(File.Exists(exported));
        var reimported = svc.ImportProfileJson(exported);
        Assert.Equal("remielle", reimported.Id);
    }

    [Fact]
    public void ExtractAndSaveSkin_AppendsSecondSkinWithoutOverwritingDefault()
    {
        var profileDir = Path.Combine(_tempRoot, "profiles");
        var svc = new CharacterProfileService(
            searchDirectories: [profileDir],
            userProfilesDirectory: profileDir);

        var skin1Ini = """
        [TextureOverride_PreSkin_BodyA]
        hash = 58dc44f8
        cs_hash = 0e413398e86f7c2d
        match_cs_t0_hash = 58dc44f8
        match_cs_t1_hash = 28cc3003
        cs_preskin_output_resource = Resource_BodyA_SkinnedOut
        [TextureOverride_BodyADraw]
        hash = 8d2e74dd
        match_first_index = 0
        match_index_count = 59094
        vb0 = ref Resource_BodyA_SkinnedOut
        """;
        var skin2Ini = """
        [TextureOverride_PreSkin_BodyA]
        hash = 11223344
        cs_hash = 0e413398e86f7c2d
        match_cs_t0_hash = 11223344
        match_cs_t1_hash = 55667788
        cs_preskin_output_resource = Resource_BodyA_SkinnedOut
        [TextureOverride_BodyADraw]
        hash = 99aabbcc
        match_first_index = 0
        match_index_count = 41000
        vb0 = ref Resource_BodyA_SkinnedOut
        """;

        var skin1 = svc.ExtractSkinFromIni(skin1Ini, "default", "空羽呢喃", "3.4.0");
        var skin2 = svc.ExtractSkinFromIni(skin2Ini, "summer", "夏日泳装", "3.5.0");

        svc.SaveExtractedSkin("remielle", "蕾米埃尔", skin1);
        svc.SaveExtractedSkin("remielle", "蕾米埃尔", skin2);

        var reloaded = svc.GetProfile("remielle");
        Assert.NotNull(reloaded);
        Assert.Equal(2, reloaded!.Skins.Count);
        Assert.NotNull(svc.GetSkin("remielle", "default"));
        Assert.NotNull(svc.GetSkin("remielle", "summer"));
    }

    [Fact]
    public void SameCharacterDifferentOfficialSkins_CoexistWithoutConflict()
    {
        var profileDir = Path.Combine(_tempRoot, "profiles");
        var profileSvc = new CharacterProfileService(
            searchDirectories: [profileDir],
            userProfilesDirectory: profileDir);

        var skin1 = new CharacterSkinProfile(
            "default", "默认皮肤", ["default"], "3.4.0",
            [new CharacterPartProfile("Body", "Body", "8d2e74dd", [new PartDrawRange("BodyA", 0, 59094)])]);
        var skin2 = new CharacterSkinProfile(
            "summer", "夏日皮肤", ["summer"], "3.5.0",
            [new CharacterPartProfile("Body", "Body", "99aabbcc", [new PartDrawRange("BodyA", 0, 41000)])]);
        profileSvc.SaveExtractedSkin("remielle", "蕾米埃尔", skin1);
        profileSvc.SaveExtractedSkin("remielle", "蕾米埃尔", skin2);

        var gameDir = Path.Combine(_tempRoot, "Game");
        Directory.CreateDirectory(gameDir);
        File.WriteAllText(Path.Combine(gameDir, "ZenlessZoneZero.exe"), "stub");
        File.WriteAllText(Path.Combine(gameDir, "d3d12.dll"), "stub");
        File.WriteAllText(Path.Combine(gameDir, "d3dx.ini"), "[System]\nreserve_direct_draw_slots = 1\n[DX12Gates]\ndescriptor_native_palette_views = 1\n[Include]\n");

        var modSvc = new Dx12ModService(
            characterCatalogPath: Path.Combine(_tempRoot, "no-catalog.json"),
            profileService: profileSvc);

        var zipDefault = CreateZip("rem-default.zip", "rem-default", "Remielle Default Mod", "蕾米埃尔", "8d2e74dd");
        var zipSummer = CreateZip("rem-summer.zip", "rem-summer", "Remielle Summer Mod", "蕾米埃尔", "99aabbcc");

        var r1 = modSvc.InstallZip(gameDir, zipDefault, enableAfterInstall: true);
        var r2 = modSvc.InstallZip(gameDir, zipSummer, enableAfterInstall: true);

        Assert.True(r1.Success);
        Assert.True(r2.Success);
        Assert.True(r2.DisabledConflicts is null || r2.DisabledConflicts.Count == 0);

        var list = modSvc.ListMods(gameDir);
        Assert.True(list.Single(m => m.Id == "rem-default").Enabled);
        Assert.True(list.Single(m => m.Id == "rem-summer").Enabled);
        Assert.Equal("default", list.Single(m => m.Id == "rem-default").SkinId);
        Assert.Equal("summer", list.Single(m => m.Id == "rem-summer").SkinId);
    }

    [Fact]
    public void DifferentCharactersSharingAccessoryIbHashWithDistinctRanges_DoNotConflict()
    {
        var profileDir = Path.Combine(_tempRoot, "profiles-cross");
        var profileSvc = new CharacterProfileService(
            searchDirectories: [profileDir],
            userProfilesDirectory: profileDir);

        var gameDir = Path.Combine(_tempRoot, "GameCross");
        Directory.CreateDirectory(gameDir);
        File.WriteAllText(Path.Combine(gameDir, "ZenlessZoneZero.exe"), "stub");
        File.WriteAllText(Path.Combine(gameDir, "d3d12.dll"), "stub");
        File.WriteAllText(Path.Combine(gameDir, "d3dx.ini"), "[System]\nreserve_direct_draw_slots = 1\n[DX12Gates]\ndescriptor_native_palette_views = 1\n[Include]\n");

        var modSvc = new Dx12ModService(
            characterCatalogPath: Path.Combine(_tempRoot, "no-catalog.json"),
            profileService: profileSvc);

        // Pulchra Part4 (0/2358 + 2358/60) vs Lucy Part4 (0/2148 + 2148/270) sharing IB hash `d553a64f`, distinct PreSkin t0/t1.
        var pulchraIni = """
            [TextureOverride_PreSkin_Part4]
            hash = 1111aaaa
            cs_hash = 0e413398e86f7c2d
            match_cs_t0_hash = 1111aaaa
            match_cs_t1_hash = 1111bbbb
            cs_preskin_command_list = CommandList_PreSkin_Part4

            [TextureOverride_Part4_A_Draw]
            hash = d553a64f
            match_indexed_draw = 1
            match_first_index = 0
            match_index_count = 2358
            handling = skip
            drawindexed = 2358, 0, 0

            [TextureOverride_Part4_B_Draw]
            hash = d553a64f
            match_indexed_draw = 1
            match_first_index = 2358
            match_index_count = 60
            handling = skip
            drawindexed = 60, 2358, 0
            """;

        var lucyIni = """
            [TextureOverride_PreSkin_Part4]
            hash = 2222aaaa
            cs_hash = 0e413398e86f7c2d
            match_cs_t0_hash = 2222aaaa
            match_cs_t1_hash = 2222bbbb
            cs_preskin_command_list = CommandList_PreSkin_Part4

            [TextureOverride_Part4_A_Draw]
            hash = d553a64f
            match_indexed_draw = 1
            match_first_index = 0
            match_index_count = 2148
            handling = skip
            drawindexed = 2148, 0, 0

            [TextureOverride_Part4_B_Draw]
            hash = d553a64f
            match_indexed_draw = 1
            match_first_index = 2148
            match_index_count = 270
            handling = skip
            drawindexed = 270, 2148, 0
            """;

        var zipPulchra = CreateZipWithIni("pulchra.zip", "pulchra-mod", "Pulchra Mod", "波可娜", pulchraIni);
        var zipLucy = CreateZipWithIni("lucy.zip", "lucy-mod", "Lucy Mod", "露西", lucyIni);

        var r1 = modSvc.InstallZip(gameDir, zipPulchra, enableAfterInstall: true);
        var r2 = modSvc.InstallZip(gameDir, zipLucy, enableAfterInstall: true);

        Assert.True(r1.Success);
        Assert.True(r2.Success);
        Assert.True(r2.DisabledConflicts is null || r2.DisabledConflicts.Count == 0);

        var list = modSvc.ListMods(gameDir);
        Assert.True(list.Single(m => m.Id == "pulchra-mod").Enabled);
        Assert.True(list.Single(m => m.Id == "lucy-mod").Enabled);
    }

    [Fact]
    public void SameCharacterDifferentSkinsSharingSkinGuardedFacePureTex_CoexistWithoutConflict_WhileUnguardedStillConflicts()
    {
        var profileDir = Path.Combine(_tempRoot, "profiles-guarded");
        var profileSvc = new CharacterProfileService(
            searchDirectories: [profileDir],
            userProfilesDirectory: profileDir);

        var skinDefault = new CharacterSkinProfile(
            "default", "默认皮肤", ["default"], "3.4.0",
            [
                new CharacterPartProfile("Body", "Body", "8d2e74dd", [new PartDrawRange("BodyA", 0, 59094)]),
                new CharacterPartProfile("Face", "Face", "f1c077d0", [new PartDrawRange("FaceA", 0, 7116)])
            ]);
        var skinOutfit = new CharacterSkinProfile(
            "night", "黑夜魅影", ["night"], "3.4.0",
            [
                new CharacterPartProfile("Body", "Body", "6ece1c79", [new PartDrawRange("BodyA", 0, 64626)]),
                new CharacterPartProfile("Face", "Face", "f1c077d0", [new PartDrawRange("FaceA", 0, 7116)])
            ]);
        profileSvc.SaveExtractedSkin("remielle", "蕾米埃尔", skinDefault);
        profileSvc.SaveExtractedSkin("remielle", "蕾米埃尔", skinOutfit);

        var gameDir = Path.Combine(_tempRoot, "GameGuarded");
        Directory.CreateDirectory(gameDir);
        File.WriteAllText(Path.Combine(gameDir, "ZenlessZoneZero.exe"), "stub");
        File.WriteAllText(Path.Combine(gameDir, "d3d12.dll"), "stub");
        File.WriteAllText(Path.Combine(gameDir, "d3dx.ini"), "[System]\nreserve_direct_draw_slots = 1\n[DX12Gates]\ndescriptor_native_palette_views = 1\n[Include]\n");

        var modSvc = new Dx12ModService(
            characterCatalogPath: Path.Combine(_tempRoot, "no-catalog.json"),
            profileService: profileSvc);

        string BuildSkinIni(string bodyPreSkinHash, string bodyDrawHash, int bodyCount, bool wrapWithGuard)
        {
            var raw = $$"""
                [Constants]
                global $active = 0

                [Present]
                post $active = 0

                [CommandList_PreSkin_Body]
                run = CustomShader_Body_Skin

                [TextureOverride_PreSkin_Body]
                hash = {{bodyPreSkinHash}}
                cs_hash = 0e413398e86f7c2d
                match_cs_t0_hash = {{bodyPreSkinHash}}
                cs_preskin_command_list = CommandList_PreSkin_Body

                [TextureOverride_Body_BodyA_1Draw]
                hash = {{bodyDrawHash}}
                match_indexed_draw = 1
                match_first_index = 0
                match_index_count = {{bodyCount}}
                handling = skip
                drawindexed = {{bodyCount}}, 0, 0

                [TextureOverride_Face_FaceA_1PureTex]
                hash = f1c077d0
                match_indexed_draw = 1
                match_first_index = 0
                match_index_count = 7116
                handling = skip
                $active = 1
                run = CommandList\PB\SetTextures
                drawindexed = 7116, 0, 0
                """;
            return wrapWithGuard
                ? ProjectBunny.Core.Services.ConverterV4.Emit.V4IniCodeGenerator.ApplySkinActiveGuardToPureTex(raw)
                : raw;
        }

        // 1. Both mods guarded via `$pb_skin_active == 1` -> MUST coexist without conflict!
        var guardedDefault = BuildSkinIni("58dc44f8", "8d2e74dd", 59094, wrapWithGuard: true);
        var guardedOutfit = BuildSkinIni("14148d98", "6ece1c79", 64626, wrapWithGuard: true);
        Assert.Contains("allow_duplicate_hash = true", guardedDefault);
        Assert.Contains("if $pb_skin_active == 1", guardedDefault);
        Assert.Contains("$pb_skin_active = $pb_skin_seen", guardedDefault);
        Assert.Contains("post $pb_skin_seen = 0", guardedDefault);

        var zipDef = CreateZipWithIni("rem-def-guarded.zip", "rem-def-g", "Remielle Default Guarded", "蕾米埃尔", guardedDefault);
        var zipOut = CreateZipWithIni("rem-out-guarded.zip", "rem-out-g", "Remielle Outfit Guarded", "蕾米埃尔", guardedOutfit);

        var r1 = modSvc.InstallZip(gameDir, zipDef, enableAfterInstall: true);
        var r2 = modSvc.InstallZip(gameDir, zipOut, enableAfterInstall: true);
        Assert.True(r1.Success);
        Assert.True(r2.Success);
        Assert.True(r2.DisabledConflicts is null || r2.DisabledConflicts.Count == 0);

        var list = modSvc.ListMods(gameDir);
        Assert.True(list.Single(m => m.Id == "rem-def-g").Enabled);
        Assert.True(list.Single(m => m.Id == "rem-out-g").Enabled);

        // 2. Legacy unguarded distinct-skin mod WITH its own PreSkin: enabling auto-upgrades its Face PureTex in-place & coexists!
        var unguardedOutfitWithPreSkin = BuildSkinIni("9911aa22", "6ece1c79", 64626, wrapWithGuard: false);
        var zipLegacyAuto = CreateZipWithIni("rem-out-legacy.zip", "rem-out-legacy", "Remielle Outfit Legacy", "蕾米埃尔", unguardedOutfitWithPreSkin);
        // Disable `rem-out-g` first so `rem-out-legacy` only meets `rem-def-g` (different skin).
        modSvc.SetModEnabled(gameDir, "rem-out-g", false);
        var rLegacy = modSvc.InstallZip(gameDir, zipLegacyAuto, enableAfterInstall: true);
        Assert.True(rLegacy.Success);
        Assert.True(rLegacy.DisabledConflicts is null || rLegacy.DisabledConflicts.Count == 0);
        var upgradedText = File.ReadAllText(Path.Combine(gameDir, "DX12ModManager", "mods", "rem-out-legacy", "port_v2.ini"));
        Assert.Contains("if $pb_skin_active == 1", upgradedText);

        // 3. Distinct-skin mod with passive Hair `_Flag_` probe (`$active1 = 1`) MUST NOT conflict with another skin's Hair PureTex!
        var skinPool = new CharacterSkinProfile(
            "pool", "影池独舞", ["pool"], "3.4.0",
            [
                new CharacterPartProfile("Body", "Body", "82dc6e53", [new PartDrawRange("BodyA", 0, 56736)]),
                new CharacterPartProfile("Hair", "Hair", "06cbb285", [new PartDrawRange("HairA", 0, 16590)])
            ]);
        profileSvc.SaveExtractedSkin("remielle", "蕾米埃尔", skinPool);
        var poolIni = """
            [Constants]
            global $active1 = 0
            [Present]
            post $active1 = 0
            [CommandList_PreSkin_Body]
            run = CustomShader_Body_Skin
            [TextureOverride_PreSkin_Body]
            hash = 3b9d61a0
            cs_hash = 0e413398e86f7c2d
            match_cs_t0_hash = 3b9d61a0
            cs_preskin_command_list = CommandList_PreSkin_Body
            [TextureOverride_Body_BodyA_1Draw]
            hash = 82dc6e53
            match_indexed_draw = 1
            match_first_index = 0
            match_index_count = 56736
            handling = skip
            drawindexed = 56736, 0, 0
            [TextureOverride_Hair_Flag_1_r0]
            hash = 06cbb285
            match_indexed_draw = 1
            match_first_index = 0
            match_index_count = 16590
            $active1 = 1
            """;
        var zipPool = CreateZipWithIni("rem-pool.zip", "rem-pool", "Remielle Pool", "蕾米埃尔", poolIni);
        var rPool = modSvc.InstallZip(gameDir, zipPool, enableAfterInstall: true);
        Assert.True(rPool.Success);
        Assert.True(rPool.DisabledConflicts is null || rPool.DisabledConflicts.Count == 0);

        // 4. Negative control: unguarded Face-only mod WITHOUT PreSkin cannot be skin-guarded and MUST still conflict!
        var faceOnlyIni = """
            [TextureOverride_Face_FaceA_1PureTex]
            hash = f1c077d0
            match_indexed_draw = 1
            match_first_index = 0
            match_index_count = 7116
            handling = skip
            run = CommandList\PB\SetTextures
            drawindexed = 7116, 0, 0
            """;
        var zipFaceOnly = CreateZipWithIni("rem-face-only.zip", "rem-face-only", "Remielle Face Only", "蕾米埃尔", faceOnlyIni);
        var rFaceOnly = modSvc.InstallZip(gameDir, zipFaceOnly, enableAfterInstall: true);
        Assert.True(rFaceOnly.Success);
        Assert.NotNull(rFaceOnly.DisabledConflicts);
        Assert.NotEmpty(rFaceOnly.DisabledConflicts!);
    }

    private string CreateZipWithIni(string fileName, string id, string name, string character, string iniContent)
    {
        var zipPath = Path.Combine(_tempRoot, fileName);
        if (File.Exists(zipPath)) File.Delete(zipPath);
        using var zip = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create);
        var manifest = $$"""
            {
              "format": "project-bunny-dx12",
              "id": "{{id}}",
              "name": "{{name}}",
              "character": "{{character}}",
              "entry": "port_v2.ini"
            }
            """;
        using (var w = new StreamWriter(zip.CreateEntry("dx12-mod.json").Open())) w.Write(manifest);
        using (var w = new StreamWriter(zip.CreateEntry("port_v2.ini").Open())) w.Write(iniContent);
        return zipPath;
    }

    [Fact]
    public void ZzzCharacterRegistry_UnifiesChineseAndEnglishModGroupsAndProfiles()
    {
        var belleFromEn = ZzzCharacterRegistry.Resolve("Belle");
        var belleFromZh = ZzzCharacterRegistry.Resolve("铃");
        var belleFromTypo = ZzzCharacterRegistry.Resolve("玲");
        Assert.NotNull(belleFromEn);
        Assert.Equal("belle", belleFromEn!.Id);
        Assert.Equal(belleFromEn.Id, belleFromZh?.Id);
        Assert.Equal(belleFromEn.Id, belleFromTypo?.Id);
        Assert.Equal("铃", belleFromEn.GetDisplayName(isEnglish: false));
        Assert.Equal("Belle", belleFromEn.GetDisplayName(isEnglish: true));

        var robin = ZzzCharacterRegistry.Resolve("robin");
        Assert.NotNull(robin);
        Assert.Equal("知更鸟", robin!.NameZh);
        Assert.Equal("Robin", robin.NameEn);

        // Two mods packaged as "Belle" vs "铃" must unify to CharacterId = "belle" and Character = "铃".
        var gameDir = Path.Combine(_tempRoot, "GameUnified");
        Directory.CreateDirectory(gameDir);
        File.WriteAllText(Path.Combine(gameDir, "ZenlessZoneZero.exe"), "stub");
        File.WriteAllText(Path.Combine(gameDir, "d3d12.dll"), "stub");
        File.WriteAllText(Path.Combine(gameDir, "d3dx.ini"), "[System]\nreserve_direct_draw_slots = 1\n[DX12Gates]\ndescriptor_native_palette_views = 1\n[Include]\n");

        var zip1 = CreateZip("belle-en.zip", "belle-en", "Belle Mod EN", "Belle", "0c982fc6");
        var zip2 = CreateZip("belle-zh.zip", "belle-zh", "Belle Mod ZH", "铃", "0c982fc6");

        var profileSvc = new CharacterProfileService(userProfilesDirectory: Path.Combine(_tempRoot, "no-user"));
        var modSvc = new Dx12ModService(characterCatalogPath: Path.Combine(_tempRoot, "no-cat.json"), profileService: profileSvc);
        Assert.True(modSvc.InstallZip(gameDir, zip1, enableAfterInstall: false).Success);
        Assert.True(modSvc.InstallZip(gameDir, zip2, enableAfterInstall: false).Success);

        var mods = modSvc.ListMods(gameDir);
        Assert.Equal(2, mods.Count);
        Assert.All(mods, m =>
        {
            Assert.Equal("belle", m.CharacterId);
            Assert.Equal("铃", m.Character);
        });
    }

    private string CreateZip(string fileName, string id, string name, string character, string ibHash)
    {
        var path = Path.Combine(_tempRoot, fileName);
        using var z = ZipFile.Open(path, ZipArchiveMode.Create);
        AddEntry(z, "dx12-mod.json", JsonSerializer.Serialize(new
        {
            format = "project-bunny-dx12",
            id,
            name,
            entry = "port_v2.ini",
            character
        }));
        AddEntry(z, "port_v2.ini", $"[TextureOverride_PreSkin_Body]\ncs_palette_srv_slot = 2\n[TextureOverride_BodyDraw]\nhash = {ibHash}\nmatch_first_index = 0\nmatch_index_count = 100\n");
        return path;
    }

    private static void AddEntry(ZipArchive archive, string name, string content)
    {
        var e = archive.CreateEntry(name);
        using var s = e.Open();
        var bytes = Encoding.UTF8.GetBytes(content);
        s.Write(bytes, 0, bytes.Length);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }
}
