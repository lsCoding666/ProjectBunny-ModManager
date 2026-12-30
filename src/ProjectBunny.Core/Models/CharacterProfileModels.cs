using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json.Serialization;

namespace ProjectBunny.Core.Models;

public sealed record PartDrawRange(
    string SubpartName,
    int FirstIndex,
    int IndexCount,
    int Instances = 1,
    string? Notes = null,
    string? MaterialGroup = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? SkipPbSlots = null);

public sealed record PreSkinSignature(
    string CsHash,
    string T0PositionHash,
    string T1BlendHash,
    int PaletteSrvSlot = 2,
    int BlendStride = 32,
    int ThreadsX = 64,
    int? BoneCount = null,
    int? OriginalVertexCount = null);

public sealed record TextureSlotLayout(
    string Role,
    int? DxgiFormat = null,
    int? Width = null,
    int? Height = null,
    int? ArraySize = null);

public sealed record CharacterPartProfile(
    string PartId,
    string DisplayName,
    string Dx12IbHash,
    IReadOnlyList<PartDrawRange> Ranges,
    PreSkinSignature? PreSkin = null,
    IReadOnlyList<string>? KnownDx11Hashes = null,
    IReadOnlyList<string>? KnownDx11VbHashes = null,
    Dictionary<string, string>? TextureSlotMap = null,
    Dictionary<string, List<string>>? KnownDx11TextureHashes = null,
    IReadOnlyList<string>? KnownDx12IbHashes = null,
    IReadOnlyList<string>? KnownDx12T0Hashes = null,
    IReadOnlyList<string>? KnownDx12T1Hashes = null,
    string? Dx12Vb1Hash = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? HasCensorSlotOffset = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, TextureSlotLayout>? Dx12SlotLayouts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PureTextureFilterIndex = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? MatchViaVb = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Dx12PsHash = null);

public static class Dx11HashCalculator
{
    public const uint BindVertexBuffer = 0x1;
    public const uint BindIndexBuffer = 0x2;
    public const uint BindShaderResource = 0x8;
    public const uint BindStreamOutput = 0x10;
    public const uint BindUnorderedAccess = 0x20;

    public static uint AppendCrc32C(uint crc, ReadOnlySpan<byte> data)
    {
        // Standard RFC 3720 / 3DMigoto crc32c_hw / crc32c_append pre- and post-inverts with 0xFFFFFFFFu
        // so chaining AppendCrc32C(AppendCrc32C(0, partA), partB) cancels the intermediate inversion seamlessly.
        crc ^= 0xFFFFFFFFu;
        var i = 0;
        while (i + 8 <= data.Length)
        {
            crc = BitOperations.Crc32C(crc, BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(i, 8)));
            i += 8;
        }
        if (i + 4 <= data.Length)
        {
            crc = BitOperations.Crc32C(crc, BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4)));
            i += 4;
        }
        while (i < data.Length)
        {
            crc = BitOperations.Crc32C(crc, data[i]);
            i++;
        }
        return crc ^ 0xFFFFFFFFu;
    }

    public static string ComputeBufferDescHash(uint dataHash, int byteWidth, uint bindFlags, uint miscFlags = 0, uint structureByteStride = 0)
    {
        Span<byte> desc = stackalloc byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(desc[0..4], (uint)byteWidth);
        BinaryPrimitives.WriteUInt32LittleEndian(desc[4..8], 0u); // D3D11_USAGE_DEFAULT
        BinaryPrimitives.WriteUInt32LittleEndian(desc[8..12], bindFlags);
        BinaryPrimitives.WriteUInt32LittleEndian(desc[12..16], 0u); // CPUAccessFlags
        BinaryPrimitives.WriteUInt32LittleEndian(desc[16..20], miscFlags);
        BinaryPrimitives.WriteUInt32LittleEndian(desc[20..24], structureByteStride);
        return AppendCrc32C(dataHash, desc).ToString("x8");
    }

    public static string ComputeBufferHash(ReadOnlySpan<byte> bytes, uint bindFlags)
    {
        var dataCrc = AppendCrc32C(0u, bytes);
        return ComputeBufferDescHash(dataCrc, bytes.Length, bindFlags);
    }

    public static IReadOnlyList<string> ComputeVertexLimitRaiseHashes(int vertexCount, int stride = 40)
    {
        if (vertexCount <= 0 || stride <= 0 || (long)vertexCount * stride > int.MaxValue)
        {
            return [];
        }

        var bw = vertexCount * stride;
        var h1 = ComputeBufferDescHash(0u, bw, BindVertexBuffer | BindShaderResource | BindStreamOutput);
        var h2 = ComputeBufferDescHash(0u, bw, BindVertexBuffer | BindShaderResource | BindUnorderedAccess);
        return h1 == h2 ? [h1] : [h1, h2];
    }
}

public sealed record CharacterShaderFilterProfile(
    string Name,
    string ShaderHash,
    int FilterIndex,
    string? Notes = null);

public sealed record CharacterSkinProfile(
    string SkinId,
    string DisplayName,
    IReadOnlyList<string> Aliases,
    string GameVersion,
    IReadOnlyList<CharacterPartProfile> Parts,
    IReadOnlyList<CharacterShaderFilterProfile>? ShaderFilters = null,
    DateTimeOffset? UpdatedAt = null,
    bool OverrideRemote = false);

public sealed record CharacterProfile(
    string Id,
    string DisplayName,
    IReadOnlyList<string> Aliases,
    IReadOnlyList<CharacterSkinProfile> Skins,
    IReadOnlyList<CharacterShaderFilterProfile>? SharedShaderFilters = null,
    string? DisplayNameEn = null);

public sealed record CharacterProfileEntry(
    CharacterProfile Profile,
    string Source, // "bundled" | "remote" | "user" | "merged"
    string? SourceFilePath);

public sealed record SkinMatchResult(
    string CharacterId,
    string CharacterName,
    string SkinId,
    string SkinName,
    string GameVersion,
    IReadOnlyList<string> MatchedPartIds,
    int MatchScore,
    bool IsExactSkinMatch);

public sealed record ProfileRemoteIndexEntry(
    string Id,
    string File,
    string? DisplayName = null,
    string? GameVersion = null);

public sealed record ProfileRemoteIndex(
    int SchemaVersion,
    string? UpdatedAt,
    IReadOnlyList<ProfileRemoteIndexEntry> Profiles);

public sealed record ProfileSyncResult(
    bool Success,
    string Message,
    int DownloadedCount,
    int SkippedCount,
    IReadOnlyList<string> UpdatedIds);

public sealed record LearnedPartDx11Mapping(
    string Dx12IbHash,
    IReadOnlyList<string> Dx11IbHashes,
    IReadOnlyList<string>? Dx11VbHashes = null,
    Dictionary<string, List<string>>? Dx11TextureHashes = null,
    string? PartId = null);

public sealed record LearnedDx11PartDelta(
    string CharacterId,
    string SkinId,
    string? PartId,
    string? Dx12IbHash,
    List<string>? KnownDx11Hashes = null,
    List<string>? KnownDx11VbHashes = null,
    Dictionary<string, List<string>>? KnownDx11TextureHashes = null);

public sealed record LearnedDx11Store(
    int SchemaVersion,
    DateTimeOffset UpdatedAt,
    List<LearnedDx11PartDelta> Entries);

public sealed record ProfilePromoteItem(
    string CharacterId,
    string SkinId,
    string Kind, // "SAFE_ADD_CHAR" | "SAFE_ADD_SKIN" | "SAFE_ADD_PART" | "SAFE_ADD_HASHES" | "CONFLICT"
    string Summary,
    bool Applied);

public sealed record ProfilePromoteResult(
    bool Success,
    bool DryRun,
    string ConflictPolicy,
    string RepoProfilesDirectory,
    string Message,
    int SafeAddCount,
    int ConflictCount,
    int AppliedFileCount,
    IReadOnlyList<ProfilePromoteItem> Items);
