using System.Buffers.Binary;
using System.Numerics;

namespace ProjectBunny.Core.Services.ConverterV4.Graph;

internal readonly record struct DdsRgbChannelStats(
    double MeanR,
    double StdR,
    double MeanG,
    double StdG,
    double MeanB,
    double R245Fraction,
    int SampledBlocks);

/// <summary>
/// Lightweight pure-C# DDS coarse-block RGB channel sampler (BC7, BC1/DXT1, BC3/DXT5, RGBA8)
/// used by Converter V4 to detect legacy ZZZ 1.x/1.7 XXMI mods whose authors swapped
/// <c>LightMap</c> (ps-t5) and <c>MaterialMap</c> (ps-t6) section/file names.
/// </summary>
internal static class DdsChannelSampler
{
    private const uint DdsMagic = 0x20534444u; // "DDS "
    private const uint FourCcDx10 = 0x30315844u; // "DX10"
    private const uint FourCcDxt1 = 0x31545844u; // "DXT1"
    private const uint FourCcDxt5 = 0x35545844u; // "DXT5"

    private const uint DxgiR8G8B8A8Unorm = 28;
    private const uint DxgiR8G8B8A8UnormSrgb = 29;
    private const uint DxgiBc1Unorm = 71;
    private const uint DxgiBc1UnormSrgb = 72;
    private const uint DxgiBc3Unorm = 77;
    private const uint DxgiBc3UnormSrgb = 78;
    private const uint DxgiBc7Unorm = 98;
    private const uint DxgiBc7UnormSrgb = 99;

    /// <summary>
    /// Returns true when a claimed (LightMap, MaterialMap) pair exhibits the unmistakable inverted
    /// ZZZ channel signature: claimed LightMap has MaterialMap's flat R≈255 + high-G Material ID
    /// distribution, while claimed MaterialMap has LightMap's broader AO R-variance and low G.
    /// </summary>
    public static bool LooksSwappedLightMapAndMaterialMap(
        DdsRgbChannelStats claimedLightMap,
        DdsRgbChannelStats claimedMaterialMap)
    {
        if (claimedLightMap.SampledBlocks < 16 || claimedMaterialMap.SampledBlocks < 16)
        {
            return false;
        }

        return claimedLightMap.R245Fraction >= 0.90
            && claimedLightMap.MeanR >= 245.0
            && claimedLightMap.R245Fraction >= claimedMaterialMap.R245Fraction + 0.15
            && claimedLightMap.MeanG >= claimedMaterialMap.MeanG + 20.0
            && claimedMaterialMap.StdR > claimedLightMap.StdR;
    }

    public static bool TrySampleRgbStats(ReadOnlySpan<byte> ddsBytes, out DdsRgbChannelStats stats)
    {
        stats = default;
        if (ddsBytes.Length < 128 || BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes[..4]) != DdsMagic)
        {
            return false;
        }

        var height = (int)BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(12, 4));
        var width = (int)BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(16, 4));
        if (width <= 0 || height <= 0 || width > 16384 || height > 16384)
        {
            return false;
        }

        var pfFlags = BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(80, 4));
        var fourCc = BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(84, 4));
        var dataOffset = 128;
        uint dxgiFormat = 0;

        if ((pfFlags & 0x4u) != 0) // DDPF_FOURCC
        {
            if (fourCc == FourCcDx10)
            {
                if (ddsBytes.Length < 148) return false;
                dxgiFormat = BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(128, 4));
                dataOffset = 148;
            }
            else if (fourCc == FourCcDxt1)
            {
                dxgiFormat = DxgiBc1Unorm;
            }
            else if (fourCc == FourCcDxt5)
            {
                dxgiFormat = DxgiBc3Unorm;
            }
            else
            {
                return false;
            }
        }
        else if ((pfFlags & 0x40u) != 0) // DDPF_RGB
        {
            var bitCount = BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(88, 4));
            var rMask = BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(92, 4));
            if (bitCount == 32 && rMask == 0x000000FFu)
            {
                dxgiFormat = DxgiR8G8B8A8Unorm;
            }
            else
            {
                return false;
            }
        }
        else
        {
            return false;
        }

        var payload = ddsBytes[dataOffset..];
        return dxgiFormat switch
        {
            DxgiBc7Unorm or DxgiBc7UnormSrgb => SampleBlocks(payload, width, height, blockBytes: 16, DecodeBc7BlockMeanRgb, out stats),
            DxgiBc1Unorm or DxgiBc1UnormSrgb => SampleBlocks(payload, width, height, blockBytes: 8, DecodeBc1BlockMeanRgb, out stats),
            DxgiBc3Unorm or DxgiBc3UnormSrgb => SampleBlocks(payload, width, height, blockBytes: 16, DecodeBc3BlockMeanRgb, out stats),
            DxgiR8G8B8A8Unorm or DxgiR8G8B8A8UnormSrgb => SampleRgba8(payload, width, height, out stats),
            _ => false
        };
    }

    private delegate bool BlockDecoder(ReadOnlySpan<byte> block, out double r, out double g, out double b);

    private static bool SampleBlocks(
        ReadOnlySpan<byte> payload,
        int width,
        int height,
        int blockBytes,
        BlockDecoder decoder,
        out DdsRgbChannelStats stats)
    {
        stats = default;
        var blocksX = Math.Max(1, (width + 3) / 4);
        var blocksY = Math.Max(1, (height + 3) / 4);
        var totalBlocks = (long)blocksX * blocksY;
        if (totalBlocks <= 0 || payload.Length < totalBlocks * blockBytes)
        {
            return false;
        }

        // Sample up to ~4096 evenly spaced blocks across mip-0 (skipping near-black UV padding).
        var step = Math.Max(1L, totalBlocks / 4096L);
        var samplesR = new List<double>(4096);
        var samplesG = new List<double>(4096);
        var samplesB = new List<double>(4096);

        for (long bi = 0; bi < totalBlocks; bi += step)
        {
            var off = (int)(bi * blockBytes);
            if (!decoder(payload.Slice(off, blockBytes), out var r, out var g, out var b))
            {
                continue;
            }
            if (r + g + b < 15.0) continue; // ignore black UV background padding
            samplesR.Add(r);
            samplesG.Add(g);
            samplesB.Add(b);
        }

        return FinalizeStats(samplesR, samplesG, samplesB, out stats);
    }

    private static bool SampleRgba8(ReadOnlySpan<byte> payload, int width, int height, out DdsRgbChannelStats stats)
    {
        stats = default;
        var totalPixels = (long)width * height;
        if (totalPixels <= 0 || payload.Length < totalPixels * 4) return false;

        var step = Math.Max(1L, totalPixels / 4096L);
        var samplesR = new List<double>(4096);
        var samplesG = new List<double>(4096);
        var samplesB = new List<double>(4096);

        for (long pi = 0; pi < totalPixels; pi += step)
        {
            var off = (int)(pi * 4);
            double r = payload[off];
            double g = payload[off + 1];
            double b = payload[off + 2];
            if (r + g + b < 15.0) continue;
            samplesR.Add(r);
            samplesG.Add(g);
            samplesB.Add(b);
        }

        return FinalizeStats(samplesR, samplesG, samplesB, out stats);
    }

    private static bool FinalizeStats(
        List<double> rs,
        List<double> gs,
        List<double> bs,
        out DdsRgbChannelStats stats)
    {
        stats = default;
        var n = rs.Count;
        if (n < 16) return false;

        double sumR = 0, sumG = 0, sumB = 0;
        var r245 = 0;
        for (var i = 0; i < n; i++)
        {
            sumR += rs[i];
            sumG += gs[i];
            sumB += bs[i];
            if (rs[i] >= 245.0) r245++;
        }

        var meanR = sumR / n;
        var meanG = sumG / n;
        var meanB = sumB / n;

        double varR = 0, varG = 0;
        for (var i = 0; i < n; i++)
        {
            var dr = rs[i] - meanR;
            var dg = gs[i] - meanG;
            varR += dr * dr;
            varG += dg * dg;
        }

        stats = new DdsRgbChannelStats(
            MeanR: meanR,
            StdR: Math.Sqrt(varR / n),
            MeanG: meanG,
            StdG: Math.Sqrt(varG / n),
            MeanB: meanB,
            R245Fraction: (double)r245 / n,
            SampledBlocks: n);
        return true;
    }

    private static bool DecodeBc1BlockMeanRgb(ReadOnlySpan<byte> block, out double r, out double g, out double b)
    {
        var c0 = BinaryPrimitives.ReadUInt16LittleEndian(block[..2]);
        var c1 = BinaryPrimitives.ReadUInt16LittleEndian(block.Slice(2, 2));
        UnpackRgb565(c0, out var r0, out var g0, out var b0);
        UnpackRgb565(c1, out var r1, out var g1, out var b1);
        r = 0.5 * (r0 + r1);
        g = 0.5 * (g0 + g1);
        b = 0.5 * (b0 + b1);
        return true;
    }

    private static bool DecodeBc3BlockMeanRgb(ReadOnlySpan<byte> block, out double r, out double g, out double b) =>
        DecodeBc1BlockMeanRgb(block[8..], out r, out g, out b);

    private static void UnpackRgb565(ushort c, out double r, out double g, out double b)
    {
        var r5 = (c >> 11) & 0x1F;
        var g6 = (c >> 5) & 0x3F;
        var b5 = c & 0x1F;
        r = (r5 << 3) | (r5 >> 2);
        g = (g6 << 2) | (g6 >> 4);
        b = (b5 << 3) | (b5 >> 2);
    }

    /// <summary>
    /// Extracts the average endpoint RGB (8-bit scale) of a BC7 128-bit block across modes 0..7,
    /// including mode 4/5 channel rotation handling.
    /// </summary>
    private static bool DecodeBc7BlockMeanRgb(ReadOnlySpan<byte> block, out double r, out double g, out double b)
    {
        r = g = b = 0;
        var firstByte = block[0];
        if (firstByte == 0) return false; // reserved invalid mode

        var mode = BitOperations.TrailingZeroCount((uint)firstByte);
        if (mode > 7) return false;

        var lo = BinaryPrimitives.ReadUInt64LittleEndian(block[..8]);
        var hi = BinaryPrimitives.ReadUInt64LittleEndian(block.Slice(8, 8));

        static int ReadBits(ulong low, ulong high, ref int bitPos, int count)
        {
            var val = 0;
            for (var i = 0; i < count; i++)
            {
                var pos = bitPos + i;
                var bit = pos < 64
                    ? (int)((low >> pos) & 1UL)
                    : (int)((high >> (pos - 64)) & 1UL);
                val |= bit << i;
            }
            bitPos += count;
            return val;
        }

        static double ExpandTo8Bit(int v, int bits) =>
            bits >= 8 ? v : ((v << (8 - bits)) | (v >> (2 * bits - 8)));

        var bitPos = mode + 1;
        int numEndpoints;
        int colorBits;
        int alphaBits = 0;
        int rotation = 0;

        switch (mode)
        {
            case 0:
                bitPos += 4; // partition
                numEndpoints = 6;
                colorBits = 4;
                break;
            case 1:
                bitPos += 6; // partition
                numEndpoints = 4;
                colorBits = 6;
                break;
            case 2:
                bitPos += 6; // partition
                numEndpoints = 6;
                colorBits = 5;
                break;
            case 3:
                bitPos += 6; // partition
                numEndpoints = 4;
                colorBits = 7;
                break;
            case 4:
                rotation = ReadBits(lo, hi, ref bitPos, 2);
                bitPos += 1; // index selection
                numEndpoints = 2;
                colorBits = 5;
                alphaBits = 6;
                break;
            case 5:
                rotation = ReadBits(lo, hi, ref bitPos, 2);
                numEndpoints = 2;
                colorBits = 7;
                alphaBits = 8;
                break;
            case 6:
                numEndpoints = 2;
                colorBits = 7;
                alphaBits = 7;
                break;
            case 7:
                bitPos += 6; // partition
                numEndpoints = 4;
                colorBits = 5;
                alphaBits = 5;
                break;
            default:
                return false;
        }

        double sumR = 0, sumG = 0, sumB = 0, sumA = 0;
        for (var i = 0; i < numEndpoints; i++) sumR += ExpandTo8Bit(ReadBits(lo, hi, ref bitPos, colorBits), colorBits);
        for (var i = 0; i < numEndpoints; i++) sumG += ExpandTo8Bit(ReadBits(lo, hi, ref bitPos, colorBits), colorBits);
        for (var i = 0; i < numEndpoints; i++) sumB += ExpandTo8Bit(ReadBits(lo, hi, ref bitPos, colorBits), colorBits);
        if (alphaBits > 0)
        {
            for (var i = 0; i < numEndpoints; i++) sumA += ExpandTo8Bit(ReadBits(lo, hi, ref bitPos, alphaBits), alphaBits);
        }

        r = sumR / numEndpoints;
        g = sumG / numEndpoints;
        b = sumB / numEndpoints;
        var a = alphaBits > 0 ? sumA / numEndpoints : 255.0;

        if (rotation == 1) (r, a) = (a, r);
        else if (rotation == 2) (g, a) = (a, g);
        else if (rotation == 3) (b, a) = (a, b);

        return true;
    }
}
