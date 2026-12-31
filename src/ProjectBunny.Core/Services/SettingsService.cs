using System.Text.Json;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;

namespace ProjectBunny.Core.Services;

public sealed record ProfilePaths(
    string? ProfileName,
    string SettingsPath,
    string DefaultPendingModsDirectory,
    string? IsolatedSkillsRoot)
{
    public bool IsIsolated => !string.IsNullOrWhiteSpace(ProfileName);
}

public sealed class SettingsService
{
    public const string StoreFolderName = "DX12ModManager";

    private static readonly Regex ProfileNameRegex = new(@"^[a-zA-Z0-9][a-zA-Z0-9_-]{0,31}$", RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _settingsPath;
    private readonly string _defaultPendingDir;

    public SettingsService(string? customSettingsPath = null, string? profileName = null, bool isolatedSkills = false)
    {
        var paths = ResolveProfilePaths(profileName, isolatedSkills);
        Profile = paths;

        if (!string.IsNullOrWhiteSpace(customSettingsPath))
        {
            _settingsPath = customSettingsPath;
        }
        else
        {
            _settingsPath = paths.SettingsPath;
        }

        _defaultPendingDir = paths.DefaultPendingModsDirectory;
    }

    public ProfilePaths Profile { get; }
    public string SettingsPath => _settingsPath;

    public static ProfilePaths ResolveProfilePaths(string? profileName, bool isolatedSkills = false)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var baseStore = Path.Combine(localAppData, StoreFolderName);

        var cleaned = profileName?.Trim();
        if (string.IsNullOrWhiteSpace(cleaned) || cleaned.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            return new ProfilePaths(
                null,
                Path.Combine(baseStore, "settings.json"),
                AppSettings.DefaultPendingModsDirectory,
                null);
        }

        if (!ProfileNameRegex.IsMatch(cleaned))
        {
            throw new ArgumentException($"无效的 profile 名称：{cleaned}（仅支持字母、数字、下划线和连字符，最长 32 位）。");
        }

        var profileDir = Path.Combine(baseStore, "profiles", cleaned);
        var pendingDir = $"{AppSettings.DefaultPendingModsDirectory}-{cleaned}";
        var skillsRoot = isolatedSkills ? Path.Combine(profileDir, ".agents", "skills") : null;

        return new ProfilePaths(
            cleaned,
            Path.Combine(profileDir, "settings.json"),
            pendingDir,
            skillsRoot);
    }

    public static void ResetIsolatedProfile(ProfilePaths profile)
    {
        if (!profile.IsIsolated)
        {
            throw new InvalidOperationException("不允许对默认配置档执行 --reset-profile，请先指定 --profile <名称>（例如 --profile demo）。");
        }

        var profileDir = Path.GetDirectoryName(profile.SettingsPath);
        if (!string.IsNullOrEmpty(profileDir) && Directory.Exists(profileDir))
        {
            Directory.Delete(profileDir, recursive: true);
        }

        if (Directory.Exists(profile.DefaultPendingModsDirectory))
        {
            Directory.Delete(profile.DefaultPendingModsDirectory, recursive: true);
        }
    }

    public AppSettings Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var json = File.ReadAllText(_settingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded is not null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.PendingModsDirectory))
                    {
                        loaded.PendingModsDirectory = _defaultPendingDir;
                    }
                    if (string.IsNullOrWhiteSpace(loaded.RuntimeDownloadUrl)
                        || IsLegacyDefaultRuntimeDownloadUrl(loaded.RuntimeDownloadUrl))
                    {
                        loaded.RuntimeDownloadUrl = AppSettings.DefaultRuntimeDownloadUrl;
                    }
                    if (string.IsNullOrWhiteSpace(loaded.ProfileIndexUrl)
                        || IsLegacyDefaultProfileIndexUrl(loaded.ProfileIndexUrl))
                    {
                        loaded.ProfileIndexUrl = AppSettings.DefaultProfileIndexUrl;
                    }
                    if (string.IsNullOrWhiteSpace(loaded.CharacterCatalogPath) || !File.Exists(loaded.CharacterCatalogPath))
                    {
                        loaded.CharacterCatalogPath = AppSettings.DefaultCharacterCatalogPath;
                    }
                    if (string.IsNullOrWhiteSpace(loaded.NsfwFilterMode))
                    {
                        loaded.NsfwFilterMode = "Blur";
                    }
                    loaded.Language = LocalizationHelper.NormalizeSetting(loaded.Language);
                    loaded.ProxyMode = NetworkProxyHelper.NormalizeProxyMode(loaded.ProxyMode, loaded.HttpProxy);
                    if (string.IsNullOrWhiteSpace(loaded.DefaultSort))
                    {
                        loaded.DefaultSort = "Generic_Newest";
                    }
                    if (loaded.ItemsPerPage is < 5 or > 50)
                    {
                        loaded.ItemsPerPage = 18;
                    }
                    // Auto-clean common double-hyphen typo "--use-d3d12" since ForceD3d12Launch handles "-use-d3d12".
                    if (!string.IsNullOrWhiteSpace(loaded.GameLaunchArguments)
                        && loaded.GameLaunchArguments.Contains("--use-d3d12", StringComparison.OrdinalIgnoreCase))
                    {
                        loaded.GameLaunchArguments = Regex
                            .Replace(loaded.GameLaunchArguments, @"(?i)(?:^|\s)--use-d3d12(?=\s|$)", " ")
                            .Trim();
                    }
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults on corrupted file.
        }

        var defaults = new AppSettings
        {
            PendingModsDirectory = _defaultPendingDir
        };
        if (Profile.IsIsolated)
        {
            // Isolated profile always starts uninitialized even if DX12_GAME_DIR env var is set.
            defaults.GameDirectory = string.Empty;
        }
        return defaults;
    }

    private static bool IsLegacyDefaultProfileIndexUrl(string url) =>
        string.Equals(url.Trim(), AppSettings.FallbackProfileIndexUrl, StringComparison.OrdinalIgnoreCase);

    private static bool IsLegacyDefaultRuntimeDownloadUrl(string url)
    {
        var trimmed = url.Trim();
        return string.Equals(trimmed, AppSettings.FallbackRuntimeDownloadUrl, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "https://api.github.com/repos/lsCoding666/ProjectBunny/releases/latest", StringComparison.OrdinalIgnoreCase);
    }

    public event Action<string>? Saved;

    public void Save(AppSettings settings)
    {
        var dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(settings, JsonOptions);
        var tempPath = Path.Combine(dir ?? ".", $"settings-{Guid.NewGuid():N}.tmp");
        File.WriteAllText(tempPath, json, System.Text.Encoding.UTF8);
        try
        {
            File.Move(tempPath, _settingsPath, overwrite: true);
            Saved?.Invoke(json);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }
}
