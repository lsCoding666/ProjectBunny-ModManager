using ProjectBunny.Core.Services;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class UtilityModCategoryTests
{
    [Fact]
    public void DetectModCategory_ClassifiesShaderRegexAndGlobalUtilityMods()
    {
        const string censorIni = """
            [ShaderRegexCensorRemover]
            shader_model = ps_6_0
            [ShaderRegexCensorRemover.Pattern]
            0x3FEE1E1E20000000
            """;

        Assert.Equal("Utility", Dx12ModService.DetectModCategory(null, "未分类", censorIni, null, hasKnownCharacter: false));
        Assert.Equal("Utility", Dx12ModService.DetectModCategory("Utility", null, "", null, hasKnownCharacter: false));
        Assert.Equal("Utility", Dx12ModService.DetectModCategory(null, "通用 / 全局", "", null, hasKnownCharacter: false));
        Assert.Equal("Character", Dx12ModService.DetectModCategory(null, "艾莲", censorIni, null, hasKnownCharacter: true));
    }

    [Fact]
    public void SetModEnabled_TwoGlobalUtilityMods_DoNotConflictWithEachOther()
    {
        var tempGame = Path.Combine(Path.GetTempPath(), "pbmm_util_test_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempGame);
            File.WriteAllText(Path.Combine(tempGame, "ZenlessZoneZero.exe"), string.Empty);
            File.WriteAllText(Path.Combine(tempGame, "d3d12.dll"), string.Empty);
            File.WriteAllText(Path.Combine(tempGame, "d3dx.ini"), "[DX12Gates]\ndescriptor_native_palette_views = 1\n[System]\nreserve_direct_draw_slots = 1\n[Include]\n");

            var modA = Path.Combine(tempGame, "DX12ModManager", "mods", "censor-remover-dx12");
            var modB = Path.Combine(tempGame, "DX12ModManager", "mods", "hide-uid-dx12");
            Directory.CreateDirectory(modA);
            Directory.CreateDirectory(modB);
            File.WriteAllText(Path.Combine(modA, "port_v2.ini"), "[ShaderRegexCensorRemover]\nshader_model = ps_6_0\n");
            File.WriteAllText(Path.Combine(modA, ".package.json"), """{"Name":"Censor Remover","Entry":"port_v2.ini","Character":"通用 / 全局"}""");
            File.WriteAllText(Path.Combine(modB, "port_v2.ini"), "[ShaderRegexHideUid]\nshader_model = ps_6_0\n");
            File.WriteAllText(Path.Combine(modB, ".package.json"), """{"Name":"Hide UID","Entry":"port_v2.ini","Character":"通用 / 全局"}""");

            var svc = new Dx12ModService();
            var r1 = svc.SetModEnabled(tempGame, "censor-remover-dx12", true);
            var r2 = svc.SetModEnabled(tempGame, "hide-uid-dx12", true);

            Assert.True(r1.Success);
            Assert.True(r2.Success);
            Assert.True(r2.DisabledConflicts is null || r2.DisabledConflicts.Count == 0);

            var listed = svc.ListMods(tempGame);
            Assert.Equal(2, listed.Count);
            Assert.All(listed, m =>
            {
                Assert.True(m.IsUtility);
                Assert.True(m.Enabled);
            });
        }
        finally
        {
            if (Directory.Exists(tempGame)) Directory.Delete(tempGame, recursive: true);
        }
    }
}
