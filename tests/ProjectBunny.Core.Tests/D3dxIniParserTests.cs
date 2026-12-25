using System.Text;
using ProjectBunny.Core.Services;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class D3dxIniParserTests
{
    [Fact]
    public void ChangeInclude_NormalizesForwardSlashesToBackslashes()
    {
        var ini = "[Loader]\r\ntarget = ZenlessZoneZero.exe\r\n\r\n[Include]\r\ninclude = DX12ModManager/mods/old/port_v2.ini\r\n";
        var updated = D3dxIniParser.ChangeInclude(ini, "DX12ModManager/mods/newmod/port_v2.ini", enabled: true);

        Assert.Contains(@"include = DX12ModManager\mods\old\port_v2.ini", updated);
        Assert.Contains(@"include = DX12ModManager\mods\newmod\port_v2.ini", updated);
        Assert.False(D3dxIniParser.HasForwardSlashIncludes(updated));
    }

    [Fact]
    public void ChangeInclude_RemovesMatchingIncludeRegardlessOfCaseAndSlash()
    {
        var ini = "[Include]\r\ninclude = ./DX12ModManager\\Mods\\Test\\Port_V2.ini\r\ninclude = other.ini\r\n";
        var updated = D3dxIniParser.ChangeInclude(ini, "dx12modmanager/mods/test/port_v2.ini", enabled: false);

        var active = D3dxIniParser.GetActiveIncludeKeys(updated);
        Assert.Single(active);
        Assert.Contains("other.ini", active);
    }

    [Fact]
    public void ChangeIncludeBytes_PreservesUtf8Bom()
    {
        var raw = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("[Loader]\r\ntarget = ZenlessZoneZero.exe\r\n")).ToArray();
        var updated = D3dxIniParser.ChangeIncludeBytes(raw, @"DX12ModManager\mods\a\port_v2.ini", enabled: true);

        Assert.True(updated.Length >= 3 && updated[0] == 0xEF && updated[1] == 0xBB && updated[2] == 0xBF);
        var text = D3dxIniParser.DecodeUtf8(updated);
        Assert.Contains("[Include]", text);
        Assert.Contains(@"include = DX12ModManager\mods\a\port_v2.ini", text);
    }

    [Fact]
    public void ExtractOverrideTargets_ExtractsHashesAndIgnoresDeadbeef()
    {
        var ini = """
        [TextureOverride_PreSkin_Body]
        hash = 1234abcd
        match_cs_t0_hash = DEADBEEF
        cs_palette_srv_slot = 2

        [TextureOverride_Draw_Body]
        hash = 99887766
        match_cs_t0_hash = aabbccdd
        """;

        var targets = D3dxIniParser.ExtractOverrideTargets(ini);
        Assert.Contains("1234abcd", targets);
        Assert.Contains("99887766", targets);
        Assert.Contains("aabbccdd", targets);
        Assert.DoesNotContain("deadbeef", targets);
    }

    [Fact]
    public void EnsureV3Gates_AddsMissingGatesAndFixesSlashes()
    {
        var ini = "[Loader]\r\ntarget = ZenlessZoneZero.exe\r\n[Include]\r\ninclude = DX12ModManager/mods/a/port_v2.ini\r\n";
        var fixedIni = D3dxIniParser.EnsureV3Gates(ini);

        Assert.True(D3dxIniParser.HasNativePaletteGate(fixedIni));
        Assert.True(D3dxIniParser.HasReserveDirectDrawSlots(fixedIni));
        Assert.False(D3dxIniParser.HasForwardSlashIncludes(fixedIni));
    }

    [Fact]
    public void SetCaptureMode_TogglesNativePaletteGateAndHuntingCleanly()
    {
        var ini = "[Loader]\r\ntarget = ZenlessZoneZero.exe\r\n[System]\r\nreserve_direct_draw_slots = 1\r\n[DX12Gates]\r\ndescriptor_native_palette_views = 1\r\n";
        var onIni = D3dxIniParser.SetCaptureMode(ini, enabled: true);

        Assert.False(D3dxIniParser.HasNativePaletteGate(onIni));
        Assert.False(D3dxIniParser.HasReserveDirectDrawSlots(onIni));
        Assert.True(D3dxIniParser.HasHuntingEnabled(onIni));
        Assert.Contains("descriptor_native_palette_views = 0", onIni);
        Assert.Contains("reserve_direct_draw_slots = 0", onIni);
        Assert.Contains("[Hunting]", onIni);

        var offIni = D3dxIniParser.SetCaptureMode(onIni, enabled: false);

        Assert.True(D3dxIniParser.HasNativePaletteGate(offIni));
        Assert.True(D3dxIniParser.HasReserveDirectDrawSlots(offIni));
        Assert.False(D3dxIniParser.HasHuntingEnabled(offIni));
        Assert.DoesNotContain("[Hunting]", offIni);
    }

    [Fact]
    public void ExtractHotkeys_FormatsModifiersArrowsAndMouseButtons()
    {
        var ini = """
        [KeySwap_0]
        key = no_ctrl right
        type = cycle
        $cloak = 0,1

        [Key$Top]
        key = CTRL VK_UP
        type = cycle
        $Top = 0,1,2

        [KeyClickedSlot]
        key = no_ctrl no_shift alt VK_LBUTTON
        run = CommandListClickedSlot
        """;

        var keys = D3dxIniParser.ExtractHotkeys(ini);
        Assert.Equal(3, keys.Count);
        Assert.Equal("→", keys[0].FormattedKey);
        Assert.Contains("披风", keys[0].Label);
        Assert.Equal("开关", keys[0].StateSummary);
        Assert.Equal("Ctrl + ↑", keys[1].FormattedKey);
        Assert.Contains("上衣", keys[1].Label);
        Assert.Equal("3 档循环", keys[1].StateSummary);
        Assert.Equal("Alt + 鼠标左键", keys[2].FormattedKey);
        Assert.Contains("面板点击切换", keys[2].Label);
    }

    [Theory]
    [InlineData("../evil.ini")]
    [InlineData("a/../b.ini")]
    [InlineData("CON.ini")]
    [InlineData("bad|name.ini")]
    public void ValidateMemberPath_RejectsUnsafePaths(string unsafePath)
    {
        Assert.Throws<ArgumentException>(() => D3dxIniParser.ValidateMemberPath(unsafePath));
    }

    [Fact]
    public void SetModKeysLocked_TogglesDx12GatesModKeysCleanly()
    {
        var ini = "[Loader]\r\ntarget = ZenlessZoneZero.exe\r\n[System]\r\nmod_keys = 0\r\n[DX12Gates]\r\ndescriptor_native_palette_views = 1\r\n";
        // mod_keys under [System] must NOT be misread as [DX12Gates]
        Assert.False(D3dxIniParser.IsModKeysLocked(ini));

        var lockedIni = D3dxIniParser.SetModKeysLocked(ini, locked: true);
        Assert.True(D3dxIniParser.IsModKeysLocked(lockedIni));
        Assert.Contains("descriptor_native_palette_views = 1", lockedIni);

        var unlockedIni = D3dxIniParser.SetModKeysLocked(lockedIni, locked: false);
        Assert.False(D3dxIniParser.IsModKeysLocked(unlockedIni));
    }

    [Fact]
    public void SetCheckForegroundWindow_TogglesSystemForegroundGuard()
    {
        var ini = "[Loader]\r\ntarget = ZenlessZoneZero.exe\r\n[System]\r\nmcp_enabled = 1\r\n";
        Assert.False(D3dxIniParser.HasCheckForegroundWindow(ini));

        var enabledIni = D3dxIniParser.SetCheckForegroundWindow(ini, enabled: true);
        Assert.True(D3dxIniParser.HasCheckForegroundWindow(enabledIni));
        Assert.Contains("check_foreground_window = 1", enabledIni);

        var disabledIni = D3dxIniParser.SetCheckForegroundWindow(enabledIni, enabled: false);
        Assert.False(D3dxIniParser.HasCheckForegroundWindow(disabledIni));
        Assert.Contains("check_foreground_window = 0", disabledIni);
    }

    [Fact]
    public void RemoveMissingIncludes_DropsDeadLinesAndPreservesGatesAndProtectedEntries()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"pb-ini-clean-{Guid.NewGuid():N}");
        try
        {
            var existingMod = Path.Combine(tempDir, "DX12ModManager", "mods", "existing-v4");
            Directory.CreateDirectory(existingMod);
            File.WriteAllText(Path.Combine(existingMod, "port_v2.ini"), "; ok");

            var ini = """
                [DX12Gates]
                descriptor_native_palette_views = 1
                [Include]
                include = DX12ModManager/mods/existing-v4/port_v2.ini
                include = DX12ModManager\mods\missing-old-v3\port_v2.ini
                include = DX12ModManager\core\pb_core.ini
                include = %USERPROFILE%\keep-var.ini
                include = DX12ModManager\mods\*\wildcard.ini
                """;

            var (updated, removed) = D3dxIniParser.RemoveMissingIncludes(
                ini,
                tempDir,
                Dx12ModService.IsSystemManagedInclude);

            Assert.Single(removed);
            Assert.Contains("missing-old-v3", removed[0]);
            Assert.Contains("[DX12Gates]", updated);
            Assert.Contains("descriptor_native_palette_views = 1", updated);
            Assert.Contains(@"include = DX12ModManager\mods\existing-v4\port_v2.ini", updated);
            Assert.Contains(@"include = DX12ModManager\core\pb_core.ini", updated);
            Assert.Contains(@"%USERPROFILE%\keep-var.ini", updated);
            Assert.Contains(@"wildcard.ini", updated);
            Assert.DoesNotContain("missing-old-v3", updated);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void CleanupMissingIncludesInFile_BacksUpAndIsIdempotent()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"pb-ini-file-{Guid.NewGuid():N}");
        try
        {
            var existingMod = Path.Combine(tempDir, "DX12ModManager", "mods", "keep-v4");
            Directory.CreateDirectory(existingMod);
            File.WriteAllText(Path.Combine(existingMod, "port_v2.ini"), "; ok");

            var iniPath = Path.Combine(tempDir, "d3dx.ini");
            var original = "[DX12Gates]\ndescriptor_native_palette_views = 1\n[Include]\ninclude = DX12ModManager\\mods\\keep-v4\\port_v2.ini\ninclude = DX12ModManager\\mods\\dead-v3\\port_v2.ini\n";
            File.WriteAllText(iniPath, original);

            var removedFirst = ProjectBunnyRuntimeService.CleanupMissingIncludesInFile(tempDir);
            Assert.Single(removedFirst);
            var afterFirst = File.ReadAllText(iniPath);
            Assert.DoesNotContain("dead-v3", afterFirst);
            Assert.Contains("keep-v4", afterFirst);
            Assert.Contains("[DX12Gates]", afterFirst);

            var backupDir = Path.Combine(tempDir, Dx12ModService.StoreFolder, "backups");
            Assert.True(Directory.Exists(backupDir));
            Assert.Single(Directory.GetFiles(backupDir, "d3dx.ini.*.missing-includes.bak"));

            var removedSecond = ProjectBunnyRuntimeService.CleanupMissingIncludesInFile(tempDir);
            Assert.Empty(removedSecond);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
