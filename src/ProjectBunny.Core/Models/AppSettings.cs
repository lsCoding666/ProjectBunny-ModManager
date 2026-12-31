using System.Text.Json.Serialization;

namespace ProjectBunny.Core.Models;

public sealed class AppSettings
{
    public const string CnbHost = "cnb.cool";
    public const string CnbRepoSlug = "lsCoding666/ProjectBunny-ModManager";

    public const string DefaultRuntimeDownloadUrl =
        "https://cnb.cool/lsCoding666/ProjectBunny-ModManager/-/releases/latest/download/ProjectBunny-DX12-Runtime-v3.zip";
    public const string FallbackRuntimeDownloadUrl =
        "https://api.github.com/repos/lsCoding666/ProjectBunny-ModManager/releases/latest";

    public const string DefaultProfileIndexUrl =
        "https://cnb.cool/lsCoding666/ProjectBunny-ModManager/-/git/raw/main/profiles/index.json";
    public const string FallbackProfileIndexUrl =
        "https://raw.githubusercontent.com/lsCoding666/ProjectBunny-ModManager/main/profiles/index.json";

    public const string DefaultExtensionsCnbManifestUrl =
        "https://cnb.cool/lsCoding666/ProjectBunny-ModManager/-/releases/download/extensions-mirror/extensions-manifest.json";
    public const string ExtensionDownloadSourceCnbFirst = "CnbFirst";
    public const string ExtensionDownloadSourceOfficialDirect = "OfficialDirect";

    public const string DefaultCrashReportEndpoint = "https://projectbunny.comitchat.xyz/v1/report";

    public const string EngineModeV4 = "V4";
    public const string EngineModeAuto = "Auto";
    public const string EngineModeV3 = "V3";
    public const string DefaultConverterEngineMode = EngineModeV4;

    public const string TextureCompressionOff = "Off";
    public const string TextureCompressionBalanced = "Balanced";
    public const string TextureCompressionCompact = "Compact";
    public const string DefaultTextureCompressionMode = TextureCompressionOff;

    public static string DefaultPendingModsDirectory => ResolveDefaultPendingModsDirectory();
    public static string DefaultCharacterCatalogPath => ResolveDefaultCharacterCatalogPath();

    public string GameDirectory { get; set; } = Environment.GetEnvironmentVariable("DX12_GAME_DIR") ?? string.Empty;
    public string InstalledModsDirectory { get; set; } = string.Empty;
    public string PendingModsDirectory { get; set; } = DefaultPendingModsDirectory;
    public string RuntimeDownloadUrl { get; set; } = DefaultRuntimeDownloadUrl;
    public string ProfileIndexUrl { get; set; } = DefaultProfileIndexUrl;
    public string Theme { get; set; } = "Dark"; // Dark | Light | System
    public string Language { get; set; } = "System"; // System | zh-CN | en-US
    public string NsfwFilterMode { get; set; } = "Blur"; // Blur | Hide | Show
    public string DefaultSort { get; set; } = "Generic_Newest";
    public string GameLaunchArguments { get; set; } = string.Empty;
    public bool ForceD3d12Launch { get; set; } = true;
    public bool LaunchGameAsAdmin { get; set; } = false;
    public bool AutoRestoreVanillaOnExit { get; set; } = false;
    public bool DeletePendingAfterImport { get; set; } = false;
    public bool AutoDisableConflictingMods { get; set; } = true;
    public bool EnableCrashReportPrompt { get; set; } = true;
    public string CrashReportEndpoint { get; set; } = DefaultCrashReportEndpoint;
    public string ProxyMode { get; set; } = string.Empty; // System (default) | Custom | Direct
    public string HttpProxy { get; set; } = string.Empty;
    public int DownloadThreadCount { get; set; } = Services.ParallelHttpDownloader.DefaultThreadCount;
    public string CharacterCatalogPath { get; set; } = DefaultCharacterCatalogPath;
    public int ItemsPerPage { get; set; } = 18;
    public bool AutoCheckV3Gate { get; set; } = true;
    public string ConverterEngineMode { get; set; } = DefaultConverterEngineMode; // V4 | Auto | V3
    public string TextureCompressionMode { get; set; } = DefaultTextureCompressionMode; // Off | Balanced | Compact
    public bool EnableExtraDllInjection { get; set; } = false;
    public List<ExtraDllEntry> ExtraDllEntries { get; set; } = [];
    public string ActiveGraphicsRouteId { get; set; } = string.Empty;
    public bool EnableExtensionOverlayChinese { get; set; } = true;
    public MultiFrameGenMode MultiFrameGen { get; set; } = MultiFrameGenMode.GameDefault;
    public string ExtensionDownloadSource { get; set; } = ExtensionDownloadSourceCnbFirst; // CnbFirst | OfficialDirect
    public string ExtensionsCnbManifestUrl { get; set; } = DefaultExtensionsCnbManifestUrl;

    [JsonIgnore]
    public string ResolvedExtensionDownloadSource => NormalizeExtensionDownloadSource(ExtensionDownloadSource);

    [JsonIgnore]
    public string ResolvedExtensionsCnbManifestUrl =>
        string.IsNullOrWhiteSpace(ExtensionsCnbManifestUrl) ? DefaultExtensionsCnbManifestUrl : ExtensionsCnbManifestUrl.Trim();

    public static string NormalizeExtensionDownloadSource(string? raw)
    {
        var trimmed = raw?.Trim();
        if (string.Equals(trimmed, ExtensionDownloadSourceOfficialDirect, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "GitHub", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Direct", StringComparison.OrdinalIgnoreCase))
        {
            return ExtensionDownloadSourceOfficialDirect;
        }

        return ExtensionDownloadSourceCnbFirst;
    }

    [JsonIgnore]
    public string ResolvedConverterEngineMode => NormalizeConverterEngineMode(ConverterEngineMode);

    [JsonIgnore]
    public string ResolvedTextureCompressionModeKey => NormalizeTextureCompressionMode(TextureCompressionMode);

    [JsonIgnore]
    public TextureCompressionMode ResolvedTextureCompressionMode => ParseTextureCompressionMode(TextureCompressionMode);

    public static string NormalizeTextureCompressionMode(string? raw)
    {
        var trimmed = raw?.Trim();
        if (string.Equals(trimmed, TextureCompressionBalanced, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "4k", StringComparison.OrdinalIgnoreCase))
        {
            return TextureCompressionBalanced;
        }
        if (string.Equals(trimmed, TextureCompressionCompact, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "low", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "2k", StringComparison.OrdinalIgnoreCase))
        {
            return TextureCompressionCompact;
        }
        return TextureCompressionOff;
    }

    public static TextureCompressionMode ParseTextureCompressionMode(string? raw) =>
        NormalizeTextureCompressionMode(raw) switch
        {
            TextureCompressionBalanced => Models.TextureCompressionMode.Balanced,
            TextureCompressionCompact => Models.TextureCompressionMode.Compact,
            _ => Models.TextureCompressionMode.Off
        };

    public static string NormalizeConverterEngineMode(string? raw)
    {
        var trimmed = raw?.Trim();
        if (string.Equals(trimmed, EngineModeV3, StringComparison.OrdinalIgnoreCase))
        {
            return EngineModeV3;
        }
        if (string.Equals(trimmed, EngineModeAuto, StringComparison.OrdinalIgnoreCase))
        {
            return EngineModeAuto;
        }
        return EngineModeV4;
    }

    [JsonIgnore]
    public string ResolvedProxyMode =>
        Services.NetworkProxyHelper.NormalizeProxyMode(ProxyMode, HttpProxy);

    [JsonIgnore]
    public int ResolvedDownloadThreadCount =>
        Services.ParallelHttpDownloader.NormalizeThreadCount(DownloadThreadCount);

    [JsonIgnore]
    public string ResolvedPendingModsDirectory =>
        string.IsNullOrWhiteSpace(PendingModsDirectory) ? DefaultPendingModsDirectory : PendingModsDirectory.Trim();

    public string ResolveInstalledModsDirectory(string? gameDirectory = null) =>
        Services.Dx12ModService.ResolveModsRoot(
            string.IsNullOrWhiteSpace(gameDirectory) ? GameDirectory : gameDirectory,
            InstalledModsDirectory);

    [JsonIgnore]
    public string ResolvedRuntimeDownloadUrl =>
        string.IsNullOrWhiteSpace(RuntimeDownloadUrl) ? DefaultRuntimeDownloadUrl : RuntimeDownloadUrl.Trim();

    [JsonIgnore]
    public string ResolvedProfileIndexUrl =>
        string.IsNullOrWhiteSpace(ProfileIndexUrl) ? DefaultProfileIndexUrl : ProfileIndexUrl.Trim();

    [JsonIgnore]
    public string ResolvedCrashReportEndpoint =>
        string.IsNullOrWhiteSpace(CrashReportEndpoint) ? DefaultCrashReportEndpoint : CrashReportEndpoint.Trim();

    private static string ResolveDefaultPendingModsDirectory()
    {
        var envDir = Environment.GetEnvironmentVariable("PBMM_PENDING_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            return Path.GetFullPath(envDir.Trim());
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var fallback = Path.Combine(localAppData, "DX12ModManager", "PendingMods");

        try
        {
            var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var underProgramFiles =
                (!string.IsNullOrEmpty(programFiles) && baseDir.StartsWith(programFiles, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(programFilesX86) && baseDir.StartsWith(programFilesX86, StringComparison.OrdinalIgnoreCase));

            if (!underProgramFiles && !string.IsNullOrWhiteSpace(baseDir))
            {
                return Path.Combine(baseDir, "PendingMods");
            }
        }
        catch
        {
            // Fall back to LocalAppData.
        }

        return fallback;
    }

    private static string ResolveDefaultCharacterCatalogPath()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            var userSkillCatalog = Path.Combine(
                home, ".agents", "skills", "port-dx12-mods", "scripts", "mod_manager", "角色目录.json");
            if (File.Exists(userSkillCatalog))
            {
                return userSkillCatalog;
            }
        }

        var bundledCatalog = Path.Combine(
            AppContext.BaseDirectory, "bundled-skills", "port-dx12-mods", "scripts", "mod_manager", "角色目录.json");
        if (File.Exists(bundledCatalog))
        {
            return bundledCatalog;
        }

        return !string.IsNullOrWhiteSpace(home)
            ? Path.Combine(home, ".agents", "skills", "port-dx12-mods", "scripts", "mod_manager", "角色目录.json")
            : bundledCatalog;
    }
}
