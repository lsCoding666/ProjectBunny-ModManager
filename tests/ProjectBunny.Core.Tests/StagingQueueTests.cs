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

    public void Dispose()
    {
        if (Directory.Exists(_pendingDir)) Directory.Delete(_pendingDir, recursive: true);
    }
}
