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
