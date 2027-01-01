using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using SharpCompress.Archives;
using SharpCompress.Readers;

namespace ProjectBunny.Core.Services.Converter;

internal sealed class ModSourceVfs : IDisposable
{
    private readonly Dictionary<string, byte[]> _memoryEntries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _diskEntries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _entrySizes = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _allKeys = [];

    private static readonly string[] PreviewImageExtensions = [".png", ".jpg", ".jpeg", ".webp", ".bmp"];

    public static ModSourceVfs Open(string sourcePath, bool iniOnly, bool includePreviewImages = false)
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
            using var zip = OpenZipReadWithEncodingFallback(full);
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name) || entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;
                var key = entry.FullName.Replace('\\', '/').TrimStart('/');
                vfs._allKeys.Add(key);
                vfs._entrySizes[key] = entry.Length;
                var isIni = key.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)
                    || (key.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase) && entry.Length <= 512L * 1024);
                var isManifest = Path.GetFileName(key).Equals(Dx12ModService.PackageManifestName, StringComparison.OrdinalIgnoreCase)
                    && entry.Length <= 256L * 1024;
                var isSmallHlsl = key.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase)
                    && entry.Length <= 512L * 1024;
                var isSmallBlendBuf = key.EndsWith(".buf", StringComparison.OrdinalIgnoreCase)
                    && Path.GetFileName(key).Contains("blend", StringComparison.OrdinalIgnoreCase)
                    && entry.Length <= 4L * 1024 * 1024;
                var isPreviewImg = includePreviewImages && IsCandidatePreviewImage(key, entry.Length);
                if (iniOnly && !isIni && !isManifest && !isSmallHlsl && !isSmallBlendBuf && !isPreviewImg) continue;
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
            var neededKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Pass 1: Read archive header metadata only (zero decompression) to index keys and select needed entries.
            foreach (var entry in archive.Entries)
            {
                if (entry.IsDirectory || string.IsNullOrWhiteSpace(entry.Key)) continue;
                var key = entry.Key.Replace('\\', '/').TrimStart('/');
                vfs._allKeys.Add(key);
                vfs._entrySizes[key] = entry.Size;
                var isIni = key.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)
                    || (key.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase) && entry.Size <= 512L * 1024);
                var isManifest = Path.GetFileName(key).Equals(Dx12ModService.PackageManifestName, StringComparison.OrdinalIgnoreCase)
                    && entry.Size <= 256L * 1024;
                var isSmallHlsl = key.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase)
                    && entry.Size <= 512L * 1024;
                var isSmallBlendBuf = key.EndsWith(".buf", StringComparison.OrdinalIgnoreCase)
                    && Path.GetFileName(key).Contains("blend", StringComparison.OrdinalIgnoreCase)
                    && entry.Size <= 4L * 1024 * 1024;
                var isPreviewImg = includePreviewImages && IsCandidatePreviewImage(key, entry.Size);
                if (!iniOnly || isIni || isManifest || isSmallHlsl || isSmallBlendBuf || isPreviewImg)
                {
                    neededKeys.Add(key);
                }
            }

            // Pass 2: For solid archives and .7z, use a single sequential streaming pass via IReader (O(N) instead of O(N^2)).
            // For non-solid .rar, SharpCompress rejects ExtractAllEntries(), so extract only needed entries directly via OpenEntryStream().
            if (neededKeys.Count > 0)
            {
                if (archive.IsSolid || archive.Type == SharpCompress.Common.ArchiveType.SevenZip)
                {
                    var remaining = neededKeys.Count;
                    using var reader = archive.ExtractAllEntries();
                    while (remaining > 0 && reader.MoveToNextEntry())
                    {
                        var entry = reader.Entry;
                        if (entry.IsDirectory || string.IsNullOrWhiteSpace(entry.Key)) continue;
                        var key = entry.Key.Replace('\\', '/').TrimStart('/');
                        if (!neededKeys.Contains(key)) continue;
                        using var ms = new MemoryStream();
                        reader.WriteEntryTo(ms);
                        vfs._memoryEntries[key] = ms.ToArray();
                        remaining--;
                    }
                }
                else
                {
                    foreach (var entry in archive.Entries)
                    {
                        if (entry.IsDirectory || string.IsNullOrWhiteSpace(entry.Key)) continue;
                        var key = entry.Key.Replace('\\', '/').TrimStart('/');
                        if (!neededKeys.Contains(key)) continue;
                        using var s = entry.OpenEntryStream();
                        using var ms = new MemoryStream();
                        s.CopyTo(ms);
                        vfs._memoryEntries[key] = ms.ToArray();
                    }
                }
            }

            return vfs;
        }

        throw new InvalidOperationException($"不支持的源 Mod 格式：{ext}（支持 .zip / .7z / .rar 或已解压目录）。");
    }

    public List<string> ListActiveIniPaths()
    {
        var candidates = _allKeys
            .Where(k =>
                k.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)
                && !k.Contains("__MACOSX/", StringComparison.OrdinalIgnoreCase)
                && !Path.GetFileName(k).Equals("d3dx.ini", StringComparison.OrdinalIgnoreCase)
                && !Path.GetFileName(k).Equals("d3dx_user.ini", StringComparison.OrdinalIgnoreCase)
                && !Path.GetFileName(k).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var active = candidates
            .Where(k => !k.Split('/').Any(seg => seg.StartsWith("disabled", StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (active.Count == 0 && candidates.Count > 0)
        {
            // Fallback: if the entire archive is wrapped inside a single top-level `disabled*` folder
            // (e.g. a mod manager export like `disabled-HASH\MOD.ini`), unwrap that top-level prefix
            // while still respecting any nested `disabled*` subfolders or `disabled*.ini` files.
            var topFolders = candidates
                .Select(k => k.Split('/'))
                .Where(segs => segs.Length >= 2)
                .Select(segs => segs[0])
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (topFolders.Count == 1 && topFolders[0].StartsWith("disabled", StringComparison.OrdinalIgnoreCase))
            {
                active = candidates
                    .Where(k =>
                    {
                        var segs = k.Split('/');
                        return segs.Length >= 2
                            && segs[0].Equals(topFolders[0], StringComparison.OrdinalIgnoreCase)
                            && !segs.Skip(1).Any(seg => seg.StartsWith("disabled", StringComparison.OrdinalIgnoreCase));
                    })
                    .ToList();
            }
        }

        // Follow explicit `[Include] include = <path>` directives from active INIs (including `DISABLED*.ini`
        // helper files that XXMI mods deliberately prefix with DISABLED so 3DMigoto only loads them via [Include]).
        if (active.Count > 0)
        {
            var seen = new HashSet<string>(active, StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<string>(active);
            while (queue.Count > 0)
            {
                var iniKey = queue.Dequeue();
                if (!HasBytes(iniKey)) continue;
                var text = System.Text.Encoding.UTF8.GetString(ReadBytes(iniKey));
                var baseDir = Dx11IniSyntax.GetPosixParent(iniKey);
                foreach (Match im in Regex.Matches(text, @"^[ \t]*include(?:_recursive)?[ \t]*=[ \t]*([^;\r\n]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                {
                    var rawRef = im.Groups[1].Value.Trim();
                    if (string.IsNullOrEmpty(rawRef)) continue;
                    var resolved = ResolvePath(baseDir, rawRef);
                    if (resolved is not null
                        && (resolved.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)
                            || resolved.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase))
                        && seen.Add(resolved))
                    {
                        active.Add(resolved);
                        queue.Enqueue(resolved);
                    }
                }
            }
        }

        return active;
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

    public IReadOnlyList<string> AllKeys => _allKeys;

    public void InjectMemoryEntry(string rawKey, byte[] bytes)
    {
        var cleanKey = rawKey.Replace('\\', '/').TrimStart('/');
        var existingKey = _allKeys.FirstOrDefault(k => k.Equals(cleanKey, StringComparison.OrdinalIgnoreCase)) ?? cleanKey;
        if (!_allKeys.Contains(existingKey, StringComparer.OrdinalIgnoreCase))
        {
            _allKeys.Add(existingKey);
        }
        _diskEntries.Remove(existingKey);
        _memoryEntries[existingKey] = bytes;
        _entrySizes[existingKey] = bytes.LongLength;
    }

    public ModSourceVfs CreateOverlay(IReadOnlyDictionary<string, byte[]> overrides)
    {
        var overlay = new ModSourceVfs();
        overlay._allKeys.AddRange(_allKeys);
        foreach (var (k, v) in _memoryEntries) overlay._memoryEntries[k] = v;
        foreach (var (k, v) in _diskEntries) overlay._diskEntries[k] = v;
        foreach (var (k, v) in _entrySizes) overlay._entrySizes[k] = v;

        foreach (var (rawKey, bytes) in overrides)
        {
            var cleanKey = rawKey.Replace('\\', '/').TrimStart('/');
            var existingKey = overlay._allKeys.FirstOrDefault(k => k.Equals(cleanKey, StringComparison.OrdinalIgnoreCase)) ?? cleanKey;
            if (!overlay._allKeys.Contains(existingKey, StringComparer.OrdinalIgnoreCase))
            {
                overlay._allKeys.Add(existingKey);
            }
            overlay._diskEntries.Remove(existingKey);
            overlay._memoryEntries[existingKey] = bytes;
            overlay._entrySizes[existingKey] = bytes.LongLength;
        }

        return overlay;
    }

    public string? FindPreviewImageEntry()
    {
        return _allKeys.FirstOrDefault(k =>
        {
            var fn = Path.GetFileName(k).ToLowerInvariant();
            return fn is "preview.jpg" or "preview.png" or "preview.jpeg" or "cover.jpg" or "cover.png";
        });
    }

    public (string Key, byte[] Bytes, string Extension)? TryExtractBestPreviewImage(IEnumerable<string>? excludedResourceKeys = null)
    {
        var excluded = excludedResourceKeys is not null
            ? new HashSet<string>(excludedResourceKeys, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var candidates = _allKeys
            .Where(k => HasBytes(k) && !excluded.Contains(k) && IsCandidatePreviewImage(k, GetEntryLength(k)))
            .Select(k =>
            {
                var fn = Path.GetFileNameWithoutExtension(k).ToLowerInvariant();
                var ext = Path.GetExtension(k).ToLowerInvariant();
                var rank = fn is "preview" or "cover" or "thumb" or "thumbnail"
                    ? 0
                    : (fn.Contains("preview", StringComparison.Ordinal)
                       || fn.Contains("cover", StringComparison.Ordinal)
                       || fn.Contains("showcase", StringComparison.Ordinal)
                       || fn.Contains("screen", StringComparison.Ordinal)
                       || fn.Contains("render", StringComparison.Ordinal))
                        ? 1
                        : 2;
                var depth = k.Count(c => c == '/');
                var size = GetEntryLength(k);
                return (Key: k, Ext: ext, Rank: rank, Depth: depth, Size: size);
            })
            .OrderBy(x => x.Rank)
            .ThenBy(x => x.Depth)
            .ThenByDescending(x => x.Size)
            .ToList();

        if (candidates.Count == 0)
        {
            return null;
        }

        var best = candidates[0];
        return (best.Key, ReadBytes(best.Key), best.Ext);
    }

    private static bool IsCandidatePreviewImage(string key, long size)
    {
        if (size is <= 0 or > 12L * 1024 * 1024) return false;
        if (key.Contains("__MACOSX/", StringComparison.OrdinalIgnoreCase)) return false;
        var ext = Path.GetExtension(key);
        if (!PreviewImageExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) return false;

        var segments = key.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s.StartsWith("disabled", StringComparison.OrdinalIgnoreCase))) return false;

        var stem = Path.GetFileNameWithoutExtension(key).ToLowerInvariant();
        if (stem.EndsWith("diffuse", StringComparison.Ordinal)
            || stem.EndsWith("lightmap", StringComparison.Ordinal)
            || stem.EndsWith("normalmap", StringComparison.Ordinal)
            || stem.EndsWith("materialmap", StringComparison.Ordinal)
            || stem.EndsWith("metalmap", StringComparison.Ordinal)
            || stem.EndsWith("shadowramp", StringComparison.Ordinal)
            || stem.Contains("texcoord", StringComparison.Ordinal)
            || stem is "icons" or "panel" or "font" or "atlas")
        {
            return false;
        }

        return true;
    }

    private static ZipArchive OpenZipReadWithEncodingFallback(string zipPath)
    {
        var zip = ZipFile.OpenRead(zipPath);
        if (zip.Entries.Any(e => e.FullName.Contains('\uFFFD')))
        {
            zip.Dispose();
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            zip = ZipFile.Open(zipPath, ZipArchiveMode.Read, Encoding.GetEncoding(936));
        }
        return zip;
    }

    public void Dispose()
    {
        _memoryEntries.Clear();
        _diskEntries.Clear();
    }
}
