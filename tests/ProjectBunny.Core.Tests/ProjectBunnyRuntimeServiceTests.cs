using System.IO.Compression;
using ProjectBunny.Core.Services;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class ProjectBunnyRuntimeServiceTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "pbmm-rt-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _gameDir;
    private readonly string _bundledDir;

    public ProjectBunnyRuntimeServiceTests()
    {
        _gameDir = Path.Combine(_tempRoot, "Game");
        _bundledDir = Path.Combine(_tempRoot, "runtime");
        Directory.CreateDirectory(_gameDir);
        Directory.CreateDirectory(_bundledDir);
        File.WriteAllText(Path.Combine(_gameDir, "ZenlessZoneZero.exe"), "stub");
    }

    private static byte[] CreateFakePeDll(byte fill, bool includeProjectBunny = true, bool includeV3Markers = true)
    {
        var bytes = new byte[70_000];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        Array.Fill(bytes, fill, 2, bytes.Length - 2);
        var offset = 1024;
        if (includeProjectBunny)
        {
            var m1 = System.Text.Encoding.Unicode.GetBytes("ProjectBunny-DX12-");
            Buffer.BlockCopy(m1, 0, bytes, offset, m1.Length);
            offset += m1.Length + 32;
        }
        if (includeProjectBunny && includeV3Markers)
        {
            var m2 = System.Text.Encoding.Unicode.GetBytes("descriptor_native_palette_views");
            Buffer.BlockCopy(m2, 0, bytes, offset, m2.Length);
            offset += m2.Length + 32;
            var m3 = System.Text.Encoding.Unicode.GetBytes("cs_preskin_command_list");
            Buffer.BlockCopy(m3, 0, bytes, offset, m3.Length);
        }
        return bytes;
    }

    [Fact]
    public void IdentifyDllBytes_DistinguishesThirdPartyLegacyAndV3()
    {
        Assert.Equal(ProjectBunny.Core.Models.RuntimeDllKind.ThirdPartyOrUnknown,
            ProjectBunnyRuntimeService.IdentifyDllBytes(CreateFakePeDll(0x10, includeProjectBunny: false, includeV3Markers: false)));
        Assert.Equal(ProjectBunny.Core.Models.RuntimeDllKind.ProjectBunnyLegacy,
            ProjectBunnyRuntimeService.IdentifyDllBytes(CreateFakePeDll(0x10, includeProjectBunny: true, includeV3Markers: false)));
        Assert.Equal(ProjectBunny.Core.Models.RuntimeDllKind.ProjectBunnyV3,
            ProjectBunnyRuntimeService.IdentifyDllBytes(CreateFakePeDll(0x10, includeProjectBunny: true, includeV3Markers: true)));
    }

    [Fact]
    public void InspectStatus_FlagsThirdPartyDllAsNeedsInstallOrReplace()
    {
        File.WriteAllBytes(Path.Combine(_gameDir, "d3d12.dll"), CreateFakePeDll(0x77, includeProjectBunny: false, includeV3Markers: false));
        File.WriteAllText(Path.Combine(_gameDir, "d3dx.ini"), "[Loader]\ntarget = ZenlessZoneZero.exe\n");

        var svc = new ProjectBunnyRuntimeService(customBundledRuntimeDirectory: _bundledDir, isGameRunning: () => false);
        var status = svc.InspectStatus(_gameDir);

        Assert.True(status.IsInstalled);
        Assert.Equal(ProjectBunny.Core.Models.RuntimeDllKind.ThirdPartyOrUnknown, status.InstalledDllKind);
        Assert.True(status.NeedsInstallOrReplace);
    }

    [Fact]
    public void InstallFromDll_FreshGameDir_WritesDllAndStandardV3D3dxIni()
    {
        var dllSrc = Path.Combine(_bundledDir, "d3d12.dll");
        File.WriteAllBytes(dllSrc, CreateFakePeDll(0x11));

        var svc = new ProjectBunnyRuntimeService(customBundledRuntimeDirectory: _bundledDir, isGameRunning: () => false);
        var before = svc.InspectStatus(_gameDir);
        Assert.False(before.IsInstalled);
        Assert.True(before.HasBundledRuntime);

        var res = svc.InstallFromLocalSource(_gameDir, dllSrc);
        Assert.True(res.Success);
        Assert.True(File.Exists(Path.Combine(_gameDir, "d3d12.dll")));
        Assert.True(File.Exists(Path.Combine(_gameDir, "d3dx.ini")));

        var ini = File.ReadAllText(Path.Combine(_gameDir, "d3dx.ini"));
        Assert.True(D3dxIniParser.HasNativePaletteGate(ini));
        Assert.True(D3dxIniParser.HasReserveDirectDrawSlots(ini));

        var after = svc.InspectStatus(_gameDir);
        Assert.True(after.IsInstalled);
        Assert.True(after.MatchesBundled);
    }

    [Fact]
    public void InstallFromZip_PreservesExistingIncludesAndBacksUpOldDll()
    {
        File.WriteAllBytes(Path.Combine(_gameDir, "d3d12.dll"), CreateFakePeDll(0x22));
        File.WriteAllText(Path.Combine(_gameDir, "d3dx.ini"), "[Loader]\r\ntarget = ZenlessZoneZero.exe\r\n[Include]\r\ninclude = DX12ModManager/mods/test/port_v2.ini\r\n");

        var zipPath = Path.Combine(_tempRoot, "ProjectBunny-v3.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("nested/d3d12.dll");
            using var s = entry.Open();
            s.Write(CreateFakePeDll(0x33));
        }

        var svc = new ProjectBunnyRuntimeService(customBundledRuntimeDirectory: _bundledDir, isGameRunning: () => false);
        var res = svc.InstallFromLocalSource(_gameDir, zipPath);
        Assert.True(res.Success);
        Assert.Contains("已备份", res.Message);

        var ini = File.ReadAllText(Path.Combine(_gameDir, "d3dx.ini"));
        Assert.Contains(@"include = DX12ModManager\mods\test\port_v2.ini", ini);
        Assert.True(D3dxIniParser.HasNativePaletteGate(ini));
        Assert.True(Directory.GetFiles(Path.Combine(_gameDir, "DX12ModManager", "backups"), "d3d12.dll.*.bak").Length == 1);
    }

    [Fact]
    public void InstallFromInvalidFile_RejectsNonPeDll()
    {
        var bad = Path.Combine(_tempRoot, "bad.dll");
        File.WriteAllText(bad, "not a dll");
        var svc = new ProjectBunnyRuntimeService(customBundledRuntimeDirectory: _bundledDir, isGameRunning: () => false);
        Assert.Throws<InvalidOperationException>(() => svc.InstallFromLocalSource(_gameDir, bad));
    }

    [Fact]
    public void InstallWhileGameRunning_RejectsOverwrite()
    {
        var dllSrc = Path.Combine(_bundledDir, "d3d12.dll");
        File.WriteAllBytes(dllSrc, CreateFakePeDll(0x55));
        var svc = new ProjectBunnyRuntimeService(customBundledRuntimeDirectory: _bundledDir, isGameRunning: () => true);
        Assert.Throws<InvalidOperationException>(() => svc.InstallFromLocalSource(_gameDir, dllSrc));
    }

    [Fact]
    public void UninstallRuntime_MovesDllToBackupAndPreservesIni()
    {
        var dllSrc = Path.Combine(_bundledDir, "d3d12.dll");
        File.WriteAllBytes(dllSrc, CreateFakePeDll(0x44));
        var svc = new ProjectBunnyRuntimeService(customBundledRuntimeDirectory: _bundledDir, isGameRunning: () => false);
        svc.InstallFromLocalSource(_gameDir, dllSrc);

        var un = svc.UninstallRuntime(_gameDir);
        Assert.True(un.Success);
        Assert.False(File.Exists(Path.Combine(_gameDir, "d3d12.dll")));
        Assert.True(File.Exists(Path.Combine(_gameDir, "d3dx.ini")));
        Assert.Single(Directory.GetFiles(Path.Combine(_gameDir, "DX12ModManager", "backups"), "d3d12.dll.*.uninstalled.bak"));
    }

    [Fact]
    public void RestoreVanillaAndPrepareMod_StashesAndRestoresDllWithoutLosingMods()
    {
        var dllSrc = Path.Combine(_bundledDir, "d3d12.dll");
        File.WriteAllBytes(dllSrc, CreateFakePeDll(0x66));
        var svc = new ProjectBunnyRuntimeService(customBundledRuntimeDirectory: _bundledDir, isGameRunning: () => false);
        svc.InstallFromLocalSource(_gameDir, dllSrc);

        // Restore vanilla: moves Project Bunny d3d12.dll to runtime-stash, keeps d3dx.ini.
        var restoreRes = svc.RestoreVanillaRuntime(_gameDir);
        Assert.True(restoreRes.Success);
        Assert.False(File.Exists(Path.Combine(_gameDir, "d3d12.dll")));
        Assert.True(File.Exists(Path.Combine(_gameDir, "d3dx.ini")));
        Assert.True(ProjectBunnyRuntimeService.HasStashedRuntime(_gameDir));

        // Calling RestoreVanillaRuntime again is a clean no-op.
        var restoreAgain = svc.RestoreVanillaRuntime(_gameDir);
        Assert.True(restoreAgain.Success);

        // InspectStatus & Dx12ModService recognize stashed vanilla state without blocking mod management.
        var status = svc.InspectStatus(_gameDir);
        Assert.False(status.IsInstalled);
        Assert.True(status.HasStashedRuntime);
        Assert.False(status.NeedsInstallOrReplace);

        var modSvc = new Dx12ModService();
        var health = modSvc.InspectHealth(_gameDir);
        Assert.True(health.IsValid);
        Assert.True(health.HasStashedRuntime);
        Assert.False(health.NeedsRuntimeInstall);
        Assert.Equal(_gameDir, modSvc.ValidateGameDirectory(_gameDir));

        // PrepareModLaunchRuntime restores from stash (even if bundled dir is removed).
        File.Delete(dllSrc);
        var prepRes = svc.PrepareModLaunchRuntime(_gameDir);
        Assert.True(prepRes.Success);
        Assert.True(File.Exists(Path.Combine(_gameDir, "d3d12.dll")));
        Assert.Equal(ProjectBunny.Core.Models.RuntimeDllKind.ProjectBunnyV3,
            ProjectBunnyRuntimeService.IdentifyDllFile(Path.Combine(_gameDir, "d3d12.dll")));
    }

    [Fact]
    public void RestoreVanillaRuntime_WhileGameRunning_Throws()
    {
        var dllSrc = Path.Combine(_bundledDir, "d3d12.dll");
        File.WriteAllBytes(dllSrc, CreateFakePeDll(0x77));
        var setupSvc = new ProjectBunnyRuntimeService(customBundledRuntimeDirectory: _bundledDir, isGameRunning: () => false);
        setupSvc.InstallFromLocalSource(_gameDir, dllSrc);

        var runningSvc = new ProjectBunnyRuntimeService(customBundledRuntimeDirectory: _bundledDir, isGameRunning: () => true);
        Assert.Throws<InvalidOperationException>(() => runningSvc.RestoreVanillaRuntime(_gameDir));
    }

    [Fact]
    public void PrepareModLaunchRuntime_ForcesUpgradeWhenInstalledV3DllDiffersFromBundled()
    {
        var oldDllBytes = CreateFakePeDll(0x31);
        var newDllBytes = CreateFakePeDll(0x99);
        var bundledDll = Path.Combine(_bundledDir, "d3d12.dll");
        File.WriteAllBytes(bundledDll, oldDllBytes);

        var svc = new ProjectBunnyRuntimeService(customBundledRuntimeDirectory: _bundledDir, isGameRunning: () => false);
        svc.InstallFromLocalSource(_gameDir, bundledDll);
        Assert.True(svc.InspectStatus(_gameDir).MatchesBundled);
        Assert.False(svc.InspectStatus(_gameDir).NeedsInstallOrReplace);

        // Manager upgrades bundled d3d12.dll to a newer build.
        File.WriteAllBytes(bundledDll, newDllBytes);

        var outdatedStatus = svc.InspectStatus(_gameDir);
        Assert.False(outdatedStatus.MatchesBundled);
        Assert.True(outdatedStatus.NeedsInstallOrReplace);

        // PrepareModLaunchRuntime must force-replace the older v3 DLL with the newer bundled one.
        var prepRes = svc.PrepareModLaunchRuntime(_gameDir);
        Assert.True(prepRes.Success);
        var afterStatus = svc.InspectStatus(_gameDir);
        Assert.True(afterStatus.MatchesBundled);
        Assert.False(afterStatus.NeedsInstallOrReplace);
        Assert.Equal(newDllBytes, File.ReadAllBytes(Path.Combine(_gameDir, "d3d12.dll")));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup failure.
        }
    }
}
