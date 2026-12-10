using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ProjectBunny.Core.GameBanana;

namespace ProjectBunny.Core.Services;

public static class PendingModStatus
{
    public const string Pending = "pending";
    public const string Converted = "converted";
    public const string Installed = "installed";

    public static string Normalize(string? status)
    {
        return status?.Trim().ToLowerInvariant() switch
        {
            Converted => Converted,
            Installed => Installed,
            _ => Pending
        };
    }
}

public sealed class PendingModMetadata
{
    public int SchemaVersion { get; set; } = 1;
    public string Source { get; set; } = "gamebanana";
    public int GameId { get; set; } = GameBananaConstants.ZzzGameId;
    public long ModId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Character { get; set; } = "General";
    public string RootCategory { get; set; } = string.Empty;
    public string Submitter { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string ProfileUrl { get; set; } = string.Empty;
    public long FileId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public long FileSize { get; set; }
    public string? Md5 { get; set; }
    public DateTimeOffset DownloadedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public string Status { get; set; } = PendingModStatus.Pending;
    public string? PreviewImage { get; set; }
    public string? OutputDx12ZipPath { get; set; }
    public string? InstalledModId { get; set; }
}

public sealed record PendingModEntry(
    string Id,
    long? GameBananaModId,
    string Name,
    string Character,
    string Submitter,
    string Status,
    string FolderPath,
    string? ArchivePath,
    long FileSize,
    DateTimeOffset DownloadedAt,
    string? ProfileUrl,
    string? PreviewImagePath,
    string? OutputDx12ZipPath,
    string? InstalledModId,
    bool HasMetadata)
{
    public string FormattedSize => GbModFile.FormatBytes(FileSize);

    public string StatusLabel => Status switch
    {
        PendingModStatus.Converted => "已转换待导入",
        PendingModStatus.Installed => "已导入游戏",
        _ => "待转换"
    };
}

public sealed class StagingQueueService
{
    public const string MetaFileName = "source-meta.json";

    private static readonly string[] ArchiveExtensions = [".zip", ".7z", ".rar"];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static async Task WriteMetadataAsync(string metaPath, PendingModMetadata meta, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(metaPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(meta, JsonOptions);
        var temp = Path.Combine(dir ?? ".", $".meta-{Guid.NewGuid():N}.tmp");
        await File.WriteAllTextAsync(temp, json, new UTF8Encoding(false), ct);
        try
        {
            File.Move(temp, metaPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public IReadOnlyList<PendingModEntry> ScanPendingMods(string pendingRoot, string? statusFilter = null)
    {
        if (string.IsNullOrWhiteSpace(pendingRoot) || !Directory.Exists(pendingRoot))
        {
            return [];
        }

        var fullRoot = Path.GetFullPath(pendingRoot);
        var entries = new List<PendingModEntry>();
        var coveredDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Structured folders containing source-meta.json (up to 3 levels deep).
        foreach (var metaFile in Directory.EnumerateFiles(fullRoot, MetaFileName, SearchOption.AllDirectories))
        {
            var folder = Path.GetDirectoryName(metaFile)!;
            coveredDirs.Add(folder);
            try
            {
                var meta = JsonSerializer.Deserialize<PendingModMetadata>(File.ReadAllText(metaFile), JsonOptions);
                if (meta is null) continue;

                var archivePath = !string.IsNullOrWhiteSpace(meta.FileName)
                    ? Path.Combine(folder, meta.FileName)
                    : FindFirstArchive(folder);

                if (archivePath is not null && !File.Exists(archivePath))
                {
                    archivePath = FindFirstArchive(folder);
                }

                var fileSize = meta.FileSize;
                if (fileSize <= 0 && archivePath is not null && File.Exists(archivePath))
                {
                    fileSize = new FileInfo(archivePath).Length;
                }

                var previewPath = !string.IsNullOrWhiteSpace(meta.PreviewImage)
                    ? Path.Combine(folder, meta.PreviewImage)
                    : null;
                if (previewPath is not null && !File.Exists(previewPath))
                {
                    previewPath = null;
                }

                var detectedOutputZip = !string.IsNullOrWhiteSpace(meta.OutputDx12ZipPath) && File.Exists(meta.OutputDx12ZipPath)
                    ? meta.OutputDx12ZipPath
                    : DetectDx12OutputZip(folder, archivePath);

                var id = meta.ModId > 0
                    ? $"gb-{meta.ModId}"
                    : Path.GetRelativePath(fullRoot, folder).Replace('\\', '/');

                entries.Add(new PendingModEntry(
                    id,
                    meta.ModId > 0 ? meta.ModId : null,
                    string.IsNullOrWhiteSpace(meta.Name) ? Path.GetFileName(folder) : meta.Name,
                    string.IsNullOrWhiteSpace(meta.Character) ? "General" : meta.Character,
                    meta.Submitter ?? string.Empty,
                    PendingModStatus.Normalize(meta.Status),
                    folder,
                    archivePath,
                    fileSize,
                    meta.DownloadedAtUtc.ToLocalTime(),
                    string.IsNullOrWhiteSpace(meta.ProfileUrl) ? null : meta.ProfileUrl,
                    previewPath,
                    detectedOutputZip,
                    meta.InstalledModId,
                    HasMetadata: true));
            }
            catch
            {
                // Ignore corrupted metadata file.
            }
        }

        // 2. Also detect loose archive files placed directly in PendingMods root by the user.
        foreach (var file in Directory.EnumerateFiles(fullRoot, "*.*", SearchOption.TopDirectoryOnly))
        {
            var ext = Path.GetExtension(file);
            if (!ArchiveExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) continue;
            var fi = new FileInfo(file);
            entries.Add(new PendingModEntry(
                "file:" + fi.Name,
                null,
                Path.GetFileNameWithoutExtension(fi.Name),
                "Unassigned",
                string.Empty,
                PendingModStatus.Pending,
                fullRoot,
                file,
                fi.Length,
                new DateTimeOffset(fi.LastWriteTimeUtc).ToLocalTime(),
                null,
                null,
                null,
                null,
                HasMetadata: false));
        }

        var normalizedFilter = string.IsNullOrWhiteSpace(statusFilter) || statusFilter.Equals("all", StringComparison.OrdinalIgnoreCase)
            ? null
            : PendingModStatus.Normalize(statusFilter);

        return entries
            .Where(e => normalizedFilter is null || e.Status == normalizedFilter)
            .OrderByDescending(e => e.DownloadedAt)
            .ToList();
    }

    public HashSet<long> GetDownloadedGameBananaModIds(string pendingRoot)
    {
        return ScanPendingMods(pendingRoot)
            .Where(e => e.GameBananaModId.HasValue)
            .Select(e => e.GameBananaModId!.Value)
            .ToHashSet();
    }

    public PendingModEntry? FindEntry(string pendingRoot, string idOrPathOrModId)
    {
        var entries = ScanPendingMods(pendingRoot);
        var needle = idOrPathOrModId.Trim();

        return entries.FirstOrDefault(e =>
            string.Equals(e.Id, needle, StringComparison.OrdinalIgnoreCase)
            || (e.GameBananaModId.HasValue && string.Equals(e.GameBananaModId.Value.ToString(), needle, StringComparison.Ordinal))
            || string.Equals(Path.GetFullPath(e.FolderPath).TrimEnd('\\'), TryFullPath(needle), StringComparison.OrdinalIgnoreCase)
            || (e.ArchivePath is not null && string.Equals(Path.GetFullPath(e.ArchivePath), TryFullPath(needle), StringComparison.OrdinalIgnoreCase)));
    }

    public async Task<PendingModEntry> UpdateStatusAsync(
        string pendingRoot,
        string idOrPathOrModId,
        string newStatus,
        string? outputDx12ZipPath = null,
        string? installedModId = null,
        CancellationToken ct = default)
    {
        var entry = FindEntry(pendingRoot, idOrPathOrModId)
            ?? throw new InvalidOperationException($"在待转换目录中找不到条目：{idOrPathOrModId}");

        var normalizedStatus = PendingModStatus.Normalize(newStatus);
        var metaPath = Path.Combine(entry.FolderPath, MetaFileName);
        PendingModMetadata meta;
        if (File.Exists(metaPath))
        {
            meta = JsonSerializer.Deserialize<PendingModMetadata>(await File.ReadAllTextAsync(metaPath, ct), JsonOptions)
                ?? new PendingModMetadata();
        }
        else
        {
            // Loose file in root cannot share root source-meta.json; wrap it into a dedicated folder if needed.
            if (string.Equals(Path.GetFullPath(entry.FolderPath).TrimEnd('\\'), Path.GetFullPath(pendingRoot).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("根目录下的散落压缩包不包含元数据目录，请先放入子文件夹后再标记状态。");
            }
            meta = new PendingModMetadata
            {
                Source = "local",
                Name = entry.Name,
                Character = entry.Character,
                FileName = entry.ArchivePath is not null ? Path.GetFileName(entry.ArchivePath) : string.Empty,
                FileSize = entry.FileSize
            };
        }

        meta.Status = normalizedStatus;
        if (!string.IsNullOrWhiteSpace(outputDx12ZipPath))
        {
            meta.OutputDx12ZipPath = Path.GetFullPath(outputDx12ZipPath);
        }
        if (!string.IsNullOrWhiteSpace(installedModId))
        {
            meta.InstalledModId = installedModId;
        }

        await WriteMetadataAsync(metaPath, meta, ct);
        return FindEntry(pendingRoot, entry.Id) ?? entry with
        {
            Status = normalizedStatus,
            OutputDx12ZipPath = meta.OutputDx12ZipPath,
            InstalledModId = meta.InstalledModId
        };
    }

    public string ExtractZipInPlace(PendingModEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.ArchivePath) || !File.Exists(entry.ArchivePath))
        {
            throw new InvalidOperationException("找不到可解压的压缩包文件。");
        }

        if (!Path.GetExtension(entry.ArchivePath).Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("内置解压仅支持 .zip 格式；.7z/.rar 请使用 7-Zip / WinRAR 解压或直接交给转换脚本处理。");
        }

        var extractDir = Path.Combine(entry.FolderPath, "extracted");
        Directory.CreateDirectory(extractDir);
        using var archive = ZipFile.OpenRead(entry.ArchivePath);
        foreach (var item in archive.Entries)
        {
            if (string.IsNullOrEmpty(item.Name) || item.FullName.EndsWith('/') || item.FullName.EndsWith('\\'))
            {
                continue;
            }
            var safeRel = D3dxIniParser.ValidateMemberPath(item.FullName);
            var dest = Path.Combine(extractDir, safeRel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            item.ExtractToFile(dest, overwrite: true);
        }
        return extractDir;
    }

    public void DeleteEntry(string pendingRoot, PendingModEntry entry)
    {
        var fullRoot = Path.GetFullPath(pendingRoot).TrimEnd('\\');
        var fullFolder = Path.GetFullPath(entry.FolderPath).TrimEnd('\\');

        if (string.Equals(fullFolder, fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            if (entry.ArchivePath is not null && File.Exists(entry.ArchivePath))
            {
                File.Delete(entry.ArchivePath);
            }
            return;
        }

        if (!fullFolder.StartsWith(fullRoot + "\\", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("拒绝删除待转换目录之外的路径。");
        }

        if (Directory.Exists(fullFolder))
        {
            Directory.Delete(fullFolder, recursive: true);
        }
    }

    public static string BuildAiPortingPrompt(PendingModEntry entry)
    {
        var sb = new StringBuilder();
        sb.AppendLine("请使用 port-dx12-mods 技能将以下 DX11 原版 Mod 移植为 Project Bunny DX12 v3 Mod，打包 DX12 安装 ZIP，并用 pbmm.exe 导入或更新状态：");
        sb.AppendLine($"- 角色/分类：{entry.Character}");
        sb.AppendLine($"- Mod 名称：{entry.Name}");
        if (!string.IsNullOrWhiteSpace(entry.ArchivePath))
        {
            sb.AppendLine($"- 原版压缩包：{entry.ArchivePath}");
        }
        sb.AppendLine($"- 待转换目录：{entry.FolderPath}");
        if (!string.IsNullOrWhiteSpace(entry.ProfileUrl))
        {
            sb.AppendLine($"- GameBanana 来源：{entry.ProfileUrl}");
        }
        sb.AppendLine($"- 队列条目 ID：{entry.Id}");
        return sb.ToString().TrimEnd();
    }

    private static string? FindFirstArchive(string folder)
    {
        return Directory.EnumerateFiles(folder, "*.*", SearchOption.TopDirectoryOnly)
            .FirstOrDefault(f => ArchiveExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase));
    }

    private static string? DetectDx12OutputZip(string folder, string? originalArchivePath)
    {
        foreach (var zip in Directory.EnumerateFiles(folder, "*.zip", SearchOption.TopDirectoryOnly))
        {
            if (originalArchivePath is not null && string.Equals(Path.GetFullPath(zip), Path.GetFullPath(originalArchivePath), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            try
            {
                using var archive = ZipFile.OpenRead(zip);
                if (archive.Entries.Any(e => Path.GetFileName(e.FullName).Equals(Dx12ModService.PackageManifestName, StringComparison.OrdinalIgnoreCase)))
                {
                    return zip;
                }
            }
            catch
            {
                // Skip unreadable zip.
            }
        }
        return null;
    }

    private static string TryFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd('\\');
        }
        catch
        {
            return path;
        }
    }
}
