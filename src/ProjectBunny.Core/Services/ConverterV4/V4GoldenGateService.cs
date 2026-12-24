using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services.ConverterV4.Ast;

namespace ProjectBunny.Core.Services.ConverterV4;

public sealed record GoldenCorpusEntry(
    string Id,
    string Category,
    string Path,
    string ExpectedOutcome = "Success");

public sealed record GoldenCorpusManifest(
    string Version,
    string Description,
    IReadOnlyList<GoldenCorpusEntry> Entries);

public sealed record DrawSemanticEvent(
    string Kind, // "IbBind" | "SetTextures" | "TTLDraw" | "RfxDraw" | "Draw"
    string ConditionPath,
    string? ActiveIb,
    string? DrawArgs,
    IReadOnlyDictionary<string, string> ActivePbBindings);

public sealed record DrawSectionFingerprint(
    string SectionKey,
    string SourceSectionName,
    int EventCount,
    string Sha256,
    IReadOnlyList<DrawSemanticEvent> Events);

public sealed record GoldenPackageFingerprint(
    string Id,
    string Category,
    string RelativePath,
    string ExpectedOutcome,
    bool SourceExists,
    bool Success,
    string? Message,
    string? MatchedCharacterId,
    string? MatchedSkinId,
    int MatchedMeshCount,
    int UnmatchedMeshCount,
    int ErrorCount,
    int WarningCount,
    int LiveResourceCount,
    int TotalAssetFileCount,
    IReadOnlyDictionary<string, int> AssetFileCountsByExt,
    int PreSkinSectionCount,
    int PresentSectionCount,
    int KeySectionCount,
    IReadOnlyList<string> BlockingReasons,
    IReadOnlyList<DrawSectionFingerprint> DrawFingerprints);

public sealed record GoldenCorpusSnapshot(
    string SchemaVersion,
    string ManifestVersion,
    string CapturedAtUtc,
    IReadOnlyList<GoldenPackageFingerprint> Packages);

public sealed record GoldenDiffFinding(
    string Id,
    string Severity, // "regression" | "warning"
    string Code,
    string Message,
    string? SectionKey = null,
    int? FirstDivergingEventIndex = null,
    string? BaselineEventSummary = null,
    string? CurrentEventSummary = null);

public sealed record GoldenCorpusDiffReport(
    bool Passed,
    bool StrictWarnings,
    int TotalCompared,
    int ExactMatchCount,
    int RegressionCount,
    int WarningCount,
    IReadOnlyList<GoldenDiffFinding> Regressions,
    IReadOnlyList<GoldenDiffFinding> Warnings);

public static class V4GoldenGateService
{
    public const string CurrentSchemaVersion = "1.0";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly JsonSerializerOptions CanonicalJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly HashSet<string> TerminalPbCommandLists = new(StringComparer.OrdinalIgnoreCase)
    {
        @"CommandList\PB\SetTextures",
        @"CommandList\PB\TTLDraw",
        @"CommandList\PB\RFXDraw"
    };

    private static readonly Regex RefPrefixRegex = new(
        @"^ref\s+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MultiWhitespaceRegex = new(
        @"\s+",
        RegexOptions.Compiled);

    public static GoldenCorpusManifest LoadManifest(string manifestPath)
    {
        var fullPath = System.IO.Path.GetFullPath(manifestPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Golden corpus manifest not found: {fullPath}", fullPath);
        }

        var json = File.ReadAllText(fullPath, Encoding.UTF8);
        var manifest = JsonSerializer.Deserialize<GoldenCorpusManifest>(json, JsonOptions)
            ?? throw new InvalidOperationException($"Failed to deserialize golden corpus manifest: {fullPath}");

        if (manifest.Entries is null || manifest.Entries.Count == 0)
        {
            throw new InvalidOperationException($"Golden corpus manifest contains no entries: {fullPath}");
        }

        return manifest;
    }

    public static GoldenCorpusSnapshot LoadSnapshot(string snapshotPath)
    {
        var fullPath = System.IO.Path.GetFullPath(snapshotPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Golden corpus snapshot not found: {fullPath}", fullPath);
        }

        var json = File.ReadAllText(fullPath, Encoding.UTF8);
        return JsonSerializer.Deserialize<GoldenCorpusSnapshot>(json, JsonOptions)
            ?? throw new InvalidOperationException($"Failed to deserialize golden corpus snapshot: {fullPath}");
    }

    public static void SaveSnapshot(GoldenCorpusSnapshot snapshot, string outPath)
    {
        var fullPath = System.IO.Path.GetFullPath(outPath);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, JsonSerializer.Serialize(snapshot, JsonOptions), new UTF8Encoding(false));
    }

    public static void SaveDiffReport(GoldenCorpusDiffReport report, string outPath)
    {
        var fullPath = System.IO.Path.GetFullPath(outPath);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, JsonSerializer.Serialize(report, JsonOptions), new UTF8Encoding(false));
    }

    public static GoldenCorpusSnapshot CaptureSnapshot(
        GoldenCorpusManifest manifest,
        string corpusRoot,
        IReadOnlyCollection<string>? onlyIds = null,
        string? profilesDir = null,
        string? shadersDir = null,
        Action<int, int, string>? progressCallback = null)
    {
        var fullRoot = System.IO.Path.GetFullPath(corpusRoot);
        var idFilter = onlyIds is { Count: > 0 }
            ? new HashSet<string>(onlyIds, StringComparer.OrdinalIgnoreCase)
            : null;

        var selectedEntries = manifest.Entries
            .Where(e => idFilter is null || idFilter.Contains(e.Id))
            .ToList();

        var profileSvc = string.IsNullOrWhiteSpace(profilesDir)
            ? new CharacterProfileService()
            : new CharacterProfileService(searchDirectories: [System.IO.Path.GetFullPath(profilesDir)]);

        // Warm profile cache once on main thread before parallel conversions.
        _ = profileSvc.LoadAllProfiles();

        var converter = new V4ConverterService(profileSvc, shadersDirectoryOverride: shadersDir);
        var results = new GoldenPackageFingerprint[selectedEntries.Count];
        var completed = 0;

        var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pbmm-v4-golden-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        var parallelOpts = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Math.Min(4, Environment.ProcessorCount), 1, 4)
        };

        try
        {
            Parallel.For(0, selectedEntries.Count, parallelOpts, idx =>
            {
                var entry = selectedEntries[idx];
                var doneNow = Interlocked.Increment(ref completed);
                progressCallback?.Invoke(doneNow, selectedEntries.Count, entry.Id);

                results[idx] = CaptureSingleEntry(entry, fullRoot, converter, tempDir, idx);
            });
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try
                {
                    Directory.Delete(tempDir, recursive: true);
                }
                catch (IOException)
                {
                    // Best-effort temp cleanup.
                }
            }
        }

        return new GoldenCorpusSnapshot(
            SchemaVersion: CurrentSchemaVersion,
            ManifestVersion: manifest.Version,
            CapturedAtUtc: DateTimeOffset.UtcNow.ToString("O"),
            Packages: results.ToList());
    }

    private static GoldenPackageFingerprint CaptureSingleEntry(
        GoldenCorpusEntry entry,
        string corpusRoot,
        V4ConverterService converter,
        string tempDir,
        int index)
    {
        var normalizedRel = entry.Path.Replace('/', System.IO.Path.DirectorySeparatorChar)
            .Replace('\\', System.IO.Path.DirectorySeparatorChar);
        var sourcePath = System.IO.Path.IsPathRooted(normalizedRel)
            ? normalizedRel
            : System.IO.Path.Combine(corpusRoot, normalizedRel);

        if (!File.Exists(sourcePath) && !Directory.Exists(sourcePath))
        {
            return new GoldenPackageFingerprint(
                Id: entry.Id,
                Category: entry.Category,
                RelativePath: entry.Path,
                ExpectedOutcome: entry.ExpectedOutcome,
                SourceExists: false,
                Success: false,
                Message: $"Source mod not found: {sourcePath}",
                MatchedCharacterId: null,
                MatchedSkinId: null,
                MatchedMeshCount: 0,
                UnmatchedMeshCount: 0,
                ErrorCount: 1,
                WarningCount: 0,
                LiveResourceCount: 0,
                TotalAssetFileCount: 0,
                AssetFileCountsByExt: new Dictionary<string, int>(),
                PreSkinSectionCount: 0,
                PresentSectionCount: 0,
                KeySectionCount: 0,
                BlockingReasons: [$"Source mod not found: {sourcePath}"],
                DrawFingerprints: []);
        }

        var outZip = System.IO.Path.Combine(tempDir, $"golden_{index:D3}_{SanitizeFileToken(entry.Id)}.zip");
        try
        {
            var convRes = converter.ConvertToDx12Zip(
                sourcePath,
                outZip,
                new AutoConvertOptions(
                    EngineVersion: ConverterEngineVersion.V4,
                    EnableProfileAutoLearn: false));

            var blocking = convRes.Preflight?.BlockingReasons?.ToList() ?? [];
            var matchedChar = convRes.MatchedSkin?.CharacterId ?? convRes.Preflight?.MatchedSkin?.CharacterId;
            var matchedSkin = convRes.MatchedSkin?.SkinId ?? convRes.Preflight?.MatchedSkin?.SkinId;
            var matchedMeshes = convRes.Preflight?.MatchedMeshCount ?? 0;
            var unmatchedMeshes = convRes.Preflight?.UnmatchedMeshCount ?? 0;
            var errorCount = convRes.Diagnostics?.ErrorCount ?? (convRes.Success ? 0 : 1);
            var warningCount = convRes.Diagnostics?.WarningCount ?? (convRes.Warnings?.Count ?? 0);

            if (!convRes.Success || !File.Exists(outZip))
            {
                // ExpectedBlocked entries are valid non-zero-mesh/non-convertible results.
                if (IsExpectedBlocked(entry.ExpectedOutcome))
                {
                    errorCount = convRes.Diagnostics?.ErrorCount ?? 0;
                }

                return new GoldenPackageFingerprint(
                    Id: entry.Id,
                    Category: entry.Category,
                    RelativePath: entry.Path,
                    ExpectedOutcome: entry.ExpectedOutcome,
                    SourceExists: true,
                    Success: convRes.Success,
                    Message: convRes.Message,
                    MatchedCharacterId: matchedChar,
                    MatchedSkinId: matchedSkin,
                    MatchedMeshCount: matchedMeshes,
                    UnmatchedMeshCount: unmatchedMeshes,
                    ErrorCount: errorCount,
                    WarningCount: warningCount,
                    LiveResourceCount: 0,
                    TotalAssetFileCount: 0,
                    AssetFileCountsByExt: new Dictionary<string, int>(),
                    PreSkinSectionCount: 0,
                    PresentSectionCount: 0,
                    KeySectionCount: 0,
                    BlockingReasons: blocking,
                    DrawFingerprints: []);
            }

            var pkgFp = ExtractPackageFingerprint(
                outZip,
                id: entry.Id,
                category: entry.Category,
                relativePath: entry.Path,
                expectedOutcome: entry.ExpectedOutcome,
                success: convRes.Success,
                message: convRes.Message,
                matchedCharacterId: matchedChar,
                matchedSkinId: matchedSkin,
                matchedMeshCount: matchedMeshes,
                unmatchedMeshCount: unmatchedMeshes,
                errorCount: errorCount,
                warningCount: warningCount,
                blockingReasons: blocking);

            return pkgFp;
        }
        catch (Exception ex)
        {
            return new GoldenPackageFingerprint(
                Id: entry.Id,
                Category: entry.Category,
                RelativePath: entry.Path,
                ExpectedOutcome: entry.ExpectedOutcome,
                SourceExists: true,
                Success: false,
                Message: $"{ex.GetType().Name}: {ex.Message}",
                MatchedCharacterId: null,
                MatchedSkinId: null,
                MatchedMeshCount: 0,
                UnmatchedMeshCount: 0,
                ErrorCount: 1,
                WarningCount: 0,
                LiveResourceCount: 0,
                TotalAssetFileCount: 0,
                AssetFileCountsByExt: new Dictionary<string, int>(),
                PreSkinSectionCount: 0,
                PresentSectionCount: 0,
                KeySectionCount: 0,
                BlockingReasons: [$"{ex.GetType().Name}: {ex.Message}"],
                DrawFingerprints: []);
        }
        finally
        {
            if (File.Exists(outZip))
            {
                try
                {
                    File.Delete(outZip);
                }
                catch (IOException)
                {
                    // Best-effort cleanup.
                }
            }
        }
    }

    public static GoldenPackageFingerprint ExtractPackageFingerprint(
        string zipPath,
        string id = "pkg",
        string category = "",
        string relativePath = "",
        string expectedOutcome = "Success",
        bool success = true,
        string? message = null,
        string? matchedCharacterId = null,
        string? matchedSkinId = null,
        int matchedMeshCount = 0,
        int unmatchedMeshCount = 0,
        int errorCount = 0,
        int warningCount = 0,
        IReadOnlyList<string>? blockingReasons = null)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var entriesByPath = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        var assetCounts = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var totalAssets = 0;

        foreach (var e in zip.Entries)
        {
            if (string.IsNullOrEmpty(e.Name)) continue; // skip directory entries
            var normPath = e.FullName.Replace('\\', '/').TrimStart('/');
            entriesByPath[normPath] = e;

            var ext = System.IO.Path.GetExtension(e.Name).ToLowerInvariant();
            if (string.IsNullOrEmpty(ext)) ext = "(none)";
            assetCounts[ext] = assetCounts.GetValueOrDefault(ext) + 1;
            totalAssets++;
        }

        var entryIniPath = ResolveEntryIniPath(entriesByPath);
        var docs = new List<IniDocumentNode>();
        if (entryIniPath is not null)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            LoadIniWithIncludes(entriesByPath, entryIniPath, visited, docs);
        }

        return ExtractFingerprintFromDocuments(
            docs,
            id,
            category,
            relativePath,
            expectedOutcome,
            success,
            message,
            matchedCharacterId,
            matchedSkinId,
            matchedMeshCount,
            unmatchedMeshCount,
            errorCount,
            warningCount,
            totalAssets,
            assetCounts,
            blockingReasons ?? []);
    }

    public static GoldenPackageFingerprint ExtractFingerprintFromIniText(
        string iniText,
        string sourcePath = "port_v2.ini",
        string id = "pkg",
        string category = "",
        string expectedOutcome = "Success")
    {
        var doc = IniParser.Parse(iniText, sourcePath);
        return ExtractFingerprintFromDocuments(
            [doc],
            id,
            category,
            sourcePath,
            expectedOutcome,
            success: true,
            message: null,
            matchedCharacterId: null,
            matchedSkinId: null,
            matchedMeshCount: 0,
            unmatchedMeshCount: 0,
            errorCount: 0,
            warningCount: 0,
            totalAssetFileCount: 0,
            assetFileCountsByExt: new Dictionary<string, int>(),
            blockingReasons: []);
    }

    public static GoldenPackageFingerprint ExtractFingerprintFromDocuments(
        IReadOnlyList<IniDocumentNode> docs,
        string id,
        string category,
        string relativePath,
        string expectedOutcome,
        bool success,
        string? message,
        string? matchedCharacterId,
        string? matchedSkinId,
        int matchedMeshCount,
        int unmatchedMeshCount,
        int errorCount,
        int warningCount,
        int totalAssetFileCount,
        IReadOnlyDictionary<string, int> assetFileCountsByExt,
        IReadOnlyList<string> blockingReasons)
    {
        var allSections = docs.SelectMany(d => d.Sections).ToList();
        var commandListsByName = new Dictionary<string, List<IniSectionNode>>(StringComparer.OrdinalIgnoreCase);

        var liveResourceCount = 0;
        var preSkinCount = 0;
        var presentCount = 0;
        var keyCount = 0;

        foreach (var sec in allSections)
        {
            switch (sec.Kind)
            {
                case IniSectionKind.Resource:
                    liveResourceCount++;
                    break;
                case IniSectionKind.Present:
                    presentCount++;
                    break;
                case IniSectionKind.Key:
                    keyCount++;
                    break;
                case IniSectionKind.CommandList:
                    if (!commandListsByName.TryGetValue(sec.Name, out var list))
                    {
                        list = [];
                        commandListsByName[sec.Name] = list;
                    }
                    list.Add(sec);
                    if (sec.Name.StartsWith("CommandList_PreSkin_", StringComparison.OrdinalIgnoreCase))
                    {
                        preSkinCount++;
                    }
                    break;
                case IniSectionKind.TextureOverride:
                    if (sec.Name.StartsWith("TextureOverride_PreSkin_", StringComparison.OrdinalIgnoreCase))
                    {
                        preSkinCount++;
                    }
                    break;
            }
        }

        var drawSections = allSections
            .Where(s => IsDrawSection(s, commandListsByName))
            .ToList();

        var sectionNameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var drawFingerprints = new List<DrawSectionFingerprint>(drawSections.Count);

        foreach (var drawSec in drawSections)
        {
            var occurrence = sectionNameCounts.GetValueOrDefault(drawSec.Name) + 1;
            sectionNameCounts[drawSec.Name] = occurrence;
            var sectionKey = occurrence == 1 ? drawSec.Name : $"{drawSec.Name}#{occurrence}";

            var state = new WalkState();
            var events = new List<DrawSemanticEvent>();
            var conditionStack = new List<string>();
            var activeCallStack = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { drawSec.Name };

            WalkStatements(
                drawSec.Statements,
                state,
                conditionStack,
                commandListsByName,
                activeCallStack,
                events);

            var sha = ComputeEventsSha256(events);
            drawFingerprints.Add(new DrawSectionFingerprint(
                SectionKey: sectionKey,
                SourceSectionName: drawSec.Name,
                EventCount: events.Count,
                Sha256: sha,
                Events: events));
        }

        // Order deterministically by section key so harmless section emission shuffling doesn't cause false diffs,
        // while every Draw section's internal event order remains strictly ordered.
        var sortedDrawFingerprints = drawFingerprints
            .OrderBy(d => d.SectionKey, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new GoldenPackageFingerprint(
            Id: id,
            Category: category,
            RelativePath: relativePath,
            ExpectedOutcome: expectedOutcome,
            SourceExists: true,
            Success: success,
            Message: message,
            MatchedCharacterId: matchedCharacterId,
            MatchedSkinId: matchedSkinId,
            MatchedMeshCount: matchedMeshCount,
            UnmatchedMeshCount: unmatchedMeshCount,
            ErrorCount: errorCount,
            WarningCount: warningCount,
            LiveResourceCount: liveResourceCount,
            TotalAssetFileCount: totalAssetFileCount,
            AssetFileCountsByExt: assetFileCountsByExt,
            PreSkinSectionCount: preSkinCount,
            PresentSectionCount: presentCount,
            KeySectionCount: keyCount,
            BlockingReasons: blockingReasons,
            DrawFingerprints: sortedDrawFingerprints);
    }

    public static GoldenCorpusDiffReport CompareSnapshots(
        GoldenCorpusSnapshot baseline,
        GoldenCorpusSnapshot current,
        bool strictWarnings = false,
        IReadOnlyCollection<string>? onlyIds = null)
    {
        var idFilter = onlyIds is { Count: > 0 }
            ? new HashSet<string>(onlyIds, StringComparer.OrdinalIgnoreCase)
            : null;

        var baseById = baseline.Packages
            .Where(p => idFilter is null || idFilter.Contains(p.Id))
            .ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var currById = current.Packages
            .Where(p => idFilter is null || idFilter.Contains(p.Id))
            .ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

        var allIds = baseById.Keys.Union(currById.Keys, StringComparer.OrdinalIgnoreCase)
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var regressions = new List<GoldenDiffFinding>();
        var warnings = new List<GoldenDiffFinding>();
        var exactMatches = 0;

        foreach (var id in allIds)
        {
            var hasBase = baseById.TryGetValue(id, out var b);
            var hasCurr = currById.TryGetValue(id, out var c);

            if (hasBase && !hasCurr)
            {
                regressions.Add(new GoldenDiffFinding(
                    id, "regression", "MISSING_IN_CURRENT",
                    $"Package '{id}' exists in baseline but is missing from current snapshot."));
                continue;
            }

            if (!hasBase && hasCurr)
            {
                warnings.Add(new GoldenDiffFinding(
                    id, "warning", "NEW_IN_CURRENT",
                    $"Package '{id}' is new in current snapshot (not present in baseline)."));
                continue;
            }

            var pkgRegStart = regressions.Count;
            var pkgWarnStart = warnings.Count;

            if (!c!.SourceExists)
            {
                regressions.Add(new GoldenDiffFinding(
                    id, "regression", "SOURCE_MISSING",
                    $"Source mod not found: {c.RelativePath}"));
                continue;
            }

            var expectBlocked = IsExpectedBlocked(b!.ExpectedOutcome) || IsExpectedBlocked(c.ExpectedOutcome);
            if (expectBlocked && !b.Success && !c.Success)
            {
                if (c.ErrorCount > b.ErrorCount)
                {
                    regressions.Add(new GoldenDiffFinding(
                        id, "regression", "ERROR_COUNT_INCREASED",
                        $"ExpectedBlocked package errorCount increased: {b.ErrorCount} -> {c.ErrorCount}."));
                }
                else
                {
                    exactMatches++;
                }
                continue;
            }

            if (b.Success && !c.Success)
            {
                regressions.Add(new GoldenDiffFinding(
                    id, "regression", "SUCCESS_REGRESSION",
                    $"Conversion regressed from Success=true to Success=false: {c.Message}"));
            }

            if (c.ErrorCount > b.ErrorCount)
            {
                regressions.Add(new GoldenDiffFinding(
                    id, "regression", "ERROR_COUNT_INCREASED",
                    $"Diagnostic errorCount increased: {b.ErrorCount} -> {c.ErrorCount}."));
            }

            if (c.MatchedMeshCount < b.MatchedMeshCount)
            {
                regressions.Add(new GoldenDiffFinding(
                    id, "regression", "MESH_COUNT_DROPPED",
                    $"matchedMeshCount dropped: {b.MatchedMeshCount} -> {c.MatchedMeshCount}."));
            }

            if (c.WarningCount > b.WarningCount)
            {
                AddWarningOrRegression(
                    warnings, regressions, strictWarnings, id,
                    "WARNING_COUNT_INCREASED",
                    $"warningCount increased: {b.WarningCount} -> {c.WarningCount}.");
            }

            if (c.LiveResourceCount != b.LiveResourceCount)
            {
                AddWarningOrRegression(
                    warnings, regressions, strictWarnings, id,
                    "LIVE_RESOURCE_COUNT_CHANGED",
                    $"liveResourceCount changed: {b.LiveResourceCount} -> {c.LiveResourceCount}.");
            }

            if (c.PreSkinSectionCount != b.PreSkinSectionCount)
            {
                AddWarningOrRegression(
                    warnings, regressions, strictWarnings, id,
                    "PRESKIN_COUNT_CHANGED",
                    $"preSkinSectionCount changed: {b.PreSkinSectionCount} -> {c.PreSkinSectionCount}.");
            }

            if (c.PresentSectionCount != b.PresentSectionCount)
            {
                AddWarningOrRegression(
                    warnings, regressions, strictWarnings, id,
                    "PRESENT_COUNT_CHANGED",
                    $"presentSectionCount changed: {b.PresentSectionCount} -> {c.PresentSectionCount}.");
            }

            if (c.KeySectionCount != b.KeySectionCount)
            {
                AddWarningOrRegression(
                    warnings, regressions, strictWarnings, id,
                    "KEY_COUNT_CHANGED",
                    $"keySectionCount changed: {b.KeySectionCount} -> {c.KeySectionCount}.");
            }

            CompareDrawFingerprints(id, b.DrawFingerprints, c.DrawFingerprints, regressions);

            if (regressions.Count == pkgRegStart && warnings.Count == pkgWarnStart)
            {
                exactMatches++;
            }
        }

        var passed = regressions.Count == 0;
        return new GoldenCorpusDiffReport(
            Passed: passed,
            StrictWarnings: strictWarnings,
            TotalCompared: allIds.Count,
            ExactMatchCount: exactMatches,
            RegressionCount: regressions.Count,
            WarningCount: warnings.Count,
            Regressions: regressions,
            Warnings: warnings);
    }

    private static void AddWarningOrRegression(
        List<GoldenDiffFinding> warnings,
        List<GoldenDiffFinding> regressions,
        bool strictWarnings,
        string id,
        string code,
        string message)
    {
        if (strictWarnings)
        {
            regressions.Add(new GoldenDiffFinding(id, "regression", code, message));
        }
        else
        {
            warnings.Add(new GoldenDiffFinding(id, "warning", code, message));
        }
    }

    private static void CompareDrawFingerprints(
        string id,
        IReadOnlyList<DrawSectionFingerprint> baseDraws,
        IReadOnlyList<DrawSectionFingerprint> currDraws,
        List<GoldenDiffFinding> regressions)
    {
        var baseMap = baseDraws.ToDictionary(d => d.SectionKey, StringComparer.OrdinalIgnoreCase);
        var currMap = currDraws.ToDictionary(d => d.SectionKey, StringComparer.OrdinalIgnoreCase);

        var allKeys = baseMap.Keys.Union(currMap.Keys, StringComparer.OrdinalIgnoreCase)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var key in allKeys)
        {
            var hasBase = baseMap.TryGetValue(key, out var bd);
            var hasCurr = currMap.TryGetValue(key, out var cd);

            if (hasBase && !hasCurr)
            {
                regressions.Add(new GoldenDiffFinding(
                    id, "regression", "DRAW_SECTION_REMOVED",
                    $"Draw section '[{key}]' was removed (baseline had {bd!.EventCount} events).",
                    SectionKey: key));
                continue;
            }

            if (!hasBase && hasCurr)
            {
                regressions.Add(new GoldenDiffFinding(
                    id, "regression", "DRAW_SECTION_ADDED",
                    $"Draw section '[{key}]' was added (current has {cd!.EventCount} events).",
                    SectionKey: key));
                continue;
            }

            if (string.Equals(bd!.Sha256, cd!.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var minLen = Math.Min(bd.Events.Count, cd.Events.Count);
            var divergeIdx = minLen;
            for (var i = 0; i < minLen; i++)
            {
                if (!EventsEqual(bd.Events[i], cd.Events[i]))
                {
                    divergeIdx = i;
                    break;
                }
            }

            var baseSummary = divergeIdx < bd.Events.Count ? FormatEventSummary(bd.Events[divergeIdx]) : "<EOF>";
            var currSummary = divergeIdx < cd.Events.Count ? FormatEventSummary(cd.Events[divergeIdx]) : "<EOF>";

            var detail = divergeIdx < minLen
                ? DescribeEventDifference(bd.Events[divergeIdx], cd.Events[divergeIdx])
                : $"Event count changed: {bd.Events.Count} -> {cd.Events.Count}.";

            regressions.Add(new GoldenDiffFinding(
                id,
                "regression",
                "DRAW_EVENT_STREAM_MISMATCH",
                $"Draw section '[{key}]' diverged at event[{divergeIdx}]: {detail}",
                SectionKey: key,
                FirstDivergingEventIndex: divergeIdx,
                BaselineEventSummary: baseSummary,
                CurrentEventSummary: currSummary));
        }
    }

    private static bool EventsEqual(DrawSemanticEvent a, DrawSemanticEvent b)
    {
        if (!string.Equals(a.Kind, b.Kind, StringComparison.Ordinal)
            || !string.Equals(a.ConditionPath, b.ConditionPath, StringComparison.Ordinal)
            || !string.Equals(a.ActiveIb, b.ActiveIb, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(a.DrawArgs, b.DrawArgs, StringComparison.OrdinalIgnoreCase)
            || a.ActivePbBindings.Count != b.ActivePbBindings.Count)
        {
            return false;
        }

        foreach (var (k, v) in a.ActivePbBindings)
        {
            if (!b.ActivePbBindings.TryGetValue(k, out var bv)
                || !string.Equals(v, bv, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static string DescribeEventDifference(DrawSemanticEvent a, DrawSemanticEvent b)
    {
        var diffs = new List<string>();
        if (!string.Equals(a.Kind, b.Kind, StringComparison.Ordinal))
        {
            diffs.Add($"kind {a.Kind} -> {b.Kind}");
        }
        if (!string.Equals(a.ConditionPath, b.ConditionPath, StringComparison.Ordinal))
        {
            diffs.Add($"condition '{a.ConditionPath}' -> '{b.ConditionPath}'");
        }
        if (!string.Equals(a.ActiveIb, b.ActiveIb, StringComparison.OrdinalIgnoreCase))
        {
            diffs.Add($"ib '{a.ActiveIb ?? "null"}' -> '{b.ActiveIb ?? "null"}'");
        }
        if (!string.Equals(a.DrawArgs, b.DrawArgs, StringComparison.OrdinalIgnoreCase))
        {
            diffs.Add($"drawArgs '{a.DrawArgs ?? ""}' -> '{b.DrawArgs ?? ""}'");
        }

        var allKeys = a.ActivePbBindings.Keys.Union(b.ActivePbBindings.Keys, StringComparer.OrdinalIgnoreCase)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase);
        foreach (var k in allKeys)
        {
            a.ActivePbBindings.TryGetValue(k, out var av);
            b.ActivePbBindings.TryGetValue(k, out var bv);
            if (!string.Equals(av, bv, StringComparison.OrdinalIgnoreCase))
            {
                diffs.Add($"{k}: '{av ?? "<unset>"}' -> '{bv ?? "<unset>"}'");
            }
        }

        return diffs.Count > 0 ? string.Join("; ", diffs) : "Canonical representation changed";
    }

    private static string FormatEventSummary(DrawSemanticEvent e)
    {
        var sb = new StringBuilder();
        sb.Append(e.Kind);
        if (!string.IsNullOrEmpty(e.ConditionPath))
        {
            sb.Append($" [{e.ConditionPath}]");
        }
        if (!string.IsNullOrEmpty(e.ActiveIb))
        {
            sb.Append($" ib={e.ActiveIb}");
        }
        if (!string.IsNullOrEmpty(e.DrawArgs))
        {
            sb.Append($" args={e.DrawArgs}");
        }
        if (e.ActivePbBindings.Count > 0)
        {
            var bindings = string.Join(", ", e.ActivePbBindings
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => $"{kv.Key}={kv.Value}"));
            sb.Append($" {{{bindings}}}");
        }
        return sb.ToString();
    }

    private static string? ResolveEntryIniPath(IReadOnlyDictionary<string, ZipArchiveEntry> entriesByPath)
    {
        var manifestEntry = entriesByPath.Keys
            .Where(p => System.IO.Path.GetFileName(p).Equals("dx12-mod.json", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.Count(ch => ch == '/'))
            .FirstOrDefault();

        if (manifestEntry is not null)
        {
            try
            {
                using var sr = new StreamReader(entriesByPath[manifestEntry].Open(), Encoding.UTF8);
                using var doc = JsonDocument.Parse(sr.ReadToEnd());
                if (doc.RootElement.TryGetProperty("entry", out var entryEl)
                    && entryEl.ValueKind == JsonValueKind.String)
                {
                    var rel = entryEl.GetString()!.Replace('\\', '/').TrimStart('/');
                    var parent = GetPosixParent(manifestEntry);
                    var combined = string.IsNullOrEmpty(parent) ? rel : $"{parent}/{rel}";
                    if (entriesByPath.ContainsKey(combined)) return combined;
                    if (entriesByPath.ContainsKey(rel)) return rel;
                }
            }
            catch (JsonException)
            {
                // Fall back to port_v2.ini discovery.
            }
        }

        return entriesByPath.Keys
            .Where(p => System.IO.Path.GetFileName(p).Equals("port_v2.ini", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.Count(ch => ch == '/'))
            .FirstOrDefault();
    }

    private static void LoadIniWithIncludes(
        IReadOnlyDictionary<string, ZipArchiveEntry> entriesByPath,
        string iniPath,
        HashSet<string> visited,
        List<IniDocumentNode> docs)
    {
        var norm = iniPath.Replace('\\', '/').TrimStart('/');
        if (!visited.Add(norm) || !entriesByPath.TryGetValue(norm, out var zipEntry))
        {
            return;
        }

        string text;
        using (var sr = new StreamReader(zipEntry.Open(), Encoding.UTF8))
        {
            text = sr.ReadToEnd();
        }

        var doc = IniParser.Parse(text, norm);
        docs.Add(doc);

        var parentDir = GetPosixParent(norm);
        foreach (var sec in doc.Sections.Where(s => s.Kind == IniSectionKind.Include))
        {
            foreach (var stmt in sec.Statements)
            {
                if (stmt is IniAssignmentStmt a
                    && a.LeftTarget.Equals("include", StringComparison.OrdinalIgnoreCase))
                {
                    var rawTarget = a.RightRawValue.Trim().Replace('\\', '/');
                    if (string.IsNullOrEmpty(rawTarget)) continue;
                    var combined = string.IsNullOrEmpty(parentDir) ? rawTarget : $"{parentDir}/{rawTarget}";
                    combined = NormalizePosixPath(combined);
                    if (entriesByPath.ContainsKey(combined))
                    {
                        LoadIniWithIncludes(entriesByPath, combined, visited, docs);
                    }
                    else if (entriesByPath.ContainsKey(rawTarget))
                    {
                        LoadIniWithIncludes(entriesByPath, rawTarget, visited, docs);
                    }
                }
            }
        }
    }

    private static bool IsDrawSection(
        IniSectionNode sec,
        IReadOnlyDictionary<string, List<IniSectionNode>> commandListsByName)
    {
        if (sec.Kind != IniSectionKind.TextureOverride)
        {
            return false;
        }

        if (sec.Name.StartsWith("TextureOverride_PreSkin_", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (sec.Name.EndsWith("Draw", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { sec.Name };
        return ContainsDrawSemantics(sec.Statements, commandListsByName, visited);
    }

    private static bool ContainsDrawSemantics(
        IReadOnlyList<IniStmtNode> stmts,
        IReadOnlyDictionary<string, List<IniSectionNode>> commandListsByName,
        HashSet<string> visited)
    {
        foreach (var stmt in stmts)
        {
            switch (stmt)
            {
                case IniDrawStmt:
                    return true;
                case IniAssignmentStmt a:
                    if (a.LeftTarget.Equals("ib", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                    break;
                case IniRunStmt r:
                    if (ClassifyTerminalCommandList(r.TargetSection) is not null)
                    {
                        return true;
                    }
                    if (commandListsByName.TryGetValue(r.TargetSection, out var targets)
                        && visited.Add(r.TargetSection))
                    {
                        foreach (var t in targets)
                        {
                            if (ContainsDrawSemantics(t.Statements, commandListsByName, visited))
                            {
                                return true;
                            }
                        }
                    }
                    break;
            }
        }

        foreach (var stmt in stmts)
        {
            if (stmt is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    if (ContainsDrawSemantics(br.Body, commandListsByName, visited))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private sealed class WalkState
    {
        public SortedDictionary<string, string> PbBindings { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? ActiveIb { get; set; }

        public WalkState Clone()
        {
            var copy = new WalkState { ActiveIb = ActiveIb };
            foreach (var (k, v) in PbBindings)
            {
                copy.PbBindings[k] = v;
            }
            return copy;
        }
    }

    private static void WalkStatements(
        IReadOnlyList<IniStmtNode> stmts,
        WalkState state,
        List<string> conditionStack,
        IReadOnlyDictionary<string, List<IniSectionNode>> commandListsByName,
        HashSet<string> activeCallStack,
        List<DrawSemanticEvent> events)
    {
        foreach (var stmt in stmts)
        {
            switch (stmt)
            {
                case IniAssignmentStmt a:
                    HandleAssignment(a, state, conditionStack, events);
                    break;

                case IniRunStmt r:
                    var terminalKind = ClassifyTerminalCommandList(r.TargetSection);
                    if (terminalKind is not null)
                    {
                        events.Add(CreateEvent(terminalKind, conditionStack, state, drawArgs: null));
                    }
                    else if (commandListsByName.TryGetValue(r.TargetSection, out var targets)
                             && activeCallStack.Add(r.TargetSection))
                    {
                        try
                        {
                            foreach (var t in targets)
                            {
                                WalkStatements(t.Statements, state, conditionStack, commandListsByName, activeCallStack, events);
                            }
                        }
                        finally
                        {
                            activeCallStack.Remove(r.TargetSection);
                        }
                    }
                    break;

                case IniDrawStmt d:
                    var phasePrefix = d.Phase == IniStmtPhase.Normal ? string.Empty : $"{d.Phase.ToString().ToLowerInvariant()} ";
                    var normArgs = NormalizeToken(d.ArgumentsRaw);
                    var drawArgs = $"{phasePrefix}{d.DrawCommand.ToLowerInvariant()}:{normArgs}";
                    events.Add(CreateEvent("Draw", conditionStack, state, drawArgs));
                    break;

                case IniIfChainStmt ic:
                    WalkIfChain(ic, state, conditionStack, commandListsByName, activeCallStack, events);
                    break;
            }
        }
    }

    private static void HandleAssignment(
        IniAssignmentStmt a,
        WalkState state,
        List<string> conditionStack,
        List<DrawSemanticEvent> events)
    {
        var left = a.LeftTarget.Trim();
        var right = NormalizeRightValue(a.RightRawValue);

        if (left.Equals("ib", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.Equals(state.ActiveIb, right, StringComparison.OrdinalIgnoreCase))
            {
                state.ActiveIb = right;
                events.Add(CreateEvent("IbBind", conditionStack, state, drawArgs: null));
            }
            return;
        }

        if (left.StartsWith(@"Resource\PB\", StringComparison.OrdinalIgnoreCase)
            || left.Equals(Dx12ModService.SharedCensorHintVarName, StringComparison.OrdinalIgnoreCase)
            || left.Equals("$pb_censor_hint", StringComparison.OrdinalIgnoreCase))
        {
            var canonicalKey = left.StartsWith(@"Resource\PB\", StringComparison.OrdinalIgnoreCase)
                ? @"Resource\PB\" + left[@"Resource\PB\".Length..]
                : Dx12ModService.SharedCensorHintVarName;
            state.PbBindings[canonicalKey] = right;
        }
    }

    private static void WalkIfChain(
        IniIfChainStmt ic,
        WalkState entryState,
        List<string> conditionStack,
        IReadOnlyDictionary<string, List<IniSectionNode>> commandListsByName,
        HashSet<string> activeCallStack,
        List<DrawSemanticEvent> events)
    {
        var branchExitStates = new List<WalkState>(ic.Branches.Count);
        var hasElse = false;

        for (var i = 0; i < ic.Branches.Count; i++)
        {
            var br = ic.Branches[i];
            string label;
            if (br.ConditionRaw is null)
            {
                hasElse = true;
                label = "ELSE";
            }
            else
            {
                var cond = NormalizeToken(br.ConditionRaw);
                label = i == 0 ? $"IF({cond})" : $"ELIF({cond})";
            }

            var branchState = entryState.Clone();
            conditionStack.Add(label);
            try
            {
                WalkStatements(br.Body, branchState, conditionStack, commandListsByName, activeCallStack, events);
            }
            finally
            {
                conditionStack.RemoveAt(conditionStack.Count - 1);
            }
            branchExitStates.Add(branchState);
        }

        MergeIfExitStates(entryState, branchExitStates, hasElse);
    }

    private static void MergeIfExitStates(
        WalkState targetState,
        IReadOnlyList<WalkState> branchExitStates,
        bool hasElse)
    {
        if (branchExitStates.Count == 0)
        {
            return;
        }

        var possibleSources = new List<WalkState>(branchExitStates.Count + 1);
        if (!hasElse)
        {
            possibleSources.Add(targetState.Clone());
        }
        possibleSources.AddRange(branchExitStates);

        // Merge Resource\PB\* / $\PB\censor_hint bindings so un-restored branch mutations surface as MAYBE(a|b)
        // on subsequent fallthrough draws instead of being silently hidden.
        var allKeys = possibleSources
            .SelectMany(s => s.PbBindings.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();

        targetState.PbBindings.Clear();
        foreach (var key in allKeys)
        {
            var distinctVals = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var src in possibleSources)
            {
                if (src.PbBindings.TryGetValue(key, out var val))
                {
                    ExpandMaybeValues(val, distinctVals);
                }
                else
                {
                    distinctVals.Add("<unset>");
                }
            }

            if (distinctVals.Count == 1)
            {
                var only = distinctVals.First();
                if (!string.Equals(only, "<unset>", StringComparison.OrdinalIgnoreCase))
                {
                    targetState.PbBindings[key] = only;
                }
            }
            else if (distinctVals.Count > 1)
            {
                targetState.PbBindings[key] = "MAYBE(" + string.Join("|", distinctVals) + ")";
            }
        }

        var distinctIbs = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var src in possibleSources)
        {
            if (string.IsNullOrEmpty(src.ActiveIb))
            {
                distinctIbs.Add("<unset>");
            }
            else
            {
                ExpandMaybeValues(src.ActiveIb, distinctIbs);
            }
        }

        if (distinctIbs.Count == 1)
        {
            var only = distinctIbs.First();
            targetState.ActiveIb = string.Equals(only, "<unset>", StringComparison.OrdinalIgnoreCase) ? null : only;
        }
        else if (distinctIbs.Count > 1)
        {
            targetState.ActiveIb = "MAYBE(" + string.Join("|", distinctIbs) + ")";
        }
    }

    private static void ExpandMaybeValues(string raw, SortedSet<string> sink)
    {
        if (raw.StartsWith("MAYBE(", StringComparison.Ordinal) && raw.EndsWith(')'))
        {
            var inner = raw[6..^1];
            foreach (var part in inner.Split('|', StringSplitOptions.RemoveEmptyEntries))
            {
                sink.Add(part);
            }
            return;
        }
        sink.Add(raw);
    }

    private static string? ClassifyTerminalCommandList(string targetSection)
    {
        var t = targetSection.Trim();
        if (t.Equals(@"CommandList\PB\SetTextures", StringComparison.OrdinalIgnoreCase))
        {
            return "SetTextures";
        }
        if (t.Equals(@"CommandList\PB\TTLDraw", StringComparison.OrdinalIgnoreCase))
        {
            return "TTLDraw";
        }
        if (TerminalPbCommandLists.Contains(t)
            || t.StartsWith(@"CommandList\RabbitFX\", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith(@"CommandList\PB\RFX", StringComparison.OrdinalIgnoreCase)
            || t.EndsWith("RFXDraw", StringComparison.OrdinalIgnoreCase))
        {
            return "RfxDraw";
        }
        return null;
    }

    private static DrawSemanticEvent CreateEvent(
        string kind,
        IReadOnlyList<string> conditionStack,
        WalkState state,
        string? drawArgs)
    {
        var condPath = conditionStack.Count == 0 ? string.Empty : string.Join(" > ", conditionStack);
        var bindingsSnapshot = new SortedDictionary<string, string>(state.PbBindings, StringComparer.OrdinalIgnoreCase);
        return new DrawSemanticEvent(
            Kind: kind,
            ConditionPath: condPath,
            ActiveIb: state.ActiveIb,
            DrawArgs: drawArgs,
            ActivePbBindings: bindingsSnapshot);
    }

    private static string ComputeEventsSha256(IReadOnlyList<DrawSemanticEvent> events)
    {
        var canonical = JsonSerializer.Serialize(events, CanonicalJsonOptions);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string NormalizeRightValue(string raw)
    {
        var trimmed = MultiWhitespaceRegex.Replace(raw.Trim(), " ");
        trimmed = RefPrefixRegex.Replace(trimmed, string.Empty);
        return trimmed.Trim();
    }

    private static string NormalizeToken(string raw)
    {
        return MultiWhitespaceRegex.Replace(raw.Trim(), " ");
    }

    private static bool IsExpectedBlocked(string? expectedOutcome)
    {
        return string.Equals(expectedOutcome, "ExpectedBlocked", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetPosixParent(string posixPath)
    {
        var idx = posixPath.LastIndexOf('/');
        return idx <= 0 ? string.Empty : posixPath[..idx];
    }

    private static string NormalizePosixPath(string path)
    {
        var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>(parts.Length);
        foreach (var p in parts)
        {
            if (p == ".") continue;
            if (p == ".." && stack.Count > 0)
            {
                stack.RemoveAt(stack.Count - 1);
                continue;
            }
            stack.Add(p);
        }
        return string.Join('/', stack);
    }

    private static string SanitizeFileToken(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        }
        return sb.ToString();
    }
}
