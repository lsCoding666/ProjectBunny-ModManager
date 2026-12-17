using System.IO.Compression;
using System.Text;
using System.Text.Json;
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
