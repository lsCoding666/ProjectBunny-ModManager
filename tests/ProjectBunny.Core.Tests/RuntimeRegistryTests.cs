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
