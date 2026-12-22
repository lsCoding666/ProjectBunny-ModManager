using System.IO.Compression;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using ProjectBunny.Core.Services.ConverterV4;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class V4UiTexturePackageConverterTests
{
    [Fact]
    public void ConvertToDx12Zip_Tier1PureStaticUiPack_PrunesUnusedAssetsIgnoresDisabledInisAndInstallsAsUtility()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "pbmm_v4_ui_tier1_" + Guid.NewGuid().ToString("N"));
        try
        {
            var srcDir = Path.Combine(tempRoot, "src");
            Directory.CreateDirectory(Path.Combine(srcDir, "Character_Menu"));
            Directory.CreateDirectory(Path.Combine(srcDir, "Circle"));

            File.WriteAllText(Path.Combine(srcDir, "Character_Menu.ini"), """
                [TextureOverrideCharacterMenuAlice]
                hash = 7bf57b2b
                this = ref ResourceCardAlice

                [ResourceCardAlice]
                filename = .\Character_Menu\CM_Alice2.dds
                """);

            // DISABLED_*.ini must be ignored even if it defines conflicting sections.
            File.WriteAllText(Path.Combine(srcDir, "DISABLED_Character_Menu.ini"), """
                [TextureOverrideCharacterMenuAlice]
                hash = 7bf57b2b
                this = ResourceCardAliceUnused

                [ResourceCardAliceUnused]
                filename = .\Character_Menu\CM_Alice1_unused.dds
                """);

            File.WriteAllText(Path.Combine(srcDir, "Circle.ini"), """
                [TextureOverrideCircleMiyabi]
                hash = 174309bb
                ps-t0 = ResourceCircleMiyabi

                [ResourceCircleMiyabi]
                filename = ./Circle/Circle_Miyabi1.dds
                """);

            File.WriteAllBytes(Path.Combine(srcDir, "Character_Menu", "CM_Alice2.dds"), [1, 2, 3, 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "Character_Menu", "CM_Alice1_unused.dds"), [9, 9, 9, 9]);
            File.WriteAllBytes(Path.Combine(srcDir, "Circle", "Circle_Miyabi1.dds"), [5, 6, 7, 8]);
            File.WriteAllBytes(Path.Combine(srcDir, "preview.png"), [0x89, 0x50, 0x4E, 0x47]);

            var autoSvc = new Dx11AutoConverterService();
            var preflight = autoSvc.AnalyzePreflightWithMode(srcDir, AppSettings.EngineModeV4);
            Assert.Equal(ConverterEngineVersion.V4, preflight.SelectedEngine);
            Assert.Equal(AutoConvertReadiness.Ready, preflight.Report.Readiness);
            Assert.True(preflight.Report.IsUiTexturePack);
            Assert.Equal(2, preflight.Report.PureTextureOverrideCount);
            Assert.Equal(0, preflight.Report.DynamicUiOverrideCount);

            var stagingInspect = autoSvc.InspectPackageForStaging(srcDir, AppSettings.EngineModeV4);
            Assert.Null(stagingInspect.SuggestedCharacterId);

            var outZip = Path.Combine(tempRoot, "icon-sticker-DX12-v4.zip");
            var res = autoSvc.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(ModName: "Icon Sticker 头像贴纸包", EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));

            Assert.True(res.Success, res.Message);
            Assert.True(File.Exists(outZip));

            // Re-analyzing the converted DX12 ZIP must return AlreadyDx12.
            var roundTrip = autoSvc.AnalyzePreflight(outZip, engineVersion: ConverterEngineVersion.V4);
            Assert.Equal(AutoConvertReadiness.AlreadyDx12, roundTrip.Readiness);

            var extracted = Path.Combine(tempRoot, "extracted");
            ZipFile.ExtractToDirectory(outZip, extracted);
            var portIni = File.ReadAllText(Path.Combine(extracted, "port_v2.ini"));

            // Tier-1 pure static pack must NOT emit ShaderRegex_PbUiSpritePs and must strip `ref ` on `this =`.
            Assert.DoesNotContain("ShaderRegex_PbUiSprite", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("this = ref ", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("this = ", portIni, StringComparison.Ordinal);
            Assert.Single(Directory.GetFiles(extracted, "CM_Alice2.dds", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(extracted, "CM_Alice1_unused.dds", SearchOption.AllDirectories));
            Assert.True(File.Exists(Path.Combine(extracted, "preview.png")));

            // Install into a stub game directory and confirm Utility categorization.
            var stubGame = Path.Combine(tempRoot, "game");
            Directory.CreateDirectory(stubGame);
            File.WriteAllText(Path.Combine(stubGame, "ZenlessZoneZero.exe"), string.Empty);
            File.WriteAllText(Path.Combine(stubGame, "d3d12.dll"), string.Empty);
            File.WriteAllText(Path.Combine(stubGame, "d3dx.ini"), "[DX12Gates]\ndescriptor_native_palette_views = 1\n[System]\nreserve_direct_draw_slots = 1\n[Include]\n");

            var modSvc = new Dx12ModService();
            var installRes = modSvc.InstallZip(stubGame, outZip, enableAfterInstall: true, overwriteExisting: true);
            Assert.True(installRes.Success, installRes.Message);
            var installed = Assert.Single(modSvc.ListMods(stubGame));
            Assert.True(installed.IsUtility);
            Assert.True(installed.Enabled);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void ConvertToDx12Zip_Tier2CharacterAwareDynamicUiPack_Remaps3dProbesMigratesCombatStateAndInjectsUiRegex()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "pbmm_v4_ui_tier2_" + Guid.NewGuid().ToString("N"));
        try
        {
            var srcDir = Path.Combine(tempRoot, "SunbringerUI");
            Directory.CreateDirectory(Path.Combine(srcDir, "Menu"));
            Directory.CreateDirectory(Path.Combine(srcDir, "Combat"));

            File.WriteAllText(Path.Combine(srcDir, "Main.ini"), """
                namespace = SunbringerUI

                [Constants]
                global $menu
                global $Eldreda
                global $combat
                global $creditinfo = 0

                [Present]
                post $menu = 0
                if $Eldreda
                    $Eldreda = $Eldreda - 1
                endif
                if $combat
                    $combat = $combat - 1
                endif
                run = CommandListCreditInfo

                --------------------------------Overrides--------------------------------

                [TextureOverride Eldreda]
                hash = 31c1e79c
                $menu = 1

                [TextureOverride Eldreda Combat_icon]
                hash = 8eb0249e
                $Eldreda = 3

                [ShaderOverride UI Hp bar VS]
                hash = 4f53d72696708132
                $combat = 3

                [ResourceSelect]
                filename = ./Menu/select_icon.dds

                [ResourceStats]
                filename = ./Menu/stats_menu.dds

                [ResourceCombatA]
                filename = ./Combat/A.dds

                [ResourceAltCombatA]
                filename = ./Combat/A_alt.dds

                [CommandListCreditInfo]
                if $creditinfo == 0 && $menu > 0
                    pre Resource\ShaderFixes\help.ini\Notification = ResourceCreditInfo
                    pre run = CustomShader\ShaderFixes\help.ini\FormatText
                    $creditinfo = 1
                endif

                [ResourceCreditInfo]
                type = Buffer
                data = "Custom UI"
                """);

            File.WriteAllText(Path.Combine(srcDir, "Menu", "Stats.ini"), """
                namespace = SunbringerUI

                [TextureOverride Select_icon]
                hash = cd5ec45d
                this = ResourceSelect

                [TextureOverride Stats_menu]
                hash = 52ce53e3
                if $menu == 1
                    this = ResourceStats
                endif
                """);

            File.WriteAllText(Path.Combine(srcDir, "Combat", "Combat.ini"), """
                namespace = SunbringerUI

                [TextureOverride Eldreda_Combat_icon]
                hash = 8eb0249e
                if $combat
                    this = ResourceCombatA
                    match_priority = 2
                endif

                [TextureOverride Alt_Combat_skills]
                hash = 8966f1d2
                if $Eldreda
                    this = ResourceAltCombatA
                endif
                """);

            File.WriteAllBytes(Path.Combine(srcDir, "Menu", "select_icon.dds"), [1, 2, 3, 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "Menu", "stats_menu.dds"), [5, 6, 7, 8]);
            File.WriteAllBytes(Path.Combine(srcDir, "Combat", "A.dds"), [9, 10, 11, 12]);
            File.WriteAllBytes(Path.Combine(srcDir, "Combat", "A_alt.dds"), [13, 14, 15, 16]);

            var v4 = new V4ConverterService();
            var outZip = Path.Combine(tempRoot, "sunbringer-ui-DX12-v4.zip");
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(ModName: "Sunbringers Custom UI", EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));

            Assert.True(res.Success, res.Message);
            Assert.NotNull(res.Preflight);
            Assert.True(res.Preflight!.IsUiTexturePack);
            Assert.Equal(1, res.Preflight.RemappedCharacterProbeCount);

            var extracted = Path.Combine(tempRoot, "extracted");
            ZipFile.ExtractToDirectory(outZip, extracted);
            var portIni = File.ReadAllText(Path.Combine(extracted, "port_v2.ini"));

            // 1) Eldreda DX11 31c1e79c probe remapped to DX12 IB 484dc6ff
            Assert.Contains("hash = 484dc6ff", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("31c1e79c", portIni, StringComparison.OrdinalIgnoreCase);

            // 2) Tier-2 UI Sprite ShaderRegex injected, help.ini & divider lines stripped, $combat migrated
            Assert.Contains("[ShaderRegex_PbUiSpritePs]", portIni, StringComparison.Ordinal);
            Assert.DoesNotContain("help.ini", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("creditinfo", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("----Overrides----", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("combat = 3", portIni, StringComparison.Ordinal);

            // 3) Passive 3D character presence probe (484dc6ff) must NOT be treated as a conflicting override target against 3D Eldreda skin mods.
            var overrideTargets = D3dxIniParser.ExtractOverrideTargets(portIni, excludePassiveVariableProbes: true);
            Assert.DoesNotContain("484dc6ff", overrideTargets);
            Assert.Contains("cd5ec45d", overrideTargets);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }
}
