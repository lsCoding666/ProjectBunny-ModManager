using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using ProjectBunny.Core.Models;

namespace ProjectBunny.Core.Services.ConverterV4.Emit;

internal sealed record TextureOptimizationRequest(
    string ResourceName,
    string VfsPath,
    byte[] RawBytes,
    TextureOptimizationPolicy Policy);

internal sealed record TextureOptimizationItemResult(
    byte[] OutputBytes,
    string OutputExtension,
    bool WasModified,
    bool UsedTier1,
    bool UsedTier2,
    bool ConvertedToDds,
    string? Note);

/// <summary>
/// Orchestrates Converter V4's two-tier automatic texture optimizer:
/// - Tier 1: Pure-C# lossless DDS Mip-0 stripping (<see cref="DdsHeaderCodec"/>).
/// - Tier 2: Parallel GPU-accelerated BC7 + Mipmap encoding via DirectXTex <c>texconv.exe</c> (<see cref="TexconvInterop"/>).
/// Guarantees zero conversion failures: any unsupported format, missing tool, or non-shrinking output falls back cleanly.
/// </summary>
internal static class V4TextureOptimizer
{
    private readonly record struct WorkItem(
        string CacheKey,
        string SampleFileName,
        byte[] RawBytes,
        TextureOptimizationPolicy Policy);

    private sealed record Tier2Plan(
        WorkItem Item,
        bool TargetIsSrgb,
        bool SourceIsWicImage,
        int? ResizeWidth,
        int? ResizeHeight,
        bool IsDownscale);

    public static (Dictionary<string, TextureOptimizationItemResult> Results, TextureOptimizationSummary Summary) OptimizeBatch(
        IReadOnlyList<TextureOptimizationRequest> requests,
        TextureCompressionMode mode,
        V4DiagnosticCollector? diagnostics = null,
        string? texconvPathOverride = null)
    {
        var sw = Stopwatch.StartNew();
        var results = new Dictionary<string, TextureOptimizationItemResult>(StringComparer.OrdinalIgnoreCase);
        var texconvPath = TexconvInterop.ResolveTexconvPath(texconvPathOverride);
        var texconvAvailable = texconvPath is not null;

        if (mode == TextureCompressionMode.Off || requests.Count == 0)
        {
            long rawTotal = 0;
            foreach (var req in requests)
            {
                rawTotal += req.RawBytes.Length;
                results[req.ResourceName] = Passthrough(req.RawBytes, req.VfsPath, null);
            }
            sw.Stop();
            return (results, new TextureOptimizationSummary(
                Mode: mode.ToString(),
                TotalTextures: requests.Count,
                Tier1MipStrippedCount: 0,
                Tier2Bc7EncodedCount: 0,
                SkippedCount: requests.Count,
                OriginalBytes: rawTotal,
                OptimizedBytes: rawTotal,
                ElapsedMs: sw.ElapsedMilliseconds,
                TexconvAvailable: texconvAvailable));
        }

        // Deduplicate identical (contentHash + effective optimization policy) work items.
        var keyByResource = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var uniqueItems = new Dictionary<string, WorkItem>(StringComparer.Ordinal);
        foreach (var req in requests)
        {
            var sha = Convert.ToHexString(SHA256.HashData(req.RawBytes));
            var p = req.Policy;
            var key = $"{sha}|{(p.IsUiOrPresent ? 1 : 0)}|{(p.DimensionLocked ? 1 : 0)}|{p.TargetMaxDim}|{(p.PreferredPngIsSrgb.HasValue ? (p.PreferredPngIsSrgb.Value ? "S" : "L") : "U")}|{p.UncompressedDdsThresholdBytes}|{p.PngThresholdBytes}";
            keyByResource[req.ResourceName] = key;
            uniqueItems.TryAdd(key, new WorkItem(key, Path.GetFileName(req.VfsPath), req.RawBytes, p));
        }

        var itemResults = new ConcurrentDictionary<string, TextureOptimizationItemResult>(StringComparer.Ordinal);
        var tier2Queue = new List<Tier2Plan>();

        // Pass 1: Classify and execute fast Tier 1 pure-C# lossless Mip-0 stripping synchronously.
        foreach (var item in uniqueItems.Values)
        {
            var p = item.Policy;
            var ext = Path.GetExtension(item.SampleFileName).ToLowerInvariant();
            if (p.IsUiOrPresent)
            {
                itemResults[item.CacheKey] = Passthrough(item.RawBytes, item.SampleFileName, "exempt:ui");
                continue;
            }

            if (ext == ".dds")
            {
                if (!DdsHeaderCodec.TryParse(item.RawBytes, out var meta) || !meta.IsSimple2D)
                {
                    itemResults[item.CacheKey] = Passthrough(item.RawBytes, item.SampleFileName, "skip:unsupported-dds");
                    continue;
                }

                var maxDim = Math.Max(meta.Width, meta.Height);
                var needsDownscale = !p.DimensionLocked && maxDim > p.TargetMaxDim;
                var needsUncompressedCompress = meta.IsUncompressedRgbaLike
                                                && item.RawBytes.Length >= p.UncompressedDdsThresholdBytes
                                                && maxDim > p.UncompressedMinDim;

                // Tier 1: Already block-compressed & mipmapped & oversized -> instant lossless Mip-0 strip!
                if (needsDownscale && meta.IsBlockCompressed && meta.MipMapCount > 1)
                {
                    if (DdsHeaderCodec.TryStripTopMipsLossless(
                            item.RawBytes,
                            p.TargetMaxDim,
                            out var stripped,
                            out var nw,
                            out var nh,
                            out var dropped))
                    {
                        itemResults[item.CacheKey] = new TextureOptimizationItemResult(
                            OutputBytes: stripped,
                            OutputExtension: ".dds",
                            WasModified: true,
                            UsedTier1: true,
                            UsedTier2: false,
                            ConvertedToDds: false,
                            Note: $"tier1-mipstrip:{meta.Width}x{meta.Height}->{nw}x{nh}(-{dropped}mip)");
                        continue;
                    }
                }

                // Tier 2 candidates for DDS:
                // (a) Uncompressed RGBA8/BGRA8 large DDS -> BC7 + full Mipmap (+ optional downscale)
                // (b) Single-mip oversized BCn DDS (cannot strip Mip-0) -> downscale + BC7 + Mipmap
                if ((needsUncompressedCompress || needsDownscale) && texconvAvailable)
                {
                    var (tw, th) = ComputeTargetDimensions(meta.Width, meta.Height, needsDownscale ? p.TargetMaxDim : int.MaxValue);
                    if (tw >= 4 && th >= 4 && (tw % 4 == 0) && (th % 4 == 0))
                    {
                        var doResize = tw != meta.Width || th != meta.Height;
                        tier2Queue.Add(new Tier2Plan(
                            Item: item,
                            TargetIsSrgb: meta.IsSrgb,
                            SourceIsWicImage: false,
                            ResizeWidth: doResize ? tw : null,
                            ResizeHeight: doResize ? th : null,
                            IsDownscale: doResize));
                        continue;
                    }
                }

                // Fallback: if texconv is unavailable and an uncompressed DDS has mips + exceeds cap, still allow Tier 1 strip!
                if (needsDownscale && meta.MipMapCount > 1
                    && DdsHeaderCodec.TryStripTopMipsLossless(item.RawBytes, p.TargetMaxDim, out var strippedUncomp, out var uw, out var uh, out var uDropped))
                {
                    itemResults[item.CacheKey] = new TextureOptimizationItemResult(
                        OutputBytes: strippedUncomp,
                        OutputExtension: ".dds",
                        WasModified: true,
                        UsedTier1: true,
                        UsedTier2: false,
                        ConvertedToDds: false,
                        Note: $"tier1-mipstrip-rgba:{meta.Width}x{meta.Height}->{uw}x{uh}(-{uDropped}mip)");
                    continue;
                }

                itemResults[item.CacheKey] = Passthrough(item.RawBytes, item.SampleFileName, null);
                continue;
            }

            if (ext is ".png" or ".tga" or ".bmp")
            {
                if (!texconvAvailable || !p.PreferredPngIsSrgb.HasValue || item.RawBytes.Length < p.PngThresholdBytes)
                {
                    itemResults[item.CacheKey] = Passthrough(item.RawBytes, item.SampleFileName, "skip:png-threshold-or-role");
                    continue;
                }

                if (ext == ".png")
                {
                    if (!DdsHeaderCodec.TryReadPngDimensions(item.RawBytes, out var pw, out var ph))
                    {
                        itemResults[item.CacheKey] = Passthrough(item.RawBytes, item.SampleFileName, "skip:png-header");
                        continue;
                    }

                    var pMax = Math.Max(pw, ph);
                    if (pMax <= p.PngMinDim)
                    {
                        itemResults[item.CacheKey] = Passthrough(item.RawBytes, item.SampleFileName, "skip:png-small");
                        continue;
                    }

                    var needsDownscale = !p.DimensionLocked && pMax > p.TargetMaxDim;
                    var (tw, th) = ComputeTargetDimensions(pw, ph, needsDownscale ? p.TargetMaxDim : int.MaxValue);
                    if (tw < 4 || th < 4 || (tw % 4 != 0) || (th % 4 != 0))
                    {
                        itemResults[item.CacheKey] = Passthrough(item.RawBytes, item.SampleFileName, "skip:png-non-4x");
                        continue;
                    }

                    var doResize = tw != pw || th != ph;
                    tier2Queue.Add(new Tier2Plan(
                        Item: item,
                        TargetIsSrgb: p.PreferredPngIsSrgb.Value,
                        SourceIsWicImage: true,
                        ResizeWidth: doResize ? tw : null,
                        ResizeHeight: doResize ? th : null,
                        IsDownscale: doResize));
                    continue;
                }

                // .tga/.bmp: let texconv encode only when dimension-locked or no resize needed.
                tier2Queue.Add(new Tier2Plan(
                    Item: item,
                    TargetIsSrgb: p.PreferredPngIsSrgb.Value,
                    SourceIsWicImage: true,
                    ResizeWidth: null,
                    ResizeHeight: null,
                    IsDownscale: false));
                continue;
            }

            itemResults[item.CacheKey] = Passthrough(item.RawBytes, item.SampleFileName, null);
        }

        // Pass 2: Execute Tier 2 texconv.exe BC7 encoding concurrently.
        if (tier2Queue.Count > 0)
        {
            var parallelOpts = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4)
            };
            var tier2Errors = new ConcurrentBag<string>();

            Parallel.ForEach(tier2Queue, parallelOpts, plan =>
            {
                var item = plan.Item;
                if (TexconvInterop.TryConvertToBc7Dds(
                        item.RawBytes,
                        item.SampleFileName,
                        plan.TargetIsSrgb,
                        plan.SourceIsWicImage,
                        plan.ResizeWidth,
                        plan.ResizeHeight,
                        out var ddsBytes,
                        out var err,
                        texconvPathOverride: texconvPath)
                    && DdsHeaderCodec.TryParse(ddsBytes, out var outMeta))
                {
                    // For DDS->DDS without downscale, require actual byte savings; for PNG->DDS, BC7 + mipmaps saves VRAM
                    // dramatically (e.g. 4K RGBA 64MB VRAM -> 21MB VRAM) even if lossless PNG compressed smaller on disk.
                    var keep = plan.SourceIsWicImage || plan.IsDownscale || ddsBytes.Length < item.RawBytes.Length;
                    if (keep)
                    {
                        var fmtTag = plan.TargetIsSrgb ? "BC7_SRGB" : "BC7_LINEAR";
                        itemResults[item.CacheKey] = new TextureOptimizationItemResult(
                            OutputBytes: ddsBytes,
                            OutputExtension: ".dds",
                            WasModified: true,
                            UsedTier1: false,
                            UsedTier2: true,
                            ConvertedToDds: plan.SourceIsWicImage,
                            Note: $"tier2-{fmtTag}:{outMeta.Width}x{outMeta.Height}(m{outMeta.MipMapCount})");
                        return;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(err))
                {
                    tier2Errors.Add($"{item.SampleFileName}: {err}");
                }

                itemResults[item.CacheKey] = Passthrough(item.RawBytes, item.SampleFileName, "fallback:tier2-kept-original");
            });

            if (diagnostics is not null && !tier2Errors.IsEmpty)
            {
                diagnostics.AddInfo(
                    "V4_TEXTURE_OPT_FALLBACK",
                    nameof(V4TextureOptimizer),
                    null,
                    $"部分贴图 BC7 编码回退为原文件保留：{string.Join("；", tier2Errors.Take(3))}");
            }
        }

        // Map deduplicated results back to every requested resource and compute summary.
        var tier1Count = 0;
        var tier2Count = 0;
        var skippedCount = 0;
        long origBytes = 0;
        long optBytes = 0;
        var countedUnique = new HashSet<string>(StringComparer.Ordinal);

        foreach (var req in requests)
        {
            var key = keyByResource[req.ResourceName];
            var res = itemResults[key];
            results[req.ResourceName] = res;

            // Count physical bytes once per unique asset payload so summary reflects real package/VRAM savings.
            if (countedUnique.Add(key))
            {
                origBytes += req.RawBytes.Length;
                optBytes += res.OutputBytes.Length;
                if (res.UsedTier1) tier1Count++;
                else if (res.UsedTier2) tier2Count++;
                else skippedCount++;
            }
        }

        sw.Stop();
        var summary = new TextureOptimizationSummary(
            Mode: mode.ToString(),
            TotalTextures: countedUnique.Count,
            Tier1MipStrippedCount: tier1Count,
            Tier2Bc7EncodedCount: tier2Count,
            SkippedCount: skippedCount,
            OriginalBytes: origBytes,
            OptimizedBytes: optBytes,
            ElapsedMs: sw.ElapsedMilliseconds,
            TexconvAvailable: texconvAvailable);

        if (diagnostics is not null && (tier1Count > 0 || tier2Count > 0))
        {
            diagnostics.AddInfo(
                "V4_TEXTURE_OPTIMIZED",
                nameof(V4TextureOptimizer),
                null,
                $"自动贴图压缩 [{mode}]：无损降 Mip {tier1Count} 张 / BC7 重编码 {tier2Count} 张 / 保留 {skippedCount} 张，" +
                $"{FormatMb(origBytes)} → {FormatMb(optBytes)}（节省 {summary.SavedPercent:F1}%，耗时 {sw.ElapsedMilliseconds}ms）。");
        }

        return (results, summary);
    }

    private static (int Width, int Height) ComputeTargetDimensions(int w, int h, int maxDim)
    {
        var curMax = Math.Max(w, h);
        if (curMax <= maxDim || maxDim <= 0)
        {
            return (w, h);
        }

        var scale = (double)maxDim / curMax;
        var tw = Math.Max(4, (int)Math.Round(w * scale));
        var th = Math.Max(4, (int)Math.Round(h * scale));
        // Align down to 4-pixel BC7 block boundary.
        tw = Math.Max(4, (tw / 4) * 4);
        th = Math.Max(4, (th / 4) * 4);
        return (tw, th);
    }

    private static TextureOptimizationItemResult Passthrough(byte[] rawBytes, string path, string? note) =>
        new(
            OutputBytes: rawBytes,
            OutputExtension: Path.GetExtension(path),
            WasModified: false,
            UsedTier1: false,
            UsedTier2: false,
            ConvertedToDds: false,
            Note: note);

    private static string FormatMb(long bytes) => $"{bytes / (1024.0 * 1024.0):F1} MB";
}
