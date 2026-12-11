using ProjectBunny.Core.Services;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class SettingsProfileTests
{
    [Fact]
    public void ResolveProfilePaths_SeparatesIsolatedProfileFromDefault()
    {
        var def = SettingsService.ResolveProfilePaths(null);
        var demo = SettingsService.ResolveProfilePaths("demo", isolatedSkills: true);

        Assert.False(def.IsIsolated);
        Assert.Null(def.IsolatedSkillsRoot);

        Assert.True(demo.IsIsolated);
        Assert.Equal("demo", demo.ProfileName);
        Assert.NotEqual(def.SettingsPath, demo.SettingsPath);
        Assert.Contains(Path.Combine("profiles", "demo", "settings.json"), demo.SettingsPath);
        Assert.EndsWith("-demo", demo.DefaultPendingModsDirectory);
        Assert.NotNull(demo.IsolatedSkillsRoot);
        Assert.Contains(Path.Combine("profiles", "demo", ".agents", "skills"), demo.IsolatedSkillsRoot);
    }

    [Theory]
    [InlineData("../bad")]
    [InlineData("bad name")]
    [InlineData("a/b")]
    public void ResolveProfilePaths_RejectsUnsafeProfileNames(string badName)
    {
        Assert.Throws<ArgumentException>(() => SettingsService.ResolveProfilePaths(badName));
    }

    [Fact]
    public void ResetIsolatedProfile_RefusesDefaultProfile()
    {
        var def = SettingsService.ResolveProfilePaths(null);
        Assert.Throws<InvalidOperationException>(() => SettingsService.ResetIsolatedProfile(def));
    }

    [Fact]
    public void IsolatedProfile_LoadAndReset_LeavesDefaultUntouched()
    {
        var uniqueName = "ut_" + Guid.NewGuid().ToString("N")[..8];
        var svc = new SettingsService(profileName: uniqueName, isolatedSkills: true);
        try
        {
            var initial = svc.Load();
            Assert.Equal(string.Empty, initial.GameDirectory);
            Assert.EndsWith("-" + uniqueName, initial.PendingModsDirectory);

            initial.GameDirectory = @"D:\FakeGame";
            svc.Save(initial);
            Assert.True(File.Exists(svc.SettingsPath));

            SettingsService.ResetIsolatedProfile(svc.Profile);
            Assert.False(File.Exists(svc.SettingsPath));
        }
        finally
        {
            if (svc.Profile.IsIsolated)
            {
                SettingsService.ResetIsolatedProfile(svc.Profile);
            }
        }
    }
}
