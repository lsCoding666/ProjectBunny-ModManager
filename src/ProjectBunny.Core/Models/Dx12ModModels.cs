namespace ProjectBunny.Core.Models;

public sealed record ModHotkeyInfo(
    string SectionName,
    string FormattedKey,
    string Label,
    string VariableName,
    int StateCount,
    string StateSummary);

public sealed record Dx12ModItem(
    string Id,
    string Name,
    string IncludePath,
    bool Enabled,
    string Character,
    string EntryHash,
    bool IsManual,
    bool IsLegacy,
    bool IsV3PreSkin,
    string? InstalledDirectory,
    string? PreviewImagePath,
    string? SourceUrl = null,
    string? Notes = null,
    IReadOnlyList<ModHotkeyInfo>? Hotkeys = null,
    string? SkinId = null,
    string? SkinName = null,
    string? CharacterId = null,
    string Category = "Character"
)
{
    public bool IsUtility => string.Equals(Category, "Utility", StringComparison.OrdinalIgnoreCase);
}

public sealed record ModOperationResult(
    bool Success,
    string Message,
    IReadOnlyList<string>? DisabledConflicts = null,
    IReadOnlyList<string>? Warnings = null,
    string? InstalledModId = null
);

public enum RuntimeDllKind
{
    Missing,
    ThirdPartyOrUnknown,
    ProjectBunnyLegacy,
    ProjectBunnyV3
}

public sealed record GameHealthReport(
    string GameDirectory,
    bool IsValid,
    bool HasGameExe,
    bool HasD3d12Dll,
    bool HasD3dxIni,
    bool HasNativePaletteGate,
    bool HasReserveDirectDrawSlots,
    bool HasForwardSlashIncludes,
    IReadOnlyList<int> RunningGamePids,
    bool IsHotReloadReady,
    bool NeedsElevation,
    IReadOnlyList<string> Issues,
    bool IsCaptureModeConfigured = false,
    bool HasHuntingEnabled = false,
    bool? LiveFrameCaptureReady = null,
    bool RequiresRestartForGateChange = false,
    RuntimeDllKind InstalledDllKind = RuntimeDllKind.Missing,
    bool NeedsRuntimeInstall = false,
    int SuspendedCaptureModCount = 0,
    int ActiveModCount = 0,
    bool? LiveSkinProbeSupported = null,
    bool HasStashedRuntime = false,
    bool IsModKeysLockedConfigured = false,
    bool? LiveModKeysLocked = null,
    bool IsForegroundWindowGuardConfigured = false,
    bool? LiveCheckForegroundWindow = null,
    bool IsVerboseDx12LoggingConfigured = false
);

public sealed record GameLaunchResult(
    bool Success,
    bool AlreadyRunning,
    int? ProcessId,
    string Message
);

public sealed record PipeStatusInfo(
    bool IsConnected,
    string? ExePath,
    bool ReloadBusy,
    string? ReloadResult,
    string? Error,
    bool? LiveNativePaletteViewsEffective = null,
    bool? LiveFrameCaptureReady = null,
    bool? LiveSkinProbeSupported = null,
    bool? LiveModKeysLocked = null,
    bool? LiveCheckForegroundWindow = null
);

public sealed record PipeModKeysLockResult(
    bool Applied,
    bool UnsupportedByRuntime,
    bool EffectiveLocked,
    string? Error
);

public sealed record SkinProbeResult(
    bool Success,
    string State,
    long ProbeId,
    int? Pid,
    int FramesCaptured,
    int PreskinCount,
    int DrawCount,
    int LinkedDrawCount,
    int ShaderLayoutCount,
    bool NativePaletteViews,
    string? SavedJsonPath,
    string? RawJson,
    string Message
);

public sealed record FrameCaptureResult(
    bool Success,
    string State,
    string? CaptureId,
    string? Path,
    bool MetadataOnly,
    int? Pid,
    string Message
);

public sealed record RuntimeStatusInfo(
    string GameDirectory,
    bool HasGameExe,
    bool IsInstalled,
    bool HasD3dxIni,
    string? InstalledDllPath,
    long InstalledDllSize,
    string? InstalledDllSha256,
    DateTimeOffset? InstalledLastWriteTime,
    bool HasBundledRuntime,
    string? BundledRuntimePath,
    string? BundledRuntimeSha256,
    string? BundledRuntimeVersion,
    bool MatchesBundled,
    string DownloadUrl,
    RuntimeDllKind InstalledDllKind = RuntimeDllKind.Missing,
    bool NeedsInstallOrReplace = false,
    bool HasStashedRuntime = false
);
