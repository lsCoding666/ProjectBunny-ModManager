using System.IO.Compression;
using ProjectBunny.Core.Services;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class SkillInstallerTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _skillsRoot;
    private readonly string _bundledRoot;

    public SkillInstallerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "pbmm-skill-tests-" + Guid.NewGuid().ToString("N"));
        _skillsRoot = Path.Combine(_tempRoot, "agents", "skills");
        _bundledRoot = Path.Combine(_tempRoot, "bundled");
        Directory.CreateDirectory(_bundledRoot);
    }

    [Fact]
    public void InstallBundledExportAndUninstall_FullLifecycleWorks()
    {
        var bundledDir = Path.Combine(_bundledRoot, "port-dx12-mods");
        Directory.CreateDirectory(Path.Combine(bundledDir, "scripts"));
        File.WriteAllText(Path.Combine(bundledDir, "SKILL.md"), """
        ---
        name: port-dx12-mods
        description: Port DX11 mods to DX12 v3.
        ---
        # Body
        """);
        File.WriteAllText(Path.Combine(bundledDir, "scripts", "tool.py"), "print('ok')");

        var svc = new SkillInstallerService(_skillsRoot, _bundledRoot);
        var before = svc.ListBundledSkills();
        Assert.Single(before);
        Assert.False(before[0].IsInstalled);

        var installRes = svc.InstallBundledSkill("port-dx12-mods");
        Assert.True(installRes.Success);
        Assert.True(File.Exists(Path.Combine(_skillsRoot, "port-dx12-mods", "SKILL.md")));

        var after = svc.ListBundledSkills();
        Assert.True(after[0].IsInstalled);
        Assert.True(after[0].IsUpToDate);

        var installed = svc.ListInstalledSkills();
        Assert.Single(installed);
        Assert.Equal("port-dx12-mods", installed[0].Name);
        Assert.Equal("Port DX11 mods to DX12 v3.", installed[0].Description);
        Assert.True(installed[0].MatchesBundled);

        // Export to ZIP, uninstall, then re-install from ZIP!
        var exportedZip = Path.Combine(_tempRoot, "exported.zip");
        var expRes = svc.ExportSkillToZip("port-dx12-mods", exportedZip);
        Assert.True(expRes.Success);
        Assert.True(File.Exists(exportedZip));

        var unRes = svc.UninstallSkill("port-dx12-mods");
        Assert.True(unRes.Success);
        Assert.Empty(svc.ListInstalledSkills());

        var zipRes = svc.InstallSkillFromSource(exportedZip);
        Assert.True(zipRes.Success);
        Assert.Single(svc.ListInstalledSkills());
    }

    [Fact]
    public void InstallSkillFromZip_RejectsZipWithoutSkillMd()
    {
        var badZip = Path.Combine(_tempRoot, "not-a-skill.zip");
        using (var arc = ZipFile.Open(badZip, ZipArchiveMode.Create))
        {
            var e = arc.CreateEntry("readme.txt");
            using var sw = new StreamWriter(e.Open());
            sw.Write("hello");
        }

        var svc = new SkillInstallerService(_skillsRoot, _bundledRoot);
        var res = svc.InstallSkillFromSource(badZip);
        Assert.False(res.Success);
    }

    [Fact]
    public void InstallBundledSkill_SucceedsWhenTargetFileIsLockedForRename()
    {
        var bundledDir = Path.Combine(_bundledRoot, "port-dx12-mods");
        Directory.CreateDirectory(bundledDir);
        File.WriteAllText(Path.Combine(bundledDir, "SKILL.md"), """
        ---
        name: port-dx12-mods
        description: v1
        ---
        # Body v1
        """);
        File.WriteAllText(Path.Combine(bundledDir, "stale.txt"), "old");

        var svc = new SkillInstallerService(_skillsRoot, _bundledRoot);
        Assert.True(svc.InstallBundledSkill("port-dx12-mods").Success);

        // Update bundled skill to v2 and drop stale file.
        File.WriteAllText(Path.Combine(bundledDir, "SKILL.md"), """
        ---
        name: port-dx12-mods
        description: v2
        ---
        # Body v2
        """);
        File.Delete(Path.Combine(bundledDir, "stale.txt"));

        // Hold an open handle inside targetDir (preventing Directory.Move while still allowing overwrite).
        var targetSkillMd = Path.Combine(_skillsRoot, "port-dx12-mods", "SKILL.md");
        using (var fs = new FileStream(targetSkillMd, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var updateRes = svc.InstallBundledSkill("port-dx12-mods", overwrite: true);
            Assert.True(updateRes.Success, updateRes.Message);
        }

        Assert.Contains("# Body v2", File.ReadAllText(targetSkillMd));
        Assert.False(File.Exists(Path.Combine(_skillsRoot, "port-dx12-mods", "stale.txt")));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
