using System.IO.Compression;
using System.Text.RegularExpressions;
using SharpCompress.Archives;

namespace ProjectBunny.Core.Services.Converter;

internal sealed class ModSourceVfs : IDisposable
{
    private readonly Dictionary<string, byte[]> _memoryEntries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _diskEntries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _entrySizes = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _allKeys = [];

    public static ModSourceVfs Open(string sourcePath, bool iniOnly)
    {
        var vfs = new ModSourceVfs();
        var full = Path.GetFullPath(sourcePath);

        if (Directory.Exists(full))
        {
            foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories)
                         .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                var rel = Path.GetRelativePath(full, file).Replace('\\', '/');
                vfs._allKeys.Add(rel);
                vfs._diskEntries[rel] = file;
                try { vfs._entrySizes[rel] = new FileInfo(file).Length; } catch { }
            }
            return vfs;
        }

        if (!File.Exists(full))
        {
            throw new InvalidOperationException($"找不到源 Mod 文件或目录：{sourcePath}");
        }

        var ext = Path.GetExtension(full).ToLowerInvariant();
        if (ext == ".zip")
        {
            using var zip = ZipFile.OpenRead(full);
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name) || entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;
                var key = entry.FullName.Replace('\\', '/').TrimStart('/');
                vfs._allKeys.Add(key);
                vfs._entrySizes[key] = entry.Length;
                var isIni = key.EndsWith(".ini", StringComparison.OrdinalIgnoreCase);
                var isSmallHlsl = key.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase)
                    && entry.Length <= 512L * 1024;
                var isSmallBlendBuf = key.EndsWith(".buf", StringComparison.OrdinalIgnoreCase)
                    && Path.GetFileName(key).Contains("blend", StringComparison.OrdinalIgnoreCase)
                    && entry.Length <= 4L * 1024 * 1024;
                if (iniOnly && !isIni && !isSmallHlsl && !isSmallBlendBuf) continue;
                using var s = entry.Open();
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                vfs._memoryEntries[key] = ms.ToArray();
            }
            return vfs;
        }

        if (ext is ".7z" or ".rar")
        {
            using var archive = ArchiveFactory.OpenArchive(full);
            foreach (var entry in archive.Entries)
            {
                if (entry.IsDirectory || string.IsNullOrWhiteSpace(entry.Key)) continue;
                var key = entry.Key.Replace('\\', '/').TrimStart('/');
                vfs._allKeys.Add(key);
                vfs._entrySizes[key] = entry.Size;
                var isIni = key.EndsWith(".ini", StringComparison.OrdinalIgnoreCase);
                var isSmallHlsl = key.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase)
                    && entry.Size <= 512L * 1024;
                var isSmallBlendBuf = key.EndsWith(".buf", StringComparison.OrdinalIgnoreCase)
                    && Path.GetFileName(key).Contains("blend", StringComparison.OrdinalIgnoreCase)
                    && entry.Size <= 4L * 1024 * 1024;
                if (iniOnly && !isIni && !isSmallHlsl && !isSmallBlendBuf) continue;
                using var s = entry.OpenEntryStream();
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                vfs._memoryEntries[key] = ms.ToArray();
            }
            return vfs;
        }

        throw new InvalidOperationException($"不支持的源 Mod 格式：{ext}（支持 .zip / .7z / .rar 或已解压目录）。");
    }

    public List<string> ListActiveIniPaths()
    {
        return _allKeys
            .Where(k =>
                k.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)
                && !k.Contains("__MACOSX/", StringComparison.OrdinalIgnoreCase)
                && !Path.GetFileName(k).Equals("d3dx.ini", StringComparison.OrdinalIgnoreCase)
                && !Path.GetFileName(k).Equals("d3dx_user.ini", StringComparison.OrdinalIgnoreCase)
                && !Path.GetFileName(k).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
                && !k.Split('/').Any(seg => seg.StartsWith("disabled", StringComparison.OrdinalIgnoreCase)))
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public bool HasBytes(string key) =>
        _memoryEntries.ContainsKey(key) || _diskEntries.ContainsKey(key);

    public long GetEntryLength(string key)
    {
        if (_entrySizes.TryGetValue(key, out var sz)) return sz;
        if (_memoryEntries.TryGetValue(key, out var bytes)) return bytes.LongLength;
        if (_diskEntries.TryGetValue(key, out var path) && File.Exists(path)) return new FileInfo(path).Length;
        return 0;
    }

    public byte[] ReadBytes(string key)
    {
        if (_memoryEntries.TryGetValue(key, out var bytes)) return bytes;
        if (_diskEntries.TryGetValue(key, out var path)) return File.ReadAllBytes(path);
        throw new FileNotFoundException($"压缩包内缺少文件：{key}");
    }

    public string? ResolvePath(string baseDirPosix, string rawRef)
    {
        var clean = rawRef.Trim().Trim('"').Replace('\\', '/');
        while (clean.StartsWith("./", StringComparison.Ordinal)) clean = clean[2..];

        var combined = string.IsNullOrEmpty(baseDirPosix) ? clean : $"{baseDirPosix}/{clean}";
        // Normalize `..` segments cleanly.
        var parts = new Stack<string>();
        foreach (var seg in combined.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == ".") continue;
            if (seg == ".." && parts.Count > 0) parts.Pop();
            else parts.Push(seg);
        }
        var normalized = string.Join('/', parts.Reverse());

        var exact = _allKeys.FirstOrDefault(k => k.Equals(normalized, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;
        var byClean = _allKeys.FirstOrDefault(k => k.Equals(clean, StringComparison.OrdinalIgnoreCase));
        if (byClean is not null) return byClean;

        // Tolerate common XXMI generator typo where INI names `*MaterialMap.dds` while archive stores `*LightMap.dds` (or vice versa).
        if (normalized.Contains("MaterialMap.", StringComparison.OrdinalIgnoreCase))
        {
            var swapped = Regex.Replace(normalized, @"MaterialMap\.", "LightMap.", RegexOptions.IgnoreCase);
            var hit = _allKeys.FirstOrDefault(k => k.Equals(swapped, StringComparison.OrdinalIgnoreCase));
            if (hit is not null) return hit;
        }
        else if (normalized.Contains("LightMap.", StringComparison.OrdinalIgnoreCase))
        {
            var swapped = Regex.Replace(normalized, @"LightMap\.", "MaterialMap.", RegexOptions.IgnoreCase);
            var hit = _allKeys.FirstOrDefault(k => k.Equals(swapped, StringComparison.OrdinalIgnoreCase));
            if (hit is not null) return hit;
        }

        return null;
    }

    public string? FindPreviewImageEntry()
    {
        return _allKeys.FirstOrDefault(k =>
        {
            var fn = Path.GetFileName(k).ToLowerInvariant();
            return fn is "preview.jpg" or "preview.png" or "preview.jpeg" or "cover.jpg" or "cover.png";
        });
    }

    public void Dispose()
    {
        _memoryEntries.Clear();
        _diskEntries.Clear();
    }
}
