using System.IO.Compression;
using System.Security.Cryptography;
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
    public string? Notes { get; set; }
    public string? SourceDirectory { get; set; }
}

public sealed record LocalPendingImportRequest(
    string SourceArchivePath,
    string? Name = null,
    string? Character = null,
    string? Submitter = null,
    string? ProfileUrl = null,
    string? Notes = null,
    string? PreviewImagePath = null,
    byte[]? PreviewImageBytes = null,
    string? PreviewImageExtension = null,
    bool LinkFolderInPlace = false);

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
    bool HasMetadata,
    string? Notes = null)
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

    private static readonly HashSet<string> SystemIniFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "d3dx.ini",
        "d3dx_user.ini",
        "desktop.ini"
    };

    private static readonly HashSet<string> IgnoredDiscoverySubdirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        "__pycache__",
        "node_modules",
        "ShaderFixes",
        "Core",
        "Buffers",
        "Buffer",
        "Textures",
        "Texture",
        "Meshes",
        "Mesh",
        "Resources",
        "Resource",
        "Shaders",
        "Shader",
        "PortMeshes",
        "PortTextures",
        "Mods_Backup",
        "Backups",
        "backup",
        "extracted"
    };

    private static readonly HashSet<string> ComponentSubdirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "body", "head", "face", "hair", "legs", "leg", "arm", "arms",
        "dress", "skirt", "coat", "jacket", "shirt", "pants", "shoes", "boots",
        "hat", "tail", "wings", "wing", "eyes", "eye", "mouth", "weapon", "weapons",
        "acc", "accessory", "accessories", "extras", "extra", "fx", "effect", "effects",
        "ui", "icon", "icons", "tex", "texture", "textures", "mesh", "meshes",
        "buf", "buffer", "buffers", "shader", "shaders", "res", "resource", "resources",
        "part1", "part2", "parta", "partb", "lod0", "lod1"
    };

    public static bool IsSystemIniFileName(string fileName) => SystemIniFileNames.Contains(fileName);

    /// <summary>
    /// Discovers individual DX11 mod folders under a user-selected directory.
    /// Returns the root itself when it is already a single mod (or single multi-part mod),
    /// or recursively expands container/collection folders (e.g. ZZMI\Mods\Character\Mod).
    /// Performs lazy .ini existence checks only and never scans asset payloads.
    /// </summary>
    public static List<string> DiscoverDx11ModFolders(string rootDirectory, int maxDepth = 4)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory))
        {
            return [];
        }

        var fullRoot = Path.GetFullPath(rootDirectory).TrimEnd('\\', '/');
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var discovered = new List<string>();
        DiscoverDx11ModFoldersCore(fullRoot, depth: 0, maxDepth, visited, discovered);
        return discovered;
    }

    private static void DiscoverDx11ModFoldersCore(
        string dir,
        int depth,
        int maxDepth,
        HashSet<string> visited,
        List<string> results)
    {
        if (!visited.Add(dir))
        {
            return;
        }

        IEnumerable<string> directFiles;
        IEnumerable<string> directDirs;
        try
        {
            directFiles = Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly);
            directDirs = Directory.EnumerateDirectories(dir, "*", SearchOption.TopDirectoryOnly);
        }
        catch
        {
            return;
        }

        var hasRootD3dxIni = false;
        var hasRootModIni = false;
        foreach (var file in directFiles)
        {
            var name = Path.GetFileName(file);
            if (name.Equals("d3dx.ini", StringComparison.OrdinalIgnoreCase))
            {
                hasRootD3dxIni = true;
            }
            if (name.EndsWith(".ini", StringComparison.OrdinalIgnoreCase) && !IsSystemIniFileName(name))
            {
                hasRootModIni = true;
                break;
            }
        }

        if (hasRootModIni)
        {
            results.Add(dir);
            return;
        }

        if (depth >= maxDepth)
        {
            if (ContainsAnyModIni(dir, maxDepth: 4))
            {
                results.Add(dir);
            }
            return;
        }

        var candidateDirs = directDirs
            .Where(sub =>
            {
                try
                {
                    var attr = File.GetAttributes(sub);
                    if ((attr & FileAttributes.ReparsePoint) != 0) return false;
                }
                catch
                {
                    return false;
                }
                var subName = Path.GetFileName(sub);
                return !IgnoredDiscoverySubdirNames.Contains(subName);
            })
            .OrderBy(sub => sub, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // XXMI / ZZMI root directory: focus on its Mods folder directly.
        if (hasRootD3dxIni)
        {
            var modsDir = candidateDirs.FirstOrDefault(d => Path.GetFileName(d).Equals("Mods", StringComparison.OrdinalIgnoreCase));
            if (modsDir is not null)
            {
                DiscoverDx11ModFoldersCore(modsDir, depth + 1, maxDepth, visited, results);
                return;
            }
        }

        var iniChildren = candidateDirs
            .Where(sub => ContainsAnyModIni(sub, maxDepth: 5))
            .ToList();

        if (iniChildren.Count == 0)
        {
            return;
        }

        // A single multi-part mod with no root ini (e.g. Body/body.ini + Hair/hair.ini).
        var allComponentFolders = iniChildren.All(sub => ComponentSubdirNames.Contains(Path.GetFileName(sub)));
        if (allComponentFolders)
        {
            results.Add(dir);
            return;
        }

        // Recurse into each child: unwraps single wrapper folders and expands multi-mod / character collections.
        foreach (var child in iniChildren)
        {
            DiscoverDx11ModFoldersCore(child, depth + 1, maxDepth, visited, results);
        }
    }

    private static bool ContainsAnyModIni(string dir, int maxDepth)
    {
        var stack = new Stack<(string Path, int Depth)>();
        stack.Push((dir, 0));

        while (stack.Count > 0)
        {
            var (current, depth) = stack.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(current, "*.ini", SearchOption.TopDirectoryOnly))
                {
                    var name = Path.GetFileName(file);
                    if (!IsSystemIniFileName(name))
                    {
                        return true;
                    }
                }

                if (depth >= maxDepth)
                {
                    continue;
                }

                foreach (var sub in Directory.EnumerateDirectories(current, "*", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                    }
                    catch
                    {
                        continue;
                    }
                    var subName = Path.GetFileName(sub);
                    if (!IgnoredDiscoverySubdirNames.Contains(subName))
                    {
                        stack.Push((sub, depth + 1));
                    }
                }
            }
            catch
            {
                // Skip unreadable folders.
            }
        }

        return false;
    }

    private static long ComputeDirectorySizeSafe(string dir)
    {
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; } catch { }
            }
        }
        catch
        {
            // Best-effort size calculation.
        }
        return total;
    }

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

                if (archivePath is null && !string.IsNullOrWhiteSpace(meta.SourceDirectory) && Directory.Exists(meta.SourceDirectory))
                {
                    archivePath = Path.GetFullPath(meta.SourceDirectory).TrimEnd('\\', '/');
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
                    HasMetadata: true,
                    Notes: string.IsNullOrWhiteSpace(meta.Notes) ? null : meta.Notes));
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

    public async Task<PendingModEntry> ImportLocalPackageAsync(
        string pendingRoot,
        LocalPendingImportRequest request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(pendingRoot))
        {
            throw new InvalidOperationException("未配置 PendingMods 待转换目录。");
        }

        if (string.IsNullOrWhiteSpace(request.SourceArchivePath)
            || (!File.Exists(request.SourceArchivePath) && !Directory.Exists(request.SourceArchivePath)))
        {
            throw new FileNotFoundException($"找不到要导入的压缩包或文件夹：{request.SourceArchivePath}");
        }

        var srcFull = Path.GetFullPath(request.SourceArchivePath).TrimEnd('\\', '/');
        var isDirectory = Directory.Exists(srcFull);
        var ext = isDirectory ? ".zip" : Path.GetExtension(srcFull);
        if (!isDirectory && !ArchiveExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"不支持的压缩包格式：{ext}（支持 .zip / .7z / .rar 或 Mod 文件夹）。");
        }

        if (isDirectory && !Directory.EnumerateFiles(srcFull, "*", SearchOption.AllDirectories).Any())
        {
            throw new InvalidOperationException($"要导入的文件夹为空：{srcFull}");
        }

        var resolvedChar = ZzzCharacterRegistry.Resolve(request.Character);
        var canonicalCharacter = resolvedChar is not null
            ? resolvedChar.NameEn
            : (string.IsNullOrWhiteSpace(request.Character) ? "General" : request.Character.Trim());

        var categoryFolder = SanitizePathSegment(canonicalCharacter, "General", 48);
        var modName = !string.IsNullOrWhiteSpace(request.Name)
            ? request.Name.Trim()
            : (isDirectory ? Path.GetFileName(srcFull) : Path.GetFileNameWithoutExtension(srcFull));
        var baseFolderSlug = SanitizePathSegment(modName, "local-mod", 64);

        var fullRoot = Path.GetFullPath(pendingRoot);
        if (isDirectory)
        {
            var srcWithSep = srcFull + Path.DirectorySeparatorChar;
            var rootWithSep = fullRoot.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            if (rootWithSep.StartsWith(srcWithSep, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("不能将包含 PendingMods 待转换目录本身的上级目录作为单个 Mod 导入。");
            }
        }

        var charRoot = Path.Combine(fullRoot, categoryFolder);
        Directory.CreateDirectory(charRoot);

        var targetDir = Path.Combine(charRoot, baseFolderSlug);
        var suffix = 2;
        while (Directory.Exists(targetDir) && Directory.EnumerateFileSystemEntries(targetDir).Any())
        {
            targetDir = Path.Combine(charRoot, $"{baseFolderSlug}-{suffix}");
            suffix++;
        }
        Directory.CreateDirectory(targetDir);

        var linkInPlace = isDirectory && request.LinkFolderInPlace;
        var safeFileName = linkInPlace
            ? string.Empty
            : (isDirectory
                ? SanitizeFileName(baseFolderSlug + ".zip", "source.zip")
                : SanitizeFileName(Path.GetFileName(srcFull), "source" + ext.ToLowerInvariant()));
        string? destArchivePath = linkInPlace ? null : Path.Combine(targetDir, safeFileName);
        long finalFileSize;
        string? md5Hex = null;

        if (linkInPlace)
        {
            finalFileSize = await Task.Run(() => ComputeDirectorySizeSafe(srcFull), ct);
        }
        else if (isDirectory)
        {
            if (File.Exists(destArchivePath!))
            {
                File.Delete(destArchivePath!);
            }
            await Task.Run(
                () => ZipFile.CreateFromDirectory(srcFull, destArchivePath!, CompressionLevel.Fastest, includeBaseDirectory: false),
                ct);
            var fi = new FileInfo(destArchivePath!);
            finalFileSize = fi.Length;
            await using var fs = File.OpenRead(destArchivePath!);
            var hash = await MD5.HashDataAsync(fs, ct);
            md5Hex = Convert.ToHexString(hash).ToLowerInvariant();
        }
        else
        {
            if (!string.Equals(srcFull, destArchivePath, StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(srcFull, destArchivePath!, overwrite: true);
            }
            var fi = new FileInfo(destArchivePath!);
            finalFileSize = fi.Length;
            await using var fs = File.OpenRead(destArchivePath!);
            var hash = await MD5.HashDataAsync(fs, ct);
            md5Hex = Convert.ToHexString(hash).ToLowerInvariant();
        }

        string? savedPreviewName = null;
        if (!string.IsNullOrWhiteSpace(request.PreviewImagePath) && File.Exists(request.PreviewImagePath))
        {
            var imgExt = Path.GetExtension(request.PreviewImagePath).ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(imgExt) || imgExt.Length > 5) imgExt = ".png";
            savedPreviewName = "preview" + imgExt;
            File.Copy(request.PreviewImagePath, Path.Combine(targetDir, savedPreviewName), overwrite: true);
        }
        else if (request.PreviewImageBytes is { Length: > 0 })
        {
            var imgExt = string.IsNullOrWhiteSpace(request.PreviewImageExtension)
                ? ".png"
                : (request.PreviewImageExtension.StartsWith('.') ? request.PreviewImageExtension.ToLowerInvariant() : "." + request.PreviewImageExtension.ToLowerInvariant());
            savedPreviewName = "preview" + imgExt;
            await File.WriteAllBytesAsync(Path.Combine(targetDir, savedPreviewName), request.PreviewImageBytes, ct);
        }

        var meta = new PendingModMetadata
        {
            SchemaVersion = 1,
            Source = linkInPlace ? "local-folder" : "local",
            GameId = GameBananaConstants.ZzzGameId,
            ModId = 0,
            Name = modName,
            Character = canonicalCharacter,
            RootCategory = "Skins",
            Submitter = request.Submitter?.Trim() ?? string.Empty,
            ProfileUrl = request.ProfileUrl?.Trim() ?? string.Empty,
            Notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim(),
            FileName = safeFileName,
            FileSize = finalFileSize,
            Md5 = md5Hex,
            SourceDirectory = linkInPlace ? srcFull : null,
            DownloadedAtUtc = DateTimeOffset.UtcNow,
            Status = PendingModStatus.Pending,
            PreviewImage = savedPreviewName
        };

        var metaPath = Path.Combine(targetDir, MetaFileName);
        await WriteMetadataAsync(metaPath, meta, ct);

        return FindEntry(fullRoot, targetDir)
               ?? new PendingModEntry(
                   Path.GetRelativePath(fullRoot, targetDir).Replace('\\', '/'),
                   null,
                   modName,
                   canonicalCharacter,
                   meta.Submitter,
                   PendingModStatus.Pending,
                   targetDir,
                   linkInPlace ? srcFull : destArchivePath,
                   finalFileSize,
                   meta.DownloadedAtUtc.ToLocalTime(),
                   string.IsNullOrWhiteSpace(meta.ProfileUrl) ? null : meta.ProfileUrl,
                   savedPreviewName is not null ? Path.Combine(targetDir, savedPreviewName) : null,
                   null,
                   null,
                   HasMetadata: true,
                   Notes: meta.Notes);
    }

    public static string BuildAiPortingPrompt(PendingModEntry entry)
    {
        var sb = new StringBuilder();
        sb.AppendLine("请使用 port-dx12-mods 技能将以下 DX11 原版 Mod 移植为 Project Bunny DX12 v3 Mod，打包 DX12 安装 ZIP，并用 pbmm.exe 导入或更新状态：");
        sb.AppendLine($"- 角色/分类：{entry.Character}");
        sb.AppendLine($"- Mod 名称：{entry.Name}");
        if (!string.IsNullOrWhiteSpace(entry.ArchivePath))
        {
            var label = Directory.Exists(entry.ArchivePath) ? "原版文件夹" : "原版压缩包";
            sb.AppendLine($"- {label}：{entry.ArchivePath}");
        }
        sb.AppendLine($"- 待转换目录：{entry.FolderPath}");
        if (!string.IsNullOrWhiteSpace(entry.ProfileUrl))
        {
            sb.AppendLine($"- 来源链接：{entry.ProfileUrl}");
        }
        if (!string.IsNullOrWhiteSpace(entry.Notes))
        {
            sb.AppendLine($"- 备注说明：{entry.Notes}");
        }
        sb.AppendLine($"- 队列条目 ID：{entry.Id}");
        return sb.ToString().TrimEnd();
    }

    private static string SanitizePathSegment(string? raw, string fallback, int maxLen = 64)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(raw.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim('.', ' ');
        if (cleaned.Length > maxLen) cleaned = cleaned[..maxLen].Trim('.', ' ');
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    private static string SanitizeFileName(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(raw.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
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
