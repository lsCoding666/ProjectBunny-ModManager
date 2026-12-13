using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class RuntimeRegistryTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "pbmm-runtime-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void RegisterCurrentInstallation_WritesAndReadsRuntimeJson()
    {
        var installDir = Path.Combine(_tempRoot, "Install");
        Directory.CreateDirectory(installDir);
        File.WriteAllText(Path.Combine(installDir, "pbmm.exe"), "stub");
        File.WriteAllText(Path.Combine(installDir, "ProjectBunnyModManager.exe"), "stub");

        var runtimePath = Path.Combine(_tempRoot, "runtime.json");
        var registered = RuntimeRegistryService.RegisterCurrentInstallation(runtimePath, installDir);

        Assert.NotNull(registered);
        Assert.Equal(Path.GetFullPath(installDir), registered!.InstallDirectory);
        Assert.Equal(Path.Combine(installDir, "pbmm.exe"), registered.CliExePath);
        Assert.Equal(Path.Combine(installDir, "ProjectBunnyModManager.exe"), registered.ManagerExePath);

        var readBack = RuntimeRegistryService.ReadRegistration(runtimePath);
        Assert.NotNull(readBack);
        Assert.Equal(registered.CliExePath, readBack!.CliExePath);
    }

    [Fact]
    public void AppSettings_DefaultsAreDynamicallyResolved()
    {
        var pending = AppSettings.DefaultPendingModsDirectory;
        var catalog = AppSettings.DefaultCharacterCatalogPath;

        Assert.Equal("PendingMods", Path.GetFileName(pending));
        Assert.Equal("角色目录.json", Path.GetFileName(catalog));
    }

    [Fact]
    public void DiscoverOtherInstallations_FindsRuntimeJsonAndUserPath_AndMigratesPathCleanly()
    {
        var oldDir = Path.Combine(_tempRoot, "OldManager");
        var newDir = Path.Combine(_tempRoot, "NewManager");
        var otherToolDir = Path.Combine(_tempRoot, "OtherTool");
        Directory.CreateDirectory(oldDir);
        Directory.CreateDirectory(newDir);
        Directory.CreateDirectory(otherToolDir);

        File.WriteAllText(Path.Combine(oldDir, "ProjectBunnyModManager.exe"), "old");
        File.WriteAllText(Path.Combine(oldDir, "pbmm.exe"), "old");
        File.WriteAllText(Path.Combine(newDir, "ProjectBunnyModManager.exe"), "new");
        File.WriteAllText(Path.Combine(newDir, "pbmm.exe"), "new");

        var runtimePath = Path.Combine(_tempRoot, "runtime.json");
        RuntimeRegistryService.RegisterCurrentInstallation(runtimePath, oldDir);

        var fakeUserPath = $"{otherToolDir};{oldDir}";
        var discovered = RuntimeRegistryService.DiscoverOtherInstallations(newDir, runtimePath, fakeUserPath);

        Assert.Single(discovered);
        Assert.Equal(Path.GetFullPath(oldDir), discovered[0].InstallDirectory);
        Assert.True(discovered[0].IsOnUserPath);
        Assert.Contains("runtime.json", discovered[0].Source);
        Assert.Contains("PATH", discovered[0].Source);

        var migrated = RuntimeRegistryService.BuildMigratedPathString(fakeUserPath, newDir, [oldDir]);
        var segments = migrated.Split(';', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains(otherToolDir, segments);
        Assert.Contains(Path.GetFullPath(newDir), segments);
        Assert.DoesNotContain(Path.GetFullPath(oldDir), segments);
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
