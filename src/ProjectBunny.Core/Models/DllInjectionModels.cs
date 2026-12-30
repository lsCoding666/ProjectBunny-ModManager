using System.Text.Json.Serialization;

namespace ProjectBunny.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DllInjectionMode
{
    RuntimeChain = 0,
    ExternalRemoteThread = 1,
    ExternalCbtHook = 2
}

public sealed class ExtraDllEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string DisplayName { get; set; } = string.Empty;
    public string DllPath { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public int Order { get; set; }
    public DllInjectionMode Mode { get; set; } = DllInjectionMode.RuntimeChain;
    public int DelayMs { get; set; }
    public string? HookExportName { get; set; }
    public string? MutexGroup { get; set; }
    public string? ManagedByExtensionId { get; set; }
    public string? Notes { get; set; }

    public ExtraDllEntry Clone() => new()
    {
        Id = Id,
        DisplayName = DisplayName,
        DllPath = DllPath,
        Enabled = Enabled,
        Order = Order,
        Mode = Mode,
        DelayMs = DelayMs,
        HookExportName = HookExportName,
        MutexGroup = MutexGroup,
        ManagedByExtensionId = ManagedByExtensionId,
        Notes = Notes
    };
}

public sealed record PeValidationResult(
    bool IsValid,
    ushort Machine,
    bool Is64Bit,
    bool IsDll,
    bool IsBlockedD3d12,
    string Message);

public sealed record DllInjectionPlanResult(
    bool MasterEnabled,
    IReadOnlyList<ExtraDllEntry> RuntimeChainEntries,
    IReadOnlyList<ExtraDllEntry> ExternalEntries,
    IReadOnlyList<string> Warnings);

public sealed record ProcessInjectionResult(
    bool Success,
    bool AccessDeniedNeedsElevation,
    int InjectedCount,
    int FailedCount,
    IReadOnlyList<string> Details,
    string Message);
