namespace ProjectBunny.Core.Models;

public sealed record SkinningCsCategoryEntry(
    string Current,
    int BlendStride,
    IReadOnlyList<string> Legacy);

public sealed record PixelShaderFilterGroup(
    int FilterIndex,
    IReadOnlyList<string> Hashes);

public sealed record GlobalShaderCatalog(
    int SchemaVersion,
    string GameVersion,
    DateTimeOffset? UpdatedAt,
    Dictionary<string, SkinningCsCategoryEntry> SkinningComputeShaders,
    Dictionary<string, PixelShaderFilterGroup> PixelShaderFilters);

public sealed record GlobalShaderCatalogValidationResult(
    bool IsValid,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings);

public sealed record GlobalPixelShaderFilterEntry(
    string SectionName,
    string ShaderHash,
    int FilterIndex,
    string GroupName);

public sealed record InstalledModCsHashMigrationItem(
    string ModId,
    string IniPath,
    int ReplacedCount,
    IReadOnlyList<string> Replacements);

public sealed record InstalledModShaderMigrationResult(
    bool Success,
    bool CoreIniUpdated,
    int GlobalPsFilterCount,
    int ScannedModCount,
    int UpdatedModCount,
    int TotalCsHashReplacements,
    string Message,
    IReadOnlyList<InstalledModCsHashMigrationItem> UpdatedMods);

public sealed record GlobalShaderProbeSyncChange(
    string Kind,      // "CS_ROTATE" | "PS_ADD" | "PS_UNCLASSIFIED"
    string Category,
    string? OldHash,
    string NewHash,
    string Reason);

public sealed record GlobalShaderProbeSyncResult(
    bool Success,
    bool DryRun,
    string CatalogPath,
    string? GameVersion,
    int CsChangeCount,
    int PsAddCount,
    int UpdatedProfileFiles,
    string Message,
    IReadOnlyList<GlobalShaderProbeSyncChange> Changes);
