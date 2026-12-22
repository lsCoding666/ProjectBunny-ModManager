using System.IO.Compression;
using ProjectBunny.Core.Services;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class StagingQueueTests : IDisposable
{
    private readonly string _pendingDir;
    private readonly StagingQueueService _staging = new();

    public StagingQueueTests()
    {
        _pendingDir = Path.Combine(Path.GetTempPath(), "pbmm-staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_pendingDir);
    }

    [Fact]
    public async Task ScanMarkPromptAndExtract_WorkEndToEnd()
    {
        var modDir = Path.Combine(_pendingDir, "Ellen Joe", "754070-Ellen_Test");
        Directory.CreateDirectory(modDir);
        var zipPath = Path.Combine(modDir, "ellen_orig.zip");
        using (var arc = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var e = arc.CreateEntry("Ellen/Ellen.ini");
            using var sw = new StreamWriter(e.Open());
            sw.Write("[TextureOverrideA]\nhash = 12345678\n");
        }

        await StagingQueueService.WriteMetadataAsync(Path.Combine(modDir, StagingQueueService.MetaFileName), new PendingModMetadata
        {
            ModId = 754070,
            Name = "Ellen Test",
            Character = "Ellen Joe",
            FileName = "ellen_orig.zip",
            ProfileUrl = "https://gamebanana.com/mods/754070"
        });

        var items = _staging.ScanPendingMods(_pendingDir);
        Assert.Single(items);
        Assert.Equal("gb-754070", items[0].Id);

        var prompt = StagingQueueService.BuildAiPortingPrompt(items[0]);
        Assert.Contains("port-dx12-mods", prompt);
        Assert.Contains("ellen_orig.zip", prompt);
        Assert.Contains("Ellen Joe", prompt);

        var extracted = _staging.ExtractZipInPlace(items[0]);
        Assert.True(File.Exists(Path.Combine(extracted, "Ellen", "Ellen.ini")));

        var updated = await _staging.UpdateStatusAsync(_pendingDir, "754070", PendingModStatus.Converted, outputDx12ZipPath: zipPath);
        Assert.Equal(PendingModStatus.Converted, updated.Status);
        Assert.Equal(zipPath, updated.OutputDx12ZipPath);
    }

    [Fact]
    public async Task InspectAndImportLocalDx11Zip_AutoMatchesCharacterExtractsCoverAndAvoidsShaderTextures()
    {
        var srcDir = Path.Combine(_pendingDir, "incoming");
        Directory.CreateDirectory(srcDir);
        var srcZip = Path.Combine(srcDir, "Robin_Summer_Outfit_09f4e.zip");
        byte[] fakeCoverPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02, 0x03];
        byte[] fakeShaderAtlasPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0xFF];

        using (var arc = ZipFile.Open(srcZip, ZipArchiveMode.Create))
        {
            var iniEntry = arc.CreateEntry("RobinSummer/Robin.ini");
            using (var sw = new StreamWriter(iniEntry.Open()))
            {
                sw.WriteLine("[TextureOverrideRobinBodyA]");
                sw.WriteLine("hash = deadbeef");
                sw.WriteLine("ps-t0 = ResourceUiAtlas");
                sw.WriteLine("[ResourceUiAtlas]");
                sw.WriteLine("filename = res/ui_atlas.png");
            }

            var texEntry = arc.CreateEntry("RobinSummer/res/ui_atlas.png");
            using (var ts = texEntry.Open()) ts.Write(fakeShaderAtlasPng);

            var coverEntry = arc.CreateEntry("RobinSummer/preview.png");
            using (var cs = coverEntry.Open()) cs.Write(fakeCoverPng);
        }

        var converter = new Dx11AutoConverterService();
        var inspection = converter.InspectPackageForStaging(srcZip);

        Assert.Equal("Robin Summer Outfit", inspection.SuggestedName);
        Assert.Equal("robin", inspection.SuggestedCharacterId);
        Assert.Equal("知更鸟", inspection.SuggestedCharacterNameZh);
        Assert.Equal("Robin", inspection.SuggestedCharacterNameEn);
        Assert.NotNull(inspection.EmbeddedPreviewBytes);
        Assert.Equal(fakeCoverPng, inspection.EmbeddedPreviewBytes);
        Assert.Equal(".png", inspection.EmbeddedPreviewExtension);

        var imported1 = await _staging.ImportLocalPackageAsync(
            _pendingDir,
            new LocalPendingImportRequest(
                SourceArchivePath: srcZip,
                Name: "知更鸟夏日皮肤",
                Character: inspection.SuggestedCharacterId,
                Submitter: "monsoon04",
                ProfileUrl: "https://gamebanana.com/mods/750612",
                Notes: "按 / 打开切换面板",
                PreviewImageBytes: inspection.EmbeddedPreviewBytes,
                PreviewImageExtension: inspection.EmbeddedPreviewExtension));

        Assert.Equal("知更鸟夏日皮肤", imported1.Name);
        Assert.Equal("Robin", imported1.Character);
        Assert.Equal("monsoon04", imported1.Submitter);
        Assert.Equal("https://gamebanana.com/mods/750612", imported1.ProfileUrl);
        Assert.Equal("按 / 打开切换面板", imported1.Notes);
        Assert.True(File.Exists(imported1.ArchivePath));
        Assert.True(File.Exists(imported1.PreviewImagePath));

        // Importing a second time with the same name must create a non-colliding `-2` folder instead of overwriting.
        var imported2 = await _staging.ImportLocalPackageAsync(
            _pendingDir,
            new LocalPendingImportRequest(
                SourceArchivePath: srcZip,
                Name: "知更鸟夏日皮肤",
                Character: "知更鸟"));

        Assert.NotEqual(imported1.FolderPath, imported2.FolderPath);
        Assert.EndsWith("-2", imported2.FolderPath, StringComparison.OrdinalIgnoreCase);

        var scanned = _staging.ScanPendingMods(_pendingDir);
        Assert.Contains(scanned, x => x.FolderPath == imported1.FolderPath && x.Notes == "按 / 打开切换面板");
        Assert.Contains(scanned, x => x.FolderPath == imported2.FolderPath);

        var prompt = StagingQueueService.BuildAiPortingPrompt(imported1);
        Assert.Contains("按 / 打开切换面板", prompt);
    }

    [Fact]
    public async Task ImportLocalPackageAsync_FolderSource_PacksToZipAndPreservesSourceFolder()
    {
        var zzmiModDir = Path.Combine(Path.GetTempPath(), "pbmm_zzmi_folder_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(zzmiModDir, "Textures"));
            File.WriteAllText(Path.Combine(zzmiModDir, "Ellen.ini"), "[TextureOverrideEllenBody]\nhash = 12345678\n");
            File.WriteAllBytes(Path.Combine(zzmiModDir, "Textures", "diffuse.dds"), [1, 2, 3, 4]);

            var imported = await _staging.ImportLocalPackageAsync(
                _pendingDir,
                new LocalPendingImportRequest(
                    SourceArchivePath: zzmiModDir,
                    Name: "艾莲测试文件夹",
                    Character: "艾莲"));

            Assert.Equal("Ellen Joe", imported.Character);
            Assert.NotNull(imported.ArchivePath);
            Assert.True(File.Exists(imported.ArchivePath));
            Assert.EndsWith(".zip", imported.ArchivePath, StringComparison.OrdinalIgnoreCase);

            using var archive = System.IO.Compression.ZipFile.OpenRead(imported.ArchivePath!);
            Assert.Contains(archive.Entries, e => e.FullName.Equals("Ellen.ini", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(archive.Entries, e => e.FullName.Replace('\\', '/').Equals("Textures/diffuse.dds", StringComparison.OrdinalIgnoreCase));

            // Source ZZMI folder must remain intact
            Assert.True(File.Exists(Path.Combine(zzmiModDir, "Ellen.ini")));
        }
        finally
        {
            if (Directory.Exists(zzmiModDir)) Directory.Delete(zzmiModDir, recursive: true);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_pendingDir)) Directory.Delete(_pendingDir, recursive: true);
    }
}
