using System.Buffers.Binary;

namespace ProjectBunny.Core.Services.ConverterV4.Emit;

internal readonly record struct DdsMetadata(
    int Width,
    int Height,
    int MipMapCount,
    uint DxgiFormat,
    int HeaderBytes,
    bool IsBlockCompressed,
    int BlockOrPixelBytes,
    bool IsSrgb,
    bool IsSimple2D,
    bool IsUncompressedRgbaLike,
    long TotalMipChainBytes);

/// <summary>
/// Pure-C# DDS / DX10 header parser, PNG dimension reader, and lossless Mip-0 stripper (Tier 1).
/// Zero external dependencies; never re-encodes pixel payloads.
/// </summary>
internal static class DdsHeaderCodec
{
    private const uint DdsMagic = 0x20534444u; // "DDS "
    private const uint FourCcDx10 = 0x30315844u; // "DX10"
    private const uint FourCcDxt1 = 0x31545844u; // "DXT1"
    private const uint FourCcDxt2 = 0x32545844u; // "DXT2"
    private const uint FourCcDxt3 = 0x33545844u; // "DXT3"
    private const uint FourCcDxt4 = 0x34545844u; // "DXT4"
    private const uint FourCcDxt5 = 0x35545844u; // "DXT5"
    private const uint FourCcAti1 = 0x31495441u; // "ATI1"
    private const uint FourCcBc4U = 0x55344342u; // "BC4U"
    private const uint FourCcBc4S = 0x53344342u; // "BC4S"
    private const uint FourCcAti2 = 0x32495441u; // "ATI2"
    private const uint FourCcBc5U = 0x55354342u; // "BC5U"
    private const uint FourCcBc5S = 0x53354342u; // "BC5S"

    private const uint DdsdCaps = 0x1u;
    private const uint DdsdHeight = 0x2u;
    private const uint DdsdWidth = 0x4u;
    private const uint DdsdPitch = 0x8u;
    private const uint DdsdPixelFormat = 0x1000u;
    private const uint DdsdMipMapCount = 0x20000u;
    private const uint DdsdLinearSize = 0x80000u;

    private const uint DdpfFourCc = 0x4u;
    private const uint DdpfRgb = 0x40u;

    private const uint DdscapsComplex = 0x8u;
    private const uint DdscapsMipMap = 0x400000u;
    private const uint Ddscaps2Cubemap = 0x200u;
    private const uint Ddscaps2Volume = 0x200000u;

    private const uint D3d10ResourceDimensionTexture2D = 3u;
    private const uint D3d10ResourceMiscTextureCube = 0x4u;

    // Subset of DXGI_FORMAT constants relevant to ZZZ mods.
    internal const uint DxgiR16G16B16A16Float = 10;
    internal const uint DxgiR16G16B16A16Unorm = 11;
    internal const uint DxgiR32G32Float = 16;
    internal const uint DxgiR11G11B10Float = 26;
    internal const uint DxgiR8G8B8A8Unorm = 28;
    internal const uint DxgiR8G8B8A8UnormSrgb = 29;
    internal const uint DxgiR16G16Float = 34;
    internal const uint DxgiR16G16Unorm = 35;
    internal const uint DxgiR32Float = 41;
    internal const uint DxgiR8G8Unorm = 49;
    internal const uint DxgiR16Float = 54;
    internal const uint DxgiR16Unorm = 56;
    internal const uint DxgiR8Unorm = 61;
    internal const uint DxgiA8Unorm = 65;
    internal const uint DxgiBc1Unorm = 71;
    internal const uint DxgiBc1UnormSrgb = 72;
    internal const uint DxgiBc2Unorm = 74;
    internal const uint DxgiBc2UnormSrgb = 75;
    internal const uint DxgiBc3Unorm = 77;
    internal const uint DxgiBc3UnormSrgb = 78;
    internal const uint DxgiBc4Unorm = 80;
    internal const uint DxgiBc4Snorm = 81;
    internal const uint DxgiBc5Unorm = 83;
    internal const uint DxgiBc5Snorm = 84;
    internal const uint DxgiB8G8R8A8Unorm = 87;
    internal const uint DxgiB8G8R8X8Unorm = 88;
    internal const uint DxgiB8G8R8A8UnormSrgb = 91;
    internal const uint DxgiB8G8R8X8UnormSrgb = 93;
    internal const uint DxgiBc6HUf16 = 95;
    internal const uint DxgiBc6HSf16 = 96;
    internal const uint DxgiBc7Unorm = 98;
    internal const uint DxgiBc7UnormSrgb = 99;

    public static bool TryParse(ReadOnlySpan<byte> bytes, out DdsMetadata meta)
    {
        meta = default;
        if (bytes.Length < 128 || BinaryPrimitives.ReadUInt32LittleEndian(bytes[..4]) != DdsMagic)
        {
            return false;
        }

        var headerSizeField = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(4, 4));
        if (headerSizeField != 124)
        {
            return false;
        }

        var flags = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(8, 4));
        var height = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(12, 4));
        var width = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(16, 4));
        var rawMipCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(28, 4));
        var mipCount = (flags & DdsdMipMapCount) != 0 && rawMipCount > 0 ? rawMipCount : Math.Max(1, rawMipCount);
        if (width <= 0 || height <= 0 || width > 32768 || height > 32768 || mipCount > 16)
        {
            return false;
        }

        var pfFlags = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(80, 4));
        var fourCc = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(84, 4));
        var caps2 = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(112, 4));
        var isSimple2D = (caps2 & (Ddscaps2Cubemap | Ddscaps2Volume)) == 0;

        var headerBytes = 128;
        uint dxgiFormat;

        if ((pfFlags & DdpfFourCc) != 0)
        {
            if (fourCc == FourCcDx10)
            {
                if (bytes.Length < 148) return false;
                headerBytes = 148;
                dxgiFormat = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(128, 4));
                var resourceDim = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(132, 4));
                var miscFlag = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(136, 4));
                var arraySize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(140, 4));
                if (resourceDim != D3d10ResourceDimensionTexture2D
                    || arraySize != 1
                    || (miscFlag & D3d10ResourceMiscTextureCube) != 0)
                {
                    isSimple2D = false;
                }
            }
            else
            {
                dxgiFormat = fourCc switch
                {
                    FourCcDxt1 => DxgiBc1Unorm,
                    FourCcDxt2 or FourCcDxt3 => DxgiBc2Unorm,
                    FourCcDxt4 or FourCcDxt5 => DxgiBc3Unorm,
                    FourCcAti1 or FourCcBc4U => DxgiBc4Unorm,
                    FourCcBc4S => DxgiBc4Snorm,
                    FourCcAti2 or FourCcBc5U => DxgiBc5Unorm,
                    FourCcBc5S => DxgiBc5Snorm,
                    _ => 0u
                };
            }
        }
        else if ((pfFlags & DdpfRgb) != 0)
        {
            var bitCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(88, 4));
            var rMask = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(92, 4));
            var gMask = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(96, 4));
            var bMask = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(100, 4));
            var aMask = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(104, 4));
            if (bitCount == 32 && rMask == 0x000000FFu && gMask == 0x0000FF00u && bMask == 0x00FF0000u)
            {
                dxgiFormat = DxgiR8G8B8A8Unorm;
            }
            else if (bitCount == 32 && bMask == 0x000000FFu && gMask == 0x0000FF00u && rMask == 0x00FF0000u)
            {
                dxgiFormat = aMask == 0xFF000000u ? DxgiB8G8R8A8Unorm : DxgiB8G8R8X8Unorm;
            }
            else
            {
                dxgiFormat = 0u;
            }
        }
        else
        {
            dxgiFormat = 0u;
        }

        if (!TryGetFormatInfo(dxgiFormat, out var isBlockCompressed, out var blockOrPixelBytes, out var isSrgb, out var isUncompressedRgba))
        {
            return false;
        }

        long totalChainBytes = 0;
        var mw = width;
        var mh = height;
        for (var i = 0; i < mipCount; i++)
        {
            totalChainBytes += ComputeMipByteSize(mw, mh, isBlockCompressed, blockOrPixelBytes);
            mw = Math.Max(1, mw >> 1);
            mh = Math.Max(1, mh >> 1);
        }

        meta = new DdsMetadata(
            Width: width,
            Height: height,
            MipMapCount: mipCount,
            DxgiFormat: dxgiFormat,
            HeaderBytes: headerBytes,
            IsBlockCompressed: isBlockCompressed,
            BlockOrPixelBytes: blockOrPixelBytes,
            IsSrgb: isSrgb,
            IsSimple2D: isSimple2D,
            IsUncompressedRgbaLike: isUncompressedRgba,
            TotalMipChainBytes: totalChainBytes);
        return true;
    }

    public static bool TryStripTopMipsLossless(
        ReadOnlySpan<byte> bytes,
        int targetMaxDim,
        out byte[] strippedBytes,
        out int newWidth,
        out int newHeight,
        out int droppedMips)
    {
        strippedBytes = [];
        newWidth = 0;
        newHeight = 0;
        droppedMips = 0;

        if (targetMaxDim < 64 || !TryParse(bytes, out var meta))
        {
            return false;
        }

        if (!meta.IsSimple2D || meta.MipMapCount <= 1 || Math.Max(meta.Width, meta.Height) <= targetMaxDim)
        {
            return false;
        }

        if (bytes.Length < meta.HeaderBytes + meta.TotalMipChainBytes)
        {
            return false;
        }

        var w = meta.Width;
        var h = meta.Height;
        var remainingMips = meta.MipMapCount;
        long skipPayloadBytes = 0;

        while (Math.Max(w, h) > targetMaxDim && remainingMips > 1)
        {
            var nextW = Math.Max(1, w >> 1);
            var nextH = Math.Max(1, h >> 1);
            if (meta.IsBlockCompressed && (nextW < 4 || nextH < 4))
            {
                break;
            }

            skipPayloadBytes += ComputeMipByteSize(w, h, meta.IsBlockCompressed, meta.BlockOrPixelBytes);
            w = nextW;
            h = nextH;
            remainingMips--;
            droppedMips++;
        }

        if (droppedMips <= 0 || skipPayloadBytes <= 0)
        {
            return false;
        }

        var remainingPayloadOffset = meta.HeaderBytes + (int)skipPayloadBytes;
        var remainingPayloadLength = bytes.Length - remainingPayloadOffset;
        if (remainingPayloadLength <= 0)
        {
            return false;
        }

        // Verify the remaining payload covers all remaining mip levels.
        long expectedRemaining = 0;
        var cw = w;
        var ch = h;
        for (var i = 0; i < remainingMips; i++)
        {
            expectedRemaining += ComputeMipByteSize(cw, ch, meta.IsBlockCompressed, meta.BlockOrPixelBytes);
            cw = Math.Max(1, cw >> 1);
            ch = Math.Max(1, ch >> 1);
        }
        if (remainingPayloadLength < expectedRemaining)
        {
            return false;
        }

        strippedBytes = new byte[meta.HeaderBytes + remainingPayloadLength];
        bytes[..meta.HeaderBytes].CopyTo(strippedBytes);
        bytes[remainingPayloadOffset..].CopyTo(strippedBytes.AsSpan(meta.HeaderBytes));

        // Update DDS_HEADER fields cleanly.
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(strippedBytes.AsSpan(8, 4));
        flags |= DdsdCaps | DdsdHeight | DdsdWidth | DdsdPixelFormat;
        if (remainingMips > 1)
        {
            flags |= DdsdMipMapCount;
        }
        else
        {
            flags &= ~DdsdMipMapCount;
        }

        uint pitchOrLinearSize;
        if (meta.IsBlockCompressed)
        {
            flags = (flags & ~DdsdPitch) | DdsdLinearSize;
            pitchOrLinearSize = (uint)ComputeMipByteSize(w, h, isBlockCompressed: true, meta.BlockOrPixelBytes);
        }
        else
        {
            flags = (flags & ~DdsdLinearSize) | DdsdPitch;
            pitchOrLinearSize = (uint)(w * meta.BlockOrPixelBytes);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(strippedBytes.AsSpan(8, 4), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(strippedBytes.AsSpan(12, 4), (uint)h);
        BinaryPrimitives.WriteUInt32LittleEndian(strippedBytes.AsSpan(16, 4), (uint)w);
        BinaryPrimitives.WriteUInt32LittleEndian(strippedBytes.AsSpan(20, 4), pitchOrLinearSize);
        BinaryPrimitives.WriteUInt32LittleEndian(strippedBytes.AsSpan(28, 4), (uint)remainingMips);

        var caps = BinaryPrimitives.ReadUInt32LittleEndian(strippedBytes.AsSpan(108, 4));
        if (remainingMips > 1)
        {
            caps |= DdscapsComplex | DdscapsMipMap;
        }
        else
        {
            caps &= ~(DdscapsComplex | DdscapsMipMap);
        }
        BinaryPrimitives.WriteUInt32LittleEndian(strippedBytes.AsSpan(108, 4), caps);

        newWidth = w;
        newHeight = h;
        return true;
    }

    public static bool TryReadPngDimensions(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = 0;
        height = 0;
        // PNG signature (8 bytes) + IHDR length (4) + "IHDR" (4) + width (4 BE) + height (4 BE) = 24 bytes.
        if (bytes.Length < 24
            || bytes[0] != 0x89 || bytes[1] != 0x50 || bytes[2] != 0x4E || bytes[3] != 0x47
            || bytes[4] != 0x0D || bytes[5] != 0x0A || bytes[6] != 0x1A || bytes[7] != 0x0A
            || bytes[12] != (byte)'I' || bytes[13] != (byte)'H' || bytes[14] != (byte)'D' || bytes[15] != (byte)'R')
        {
            return false;
        }

        width = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(16, 4));
        height = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(20, 4));
        return width > 0 && height > 0 && width <= 32768 && height <= 32768;
    }

    public static long ComputeMipByteSize(int width, int height, bool isBlockCompressed, int blockOrPixelBytes)
    {
        if (isBlockCompressed)
        {
            long blocksX = Math.Max(1, (width + 3) / 4);
            long blocksY = Math.Max(1, (height + 3) / 4);
            return blocksX * blocksY * blockOrPixelBytes;
        }

        return (long)Math.Max(1, width) * Math.Max(1, height) * blockOrPixelBytes;
    }

    private static bool TryGetFormatInfo(
        uint dxgiFormat,
        out bool isBlockCompressed,
        out int blockOrPixelBytes,
        out bool isSrgb,
        out bool isUncompressedRgbaLike)
    {
        isBlockCompressed = false;
        blockOrPixelBytes = 0;
        isSrgb = false;
        isUncompressedRgbaLike = false;

        switch (dxgiFormat)
        {
            case DxgiBc1Unorm:
            case DxgiBc4Unorm:
            case DxgiBc4Snorm:
                isBlockCompressed = true;
                blockOrPixelBytes = 8;
                return true;
            case DxgiBc1UnormSrgb:
                isBlockCompressed = true;
                blockOrPixelBytes = 8;
                isSrgb = true;
                return true;
            case DxgiBc2Unorm:
            case DxgiBc3Unorm:
            case DxgiBc5Unorm:
            case DxgiBc5Snorm:
            case DxgiBc6HUf16:
            case DxgiBc6HSf16:
            case DxgiBc7Unorm:
                isBlockCompressed = true;
                blockOrPixelBytes = 16;
                return true;
            case DxgiBc2UnormSrgb:
            case DxgiBc3UnormSrgb:
            case DxgiBc7UnormSrgb:
                isBlockCompressed = true;
                blockOrPixelBytes = 16;
                isSrgb = true;
                return true;
            case DxgiR8G8B8A8Unorm:
            case DxgiB8G8R8A8Unorm:
            case DxgiB8G8R8X8Unorm:
                blockOrPixelBytes = 4;
                isUncompressedRgbaLike = true;
                return true;
            case DxgiR8G8B8A8UnormSrgb:
            case DxgiB8G8R8A8UnormSrgb:
            case DxgiB8G8R8X8UnormSrgb:
                blockOrPixelBytes = 4;
                isSrgb = true;
                isUncompressedRgbaLike = true;
                return true;
            case DxgiR11G11B10Float:
            case DxgiR16G16Float:
            case DxgiR16G16Unorm:
            case DxgiR32Float:
                blockOrPixelBytes = 4;
                return true;
            case DxgiR16G16B16A16Float:
            case DxgiR16G16B16A16Unorm:
            case DxgiR32G32Float:
                blockOrPixelBytes = 8;
                return true;
            case DxgiR8G8Unorm:
            case DxgiR16Float:
            case DxgiR16Unorm:
                blockOrPixelBytes = 2;
                return true;
            case DxgiR8Unorm:
            case DxgiA8Unorm:
                blockOrPixelBytes = 1;
                return true;
            default:
                return false;
        }
    }
}
