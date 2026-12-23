using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;
using ProjectBunny.Core.Models;

namespace ProjectBunny.Core.Services;

public sealed record CrashModSummary(
    string Id,
    string Name,
    string Character,
    string EntryHash,
    bool IsV3PreSkin);

public sealed record GpuAdapterInfo(
    string Name,
    string? DriverVersion,
    string? DriverDate,
    string? ProviderName,
    string? MatchingDeviceId);

public sealed record RuntimeFileStatus(
    string Name,
    bool Exists,
    long? SizeBytes,
    string? FileVersion);

public sealed record CrashDumpSummary(
    string Name,
    long SizeBytes,
    string LastWriteUtc);

public sealed record WindowsTdrEvent(
    string TimeCreatedUtc,
    string ProviderName,
    int EventId,
    string? Message);

public sealed record CrashReportPayload(
    int SchemaVersion,
    string TimestampUtc,
    string AppVersion,
    string CrashSignature,
    string DetectionSource,
    string? FaultModule,
    string? ExceptionCode,
    string? FaultOffset,
    string OsVersion,
    string? GpuName,
    string? D3d12DllSha256,
    int ActiveModCount,
    IReadOnlyList<CrashModSummary> ActiveMods,
    string? UnityCrashSummary,
    IReadOnlyList<string> D3d12ErrorHighlights,
    IReadOnlyList<string> D3d12LogTail,
    string? FaultModuleVersion = null,
    string? FaultModuleTimestamp = null,
    string? GameAppVersion = null,
    string? OsDisplayVersion = null,
    IReadOnlyList<GpuAdapterInfo>? Gpus = null,
    string? D3d12LogStatus = null,
    long? D3d12LogSizeBytes = null,
    double? D3d12LogAgeSeconds = null,
    bool? D3dxIniLogEnabled = null,
    IReadOnlyList<RuntimeFileStatus>? RuntimeFiles = null,
    IReadOnlyList<CrashDumpSummary>? CrashDumps = null,
    IReadOnlyList<WindowsTdrEvent>? DisplayTdrEvents = null,
    string? PlayerLogStatus = null,
    IReadOnlyList<string>? PlayerLogTail = null,
    bool? IsApplicationHang = null,
    string? HangType = null);

public sealed record CrashDetectionResult(
    CrashReportPayload Payload,
    int EstimatedJsonBytes);

public sealed record CrashUploadResult(
    bool Success,
    string? ReportId,
    string? StorageKey,
    bool Deduplicated,
    string Message);

internal sealed record WindowsEvent1000Hit(
    DateTimeOffset TimeCreatedUtc,
    string ApplicationName,
    string? FaultModule,
    string? ExceptionCode,
    string? FaultOffset,
    string? GameAppVersion = null,
    string? FaultModuleVersion = null,
    string? FaultModuleTimestamp = null,
    string? ProcessId = null);

internal sealed record WindowsEvent1002Hit(
    DateTimeOffset TimeCreatedUtc,
    string ApplicationName,
    string? GameAppVersion = null,
    string? ProcessId = null,
    string? HangType = null);

public sealed class CrashReportService
{
    public const int TailReadLimitBytes = 65536;
    public const int PlayerLogReadLimitBytes = 262144; // 256 KB to capture up to 1000 trailing lines
    public const int PlayerLogTailMaxLines = 1000;
    public const int TargetMaxJsonBytes = 262144; // 256 KB budget (worker ceiling is 512 KB decompressed)
    private const string ClientHeaderValue = "ProjectBunnyModManager";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private static readonly Regex UserPathRegex = new(
        @"[A-Za-z]:\\Users\\[^\\/\r\n""'<>|]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex TimestampPrefixRegex = new(
        @"^(?:(?:\[?\d{2,4}[-/:.]\d{2}[-/:.]\d{2,4}(?:[ T]\d{2}:\d{2}:\d{2})?(?:\.\d+)?\]?\s*)+|time=\d+,\s*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SignatureInvalidCharsRegex = new(
        @"[^a-zA-Z0-9._:-]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex D3d12HighlightRegex = new(
        @"(error|fatal|crash|exception|device\s*removed|dred|0x887a|access\s*violation|failed|invalid|warn)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex D3d12PinnedCrashLineRegex = new(
        @"\bfunc=(?:DX12Crash(?:Record|Context|Code|Stack|Breadcrumb|Dump)\b|DX12Crash\b.*\bevent=(?:detected|report_done)\b|DX12CrashThread\b.*\bfaulting=true\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex D3d12CrashDetectedLineRegex = new(
        @"\bfunc=DX12Crash\b.*\bevent=detected\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex D3d12NonFaultingThreadRegex = new(
        @"\bfunc=DX12CrashThread\b.*\bfaulting=false\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex D3d12BenignWaitLineRegex = new(
        @"\bfunc=DX12WaitableObject\b.*\blastError=(?:0x)?0+\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex D3d12BenignLastErrorTokenRegex = new(
        @"\blastError=(?:0x)?0+\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex D3d12CrashRecordCodeRegex = new(
        @"\bcode=(0x[0-9a-fA-F]+)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex D3d12CrashRecordWhereRegex = new(
        @"\bwhere=([^,\s+]+)\+(0x[0-9a-fA-F]+)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex D3d12FatalRegex = new(
        @"(fatal|unhandled\s+exception|access\s+violation|device\s*removed|0x887a0005|0x887a0006|0xc0000005|dred\s+page\s+fault|crash\s+detected|\bfunc=DX12Crash,event=detected\b|\bfunc=DX12CrashRecord\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex UnityPlayerFatalRegex = new(
        @"(Crash!!!|Got a SIGSEGV|d3d12:\s*Device removed|Fatal error|0x887A0005|0x887A0006|EXCEPTION_ACCESS_VIOLATION)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string[] UnityProductFolderNames = ["绝区零", "ZenlessZoneZero"];

    internal static string? ResolveUnityCrashRootDir(string? tempRoot)
    {
        if (string.IsNullOrWhiteSpace(tempRoot))
        {
            return null;
        }

        string? bestDir = null;
        var bestWrite = DateTime.MinValue;
        string? existingFallback = null;

        foreach (var product in UnityProductFolderNames)
        {
            var crashDir = Path.Combine(tempRoot, "miHoYo", product, "Crashes");
            if (!Directory.Exists(crashDir))
            {
                continue;
            }

            existingFallback ??= crashDir;
            try
            {
                var latest = Directory.EnumerateDirectories(crashDir, "Crash_*")
                    .Select(d => Path.Combine(d, "error.log"))
                    .Where(File.Exists)
                    .Select(f => File.GetLastWriteTimeUtc(f))
                    .DefaultIfEmpty(DateTime.MinValue)
                    .Max();
                if (latest > bestWrite)
                {
                    bestWrite = latest;
                    bestDir = crashDir;
                }
            }
            catch
            {
                // Ignore inaccessible temp crash folders.
            }
        }

        return bestDir ?? existingFallback ?? Path.Combine(tempRoot, "miHoYo", UnityProductFolderNames[0], "Crashes");
    }

    internal static string? ResolvePlayerLogPath(string? userProfile)
    {
        if (string.IsNullOrWhiteSpace(userProfile))
        {
            return null;
        }

        string? bestPath = null;
        var bestWrite = DateTime.MinValue;
        string? existingFallback = null;

        foreach (var product in UnityProductFolderNames)
        {
            var dir = Path.Combine(userProfile, "AppData", "LocalLow", "miHoYo", product);
            var primary = Path.Combine(dir, "Player.log");
            var prev = Path.Combine(dir, "Player-prev.log");

            if (File.Exists(primary))
            {
                existingFallback ??= primary;
                try
                {
                    var fi = new FileInfo(primary);
                    if (fi.Length > 0 && fi.LastWriteTimeUtc > bestWrite)
                    {
                        bestWrite = fi.LastWriteTimeUtc;
                        bestPath = primary;
                    }
                }
                catch
                {
                    // Ignore metadata read failure.
                }
            }

            if (File.Exists(prev))
            {
                existingFallback ??= primary; // Keep primary path so fallback checks sibling Player-prev.log
                try
                {
                    var fi = new FileInfo(prev);
                    if (fi.Length > 0 && fi.LastWriteTimeUtc > bestWrite && bestPath is null)
                    {
                        bestWrite = fi.LastWriteTimeUtc;
                        bestPath = primary;
                    }
                }
                catch
                {
                    // Ignore metadata read failure.
                }
            }
        }

        return bestPath ?? existingFallback ?? Path.Combine(userProfile, "AppData", "LocalLow", "miHoYo", UnityProductFolderNames[0], "Player.log");
    }

    public CrashDetectionResult? DetectCrashAfterExit(
        string gameDirectory,
        DateTimeOffset sessionStartedUtc,
        IReadOnlyList<Dx12ModItem> installedMods,
        string appVersion)
    {
        var eventXml = QueryWindowsEvent1000Xml();
        var hangXml = QueryWindowsEvent1002Xml();
        var tdrXml = QueryDisplayTdrXml();
        var tempRoot = Path.GetTempPath();
        var unityCrashRoot = ResolveUnityCrashRootDir(tempRoot);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var playerLogPath = ResolvePlayerLogPath(userProfile);
        var d3d12LogPath = string.IsNullOrWhiteSpace(gameDirectory)
            ? null
            : Path.Combine(gameDirectory, "d3d12_log.txt");
        var d3d12DllPath = string.IsNullOrWhiteSpace(gameDirectory)
            ? null
            : Path.Combine(gameDirectory, ProjectBunnyRuntimeService.DllFileName);
        var gpus = DetectGpuAdapters();

        return DetectCrashAfterExitCore(
            gameDirectory: gameDirectory,
            sessionStartedUtc: sessionStartedUtc,
            installedMods: installedMods,
            appVersion: appVersion,
            event1000Xml: eventXml,
            unityCrashRootDir: unityCrashRoot,
            playerLogPath: playerLogPath,
            d3d12LogPath: d3d12LogPath,
            d3d12DllPath: d3d12DllPath,
            userProfileDir: userProfile,
            gpuName: gpus.FirstOrDefault()?.Name,
            isManual: false,
            gpus: gpus,
            displayTdrXml: tdrXml,
            osDisplayVersion: DetectOsDisplayVersion(),
            event1002Xml: hangXml,
            tempRootDir: tempRoot);
    }

    public CrashDetectionResult BuildManualDiagnosticReport(
        string gameDirectory,
        IReadOnlyList<Dx12ModItem> installedMods,
        string appVersion,
        TimeSpan? lookbackWindow = null)
    {
        var window = lookbackWindow ?? TimeSpan.FromHours(24);
        var sinceUtc = DateTimeOffset.UtcNow - window;
        var eventXml = QueryWindowsEvent1000Xml();
        var hangXml = QueryWindowsEvent1002Xml();
        var tdrXml = QueryDisplayTdrXml();
        var tempRoot = Path.GetTempPath();
        var unityCrashRoot = ResolveUnityCrashRootDir(tempRoot);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var playerLogPath = ResolvePlayerLogPath(userProfile);
        var d3d12LogPath = string.IsNullOrWhiteSpace(gameDirectory)
            ? null
            : Path.Combine(gameDirectory, "d3d12_log.txt");
        var d3d12DllPath = string.IsNullOrWhiteSpace(gameDirectory)
            ? null
            : Path.Combine(gameDirectory, ProjectBunnyRuntimeService.DllFileName);
        var gpus = DetectGpuAdapters();

        return DetectCrashAfterExitCore(
            gameDirectory: gameDirectory,
            sessionStartedUtc: sinceUtc,
            installedMods: installedMods,
            appVersion: appVersion,
            event1000Xml: eventXml,
            unityCrashRootDir: unityCrashRoot,
            playerLogPath: playerLogPath,
            d3d12LogPath: d3d12LogPath,
            d3d12DllPath: d3d12DllPath,
            userProfileDir: userProfile,
            gpuName: gpus.FirstOrDefault()?.Name,
            isManual: true,
            gpus: gpus,
            displayTdrXml: tdrXml,
            osDisplayVersion: DetectOsDisplayVersion(),
            event1002Xml: hangXml,
            tempRootDir: tempRoot)!;
    }

    internal static CrashDetectionResult? DetectCrashAfterExitCore(
        string gameDirectory,
        DateTimeOffset sessionStartedUtc,
        IReadOnlyList<Dx12ModItem> installedMods,
        string appVersion,
        string? event1000Xml,
        string? unityCrashRootDir,
        string? playerLogPath,
        string? d3d12LogPath,
        string? d3d12DllPath,
        string? userProfileDir,
        string? gpuName,
        bool isManual = false,
        IReadOnlyList<GpuAdapterInfo>? gpus = null,
        string? displayTdrXml = null,
        string? osDisplayVersion = null,
        string? event1002Xml = null,
        string? tempRootDir = null)
    {
        // Allow a small 2-second clock cushion around session start.
        var nowUtc = DateTimeOffset.UtcNow;
        var thresholdUtc = sessionStartedUtc.AddSeconds(-2);

        var eventHit = ParseWindowsEvent1000Xml(event1000Xml, thresholdUtc);
        var hangHit = ParseWindowsEvent1002Xml(event1002Xml, thresholdUtc);
        var tdrEvents = ParseDisplayTdrXml(displayTdrXml, thresholdUtc);
        var (unitySummary, unityModuleHint) = TryExtractUnityCrashExcerpt(
            unityCrashRootDir,
            playerLogPath,
            thresholdUtc,
            gameDirectory,
            userProfileDir);

        IReadOnlyList<string> d3d12Highlights = [];
        IReadOnlyList<string> d3d12Tail = [];
        var hasD3d12Fatal = false;
        (string? FaultModule, string? ExceptionCode, string? FaultOffset) d3d12CrashRecord = default;
        string d3d12LogStatus;
        long? d3d12LogSizeBytes = null;
        double? d3d12LogAgeSeconds = null;
        var combinedD3d12Lines = new List<string>();

        if (string.IsNullOrWhiteSpace(d3d12LogPath))
        {
            d3d12LogStatus = "no_path";
        }
        else if (!File.Exists(d3d12LogPath))
        {
            d3d12LogStatus = "missing";
        }
        else
        {
            try
            {
                var fi = new FileInfo(d3d12LogPath);
                d3d12LogSizeBytes = fi.Length;
                var lastWriteUtc = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero);
                d3d12LogAgeSeconds = Math.Round(Math.Max(0, (nowUtc - lastWriteUtc).TotalSeconds), 1);

                if (fi.Length == 0)
                {
                    d3d12LogStatus = "empty";
                }
                else if (!isManual && lastWriteUtc < thresholdUtc)
                {
                    d3d12LogStatus = "stale";
                }
                else
                {
                    var tailText = ReadFileTailUtf8(d3d12LogPath, TailReadLimitBytes);
                    if (string.IsNullOrWhiteSpace(tailText.TrimStart('\uFEFF')))
                    {
                        d3d12LogStatus = "empty";
                    }
                    else
                    {
                        var sanitizedLines = SplitLines(tailText)
                            .Select(l => SanitizeText(l, gameDirectory, userProfileDir))
                            .Where(l => !string.IsNullOrWhiteSpace(l))
                            .ToList();

                        if (sanitizedLines.Count == 0)
                        {
                            d3d12LogStatus = "empty";
                        }
                        else
                        {
                            d3d12LogStatus = "ok";
                            combinedD3d12Lines.AddRange(sanitizedLines);
                        }
                    }
                }
            }
            catch
            {
                d3d12LogStatus = "read_error";
            }
        }

        // Also check separate DX12 crash report files written by DX12CrashReport when d3d12_log.txt
        // does not exist or could not be quiesced (<gameDir>\CrashDumps\dx12_crash_*.txt or %TEMP%\3Dmigoto-DX12-CrashDumps\dx12_crash_*.txt).
        var latestCrashTxt = TryFindLatestDx12CrashReportFile(gameDirectory, tempRootDir, thresholdUtc, isManual);
        if (latestCrashTxt is not null)
        {
            try
            {
                var crashText = ReadFileTailUtf8(latestCrashTxt.FullName, TailReadLimitBytes);
                var crashLines = SplitLines(crashText)
                    .Select(l => SanitizeText(l, gameDirectory, userProfileDir))
                    .Where(l => !string.IsNullOrWhiteSpace(l))
                    .ToList();
                if (crashLines.Count > 0)
                {
                    if (d3d12LogStatus == "ok")
                    {
                        combinedD3d12Lines.AddRange(crashLines);
                        d3d12LogStatus = "ok+crash_file";
                    }
                    else
                    {
                        combinedD3d12Lines.Clear();
                        combinedD3d12Lines.AddRange(crashLines);
                        d3d12LogStatus = "ok_crash_file";
                        d3d12LogSizeBytes = latestCrashTxt.Length;
                        var crashWriteUtc = new DateTimeOffset(latestCrashTxt.LastWriteTimeUtc, TimeSpan.Zero);
                        d3d12LogAgeSeconds = Math.Round(Math.Max(0, (nowUtc - crashWriteUtc).TotalSeconds), 1);
                    }
                }
            }
            catch
            {
                // Ignore unreadable crash report text file.
            }
        }

        if (combinedD3d12Lines.Count > 0)
        {
            hasD3d12Fatal = combinedD3d12Lines.Any(HasFatalD3d12Marker);
            d3d12Highlights = ExtractD3d12Highlights(combinedD3d12Lines, maxHighlights: 40);
            var tailSource = combinedD3d12Lines.Where(l => !D3d12NonFaultingThreadRegex.IsMatch(l));
            d3d12Tail = FoldDuplicateLines(tailSource, maxOutputLines: 50);
            d3d12CrashRecord = TryExtractFromD3d12CrashRecord(combinedD3d12Lines);
        }

        // Automatic mode only reports if at least one hard crash or application hang signal was observed during this session.
        if (!isManual && eventHit is null && hangHit is null && string.IsNullOrWhiteSpace(unitySummary) && !hasD3d12Fatal)
        {
            return null;
        }

        // Fallback: always capture up to the last 1000 sanitized lines of Player.log on any reported crash
        // or manual diagnostic report, even when Unity didn't print a "Crash!!!" marker (e.g. driver AV).
        var (playerLogStatus, playerLogTail) = TryExtractPlayerLogTail(
            playerLogPath,
            thresholdUtc,
            isManual,
            gameDirectory,
            userProfileDir,
            PlayerLogTailMaxLines);

        var sources = new List<string>(5);
        if (isManual) sources.Add("Manual");
        if (eventHit is not null) sources.Add("EventLog");
        if (hangHit is not null) sources.Add("EventLogHang");
        if (!string.IsNullOrWhiteSpace(unitySummary)) sources.Add("UnityCrash");
        if (hasD3d12Fatal) sources.Add("D3d12Log");

        var isHangOnly = hangHit is not null && eventHit is null && !hasD3d12Fatal && string.IsNullOrWhiteSpace(unitySummary);
        var faultModule = !string.IsNullOrWhiteSpace(eventHit?.FaultModule)
            ? Path.GetFileName(eventHit.FaultModule)
            : unityModuleHint;
        var exceptionCode = eventHit?.ExceptionCode;
        var faultOffset = eventHit?.FaultOffset;

        var usedCrashRecordModule = false;
        if (IsMissingModule(faultModule) && !string.IsNullOrWhiteSpace(d3d12CrashRecord.FaultModule))
        {
            faultModule = d3d12CrashRecord.FaultModule;
            usedCrashRecordModule = true;
        }
        if (IsMissingHexToken(exceptionCode) && !string.IsNullOrWhiteSpace(d3d12CrashRecord.ExceptionCode))
        {
            exceptionCode = d3d12CrashRecord.ExceptionCode;
        }
        if (IsMissingHexToken(faultOffset)
            && !string.IsNullOrWhiteSpace(d3d12CrashRecord.FaultOffset)
            && (usedCrashRecordModule
                || string.Equals(faultModule, d3d12CrashRecord.FaultModule, StringComparison.OrdinalIgnoreCase)))
        {
            faultOffset = d3d12CrashRecord.FaultOffset;
        }

        var fallbackTag = isManual
            ? (hasD3d12Fatal ? "manual-d3d12-fatal" : (isHangOnly ? "manual-app-hang" : "manual-report"))
            : (hasD3d12Fatal ? "d3d12-fatal" : (isHangOnly ? "app-hang" : "unity-crash"));
        var signature = BuildCrashSignature(faultModule, exceptionCode, faultOffset, fallbackTag);

        var activeMods = installedMods
            .Where(m => m.Enabled)
            .Take(64)
            .Select(m => new CrashModSummary(
                Id: SanitizeText(m.Id, gameDirectory, userProfileDir),
                Name: SanitizeText(m.Name, gameDirectory, userProfileDir),
                Character: SanitizeText(m.Character, gameDirectory, userProfileDir),
                EntryHash: m.EntryHash ?? string.Empty,
                IsV3PreSkin: m.IsV3PreSkin))
            .ToList();

        var dllSha = ComputeShortFileSha256(d3d12DllPath);
        var d3dxIniLogEnabled = ReadD3dxIniLogEnabled(gameDirectory);
        var runtimeFiles = CollectRuntimeFileStatuses(gameDirectory);
        var crashDumps = CollectRecentCrashDumps(gameDirectory, tempRootDir, thresholdUtc, isManual);
        var sanitizedGpus = gpus?.Count > 0
            ? gpus.Select(g => g with { Name = SanitizeText(g.Name, gameDirectory, userProfileDir) }).ToList()
            : null;
        var resolvedGpuName = !string.IsNullOrWhiteSpace(gpuName)
            ? SanitizeText(gpuName, gameDirectory, userProfileDir)
            : sanitizedGpus?.FirstOrDefault()?.Name;

        var payload = new CrashReportPayload(
            SchemaVersion: 2,
            TimestampUtc: nowUtc.ToString("O"),
            AppVersion: string.IsNullOrWhiteSpace(appVersion) ? "unknown" : appVersion.Trim(),
            CrashSignature: signature,
            DetectionSource: string.Join("+", sources),
            FaultModule: string.IsNullOrWhiteSpace(faultModule) ? null : faultModule,
            ExceptionCode: string.IsNullOrWhiteSpace(exceptionCode) ? null : exceptionCode,
            FaultOffset: string.IsNullOrWhiteSpace(faultOffset) ? null : faultOffset,
            OsVersion: Environment.OSVersion.VersionString,
            GpuName: string.IsNullOrWhiteSpace(resolvedGpuName) ? null : resolvedGpuName,
            D3d12DllSha256: dllSha,
            ActiveModCount: installedMods.Count(m => m.Enabled),
            ActiveMods: activeMods,
            UnityCrashSummary: unitySummary,
            D3d12ErrorHighlights: d3d12Highlights,
            D3d12LogTail: d3d12Tail,
            FaultModuleVersion: string.IsNullOrWhiteSpace(eventHit?.FaultModuleVersion) ? null : eventHit.FaultModuleVersion,
            FaultModuleTimestamp: string.IsNullOrWhiteSpace(eventHit?.FaultModuleTimestamp) ? null : eventHit.FaultModuleTimestamp,
            GameAppVersion: string.IsNullOrWhiteSpace(eventHit?.GameAppVersion)
                ? (string.IsNullOrWhiteSpace(hangHit?.GameAppVersion) ? null : hangHit.GameAppVersion)
                : eventHit.GameAppVersion,
            OsDisplayVersion: string.IsNullOrWhiteSpace(osDisplayVersion) ? null : osDisplayVersion,
            Gpus: sanitizedGpus,
            D3d12LogStatus: d3d12LogStatus,
            D3d12LogSizeBytes: d3d12LogSizeBytes,
            D3d12LogAgeSeconds: d3d12LogAgeSeconds,
            D3dxIniLogEnabled: d3dxIniLogEnabled,
            RuntimeFiles: runtimeFiles.Count > 0 ? runtimeFiles : null,
            CrashDumps: crashDumps.Count > 0 ? crashDumps : null,
            DisplayTdrEvents: tdrEvents.Count > 0 ? tdrEvents : null,
            PlayerLogStatus: playerLogStatus,
            PlayerLogTail: playerLogTail.Count > 0 ? playerLogTail : null,
            IsApplicationHang: hangHit is not null ? true : null,
            HangType: string.IsNullOrWhiteSpace(hangHit?.HangType) ? null : hangHit.HangType);

        payload = TrimPayloadToBudget(payload, TargetMaxJsonBytes);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions).Length;
        return new CrashDetectionResult(payload, bytes);
    }

    public async Task<CrashUploadResult> UploadAsync(
        CrashReportPayload payload,
        string endpointUrl,
        string? proxyMode = null,
        string? httpProxy = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(endpointUrl) || !Uri.TryCreate(endpointUrl.Trim(), UriKind.Absolute, out var uri))
        {
            return new CrashUploadResult(false, null, null, false, "Invalid crash report endpoint URL.");
        }

        try
        {
            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
            byte[] compressed;
            using (var ms = new MemoryStream())
            {
                using (var gzip = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                {
                    gzip.Write(jsonBytes, 0, jsonBytes.Length);
                }
                compressed = ms.ToArray();
            }

            using var handler = NetworkProxyHelper.CreateHttpHandler(
                proxyMode,
                httpProxy,
                connectTimeout: TimeSpan.FromSeconds(10));
            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(15)
            };

            var uaVersion = string.IsNullOrWhiteSpace(payload.AppVersion) ? "1.0" : payload.AppVersion.Trim();
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"ProjectBunnyModManager/{uaVersion}");
            client.DefaultRequestHeaders.Add("X-PB-Client", ClientHeaderValue);

            using var content = new ByteArrayContent(compressed);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            content.Headers.ContentEncoding.Add("gzip");

            using var resp = await client.PostAsync(uri, content, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            if (!resp.IsSuccessStatusCode)
            {
                return new CrashUploadResult(
                    false,
                    null,
                    null,
                    false,
                    $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}: {TruncateSingleLine(body, 200)}");
            }

            string? reportId = null;
            string? storageKey = null;
            var deduplicated = false;
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                {
                    reportId = idEl.GetString();
                }
                if (root.TryGetProperty("key", out var keyEl) && keyEl.ValueKind == JsonValueKind.String)
                {
                    storageKey = keyEl.GetString();
                }
                if (root.TryGetProperty("deduplicated", out var dedupEl) && dedupEl.ValueKind == JsonValueKind.True)
                {
                    deduplicated = true;
                }
            }
            catch (JsonException)
            {
                // Server returned 2xx with non-JSON body; still treat as uploaded.
            }

            return new CrashUploadResult(
                Success: true,
                ReportId: reportId,
                StorageKey: storageKey,
                Deduplicated: deduplicated,
                Message: deduplicated
                    ? "Report acknowledged (signature daily quota reached)."
                    : $"Uploaded ({compressed.Length} B gzip / {jsonBytes.Length} B json).");
        }
        catch (Exception ex)
        {
            return new CrashUploadResult(false, null, null, false, ex.Message);
        }
    }

    public static string SanitizeText(string? input, string? gameDirectory = null, string? userProfile = null)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var result = input;
        if (!string.IsNullOrWhiteSpace(gameDirectory))
        {
            var trimmedGame = gameDirectory.TrimEnd('\\', '/');
            if (trimmedGame.Length > 0)
            {
                result = result.Replace(trimmedGame, "<GAME_DIR>", StringComparison.OrdinalIgnoreCase);
            }
        }

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            var trimmedProfile = userProfile.TrimEnd('\\', '/');
            if (trimmedProfile.Length > 0)
            {
                result = result.Replace(trimmedProfile, "<USER>", StringComparison.OrdinalIgnoreCase);
            }
        }

        result = UserPathRegex.Replace(result, "<USER>");

        var sb = new StringBuilder(result.Length);
        foreach (var ch in result)
        {
            if (ch == '\r' || ch == '\n' || ch == '\t' || !char.IsControl(ch))
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    public static string ReadFileTailUtf8(string filePath, int maxBytes = TailReadLimitBytes)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath) || maxBytes <= 0)
        {
            return string.Empty;
        }

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = fs.Length;
        if (length == 0)
        {
            return string.Empty;
        }

        var seekOffset = Math.Max(0L, length - maxBytes);
        fs.Seek(seekOffset, SeekOrigin.Begin);

        var toRead = (int)Math.Min(maxBytes, length - seekOffset);
        var buffer = new byte[toRead];
        var totalRead = 0;
        while (totalRead < toRead)
        {
            var read = fs.Read(buffer, totalRead, toRead - totalRead);
            if (read <= 0) break;
            totalRead += read;
        }

        var text = Encoding.UTF8.GetString(buffer, 0, totalRead);
        if (seekOffset > 0)
        {
            var firstNewline = text.IndexOf('\n');
            if (firstNewline >= 0 && firstNewline + 1 < text.Length)
            {
                text = text[(firstNewline + 1)..];
            }
        }

        return text;
    }

    public static IReadOnlyList<string> FoldDuplicateLines(IEnumerable<string> lines, int maxOutputLines)
    {
        if (maxOutputLines <= 0)
        {
            return [];
        }

        var folded = new List<string>();
        string? prevKey = null;
        string? prevDisplay = null;
        var repeatCount = 0;

        void Flush()
        {
            if (prevDisplay is null) return;
            folded.Add(repeatCount > 1 ? $"{prevDisplay}  (x{repeatCount})" : prevDisplay);
        }

        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (line.Length > 320)
            {
                line = line[..320] + "...";
            }

            var normKey = TimestampPrefixRegex.Replace(line, string.Empty).Trim();
            if (prevKey is not null && string.Equals(normKey, prevKey, StringComparison.Ordinal))
            {
                repeatCount++;
            }
            else
            {
                Flush();
                prevKey = normKey;
                prevDisplay = line;
                repeatCount = 1;
            }
        }
        Flush();

        if (folded.Count <= maxOutputLines)
        {
            return folded;
        }

        return folded.Skip(folded.Count - maxOutputLines).ToList();
    }

    public static IReadOnlyList<string> ExtractD3d12Highlights(IReadOnlyList<string> lines, int maxHighlights = 40)
    {
        if (maxHighlights <= 0 || lines.Count == 0)
        {
            return [];
        }

        var lastDetectedIdx = -1;
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            if (D3d12CrashDetectedLineRegex.IsMatch(lines[i]))
            {
                lastDetectedIdx = i;
                break;
            }
        }

        var pinnedStart = lastDetectedIdx >= 0 ? lastDetectedIdx : 0;
        var pinnedRaw = new List<string>();
        for (var i = pinnedStart; i < lines.Count; i++)
        {
            var line = lines[i];
            if (D3d12PinnedCrashLineRegex.IsMatch(line))
            {
                pinnedRaw.Add(line);
            }
        }

        var foldedPinned = FoldDuplicateLines(pinnedRaw, int.MaxValue);
        List<string> result;
        if (foldedPinned.Count <= maxHighlights)
        {
            result = [.. foldedPinned];
        }
        else
        {
            // Keep crash header + top stack frames at the front, plus trailing breadcrumbs/dump/report_done.
            var tailReserve = Math.Min(6, maxHighlights / 4);
            var headCount = maxHighlights - tailReserve;
            result = new List<string>(maxHighlights);
            for (var i = 0; i < headCount; i++)
            {
                result.Add(foldedPinned[i]);
            }
            for (var i = foldedPinned.Count - tailReserve; i < foldedPinned.Count; i++)
            {
                result.Add(foldedPinned[i]);
            }
        }

        var remaining = maxHighlights - result.Count;
        if (remaining > 0)
        {
            var otherMatched = lines.Where(l =>
                !D3d12PinnedCrashLineRegex.IsMatch(l)
                && !D3d12NonFaultingThreadRegex.IsMatch(l)
                && !D3d12BenignWaitLineRegex.IsMatch(l)
                && D3d12HighlightRegex.IsMatch(D3d12BenignLastErrorTokenRegex.Replace(l, string.Empty)));
            result.AddRange(FoldDuplicateLines(otherMatched, remaining));
        }

        return result;
    }

    public static bool HasFatalD3d12Marker(string line) =>
        !string.IsNullOrWhiteSpace(line)
        && !D3d12NonFaultingThreadRegex.IsMatch(line)
        && D3d12FatalRegex.IsMatch(line);

    private static (string? FaultModule, string? ExceptionCode, string? FaultOffset) TryExtractFromD3d12CrashRecord(
        IReadOnlyList<string> lines)
    {
        string? candidate = null;
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var line = lines[i];
            if (!line.Contains("func=DX12CrashRecord", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            candidate ??= line;
            if (line.Contains("record=0", StringComparison.OrdinalIgnoreCase))
            {
                candidate = line;
                break;
            }
        }

        if (candidate is null)
        {
            return default;
        }

        string? code = null;
        var codeMatch = D3d12CrashRecordCodeRegex.Match(candidate);
        if (codeMatch.Success)
        {
            code = NormalizeHexToken(codeMatch.Groups[1].Value);
        }

        string? module = null;
        string? offset = null;
        var whereMatch = D3d12CrashRecordWhereRegex.Match(candidate);
        if (whereMatch.Success)
        {
            var rawMod = Path.GetFileName(whereMatch.Groups[1].Value.Trim());
            if (!IsMissingModule(rawMod))
            {
                module = rawMod;
                offset = NormalizeHexToken(whereMatch.Groups[2].Value);
            }
        }

        return (module, code, offset);
    }

    private static bool IsMissingModule(string? module) =>
        string.IsNullOrWhiteSpace(module)
        || string.Equals(module.Trim(), "unknown", StringComparison.OrdinalIgnoreCase);

    private static bool IsMissingHexToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return true;
        }

        var normalized = NormalizeHexToken(token);
        if (!normalized.StartsWith("0x", StringComparison.Ordinal))
        {
            return false;
        }

        var hexDigits = normalized[2..];
        return hexDigits.Length > 0 && hexDigits.All(c => c == '0');
    }

    public static string BuildCrashSignature(
        string? faultModule,
        string? exceptionCode,
        string? faultOffset,
        string fallbackTag = "unknown")
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(faultModule))
        {
            parts.Add(Path.GetFileName(faultModule.Trim()).ToLowerInvariant());
        }
        if (!string.IsNullOrWhiteSpace(exceptionCode))
        {
            parts.Add(NormalizeHexToken(exceptionCode));
        }
        if (!string.IsNullOrWhiteSpace(faultOffset))
        {
            parts.Add(NormalizeHexToken(faultOffset));
        }

        var raw = parts.Count > 0 ? string.Join(":", parts) : fallbackTag;
        var clean = SignatureInvalidCharsRegex.Replace(raw, "_").Trim('_');
        if (string.IsNullOrWhiteSpace(clean))
        {
            clean = "unknown";
        }
        return clean.Length > 96 ? clean[..96] : clean;
    }

    internal static WindowsEvent1000Hit? ParseWindowsEvent1000Xml(string? xmlText, DateTimeOffset minTimeUtc)
    {
        if (string.IsNullOrWhiteSpace(xmlText))
        {
            return null;
        }

        // wevtutil emits concatenated <Event>...</Event> elements without a single root wrapper.
        var wrapped = $"<Events>{xmlText}</Events>";
        XDocument doc;
        try
        {
            doc = XDocument.Parse(wrapped);
        }
        catch
        {
            return null;
        }

        foreach (var ev in doc.Descendants().Where(e => e.Name.LocalName == "Event"))
        {
            var timeAttr = ev.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "TimeCreated")
                ?.Attribute("SystemTime")?.Value;

            if (string.IsNullOrWhiteSpace(timeAttr)
                || !DateTimeOffset.TryParse(timeAttr, out var eventTimeUtc)
                || eventTimeUtc < minTimeUtc)
            {
                continue;
            }

            var dataElements = ev.Descendants()
                .Where(e => e.Name.LocalName == "Data")
                .Select(e => e.Value?.Trim() ?? string.Empty)
                .ToList();

            if (dataElements.Count < 7)
            {
                continue;
            }

            var appName = dataElements[0];
            if (!appName.Contains(GameLauncherService.GameExeName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var gameAppVersion = dataElements.Count > 1 && !string.IsNullOrWhiteSpace(dataElements[1]) ? dataElements[1] : null;
            var faultModule = dataElements.Count > 3 ? dataElements[3] : null;
            var faultModuleVersion = dataElements.Count > 4 && !string.IsNullOrWhiteSpace(dataElements[4]) ? dataElements[4] : null;
            var faultModuleTimestamp = dataElements.Count > 5 && !string.IsNullOrWhiteSpace(dataElements[5]) ? NormalizeHexToken(dataElements[5]) : null;
            var exceptionCode = dataElements.Count > 6 ? NormalizeHexToken(dataElements[6]) : null;
            var faultOffset = dataElements.Count > 7 ? NormalizeHexToken(dataElements[7]) : null;
            var processId = dataElements.Count > 8 && !string.IsNullOrWhiteSpace(dataElements[8]) ? NormalizeHexToken(dataElements[8]) : null;

            return new WindowsEvent1000Hit(
                eventTimeUtc,
                appName,
                faultModule,
                exceptionCode,
                faultOffset,
                gameAppVersion,
                faultModuleVersion,
                faultModuleTimestamp,
                processId);
        }

        return null;
    }

    internal static WindowsEvent1002Hit? ParseWindowsEvent1002Xml(string? xmlText, DateTimeOffset minTimeUtc)
    {
        if (string.IsNullOrWhiteSpace(xmlText))
        {
            return null;
        }

        var wrapped = $"<Events>{xmlText}</Events>";
        XDocument doc;
        try
        {
            doc = XDocument.Parse(wrapped);
        }
        catch
        {
            return null;
        }

        foreach (var ev in doc.Descendants().Where(e => e.Name.LocalName == "Event"))
        {
            var timeAttr = ev.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "TimeCreated")
                ?.Attribute("SystemTime")?.Value;

            if (string.IsNullOrWhiteSpace(timeAttr)
                || !DateTimeOffset.TryParse(timeAttr, out var eventTimeUtc)
                || eventTimeUtc < minTimeUtc)
            {
                continue;
            }

            var dataNodes = ev.Descendants()
                .Where(e => e.Name.LocalName == "Data")
                .ToList();

            if (dataNodes.Count == 0)
            {
                continue;
            }

            string? GetNamedOrIndex(string name, int index)
            {
                var named = dataNodes.FirstOrDefault(n =>
                    string.Equals(n.Attribute("Name")?.Value, name, StringComparison.OrdinalIgnoreCase));
                var val = named?.Value ?? (dataNodes.Count > index ? dataNodes[index].Value : null);
                val = val?.Trim();
                return string.IsNullOrWhiteSpace(val) ? null : val;
            }

            var appName = GetNamedOrIndex("AppName", 0);
            if (string.IsNullOrWhiteSpace(appName)
                || !appName.Contains(GameLauncherService.GameExeName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var gameAppVersion = GetNamedOrIndex("AppVersion", 1);
            var rawPid = GetNamedOrIndex("ProcessId", 2);
            var processId = rawPid is null ? null : NormalizeHexToken(rawPid);
            var hangType = GetNamedOrIndex("HangType", 4);

            return new WindowsEvent1002Hit(
                eventTimeUtc,
                appName,
                gameAppVersion,
                processId,
                hangType);
        }

        return null;
    }

    internal static IReadOnlyList<WindowsTdrEvent> ParseDisplayTdrXml(string? xmlText, DateTimeOffset minTimeUtc)
    {
        if (string.IsNullOrWhiteSpace(xmlText))
        {
            return [];
        }

        var wrapped = $"<Events>{xmlText}</Events>";
        XDocument doc;
        try
        {
            doc = XDocument.Parse(wrapped);
        }
        catch
        {
            return [];
        }

        var results = new List<WindowsTdrEvent>();
        foreach (var ev in doc.Descendants().Where(e => e.Name.LocalName == "Event"))
        {
            var timeAttr = ev.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "TimeCreated")
                ?.Attribute("SystemTime")?.Value;

            if (string.IsNullOrWhiteSpace(timeAttr)
                || !DateTimeOffset.TryParse(timeAttr, out var eventTimeUtc)
                || eventTimeUtc < minTimeUtc)
            {
                continue;
            }

            var provider = ev.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "Provider")
                ?.Attribute("Name")?.Value ?? "Display";

            var idText = ev.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "EventID")?.Value;
            _ = int.TryParse(idText, out var eventId);

            var dataParts = ev.Descendants()
                .Where(e => e.Name.LocalName == "Data")
                .Select(e => e.Value?.Trim())
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .ToList();

            var message = dataParts.Count > 0 ? TruncateSingleLine(string.Join(" | ", dataParts), 240) : null;
            results.Add(new WindowsTdrEvent(eventTimeUtc.ToString("O"), provider, eventId, message));
            if (results.Count >= 5)
            {
                break;
            }
        }

        return results;
    }

    internal static (string Status, IReadOnlyList<string> Lines) TryExtractPlayerLogTail(
        string? playerLogPath,
        DateTimeOffset minTimeUtc,
        bool isManual,
        string? gameDirectory,
        string? userProfileDir,
        int maxLines = PlayerLogTailMaxLines)
    {
        if (string.IsNullOrWhiteSpace(playerLogPath))
        {
            return ("no_path", []);
        }

        var primary = TryReadSinglePlayerLog(playerLogPath, minTimeUtc, isManual, gameDirectory, userProfileDir, maxLines);
        if (primary.Status == "ok")
        {
            return primary;
        }

        // Unity truncates Player.log to 0 bytes on startup or rotates the previous session into Player-prev.log.
        // Fall back to sibling Player-prev.log when primary Player.log is missing, empty, or stale.
        var dir = Path.GetDirectoryName(playerLogPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            var prevPath = Path.Combine(dir, "Player-prev.log");
            if (!string.Equals(prevPath, playerLogPath, StringComparison.OrdinalIgnoreCase) && File.Exists(prevPath))
            {
                var prev = TryReadSinglePlayerLog(prevPath, minTimeUtc, isManual, gameDirectory, userProfileDir, maxLines);
                if (prev.Status == "ok")
                {
                    return ("ok_prev", prev.Lines);
                }
            }
        }

        return primary;
    }

    private static (string Status, IReadOnlyList<string> Lines) TryReadSinglePlayerLog(
        string path,
        DateTimeOffset minTimeUtc,
        bool isManual,
        string? gameDirectory,
        string? userProfileDir,
        int maxLines)
    {
        if (!File.Exists(path))
        {
            return ("missing", []);
        }

        try
        {
            var fi = new FileInfo(path);
            if (fi.Length == 0)
            {
                return ("empty", []);
            }

            var lastWriteUtc = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero);
            if (!isManual && lastWriteUtc < minTimeUtc)
            {
                return ("stale", []);
            }

            var tail = ReadFileTailUtf8(path, PlayerLogReadLimitBytes);
            if (string.IsNullOrWhiteSpace(tail.TrimStart('\uFEFF')))
            {
                return ("empty", []);
            }

            var sanitizedLines = SplitLines(tail)
                .Select(l => SanitizeText(l.TrimStart('\uFEFF'), gameDirectory, userProfileDir).TrimEnd())
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Select(l => l.Length > 320 ? l[..320] + "..." : l)
                .ToList();

            if (sanitizedLines.Count == 0)
            {
                return ("empty", []);
            }

            var result = sanitizedLines.Count <= maxLines
                ? sanitizedLines
                : sanitizedLines.Skip(sanitizedLines.Count - maxLines).ToList();

            return ("ok", result);
        }
        catch
        {
            return ("read_error", []);
        }
    }

    internal static bool? ReadD3dxIniLogEnabled(string? gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return null;
        }

        var iniPath = Path.Combine(gameDirectory, "d3dx.ini");
        if (!File.Exists(iniPath))
        {
            return null;
        }

        try
        {
            var inLoggingSection = false;
            bool? explicitLogLevelEnabled = null;
            bool? legacyEnabled = null;
            using var fs = new FileStream(iniPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            while (reader.ReadLine() is { } rawLine)
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith(';'))
                {
                    continue;
                }

                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    inLoggingSection = string.Equals(line, "[Logging]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (!inLoggingSection)
                {
                    continue;
                }

                var eqIdx = line.IndexOf('=');
                if (eqIdx <= 0)
                {
                    continue;
                }

                var key = line[..eqIdx].Trim();
                var value = line[(eqIdx + 1)..].Split(';')[0].Trim();
                if (string.Equals(key, "calls", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(key, "debug", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(key, "input", StringComparison.OrdinalIgnoreCase))
                {
                    var enabled = value == "1"
                        || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(value, "on", StringComparison.OrdinalIgnoreCase);
                    legacyEnabled = (legacyEnabled ?? false) || enabled;
                }
                else if (string.Equals(key, "log_level", StringComparison.OrdinalIgnoreCase))
                {
                    var enabled = !string.IsNullOrWhiteSpace(value)
                        && value != "0"
                        && !string.Equals(value, "disabled", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(value, "off", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(value, "none", StringComparison.OrdinalIgnoreCase);
                    explicitLogLevelEnabled = enabled;
                }
            }

            return explicitLogLevelEnabled ?? legacyEnabled;
        }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyList<RuntimeFileStatus> CollectRuntimeFileStatuses(string? gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
        {
            return [];
        }

        string[] files = [ProjectBunnyRuntimeService.DllFileName, "dxcompiler.dll", "dxil.dll"];
        var statuses = new List<RuntimeFileStatus>(files.Length);
        foreach (var name in files)
        {
            var path = Path.Combine(gameDirectory, name);
            if (!File.Exists(path))
            {
                statuses.Add(new RuntimeFileStatus(name, false, null, null));
                continue;
            }

            try
            {
                var fi = new FileInfo(path);
                string? fileVersion = null;
                try
                {
                    fileVersion = FileVersionInfo.GetVersionInfo(path).FileVersion;
                }
                catch
                {
                    // Ignore missing version resource.
                }
                statuses.Add(new RuntimeFileStatus(name, true, fi.Length, string.IsNullOrWhiteSpace(fileVersion) ? null : fileVersion.Trim()));
            }
            catch
            {
                statuses.Add(new RuntimeFileStatus(name, true, null, null));
            }
        }
        return statuses;
    }

    internal static FileInfo? TryFindLatestDx12CrashReportFile(
        string? gameDirectory,
        string? tempRootDir,
        DateTimeOffset minTimeUtc,
        bool isManual)
    {
        var dirs = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(gameDirectory))
        {
            dirs.Add(Path.Combine(gameDirectory, "CrashDumps"));
        }
        if (!string.IsNullOrWhiteSpace(tempRootDir))
        {
            dirs.Add(Path.Combine(tempRootDir, "3Dmigoto-DX12-CrashDumps"));
        }

        FileInfo? best = null;
        foreach (var dir in dirs)
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            try
            {
                foreach (var path in Directory.EnumerateFiles(dir, "dx12_crash_*.txt"))
                {
                    var fi = new FileInfo(path);
                    if (fi.Length <= 0)
                    {
                        continue;
                    }
                    var lastWriteUtc = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero);
                    if (!isManual && lastWriteUtc < minTimeUtc)
                    {
                        continue;
                    }
                    if (best is null || fi.LastWriteTimeUtc > best.LastWriteTimeUtc)
                    {
                        best = fi;
                    }
                }
            }
            catch
            {
                // Ignore inaccessible crash dump folders.
            }
        }

        return best;
    }

    private static IReadOnlyList<CrashDumpSummary> CollectRecentCrashDumps(
        string? gameDirectory,
        string? tempRootDir,
        DateTimeOffset minTimeUtc,
        bool isManual)
    {
        var candidates = new List<FileInfo>();
        try
        {
            if (!string.IsNullOrWhiteSpace(gameDirectory) && Directory.Exists(gameDirectory))
            {
                foreach (var path in Directory.EnumerateFiles(gameDirectory, "*.dmp"))
                {
                    candidates.Add(new FileInfo(path));
                }

                var dumpDir = Path.Combine(gameDirectory, "CrashDumps");
                if (Directory.Exists(dumpDir))
                {
                    foreach (var path in Directory.EnumerateFiles(dumpDir, "*.dmp"))
                    {
                        candidates.Add(new FileInfo(path));
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(tempRootDir))
            {
                var tempDumpDir = Path.Combine(tempRootDir, "3Dmigoto-DX12-CrashDumps");
                if (Directory.Exists(tempDumpDir))
                {
                    foreach (var path in Directory.EnumerateFiles(tempDumpDir, "*.dmp"))
                    {
                        candidates.Add(new FileInfo(path));
                    }
                }
            }
        }
        catch
        {
            return [];
        }

        return candidates
            .Where(fi => isManual || new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero) >= minTimeUtc)
            .OrderByDescending(fi => fi.LastWriteTimeUtc)
            .Take(5)
            .Select(fi => new CrashDumpSummary(
                fi.Name,
                fi.Length,
                new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero).ToString("O")))
            .ToList();
    }

    internal static (string? Summary, string? ModuleHint) TryExtractUnityCrashExcerpt(
        string? unityCrashRootDir,
        string? playerLogPath,
        DateTimeOffset minTimeUtc,
        string? gameDirectory,
        string? userProfileDir)
    {
        if (!string.IsNullOrWhiteSpace(unityCrashRootDir) && Directory.Exists(unityCrashRootDir))
        {
            try
            {
                var latestErrorLog = Directory.EnumerateDirectories(unityCrashRootDir, "Crash_*")
                    .Select(dir => Path.Combine(dir, "error.log"))
                    .Where(File.Exists)
                    .Select(path => new FileInfo(path))
                    .Where(fi => new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero) >= minTimeUtc)
                    .OrderByDescending(fi => fi.LastWriteTimeUtc)
                    .FirstOrDefault();

                if (latestErrorLog is not null)
                {
                    var headLines = ReadFirstLinesUtf8(latestErrorLog.FullName, maxLines: 35)
                        .Select(l => SanitizeText(l, gameDirectory, userProfileDir))
                        .Where(l => !string.IsNullOrWhiteSpace(l))
                        .ToList();

                    if (headLines.Count > 0)
                    {
                        var moduleHint = ExtractModuleHintFromUnityError(headLines);
                        return (string.Join("\n", headLines), moduleHint);
                    }
                }
            }
            catch
            {
                // Ignore inaccessible temp crash directories.
            }
        }

        if (!string.IsNullOrWhiteSpace(playerLogPath) && File.Exists(playerLogPath))
        {
            try
            {
                var lastWriteUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(playerLogPath), TimeSpan.Zero);
                if (lastWriteUtc >= minTimeUtc)
                {
                    var tail = ReadFileTailUtf8(playerLogPath, TailReadLimitBytes);
                    if (UnityPlayerFatalRegex.IsMatch(tail))
                    {
                        var lines = SplitLines(tail)
                            .Select(l => SanitizeText(l, gameDirectory, userProfileDir))
                            .Where(l => !string.IsNullOrWhiteSpace(l))
                            .ToList();

                        var hitIdx = lines.FindIndex(l => UnityPlayerFatalRegex.IsMatch(l));
                        var start = Math.Max(0, hitIdx - 3);
                        var excerpt = lines.Skip(start).Take(30).ToList();
                        if (excerpt.Count > 0)
                        {
                            return (string.Join("\n", excerpt), ExtractModuleHintFromUnityError(excerpt));
                        }
                    }
                }
            }
            catch
            {
                // Ignore Player.log read failure.
            }
        }

        return (null, null);
    }

    private static string? QueryWindowsEvent1000Xml()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "wevtutil.exe",
                Arguments = "qe Application /q:\"*[System[(EventID=1000)]]\" /f:xml /rd:true /c:10",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var stdout = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(3000);
            return stdout;
        }
        catch
        {
            return null;
        }
    }

    private static string? QueryWindowsEvent1002Xml()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "wevtutil.exe",
                Arguments = "qe Application /q:\"*[System[(EventID=1002)]]\" /f:xml /rd:true /c:10",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var stdout = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(3000);
            return stdout;
        }
        catch
        {
            return null;
        }
    }

    private static string? QueryDisplayTdrXml()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "wevtutil.exe",
                Arguments = "qe System /q:\"*[System[(EventID=4101)]]\" /f:xml /rd:true /c:5",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var stdout = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(3000);
            return stdout;
        }
        catch
        {
            return null;
        }
    }

    private static string? DetectOsDisplayVersion()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", writable: false);
            if (key is null) return null;

            var displayVersion = (key.GetValue("DisplayVersion") as string)?.Trim();
            var currentBuild = (key.GetValue("CurrentBuild") as string)?.Trim();
            var ubr = key.GetValue("UBR");
            var buildPart = !string.IsNullOrWhiteSpace(currentBuild)
                ? (ubr is not null ? $"{currentBuild}.{ubr}" : currentBuild)
                : null;

            if (!string.IsNullOrWhiteSpace(displayVersion) && !string.IsNullOrWhiteSpace(buildPart))
            {
                return $"{displayVersion} ({buildPart})";
            }
            return displayVersion ?? buildPart;
        }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyList<GpuAdapterInfo> DetectGpuAdapters()
    {
        var adapters = new List<GpuAdapterInfo>();
        GpuAdapterInfo? basicFallback = null;
        try
        {
            const string displayClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
            using var root = Registry.LocalMachine.OpenSubKey(displayClassKey, writable: false);
            if (root is null) return [];

            foreach (var subName in root.GetSubKeyNames())
            {
                if (subName.Length != 4 || !subName.All(char.IsDigit)) continue;
                using var sub = root.OpenSubKey(subName, writable: false);
                var desc = (sub?.GetValue("DriverDesc") as string)?.Trim();
                if (string.IsNullOrWhiteSpace(desc)) continue;

                var info = new GpuAdapterInfo(
                    Name: desc,
                    DriverVersion: (sub?.GetValue("DriverVersion") as string)?.Trim(),
                    DriverDate: (sub?.GetValue("DriverDate") as string)?.Trim(),
                    ProviderName: (sub?.GetValue("ProviderName") as string)?.Trim(),
                    MatchingDeviceId: (sub?.GetValue("MatchingDeviceId") as string)?.Trim());

                if (desc.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase))
                {
                    basicFallback ??= info;
                }
                else
                {
                    adapters.Add(info);
                }
            }
        }
        catch
        {
            // Ignore registry read failures.
        }

        if (adapters.Count == 0 && basicFallback is not null)
        {
            adapters.Add(basicFallback);
        }
        return adapters;
    }

    private static string? ComputeShortFileSha256(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var hash = SHA256.HashData(fs);
            return Convert.ToHexString(hash).ToLowerInvariant()[..16];
        }
        catch
        {
            return null;
        }
    }

    private static CrashReportPayload TrimPayloadToBudget(CrashReportPayload payload, int maxBytes)
    {
        var current = payload;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(current, JsonOptions).Length;
        if (bytes <= maxBytes) return current;

        if (current.PlayerLogTail is { Count: > 0 })
        {
            foreach (var keepLines in new[] { 600, 300, 120 })
            {
                if (current.PlayerLogTail.Count > keepLines)
                {
                    current = current with
                    {
                        PlayerLogTail = current.PlayerLogTail.Skip(current.PlayerLogTail.Count - keepLines).ToList()
                    };
                    bytes = JsonSerializer.SerializeToUtf8Bytes(current, JsonOptions).Length;
                    if (bytes <= maxBytes) return current;
                }
            }
        }

        if (current.D3d12LogTail.Count > 20)
        {
            current = current with { D3d12LogTail = current.D3d12LogTail.Skip(current.D3d12LogTail.Count - 20).ToList() };
            bytes = JsonSerializer.SerializeToUtf8Bytes(current, JsonOptions).Length;
            if (bytes <= maxBytes) return current;
        }

        if (!string.IsNullOrEmpty(current.UnityCrashSummary) && current.UnityCrashSummary.Length > 2000)
        {
            current = current with { UnityCrashSummary = current.UnityCrashSummary[..2000] + "\n...[truncated]" };
            bytes = JsonSerializer.SerializeToUtf8Bytes(current, JsonOptions).Length;
            if (bytes <= maxBytes) return current;
        }

        if (current.D3d12ErrorHighlights.Count > 25)
        {
            current = current with { D3d12ErrorHighlights = current.D3d12ErrorHighlights.Take(25).ToList() };
            bytes = JsonSerializer.SerializeToUtf8Bytes(current, JsonOptions).Length;
            if (bytes <= maxBytes) return current;
        }

        if (current.D3d12ErrorHighlights.Count > 15)
        {
            current = current with { D3d12ErrorHighlights = current.D3d12ErrorHighlights.Take(15).ToList() };
        }

        return current;
    }

    private static IReadOnlyList<string> ReadFirstLinesUtf8(string filePath, int maxLines)
    {
        var lines = new List<string>(maxLines);
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        while (lines.Count < maxLines && reader.ReadLine() is { } line)
        {
            lines.Add(line.Length > 320 ? line[..320] + "..." : line);
        }
        return lines;
    }

    private static string? ExtractModuleHintFromUnityError(IReadOnlyList<string> lines)
    {
        foreach (var line in lines)
        {
            var match = Regex.Match(line, @"([A-Za-z0-9_\-.]+\.(dll|exe))\s+caused\s+an?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (match.Success)
            {
                return match.Groups[1].Value;
            }
        }
        return null;
    }

    private static string NormalizeHexToken(string raw)
    {
        var trimmed = raw.Trim().ToLowerInvariant();
        if (trimmed.StartsWith("0x", StringComparison.Ordinal))
        {
            return trimmed;
        }
        if (trimmed.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
        {
            return "0x" + trimmed;
        }
        return trimmed;
    }

    private static IEnumerable<string> SplitLines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');

    private static string TruncateSingleLine(string text, int maxLen)
    {
        var flat = (text ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return flat.Length > maxLen ? flat[..maxLen] + "..." : flat;
    }
}
