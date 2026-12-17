using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;
using ProjectBunny.Core.GameBanana;
using ProjectBunny.Core.Services;

namespace ProjectBunny.App.Services;

public sealed class ImageCacheService
{
    private readonly string _cacheDir;
    private readonly ConcurrentDictionary<string, BitmapImage> _memoryCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (long LastWriteUtcTicks, BitmapImage Image)> _localCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _downloadSlots = new(6, 6);
    private readonly SemaphoreSlim _localDecodeSlots = new(4, 4);

    public ImageCacheService()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _cacheDir = Path.Combine(localAppData, SettingsService.StoreFolderName, "image-cache");
        Directory.CreateDirectory(_cacheDir);
    }

    public string CacheDirectory => _cacheDir;

    public async Task<BitmapImage?> GetRemoteImageAsync(
        GameBananaApiClient client,
        string? url,
        int decodePixelWidth = 360,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;

        var memKey = $"{url}@{decodePixelWidth}";
        if (_memoryCache.TryGetValue(memKey, out var cached))
        {
            return cached;
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant();
        var cacheFile = Path.Combine(_cacheDir, hash + ".img");

        try
        {
            if (!File.Exists(cacheFile))
            {
                await _downloadSlots.WaitAsync(ct);
                try
                {
                    if (!File.Exists(cacheFile))
                    {
                        var bytes = await client.DownloadImageBytesAsync(url, ct);
                        var tmp = cacheFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        await File.WriteAllBytesAsync(tmp, bytes, ct);
                        File.Move(tmp, cacheFile, overwrite: true);
                    }
                }
                finally
                {
                    _downloadSlots.Release();
                }
            }

            var bmp = await Task.Run(() => LoadFrozenBitmap(cacheFile, decodePixelWidth), ct);
            if (bmp is not null)
            {
                if (_memoryCache.Count > 240)
                {
                    _memoryCache.Clear();
                }
                _memoryCache[memKey] = bmp;
            }
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public BitmapImage? TryGetCachedLocalImage(string? filePath, int decodePixelWidth = 240)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        var key = $"{filePath}@{decodePixelWidth}";
        return _localCache.TryGetValue(key, out var entry) ? entry.Image : null;
    }

    public async Task<BitmapImage?> GetLocalImageAsync(
        string? filePath,
        int decodePixelWidth = 240,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        var key = $"{filePath}@{decodePixelWidth}";
        if (_localCache.TryGetValue(key, out var fastHit))
        {
            return fastHit.Image;
        }

        await _localDecodeSlots.WaitAsync(ct);
        try
        {
            if (_localCache.TryGetValue(key, out var hitAfterWait))
            {
                return hitAfterWait.Image;
            }

            return await Task.Run(() => LoadLocalImage(filePath, decodePixelWidth), ct);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            _localDecodeSlots.Release();
        }
    }

    public void InvalidateLocalImage(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        foreach (var key in _localCache.Keys)
        {
            if (key.StartsWith(filePath + "@", StringComparison.OrdinalIgnoreCase))
            {
                _localCache.TryRemove(key, out _);
            }
        }
    }

    public BitmapImage? LoadLocalImage(string? filePath, int decodePixelWidth = 320)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;
        try
        {
            var ticks = File.GetLastWriteTimeUtc(filePath).Ticks;
            var key = $"{filePath}@{decodePixelWidth}";
            if (_localCache.TryGetValue(key, out var cached) && cached.LastWriteUtcTicks == ticks)
            {
                return cached.Image;
            }

            var bmp = LoadFrozenBitmap(filePath, decodePixelWidth);
            if (bmp is not null)
            {
                if (_localCache.Count > 400)
                {
                    _localCache.Clear();
                }
                _localCache[key] = (ticks, bmp);
            }
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public long GetCacheSizeBytes()
    {
        if (!Directory.Exists(_cacheDir)) return 0;
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(_cacheDir))
        {
            try { total += new FileInfo(file).Length; } catch { }
        }
        return total;
    }

    public void ClearCache()
    {
        _memoryCache.Clear();
        _localCache.Clear();
        if (!Directory.Exists(_cacheDir)) return;
        foreach (var file in Directory.EnumerateFiles(_cacheDir))
        {
            try { File.Delete(file); } catch { }
        }
    }

    private static BitmapImage? LoadFrozenBitmap(string filePath, int decodePixelWidth)
    {
        var bytes = File.ReadAllBytes(filePath);
        if (bytes.Length == 0) return null;

        using var ms = new MemoryStream(bytes);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        if (decodePixelWidth > 0)
        {
            bmp.DecodePixelWidth = decodePixelWidth;
        }
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }
}
