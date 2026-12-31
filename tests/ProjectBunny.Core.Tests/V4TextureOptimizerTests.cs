using System.Buffers.Binary;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services.ConverterV4.Emit;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class V4TextureOptimizerTests
{
    private static byte[] MakeSyntheticDx10Dds(
        int width,
        int height,
        int mipCount,
        uint dxgiFormat,
        bool isBlockCompressed,
        int blockOrPixelBytes,
        uint arraySize = 1,
        uint miscFlag = 0,
        uint caps2 = 0)
    {
        long totalPayload = 0;
        var mw = width;
        var mh = height;
        for (var i = 0; i < mipCount; i++)
        {
            totalPayload += DdsHeaderCodec.ComputeMipByteSize(mw, mh, isBlockCompressed, blockOrPixelBytes);
            mw = Math.Max(1, mw >> 1);
            mh = Math.Max(1, mh >> 1);
        }

        var bytes = new byte[148 + totalPayload];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), 0x20534444u); // "DDS "
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), 124u);
        uint flags = 0x1u | 0x2u | 0x4u | 0x1000u | (mipCount > 1 ? 0x20000u : 0u) | (isBlockCompressed ? 0x80000u : 0x8u);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8, 4), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12, 4), (uint)height);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, 4), (uint)width);
        uint pitchOrLin = isBlockCompressed
            ? (uint)DdsHeaderCodec.ComputeMipByteSize(width, height, true, blockOrPixelBytes)
            : (uint)(width * blockOrPixelBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20, 4), pitchOrLin);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28, 4), (uint)mipCount);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(76, 4), 32u); // ddspf.dwSize
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(80, 4), 0x4u); // DDPF_FOURCC
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(84, 4), 0x30315844u); // "DX10"
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(108, 4), mipCount > 1 ? (0x1000u | 0x8u | 0x400000u) : 0x1000u);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(112, 4), caps2);

        // DX10 header
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(128, 4), dxgiFormat);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(132, 4), 3u); // TEXTURE2D
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(136, 4), miscFlag);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(140, 4), arraySize);

        // Stamp each mip level with a distinct deterministic byte pattern so slice alignment is exact.
        var offset = 148;
        mw = width;
        mh = height;
        for (var m = 0; m < mipCount; m++)
        {
            var sz = (int)DdsHeaderCodec.ComputeMipByteSize(mw, mh, isBlockCompressed, blockOrPixelBytes);
            bytes.AsSpan(offset, sz).Fill((byte)(0x10 + m));
            offset += sz;
            mw = Math.Max(1, mw >> 1);
            mh = Math.Max(1, mh >> 1);
        }

        return bytes;
    }

    private static byte[] MakeSyntheticLegacyDxt5Dds(int width, int height, int mipCount)
    {
        long totalPayload = 0;
        var mw = width;
        var mh = height;
        for (var i = 0; i < mipCount; i++)
        {
            totalPayload += DdsHeaderCodec.ComputeMipByteSize(mw, mh, true, 16);
            mw = Math.Max(1, mw >> 1);
            mh = Math.Max(1, mh >> 1);
        }

        var bytes = new byte[128 + totalPayload];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), 0x20534444u);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), 124u);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8, 4), 0x1u | 0x2u | 0x4u | 0x1000u | 0x20000u | 0x80000u);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12, 4), (uint)height);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, 4), (uint)width);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20, 4), (uint)DdsHeaderCodec.ComputeMipByteSize(width, height, true, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28, 4), (uint)mipCount);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(76, 4), 32u);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(80, 4), 0x4u);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(84, 4), 0x35545844u); // "DXT5"
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(108, 4), 0x1000u | 0x8u | 0x400000u);

        var offset = 128;
        mw = width;
        mh = height;
        for (var m = 0; m < mipCount; m++)
        {
            var sz = (int)DdsHeaderCodec.ComputeMipByteSize(mw, mh, true, 16);
            bytes.AsSpan(offset, sz).Fill((byte)(0x40 + m));
            offset += sz;
            mw = Math.Max(1, mw >> 1);
            mh = Math.Max(1, mh >> 1);
        }

        return bytes;
    }

    [Fact]
    public void DdsHeaderCodec_StripsTopMipsLosslessly_ForBc7SrgbAndLinear()
    {
        // 4096x2048 BC7_UNORM_SRGB with 13 mips -> strip to 2048x1024 (drop 1 mip)
        var srgb4k = MakeSyntheticDx10Dds(4096, 2048, 13, DdsHeaderCodec.DxgiBc7UnormSrgb, true, 16);
        Assert.True(DdsHeaderCodec.TryParse(srgb4k, out var origMeta));
        Assert.True(origMeta.IsSrgb);
        Assert.True(origMeta.IsSimple2D);
        Assert.True(origMeta.IsBlockCompressed);

        Assert.True(DdsHeaderCodec.TryStripTopMipsLossless(srgb4k, 2048, out var stripped, out var nw, out var nh, out var dropped));
        Assert.Equal(2048, nw);
        Assert.Equal(1024, nh);
        Assert.Equal(1, dropped);

        Assert.True(DdsHeaderCodec.TryParse(stripped, out var newMeta));
        Assert.Equal(2048, newMeta.Width);
        Assert.Equal(1024, newMeta.Height);
        Assert.Equal(12, newMeta.MipMapCount);
        Assert.True(newMeta.IsSrgb);
        Assert.Equal(DdsHeaderCodec.DxgiBc7UnormSrgb, newMeta.DxgiFormat);
        // First byte of new payload must equal sentinel of original mip 1 (0x11)
        Assert.Equal((byte)0x11, stripped[148]);
        // Size must drop by ~75%
        Assert.True(stripped.Length < srgb4k.Length / 3);

        // Linear BC7_UNORM 2048x2048 -> strip to 512x512 (drop 2 mips)
        var lin2k = MakeSyntheticDx10Dds(2048, 2048, 12, DdsHeaderCodec.DxgiBc7Unorm, true, 16);
        Assert.True(DdsHeaderCodec.TryStripTopMipsLossless(lin2k, 512, out var strippedLin, out var lw, out var lh, out var lDrop));
        Assert.Equal(512, lw);
        Assert.Equal(512, lh);
        Assert.Equal(2, lDrop);
        Assert.True(DdsHeaderCodec.TryParse(strippedLin, out var linMeta));
        Assert.False(linMeta.IsSrgb);
        Assert.Equal(10, linMeta.MipMapCount);
        Assert.Equal((byte)0x12, strippedLin[148]);
    }

    [Fact]
    public void DdsHeaderCodec_StripsLegacyFourCcDxt5_AndRejectsCubemapArraySingleMipAndTruncated()
    {
        var dxt5 = MakeSyntheticLegacyDxt5Dds(2048, 2048, 12);
        Assert.True(DdsHeaderCodec.TryStripTopMipsLossless(dxt5, 1024, out var stripped, out var nw, out var nh, out var dropped));
        Assert.Equal(1024, nw);
        Assert.Equal(1024, nh);
        Assert.Equal(1, dropped);
        Assert.Equal((byte)0x41, stripped[128]);

        // Single mip cannot be stripped losslessly
        var singleMip = MakeSyntheticDx10Dds(2048, 2048, 1, DdsHeaderCodec.DxgiBc7Unorm, true, 16);
        Assert.False(DdsHeaderCodec.TryStripTopMipsLossless(singleMip, 1024, out _, out _, out _, out _));

        // Cubemap rejected
        var cubemap = MakeSyntheticDx10Dds(2048, 2048, 12, DdsHeaderCodec.DxgiBc7Unorm, true, 16, miscFlag: 0x4u, caps2: 0x200u);
        Assert.False(DdsHeaderCodec.TryStripTopMipsLossless(cubemap, 1024, out _, out _, out _, out _));

        // Texture2DArray (arraySize=2) rejected
        var texArray = MakeSyntheticDx10Dds(2048, 2048, 12, DdsHeaderCodec.DxgiBc7Unorm, true, 16, arraySize: 2);
        Assert.False(DdsHeaderCodec.TryStripTopMipsLossless(texArray, 1024, out _, out _, out _, out _));

        // Truncated payload rejected
        var truncated = dxt5[..(dxt5.Length - 1024)];
        Assert.False(DdsHeaderCodec.TryStripTopMipsLossless(truncated, 1024, out _, out _, out _, out _));
    }

    [Fact]
    public void V4TextureOptimizer_EnforcesUiExempt_DimensionLock_AndCompactFaceAsymmetry()
    {
        var bc7_4k = MakeSyntheticDx10Dds(4096, 4096, 13, DdsHeaderCodec.DxgiBc7UnormSrgb, true, 16);
        var bc7_4k_lin = MakeSyntheticDx10Dds(4096, 4096, 13, DdsHeaderCodec.DxgiBc7Unorm, true, 16);

        var requests = new List<TextureOptimizationRequest>
        {
            // UI menu texture: exempt even in Compact mode
            new("ResourceUiMenu", "ui/menu.dds", bc7_4k, new TextureOptimizationPolicy(
                "ResourceUiMenu", TextureSemanticRole.Unknown, IsUiOrPresent: true, DimensionLocked: false, IsAlbedoBakeSource: false,
                TargetMaxDim: 2048, PreferredPngIsSrgb: null, UncompressedDdsThresholdBytes: 2_000_000, UncompressedMinDim: 512, PngThresholdBytes: 1_000_000, PngMinDim: 512)),
            // Compute-bound texture: dimension-locked -> cannot downscale BC7
            new("ResourceCsSrc", "tex/cs_src.dds", bc7_4k_lin, new TextureOptimizationPolicy(
                "ResourceCsSrc", TextureSemanticRole.Diffuse, IsUiOrPresent: false, DimensionLocked: true, IsAlbedoBakeSource: false,
                TargetMaxDim: 2048, PreferredPngIsSrgb: true, UncompressedDdsThresholdBytes: 2_000_000, UncompressedMinDim: 512, PngThresholdBytes: 1_000_000, PngMinDim: 512)),
            // Face diffuse in Compact (Option A): TargetMaxDim=4096 -> stays 4K
            new("ResourceFaceDiffuse", "tex/face.dds", bc7_4k, new TextureOptimizationPolicy(
                "ResourceFaceDiffuse", TextureSemanticRole.FaceDiffuse, IsUiOrPresent: false, DimensionLocked: false, IsAlbedoBakeSource: false,
                TargetMaxDim: 4096, PreferredPngIsSrgb: true, UncompressedDdsThresholdBytes: 2_000_000, UncompressedMinDim: 512, PngThresholdBytes: 1_000_000, PngMinDim: 512)),
            // Body LightMap in Compact: TargetMaxDim=2048 -> stripped to 2K via Tier 1
            new("ResourceBodyLightMap", "tex/body_lm.dds", bc7_4k_lin, new TextureOptimizationPolicy(
                "ResourceBodyLightMap", TextureSemanticRole.LightMap, IsUiOrPresent: false, DimensionLocked: false, IsAlbedoBakeSource: false,
                TargetMaxDim: 2048, PreferredPngIsSrgb: false, UncompressedDdsThresholdBytes: 2_000_000, UncompressedMinDim: 512, PngThresholdBytes: 1_000_000, PngMinDim: 512))
        };

        // Pass non-existent texconv path to prove Tier 1 works with zero external dependencies and zero errors.
        var (results, summary) = V4TextureOptimizer.OptimizeBatch(
            requests,
            TextureCompressionMode.Compact,
            texconvPathOverride: @"Z:\nonexistent\texconv.exe");

        Assert.False(summary.TexconvAvailable);
        Assert.False(results["ResourceUiMenu"].WasModified);
        Assert.False(results["ResourceCsSrc"].WasModified);
        Assert.False(results["ResourceFaceDiffuse"].WasModified);

        var bodyLm = results["ResourceBodyLightMap"];
        Assert.True(bodyLm.WasModified);
        Assert.True(bodyLm.UsedTier1);
        Assert.False(bodyLm.UsedTier2);
        Assert.True(DdsHeaderCodec.TryParse(bodyLm.OutputBytes, out var lmMeta));
        Assert.Equal(2048, lmMeta.Width);
        Assert.Equal(2048, lmMeta.Height);
        Assert.False(lmMeta.IsSrgb);
        Assert.Equal(1, summary.Tier1MipStrippedCount);
        Assert.Equal(0, summary.Tier2Bc7EncodedCount);
        Assert.True(summary.SavedBytes > 10 * 1024 * 1024);
    }

    [Fact]
    public void V4TextureOptimizer_Tier2_TexconvCompressesUncompressedRgba8_PreservingSrgbAndLinear()
    {
        if (!TexconvInterop.IsAvailable)
        {
            return; // Gracefully skip live texconv test on environments without runtime/texconv.exe.
        }

        // 2048x2048 uncompressed R8G8B8A8_UNORM (16 MB, Linear) and R8G8B8A8_UNORM_SRGB (16 MB, sRGB)
        var rgbaLinear = MakeSyntheticDx10Dds(2048, 2048, 1, DdsHeaderCodec.DxgiR8G8B8A8Unorm, false, 4);
        var rgbaSrgb = MakeSyntheticDx10Dds(2048, 2048, 1, DdsHeaderCodec.DxgiR8G8B8A8UnormSrgb, false, 4);

        var requests = new List<TextureOptimizationRequest>
        {
            new("ResourceLinearMap", "tex/mat.dds", rgbaLinear, new TextureOptimizationPolicy(
                "ResourceLinearMap", TextureSemanticRole.MaterialMap, IsUiOrPresent: false, DimensionLocked: false, IsAlbedoBakeSource: false,
                TargetMaxDim: 4096, PreferredPngIsSrgb: false, UncompressedDdsThresholdBytes: 8L * 1024 * 1024, UncompressedMinDim: 1024, PngThresholdBytes: 2L * 1024 * 1024, PngMinDim: 1024)),
            new("ResourceSrgbDiff", "tex/diff.dds", rgbaSrgb, new TextureOptimizationPolicy(
                "ResourceSrgbDiff", TextureSemanticRole.Diffuse, IsUiOrPresent: false, DimensionLocked: false, IsAlbedoBakeSource: false,
                TargetMaxDim: 4096, PreferredPngIsSrgb: true, UncompressedDdsThresholdBytes: 8L * 1024 * 1024, UncompressedMinDim: 1024, PngThresholdBytes: 2L * 1024 * 1024, PngMinDim: 1024))
        };

        var (results, summary) = V4TextureOptimizer.OptimizeBatch(requests, TextureCompressionMode.Balanced);

        Assert.True(summary.TexconvAvailable);
        Assert.Equal(2, summary.Tier2Bc7EncodedCount);
        Assert.True(summary.SavedPercent > 60.0);

        var linRes = results["ResourceLinearMap"];
        Assert.True(linRes.WasModified && linRes.UsedTier2);
        Assert.True(DdsHeaderCodec.TryParse(linRes.OutputBytes, out var linMeta));
        Assert.Equal(DdsHeaderCodec.DxgiBc7Unorm, linMeta.DxgiFormat);
        Assert.False(linMeta.IsSrgb);
        Assert.Equal(12, linMeta.MipMapCount);

        var srgbRes = results["ResourceSrgbDiff"];
        Assert.True(srgbRes.WasModified && srgbRes.UsedTier2);
        Assert.True(DdsHeaderCodec.TryParse(srgbRes.OutputBytes, out var srgbMeta));
        Assert.Equal(DdsHeaderCodec.DxgiBc7UnormSrgb, srgbMeta.DxgiFormat);
        Assert.True(srgbMeta.IsSrgb);
        Assert.Equal(12, srgbMeta.MipMapCount);
    }

    [Fact]
    public void AppSettings_DefaultTextureCompression_IsOff_AndNormalizesAliases()
    {
        var settings = new AppSettings();
        Assert.Equal(AppSettings.TextureCompressionOff, settings.TextureCompressionMode);
        Assert.Equal(TextureCompressionMode.Off, settings.ResolvedTextureCompressionMode);

        Assert.Equal(TextureCompressionMode.Off, AppSettings.ParseTextureCompressionMode("off"));
        Assert.Equal(TextureCompressionMode.Off, AppSettings.ParseTextureCompressionMode("none"));
        Assert.Equal(TextureCompressionMode.Off, AppSettings.ParseTextureCompressionMode(null));
        Assert.Equal(TextureCompressionMode.Compact, AppSettings.ParseTextureCompressionMode("compact"));
        Assert.Equal(TextureCompressionMode.Compact, AppSettings.ParseTextureCompressionMode("2k"));
        Assert.Equal(TextureCompressionMode.Balanced, AppSettings.ParseTextureCompressionMode("balanced"));
        Assert.Equal(TextureCompressionMode.Balanced, AppSettings.ParseTextureCompressionMode("4k"));
    }
}
