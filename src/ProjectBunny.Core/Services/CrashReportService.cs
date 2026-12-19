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
    IReadOnlyList<string> D3d12LogTail);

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
    string? FaultOffset);

public sealed class CrashReportService
{
    public const int TailReadLimitBytes = 65536;
    public const int TargetMaxJsonBytes = 32768;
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

    public CrashDetectionResult? DetectCrashAfterExit(
        string gameDirectory,
        DateTimeOffset sessionStartedUtc,
        IReadOnlyList<Dx12ModItem> installedMods,
        string appVersion)
    {
        var eventXml = QueryWindowsEvent1000Xml();
        var tempRoot = Path.GetTempPath();
        var unityCrashRoot = Path.Combine(tempRoot, "miHoYo", "ZenlessZoneZero", "Crashes");
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var playerLogPath = string.IsNullOrWhiteSpace(userProfile)
            ? null
            : Path.Combine(userProfile, "AppData", "LocalLow", "miHoYo", "ZenlessZoneZero", "Player.log");
        var d3d12LogPath = string.IsNullOrWhiteSpace(gameDirectory)
            ? null
            : Path.Combine(gameDirectory, "d3d12_log.txt");
        var d3d12DllPath = string.IsNullOrWhiteSpace(gameDirectory)
            ? null
            : Path.Combine(gameDirectory, ProjectBunnyRuntimeService.DllFileName);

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
            gpuName: DetectPrimaryGpuName(),
            isManual: false);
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
        var tempRoot = Path.GetTempPath();
        var unityCrashRoot = Path.Combine(tempRoot, "miHoYo", "ZenlessZoneZero", "Crashes");
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var playerLogPath = string.IsNullOrWhiteSpace(userProfile)
            ? null
            : Path.Combine(userProfile, "AppData", "LocalLow", "miHoYo", "ZenlessZoneZero", "Player.log");
        var d3d12LogPath = string.IsNullOrWhiteSpace(gameDirectory)
            ? null
            : Path.Combine(gameDirectory, "d3d12_log.txt");
        var d3d12DllPath = string.IsNullOrWhiteSpace(gameDirectory)
            ? null
            : Path.Combine(gameDirectory, ProjectBunnyRuntimeService.DllFileName);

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
            gpuName: DetectPrimaryGpuName(),
            isManual: true)!;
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
        bool isManual = false)
    {
        // Allow a small 2-second clock cushion around session start.
        var thresholdUtc = sessionStartedUtc.AddSeconds(-2);

        var eventHit = ParseWindowsEvent1000Xml(event1000Xml, thresholdUtc);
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

        if (!string.IsNullOrWhiteSpace(d3d12LogPath) && File.Exists(d3d12LogPath))
        {
            var lastWriteUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(d3d12LogPath), TimeSpan.Zero);
            if (isManual || lastWriteUtc >= thresholdUtc)
            {
                var tailText = ReadFileTailUtf8(d3d12LogPath, TailReadLimitBytes);
                if (!string.IsNullOrWhiteSpace(tailText))
                {
                    var sanitizedLines = SplitLines(tailText)
                        .Select(l => SanitizeText(l, gameDirectory, userProfileDir))
                        .Where(l => !string.IsNullOrWhiteSpace(l))
                        .ToList();

                    hasD3d12Fatal = sanitizedLines.Any(HasFatalD3d12Marker);
                    d3d12Highlights = ExtractD3d12Highlights(sanitizedLines, maxHighlights: 40);
                    var tailSource = sanitizedLines.Where(l => !D3d12NonFaultingThreadRegex.IsMatch(l));
                    d3d12Tail = FoldDuplicateLines(tailSource, maxOutputLines: 50);
                    d3d12CrashRecord = TryExtractFromD3d12CrashRecord(sanitizedLines);
                }
            }
        }

        // Automatic mode only reports if at least one hard crash signal was observed during this session.
        if (!isManual && eventHit is null && string.IsNullOrWhiteSpace(unitySummary) && !hasD3d12Fatal)
        {
            return null;
        }

        var sources = new List<string>(4);
        if (isManual) sources.Add("Manual");
        if (eventHit is not null) sources.Add("EventLog");
        if (!string.IsNullOrWhiteSpace(unitySummary)) sources.Add("UnityCrash");
        if (hasD3d12Fatal) sources.Add("D3d12Log");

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
            ? (hasD3d12Fatal ? "manual-d3d12-fatal" : "manual-report")
            : (hasD3d12Fatal ? "d3d12-fatal" : "unity-crash");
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

        var payload = new CrashReportPayload(
            SchemaVersion: 1,
            TimestampUtc: DateTimeOffset.UtcNow.ToString("O"),
            AppVersion: string.IsNullOrWhiteSpace(appVersion) ? "unknown" : appVersion.Trim(),
            CrashSignature: signature,
            DetectionSource: string.Join("+", sources),
            FaultModule: string.IsNullOrWhiteSpace(faultModule) ? null : faultModule,
            ExceptionCode: string.IsNullOrWhiteSpace(exceptionCode) ? null : exceptionCode,
            FaultOffset: string.IsNullOrWhiteSpace(faultOffset) ? null : faultOffset,
            OsVersion: Environment.OSVersion.VersionString,
            GpuName: string.IsNullOrWhiteSpace(gpuName) ? null : SanitizeText(gpuName, gameDirectory, userProfileDir),
            D3d12DllSha256: dllSha,
            ActiveModCount: installedMods.Count(m => m.Enabled),
            ActiveMods: activeMods,
            UnityCrashSummary: unitySummary,
            D3d12ErrorHighlights: d3d12Highlights,
            D3d12LogTail: d3d12Tail);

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

            var faultModule = dataElements.Count > 3 ? dataElements[3] : null;
            var exceptionCode = dataElements.Count > 6 ? NormalizeHexToken(dataElements[6]) : null;
            var faultOffset = dataElements.Count > 7 ? NormalizeHexToken(dataElements[7]) : null;

            return new WindowsEvent1000Hit(
                eventTimeUtc,
                appName,
                faultModule,
                exceptionCode,
                faultOffset);
        }

        return null;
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

    private static string? DetectPrimaryGpuName()
    {
        try
        {
            const string displayClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
            using var root = Registry.LocalMachine.OpenSubKey(displayClassKey, writable: false);
            if (root is null) return null;

            string? fallback = null;
            foreach (var subName in root.GetSubKeyNames())
            {
                if (subName.Length != 4 || !subName.All(char.IsDigit)) continue;
                using var sub = root.OpenSubKey(subName, writable: false);
                var desc = sub?.GetValue("DriverDesc") as string;
                if (string.IsNullOrWhiteSpace(desc)) continue;

                // Prefer discrete GPU over Microsoft Basic Display Adapter.
                if (!desc.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase))
                {
                    return desc.Trim();
                }
                fallback ??= desc.Trim();
            }

            return fallback;
        }
        catch
        {
            return null;
        }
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
