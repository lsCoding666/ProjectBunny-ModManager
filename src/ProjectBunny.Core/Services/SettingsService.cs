using System.Text.Json;
using ProjectBunny.Core.Models;

namespace ProjectBunny.Core.Services;

public sealed class SettingsService
{
    public const string StoreFolderName = "DX12ModManager";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _settingsPath;

    public SettingsService(string? customSettingsPath = null)
    {
        if (!string.IsNullOrWhiteSpace(customSettingsPath))
        {
            _settingsPath = customSettingsPath;
        }
        else
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _settingsPath = Path.Combine(localAppData, StoreFolderName, "settings.json");
        }
    }

    public string SettingsPath => _settingsPath;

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
                        loaded.PendingModsDirectory = AppSettings.DefaultPendingModsDirectory;
                    }
                    if (string.IsNullOrWhiteSpace(loaded.RuntimeDownloadUrl))
                    {
                        loaded.RuntimeDownloadUrl = AppSettings.DefaultRuntimeDownloadUrl;
                    }
                    if (string.IsNullOrWhiteSpace(loaded.CharacterCatalogPath) || !File.Exists(loaded.CharacterCatalogPath))
                    {
                        loaded.CharacterCatalogPath = AppSettings.DefaultCharacterCatalogPath;
                    }
                    if (string.IsNullOrWhiteSpace(loaded.NsfwFilterMode))
                    {
                        loaded.NsfwFilterMode = "Blur";
                    }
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
                        loaded.GameLaunchArguments = System.Text.RegularExpressions.Regex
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

        return new AppSettings();
    }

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
