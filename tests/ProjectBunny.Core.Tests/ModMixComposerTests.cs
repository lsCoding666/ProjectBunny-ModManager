using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class ModMixComposerTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _gameDir;
    private readonly CharacterProfileService _profileSvc;
    private readonly Dx12ModService _modSvc;
    private readonly ModMixComposerService _mixSvc;

    public ModMixComposerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "pbmm-mix-tests-" + Guid.NewGuid().ToString("N"));
        _gameDir = Path.Combine(_tempRoot, "Game");
        Directory.CreateDirectory(_gameDir);
        File.WriteAllText(Path.Combine(_gameDir, "ZenlessZoneZero.exe"), "stub");
        File.WriteAllText(Path.Combine(_gameDir, "d3d12.dll"), "stub");
        File.WriteAllText(Path.Combine(_gameDir, "d3dx.ini"), "[System]\nreserve_direct_draw_slots = 1\n[DX12Gates]\ndescriptor_native_palette_views = 1\n[Include]\n");

        var profileDir = Path.Combine(_tempRoot, "profiles");
        _profileSvc = new CharacterProfileService(userProfilesDirectory: profileDir);
        // Add a synthetic second skin for Remielle to verify cross-skin rejection.
        _profileSvc.SaveExtractedSkin(
            "remielle",
            "蕾米埃尔",
            new CharacterSkinProfile(
                "summer",
                "夏日泳装",
                ["summer"],
                "3.5.0",
                [new CharacterPartProfile("Body", "Body", "99aabbcc", [new PartDrawRange("BodyA", 0, 41000)])]));

        _modSvc = new Dx12ModService(characterCatalogPath: Path.Combine(_tempRoot, "no-catalog.json"), profileService: _profileSvc);
        _mixSvc = new ModMixComposerService(_modSvc, _profileSvc);
    }

    [Fact]
    public void CreateMix_CombinesPartsFromSameSkinWithIsolatedNamespacesAndPassesDiagnose()
    {
        var modAIni = """
        [Constants]
        global $active = 0
        global persist $HairCL = 1

        [KeyHairCL]
        key = alt i
        type = cycle
        $HairCL = 0,1

        [Resource_HairPos]
        filename = meshes\hair_pos.buf
        [Resource_HairTex]
        filename = tex\hair.dds
        [Resource_Hair_SkinnedOut]
        type = RWBuffer
        compute_scope = command_list
        compute_full_write = 1

        [CommandList_PreSkin_Hair]
        cs-t0 = Resource_HairPos
        cs-u0 = Resource_Hair_SkinnedOut
        dispatch = 100, 1, 1

        [TextureOverride_PreSkin_Hair]
        hash = 4313e19a
        cs_hash = 0e413398e86f7c2d
        match_cs_t0_hash = 4313e19a
        match_cs_t1_hash = ed260e07
        cs_palette_srv_slot = 2
        cs_preskin_output_resource = Resource_Hair_SkinnedOut
        cs_preskin_command_list = CommandList_PreSkin_Hair

        [TextureOverride_HairDraw]
        hash = 06cbb285
        match_first_index = 0
        match_index_count = 16590
        vb0 = ref Resource_Hair_SkinnedOut
        if $HairCL == 1
            ps-t3 = Resource_HairTex
        endif
        drawindexed = 16590, 0, 0
        """;

        var modBIni = """
        [Constants]
        global $active = 0
        global persist $SuitCL = 0

        [KeySuitCL]
        key = alt k
        type = cycle
        $SuitCL = 0,1

        [Resource_BodyPos]
        filename = meshes\body_pos.buf
        [Resource_BodyTex]
        filename = tex\body.dds
        [Resource_Body_SkinnedOut]
        type = RWBuffer
        compute_scope = command_list
        compute_full_write = 1

        [CommandList_PreSkin_Body]
        cs-t0 = Resource_BodyPos
        cs-u0 = Resource_Body_SkinnedOut
        dispatch = 200, 1, 1

        [TextureOverride_PreSkin_Body]
        hash = 58dc44f8
        cs_hash = 0e413398e86f7c2d
        match_cs_t0_hash = 58dc44f8
        match_cs_t1_hash = 28cc3003
        cs_palette_srv_slot = 2
        cs_preskin_output_resource = Resource_Body_SkinnedOut
        cs_preskin_command_list = CommandList_PreSkin_Body

        [TextureOverride_BodyDraw]
        hash = 8d2e74dd
        match_first_index = 0
        match_index_count = 59094
        vb0 = ref Resource_Body_SkinnedOut
        if $SuitCL == 0
            ps-t3 = Resource_BodyTex
        endif
        drawindexed = 59094, 0, 0
        """;

        var zipA = CreateZipWithAssets("rem-a.zip", "rem-seraphic", "Seraphic Sin", "蕾米埃尔", modAIni,
            new Dictionary<string, string> { ["meshes/hair_pos.buf"] = "POS", ["tex/hair.dds"] = "DDS" });
        var zipB = CreateZipWithAssets("rem-b.zip", "rem-racequeen", "Race Queen", "蕾米埃尔", modBIni,
            new Dictionary<string, string> { ["meshes/body_pos.buf"] = "POS", ["tex/body.dds"] = "DDS" });

        _modSvc.InstallZip(_gameDir, zipA, enableAfterInstall: true);
        _modSvc.InstallZip(_gameDir, zipB, enableAfterInstall: false);

        var mixRes = _mixSvc.CreateMix(
            _gameDir,
            "remielle",
            "default",
            new Dictionary<string, string>
            {
                ["Hair"] = "rem-seraphic",
                ["Body"] = "rem-racequeen"
            },
            "蕾米埃尔 头发+赛车服混搭",
            enableAfterCreate: true);

        Assert.True(mixRes.Success);
        Assert.False(string.IsNullOrWhiteSpace(mixRes.InstalledModId));

        var diagSvc = new ModDiagnosticService(_modSvc, _profileSvc);
        var diag = diagSvc.Diagnose(_gameDir, mixRes.InstalledModId!);
        Assert.Equal(0, diag.ErrorCount);
        Assert.NotNull(diag.MatchedSkin);
        Assert.Contains("Hair", diag.MatchedSkin!.MatchedPartIds);
        Assert.Contains("Body", diag.MatchedSkin.MatchedPartIds);

        var mixIni = File.ReadAllText(Path.Combine(_gameDir, "DX12ModManager", "mods", mixRes.InstalledModId!, "port_v2.ini"));
        Assert.Contains("global persist $m1_HairCL = 1", mixIni);
        Assert.Contains("global persist $m2_SuitCL = 0", mixIni);
        Assert.Contains(@"assets\m1\meshes\hair_pos.buf", mixIni);
        Assert.Contains(@"assets\m2\meshes\body_pos.buf", mixIni);
    }

    [Fact]
    public void CreateMix_RejectsCrossSkinMixing()
    {
        var defaultIni = "[TextureOverride_PreSkin_Body]\ncs_palette_srv_slot = 2\n[TextureOverride_BodyDraw]\nhash = 8d2e74dd\n";
        var summerIni = "[TextureOverride_PreSkin_Body]\ncs_palette_srv_slot = 2\n[TextureOverride_BodyDraw]\nhash = 99aabbcc\n";

        var zipDefault = CreateZipWithAssets("rem-def.zip", "rem-def", "Rem Default", "蕾米埃尔", defaultIni, []);
        var zipSummer = CreateZipWithAssets("rem-sum.zip", "rem-sum", "Rem Summer", "蕾米埃尔", summerIni, []);
        _modSvc.InstallZip(_gameDir, zipDefault);
        _modSvc.InstallZip(_gameDir, zipSummer);

        var ex = Assert.Throws<InvalidOperationException>(() => _mixSvc.CreateMix(
            _gameDir,
            "remielle",
            "default",
            new Dictionary<string, string> { ["Body"] = "rem-sum" },
            "Bad Cross Skin Mix"));

        Assert.Contains("拒绝跨皮肤混搭", ex.Message);
    }

    private string CreateZipWithAssets(string fileName, string id, string name, string character, string ini, Dictionary<string, string> assets)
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
        AddEntry(z, "port_v2.ini", ini);
        foreach (var (rel, content) in assets)
        {
            AddEntry(z, rel, content);
        }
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
