using System.Text.Json.Serialization;

namespace ProjectBunny.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GpuVendor
{
    Unknown = 0,
    Nvidia = 1,
    Amd = 2,
    Intel = 3
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GpuArchitectureTier
{
    Unknown = 0,
    NvidiaBlackwellRtx50 = 1,
    NvidiaAdaRtx40 = 2,
    NvidiaAmpereRtx30 = 3,
    NvidiaTuringRtx20 = 4,
    NvidiaLegacyUnsupported = 5,
    AmdRdna4Rx9000 = 10,
    AmdRdna3Rx7000 = 11,
    AmdRdna2Rx6000 = 12,
    AmdLegacy = 13,
    IntelArc = 20,
    IntelIntegrated = 21
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MultiFrameGenMode
{
    GameDefault = 0,
    AutoDynamic = 1,
    Mfg2x = 2,
    Mfg3x = 3,
    Mfg4x = 4,
    Mfg5x = 5,
    Mfg6x = 6
}

public sealed record DetectedGpuAdapter(
    string Name,
    uint VendorId,
    uint DeviceId,
    ulong DedicatedVideoMemoryBytes,
    bool IsSoftwareAdapter,
    string? DriverVersion,
    GpuVendor Vendor,
    GpuArchitectureTier Tier)
{
    public double DedicatedVramGiB => Math.Round(DedicatedVideoMemoryBytes / (1024d * 1024d * 1024d), 1);
}

public sealed record GpuCapabilityReport(
    DetectedGpuAdapter? PrimaryAdapter,
    IReadOnlyList<DetectedGpuAdapter> AllAdapters,
    bool IsHybridMultiGpu,
    bool SupportsDlss5,
    string RecommendedRouteId,
    string SummaryZh,
    string SummaryEn,
    IReadOnlyList<string> Advisories);

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ExtensionLicenseCategory
{
    PermissiveOpenSource = 0,
    CopyleftOrNonCommercialAggregate = 1,
    ProprietaryUserSupplied = 2
}

public sealed record UpstreamPackageSpec(
    string PackageId,
    string DisplayName,
    string UpstreamAuthor,
    string UpstreamRepoUrl,
    string LicenseName,
    ExtensionLicenseCategory LicenseCategory,
    string? OfficialReleaseApiOrDownloadUrl,
    string? ExpectedSha256,
    string RequiredAttributionNotice,
    IReadOnlyList<string> ExpectedRelativeFiles);

public sealed record GraphicsRouteSpec(
    string RouteId,
    string TitleZh,
    string TitleEn,
    string SummaryZh,
    string SummaryEn,
    GpuVendor TargetVendor,
    bool UsesNativeGameHooks,
    DllInjectionMode RecommendedInjectionMode,
    IReadOnlyList<string> RequiredPackageIds,
    IReadOnlyList<string> UserSuppliedFileNames,
    string EntryDllPackageId,
    string EntryDllRelativePath,
    string OverlayHotkeyHint);

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum HealthCheckSeverity
{
    Pass = 0,
    Warning = 1,
    Error = 2
}

public sealed record HealthCheckItem(
    string Id,
    string TitleZh,
    string TitleEn,
    HealthCheckSeverity Severity,
    string DetailZh,
    string DetailEn,
    bool CanAutoCleanup = false);

public sealed record GraphicsHealthReport(
    DateTimeOffset CheckedAt,
    bool IsHealthy,
    string RuntimeInjectionStatusZh,
    string RuntimeInjectionStatusEn,
    IReadOnlyList<HealthCheckItem> Items,
    IReadOnlyList<string> WildGameRootFiles);

public sealed class ExtensionStateManifest
{
    public string ActiveRouteId { get; set; } = string.Empty;
    public DateTimeOffset ActivatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<string> GeneratedConfigFiles { get; set; } = [];
    public List<string> ManagedInjectionEntryIds { get; set; } = [];
}

public sealed class LegacyCleanupManifest
{
    public string BackupId { get; set; } = string.Empty;
    public string GameDirectory { get; set; } = string.Empty;
    public DateTimeOffset ArchivedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<ArchivedWildFileEntry> Files { get; set; } = [];
}

public sealed class ArchivedWildFileEntry
{
    public string RelativePath { get; set; } = string.Empty;
    public string ArchivedFullPath { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
}

public sealed class CnbExtensionsMirrorManifest
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("syncedAtUtc")]
    public string SyncedAtUtc { get; set; } = string.Empty;

    [JsonPropertyName("packages")]
    public List<CnbMirroredPackageEntry> Packages { get; set; } = [];
}

public sealed class CnbMirroredPackageEntry
{
    [JsonPropertyName("packageId")]
    public string PackageId { get; set; } = string.Empty;

    [JsonPropertyName("tagName")]
    public string TagName { get; set; } = string.Empty;

    [JsonPropertyName("assetName")]
    public string AssetName { get; set; } = string.Empty;

    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; set; }

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("downloadUrl")]
    public string DownloadUrl { get; set; } = string.Empty;

    [JsonPropertyName("sourceArchiveUrl")]
    public string? SourceArchiveUrl { get; set; }

    [JsonPropertyName("upstreamReleaseUrl")]
    public string? UpstreamReleaseUrl { get; set; }
}
