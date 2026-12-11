using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ProjectBunny.Core.Services;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class ModWardrobeTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _gameDir;
    private readonly Dx12ModService _modService;
    private readonly ModWardrobeService _wardrobeService;

    public ModWardrobeTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "pbmm-wardrobe-tests-" + Guid.NewGuid().ToString("N"));
        _gameDir = Path.Combine(_tempRoot, "Game");
        Directory.CreateDirectory(_gameDir);
        File.WriteAllText(Path.Combine(_gameDir, "ZenlessZoneZero.exe"), "stub");
        File.WriteAllText(Path.Combine(_gameDir, "d3d12.dll"), "stub");
        File.WriteAllText(Path.Combine(_gameDir, "d3dx.ini"), "[System]\nreserve_direct_draw_slots = 1\n[DX12Gates]\ndescriptor_native_palette_views = 1\n[Include]\n");

        _modService = new Dx12ModService(characterCatalogPath: Path.Combine(_tempRoot, "no-catalog.json"));
        _wardrobeService = new ModWardrobeService(_modService);
    }

    [Fact]
    public void Wardrobe_ExtractsVariablesPersistsStateSyncsUserIniAndHandlesPresets()
    {
        var ini = """
        [Constants]
        global $active0 = 0
        global persist $Skirt = 1
        global persist $Wings = 0
        global persist $HairCL = 1
        global $menu = 0
        global persist $final_x_off = 0.66

        [Key$Skirt]
        key = alt k
        type = cycle
        $Skirt = 0,1

        [Key$Wings]
        key = alt w
        type = cycle
        $Wings = 0,1,2

        [Key$HairCL]
        key = alt i
        type = cycle
        $HairCL = 0,1

        [KeyToggleUI]
        key = /
        type = cycle
        $menu = 0,1

        [TextureOverride_PreSkin_Body]
        cs_palette_srv_slot = 2
        [TextureOverride_BodyDraw]
        hash = 8d2e74dd
        """;

        var zipPath = Path.Combine(_tempRoot, "rem.zip");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddEntry(z, "dx12-mod.json", JsonSerializer.Serialize(new
            {
                format = "project-bunny-dx12",
                id = "rem-test-wardrobe",
                name = "Remielle Wardrobe Test",
                entry = "port_v2.ini",
                character = "蕾米埃尔"
            }));
            AddEntry(z, "port_v2.ini", ini);
        }

        _modService.InstallZip(_gameDir, zipPath, enableAfterInstall: true);

        // Initial load reads defaults from [Constants]
        var snap = _wardrobeService.LoadWardrobe(_gameDir, "rem-test-wardrobe");
        Assert.Equal(3, snap.Variables.Count(v => !v.IsUiInternal));
        Assert.Equal(1d, snap.Variables.Single(v => v.Name == "$Skirt").CurrentValue);
        Assert.Equal([0d, 1d, 2d], snap.Variables.Single(v => v.Name == "$Wings").AllowedValues);

        // Apply new variables + suppress menu -> writes .pbmm-state.json and syncs d3dx_user.ini without touching port_v2.ini
        var originalIni = File.ReadAllText(Path.Combine(_gameDir, "DX12ModManager", "mods", "rem-test-wardrobe", "port_v2.ini"));
        var applyRes = _wardrobeService.ApplyVariables(
            _gameDir,
            "rem-test-wardrobe",
            new Dictionary<string, double> { ["$Skirt"] = 0, ["$Wings"] = 2 },
            suppressInGameMenu: true,
            triggerHotReload: false);
        Assert.True(applyRes.Success);
        Assert.True(File.Exists(snap.StateFilePath));

        var userIni = File.ReadAllText(Path.Combine(_gameDir, "d3dx_user.ini"));
        Assert.Contains(@"$\dx12modmanager\mods\rem-test-wardrobe\port_v2.ini\skirt = 0", userIni);
        Assert.Contains(@"$\dx12modmanager\mods\rem-test-wardrobe\port_v2.ini\wings = 2", userIni);
        Assert.Equal(originalIni, File.ReadAllText(Path.Combine(_gameDir, "DX12ModManager", "mods", "rem-test-wardrobe", "port_v2.ini")));

        // Save preset, change values, then apply preset back
        var saveRes = _wardrobeService.SavePreset(_gameDir, "rem-test-wardrobe", "全翼形态");
        Assert.True(saveRes.Success);

        _wardrobeService.ApplyVariables(_gameDir, "rem-test-wardrobe", new Dictionary<string, double> { ["$Wings"] = 0 });
        Assert.Equal(0d, _wardrobeService.LoadWardrobe(_gameDir, "rem-test-wardrobe").Variables.Single(v => v.Name == "$Wings").CurrentValue);

        var applyPresetRes = _wardrobeService.ApplyPreset(_gameDir, "rem-test-wardrobe", "全翼形态");
        Assert.True(applyPresetRes.Success);
        Assert.Equal(2d, _wardrobeService.LoadWardrobe(_gameDir, "rem-test-wardrobe").Variables.Single(v => v.Name == "$Wings").CurrentValue);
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
