namespace ProjectBunny.Core.Models;

public sealed record PartDrawRange(
    string SubpartName,
    int FirstIndex,
    int IndexCount,
    int Instances = 1,
    string? Notes = null);

public sealed record PreSkinSignature(
    string CsHash,
    string T0PositionHash,
    string T1BlendHash,
    int PaletteSrvSlot = 2,
    int BlendStride = 32,
    int ThreadsX = 64);

public sealed record CharacterPartProfile(
    string PartId,
    string DisplayName,
    string Dx12IbHash,
    IReadOnlyList<PartDrawRange> Ranges,
    PreSkinSignature? PreSkin = null,
    IReadOnlyList<string>? KnownDx11Hashes = null,
    IReadOnlyList<string>? KnownDx11VbHashes = null,
    Dictionary<string, string>? TextureSlotMap = null);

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
    IReadOnlyList<CharacterShaderFilterProfile>? ShaderFilters = null);

public sealed record CharacterProfile(
    string Id,
    string DisplayName,
    IReadOnlyList<string> Aliases,
    IReadOnlyList<CharacterSkinProfile> Skins,
    IReadOnlyList<CharacterShaderFilterProfile>? SharedShaderFilters = null,
    string? DisplayNameEn = null);

public sealed record CharacterProfileEntry(
    CharacterProfile Profile,
    string Source, // "bundled" | "user" | "merged"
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
    IReadOnlyList<string>? Dx11VbHashes = null);
