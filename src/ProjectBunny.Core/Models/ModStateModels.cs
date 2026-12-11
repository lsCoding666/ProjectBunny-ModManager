namespace ProjectBunny.Core.Models;

public sealed record ModVariableSpec(
    string Name,
    string DisplayName,
    double DefaultValue,
    IReadOnlyList<double> AllowedValues,
    string? FormattedKey,
    string KeyType,
    bool IsPersistent,
    bool IsUiInternal);

public sealed record ModWardrobeVariableEntry(
    string Name,
    string DisplayName,
    double CurrentValue,
    double DefaultValue,
    IReadOnlyList<double> AllowedValues,
    string? FormattedKey,
    string KeyType,
    bool IsPersistent,
    bool IsUiInternal);

public sealed class ModWardrobePreset
{
    public string Name { get; set; } = string.Empty;
    public Dictionary<string, double> Variables { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class ModStateFile
{
    public int SchemaVersion { get; set; } = 1;
    public string ModId { get; set; } = string.Empty;
    public string? ActivePreset { get; set; }
    public bool SuppressInGameMenu { get; set; }
    public Dictionary<string, double> Variables { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ModWardrobePreset> Presets { get; set; } = [];
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed record ModWardrobeSnapshot(
    string ModId,
    string ModName,
    string Character,
    string? SkinId,
    string? SkinName,
    string StateFilePath,
    string? ActivePreset,
    bool SuppressInGameMenu,
    IReadOnlyList<ModWardrobeVariableEntry> Variables,
    IReadOnlyList<ModWardrobePreset> Presets);
