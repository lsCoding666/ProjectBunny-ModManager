using System.Diagnostics;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Reflection;

namespace ProjectBunny.Core.Services.ConverterV4;

public sealed record V3V4PackageComparisonRecord(
    string SourcePath,
    string DisplayName,
    string OutcomeKind, // ParityMaintained | NewlyUnlockedByV4 | ImprovedMeshCoverageByV4 | ExpectedBlocked |AlreadyDx12 | UnexpectedRegression
    string V3Readiness,
    string V4Readiness,
    string? MatchedCharacterId,
    string? MatchedSkinId,
    int V3MatchedMeshCount,
    int V4MatchedMeshCount,
    bool V4ConversionAttempted,
    bool V4ConversionSucceeded,
    int V4DiagnosticErrorCount,
    string? Detail);

public sealed record V3V4CorpusComparisonReport(
    IReadOnlyList<string> ScannedRoots,
    int TotalPackagesScanned,
    int ParityMaintainedCount,
    int NewlyUnlockedByV4Count,
    int ImprovedMeshCoverageByV4Count,
    int ExpectedBlockedCount,
    int AlreadyDx12Count,
    int UnexpectedRegressionCount,
    int V4FullConversionsAttempted,
    int V4FullConversionsPassedZeroErrors,
    int V4FullConversionsFailed,
    long ElapsedMilliseconds,
    IReadOnlyList<V3V4PackageComparisonRecord> Packages);

public sealed record ModPackageCorpusRecord(
    string SourcePath,
    string DisplayName,
    bool OpenSucceeded,
    string? OpenError,
    int ActiveIniCount,
    int TotalSectionCount,
    int TotalStatementCount,
    int ShaderRegexSectionCount,
    int UnknownStatementCount,
    bool RoundTripIsomorphic,
    string? RoundTripMismatchDetail,
    IReadOnlyDictionary<string, int> DiagnosticCounts,
    IReadOnlyList<IniParseDiagnostic> SampleUnknownOrErrorDiagnostics,
    IReadOnlyList<ClassifiedCustomShaderInfo> ClassifiedShaders);

public sealed record CorpusAuditSummaryReport(
    IReadOnlyList<string> ScannedRoots,
    int TotalPackagesScanned,
    int PackagesOpenedOk,
    int PackagesFailedToOpen,
    int TotalActiveInisParsed,
    int TotalSectionsParsed,
    int TotalStatementsParsed,
    int TotalShaderRegexSections,
    int TotalUnknownStatements,
    int PackagesRoundTripPassed,
    int PackagesRoundTripFailed,
    bool DxcAvailable,
    string? DxcLoadedDirectory,
    int PortableShadersSm6Checked,
    int PortableShadersSm6Passed,
    int PortableShadersSm6Signed,
    int PortableShadersSm6Normalized,
    int PortableShadersSm6Failed,
    long ElapsedMilliseconds,
    IReadOnlyDictionary<string, int> AggregateDiagnosticCounts,
    IReadOnlyDictionary<string, int> AggregateShaderCategoryCounts,
    IReadOnlyList<ModPackageCorpusRecord> Packages);

public static class V4CorpusAuditService
{
    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".7z", ".rar"
    };

    public static List<string> DiscoverModPackages(IEnumerable<string> targetPaths, bool includeConvertedDx12 = false)
    {
        var discovered = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawTarget in targetPaths)
        {
            if (string.IsNullOrWhiteSpace(rawTarget)) continue;
            var full = Path.GetFullPath(rawTarget);

            if (File.Exists(full))
            {
                if (seen.Add(full)) discovered.Add(full);
                continue;
            }

            if (!Directory.Exists(full)) continue;

            // Check if target itself is a single unpacked mod directory containing an active .ini directly
            var directInis = Directory.EnumerateFiles(full, "*.ini", SearchOption.TopDirectoryOnly)
                .Where(f => !Path.GetFileName(f).Equals("d3dx.ini", StringComparison.OrdinalIgnoreCase)
                            && !Path.GetFileName(f).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (directInis.Count > 0)
            {
                if (seen.Add(full)) discovered.Add(full);
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(full, "*.*", SearchOption.AllDirectories)
                         .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                if (!ArchiveExtensions.Contains(Path.GetExtension(file))) continue;
                var fn = Path.GetFileName(file);
                if (!includeConvertedDx12
                    && (fn.Contains("-DX12-v3", StringComparison.OrdinalIgnoreCase)
                        || fn.Contains("-DX12-v4", StringComparison.OrdinalIgnoreCase)
                        || fn.Contains("_dx12", StringComparison.OrdinalIgnoreCase)
                        || fn.Equals("port-dx12-mods.skill.zip", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                if (seen.Add(file)) discovered.Add(file);
            }

            // Also discover unpacked mod subdirectories inside `寰呮祴璇昺od` / `ZZMI\Mods` that have no archive sibling
            foreach (var subDir in Directory.EnumerateDirectories(full, "*", SearchOption.TopDirectoryOnly)
                         .OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                var hasArchiveInside = Directory.EnumerateFiles(subDir, "*.*", SearchOption.AllDirectories)
                    .Any(f => ArchiveExtensions.Contains(Path.GetExtension(f)));
                if (hasArchiveInside) continue;

                var hasIniInside = Directory.EnumerateFiles(subDir, "*.ini", SearchOption.AllDirectories)
                    .Any(f => !Path.GetFileName(f).Equals("d3dx.ini", StringComparison.OrdinalIgnoreCase)
                              && !Path.GetFileName(f).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase));
                if (hasIniInside && seen.Add(subDir))
                {
                    discovered.Add(subDir);
                }
            }
        }

        return discovered;
    }

    public static CorpusAuditSummaryReport AuditCorpus(
        IEnumerable<string> targetPaths,
        bool includeConvertedDx12 = false,
        Action<int, int, string>? progressCallback = null)
    {
        var sw = Stopwatch.StartNew();
        var roots = targetPaths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(Path.GetFullPath).ToList();
        var packages = DiscoverModPackages(roots, includeConvertedDx12);

        var records = new List<ModPackageCorpusRecord>(packages.Count);
        var aggDiag = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var aggShaders = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        var openedOk = 0;
        var failedOpen = 0;
        var totalInis = 0;
        var totalSections = 0;
        var totalStmts = 0;
        var totalRegexSecs = 0;
        var totalUnknownStmts = 0;
        var rtPassed = 0;
        var rtFailed = 0;
        var sm6Checked = 0;
        var sm6Passed = 0;
        var sm6Signed = 0;
        var sm6Normalized = 0;
        var sm6Failed = 0;

        for (var idx = 0; idx < packages.Count; idx++)
        {
            var pkgPath = packages[idx];
            progressCallback?.Invoke(idx + 1, packages.Count, pkgPath);
            var rec = AuditSinglePackage(pkgPath);
            records.Add(rec);

            if (!rec.OpenSucceeded)
            {
                failedOpen++;
                continue;
            }

            openedOk++;
            totalInis += rec.ActiveIniCount;
            totalSections += rec.TotalSectionCount;
            totalStmts += rec.TotalStatementCount;
            totalRegexSecs += rec.ShaderRegexSectionCount;
            totalUnknownStmts += rec.UnknownStatementCount;
            if (rec.RoundTripIsomorphic) rtPassed++;
            else rtFailed++;

            foreach (var (code, cnt) in rec.DiagnosticCounts)
            {
                aggDiag[code] = aggDiag.GetValueOrDefault(code) + cnt;
            }

            foreach (var sh in rec.ClassifiedShaders)
            {
                var catKey = sh.Category.ToString();
                aggShaders[catKey] = aggShaders.GetValueOrDefault(catKey) + 1;
                if (sh.Sm6Checked)
                {
                    sm6Checked++;
                    if (sh.Sm6CompileSucceeded)
                    {
                        sm6Passed++;
                        if (sh.Sm6SignedDxil) sm6Signed++;
                        if (sh.Sm6UsedNormalization) sm6Normalized++;
                    }
                    else
                    {
                        sm6Failed++;
                    }
                }
            }
        }

        sw.Stop();
        return new CorpusAuditSummaryReport(
            ScannedRoots: roots,
            TotalPackagesScanned: packages.Count,
            PackagesOpenedOk: openedOk,
            PackagesFailedToOpen: failedOpen,
            TotalActiveInisParsed: totalInis,
            TotalSectionsParsed: totalSections,
            TotalStatementsParsed: totalStmts,
            TotalShaderRegexSections: totalRegexSecs,
            TotalUnknownStatements: totalUnknownStmts,
            PackagesRoundTripPassed: rtPassed,
            PackagesRoundTripFailed: rtFailed,
            DxcAvailable: DxcCompilerInterop.IsAvailable,
            DxcLoadedDirectory: DxcCompilerInterop.LoadedDxcDirectory,
            PortableShadersSm6Checked: sm6Checked,
            PortableShadersSm6Passed: sm6Passed,
            PortableShadersSm6Signed: sm6Signed,
            PortableShadersSm6Normalized: sm6Normalized,
            PortableShadersSm6Failed: sm6Failed,
            ElapsedMilliseconds: sw.ElapsedMilliseconds,
            AggregateDiagnosticCounts: aggDiag,
            AggregateShaderCategoryCounts: aggShaders,
            Packages: records);
    }

    public static ModPackageCorpusRecord AuditSinglePackage(string sourcePath)
    {
        var displayName = Path.GetFileName(sourcePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        ModSourceVfs vfs;
        try
        {
            vfs = ModSourceVfs.Open(sourcePath, iniOnly: true);
        }
        catch (Exception ex)
        {
            return new ModPackageCorpusRecord(
                sourcePath, displayName,
                OpenSucceeded: false,
                OpenError: ex.Message,
                ActiveIniCount: 0,
                TotalSectionCount: 0,
                TotalStatementCount: 0,
                ShaderRegexSectionCount: 0,
                UnknownStatementCount: 0,
                RoundTripIsomorphic: false,
                RoundTripMismatchDetail: null,
                DiagnosticCounts: new Dictionary<string, int>(),
                SampleUnknownOrErrorDiagnostics: [],
                ClassifiedShaders: []);
        }

        using (vfs)
        {
            try
            {
                var iniKeys = vfs.ListActiveIniPaths();
                var secCount = 0;
                var stmtCount = 0;
                var regexSecCount = 0;
                var unknownCount = 0;
                var allRoundTripOk = true;
                string? firstRtMismatch = null;

                var diagCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var sampleIssues = new List<IniParseDiagnostic>();
                var shaders = new List<ClassifiedCustomShaderInfo>();
                var stageCache = new Dictionary<(string VfsPath, HlslStageKind Stage), HlslStageReflection>();
                var sm6Cache = new Dictionary<(string VfsPath, HlslStageKind Stage), DxcSm6CompileResult>();

                // Pass 1: Parse all active INI files in the package so cross-file namespace flattening
                // and game-register capture taint propagation work across multi-INI packages.
                var parsedDocs = new List<(string IniKey, IniDocumentNode RawDoc)>(iniKeys.Count);
                foreach (var iniKey in iniKeys)
                {
                    if (!vfs.HasBytes(iniKey)) continue;
                    var text = D3dxIniParser.DecodeUtf8(vfs.ReadBytes(iniKey));
                    var doc1 = IniParser.Parse(text, iniKey);
                    parsedDocs.Add((iniKey, doc1));

                    secCount += doc1.Sections.Count;
                    foreach (var d in doc1.Diagnostics)
                    {
                        diagCounts[d.Code] = diagCounts.GetValueOrDefault(d.Code) + 1;
                        if ((d.Code == "AST_UNKNOWN_STATEMENT" || d.Code == "AST_EXPR_FALLBACK" || d.Severity == IniDiagnosticSeverity.Error)
                            && sampleIssues.Count < 15)
                        {
                            sampleIssues.Add(d);
                        }
                    }

                    // Gate A: AST Round-Trip structural isomorphism check (`Parse -> FormatDocument -> Parse`)
                    var formatted = IniParser.FormatDocument(doc1);
                    var doc2 = IniParser.Parse(formatted, iniKey);
                    if (!VerifyAstStructuralEquivalence(doc1, doc2, out var mismatch))
                    {
                        allRoundTripOk = false;
                        firstRtMismatch ??= $"{iniKey}: {mismatch}";
                    }
                }

                // Resolve namespaces across the package so cross-INI resource taint (`Resource\Ns\Orig = copy vs-t0`) resolves accurately.
                var nsResolved = NamespaceResolver.ResolveAndFlatten(parsedDocs.Select(p => p.RawDoc).ToList());
                var flowContext = HlslSemanticClassifier.CollectPackageFlowContext(nsResolved.FlattenedDocuments);

                for (var dIdx = 0; dIdx < parsedDocs.Count; dIdx++)
                {
                    var flatDoc = nsResolved.FlattenedDocuments[dIdx];
                    var rawDoc = parsedDocs[dIdx].RawDoc;

                    for (var sIdx = 0; sIdx < rawDoc.Sections.Count; sIdx++)
                    {
                        var rawSec = rawDoc.Sections[sIdx];
                        if (rawSec.Kind == IniSectionKind.ShaderRegex) regexSecCount++;
                        CountStatementsRecursive(rawSec.Statements, ref stmtCount, ref unknownCount);

                        if (rawSec.Kind == IniSectionKind.CustomShader && sIdx < flatDoc.Sections.Count)
                        {
                            var flatSec = flatDoc.Sections[sIdx];
                            var classified = HlslSemanticClassifier.TryClassifySection(
                                vfs,
                                flatDoc,
                                flatSec,
                                stageCache,
                                sm6Cache,
                                flowContext.TaintedGameResources,
                                verifySm6WithDxc: true,
                                flowContext: flowContext);
                            if (classified is not null)
                            {
                                // Preserve original unflattened section name for human readability in reports
                                shaders.Add(classified with { SectionName = rawSec.Name });
                            }
                        }
                    }
                }

                return new ModPackageCorpusRecord(
                    sourcePath,
                    displayName,
                    OpenSucceeded: true,
                    OpenError: null,
                    ActiveIniCount: iniKeys.Count,
                    TotalSectionCount: secCount,
                    TotalStatementCount: stmtCount,
                    ShaderRegexSectionCount: regexSecCount,
                    UnknownStatementCount: unknownCount,
                    RoundTripIsomorphic: allRoundTripOk,
                    RoundTripMismatchDetail: firstRtMismatch,
                    DiagnosticCounts: diagCounts,
                    SampleUnknownOrErrorDiagnostics: sampleIssues,
                    ClassifiedShaders: shaders);
            }
            catch (Exception ex)
            {
                return new ModPackageCorpusRecord(
                    sourcePath, displayName,
                    OpenSucceeded: false,
                    OpenError: $"AST/Reflection unhandled exception: {ex.GetType().Name}: {ex.Message}",
                    ActiveIniCount: 0,
                    TotalSectionCount: 0,
                    TotalStatementCount: 0,
                    ShaderRegexSectionCount: 0,
                    UnknownStatementCount: 0,
                    RoundTripIsomorphic: false,
                    RoundTripMismatchDetail: null,
                    DiagnosticCounts: new Dictionary<string, int>(),
                    SampleUnknownOrErrorDiagnostics: [],
                    ClassifiedShaders: []);
            }
        }
    }

    private static void CountStatementsRecursive(IReadOnlyList<IniStmtNode> stmts, ref int total, ref int unknown)
    {
        foreach (var s in stmts)
        {
            total++;
            if (s is IniUnknownStmt) unknown++;
            else if (s is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    CountStatementsRecursive(br.Body, ref total, ref unknown);
                }
            }
        }
    }

    public static bool VerifyAstStructuralEquivalence(IniDocumentNode a, IniDocumentNode b, out string? mismatch)
    {
        mismatch = null;
        if (!string.Equals(a.DeclaredNamespace, b.DeclaredNamespace, StringComparison.OrdinalIgnoreCase))
        {
            mismatch = $"Namespace mismatch: '{a.DeclaredNamespace}' vs '{b.DeclaredNamespace}'";
            return false;
        }

        if (a.Sections.Count != b.Sections.Count)
        {
            mismatch = $"Section count mismatch: {a.Sections.Count} vs {b.Sections.Count}";
            return false;
        }

        for (var i = 0; i < a.Sections.Count; i++)
        {
            var sa = a.Sections[i];
            var sb = b.Sections[i];
            if (!sa.Name.Equals(sb.Name, StringComparison.Ordinal) || sa.Kind != sb.Kind)
            {
                mismatch = $"Section[{i}] header mismatch: [{sa.Name}]({sa.Kind}) vs [{sb.Name}]({sb.Kind})";
                return false;
            }

            if (sa.RawPayloadBody is not null || sb.RawPayloadBody is not null)
            {
                var ra = (sa.RawPayloadBody ?? string.Empty).TrimEnd('\r', '\n');
                var rb = (sb.RawPayloadBody ?? string.Empty).TrimEnd('\r', '\n');
                if (!string.Equals(ra, rb, StringComparison.Ordinal))
                {
                    mismatch = $"Section [{sa.Name}] raw payload mismatch";
                    return false;
                }
                continue;
            }

            if (!VerifyStmtListEquivalence(sa.Statements, sb.Statements, sa.Name, out mismatch))
            {
                return false;
            }
        }

        return true;
    }

    private static bool VerifyStmtListEquivalence(
        IReadOnlyList<IniStmtNode> listA,
        IReadOnlyList<IniStmtNode> listB,
        string secName,
        out string? mismatch)
    {
        mismatch = null;
        var effectiveA = listA.Where(s => s is not IniUnknownStmt).ToList();
        var effectiveB = listB.Where(s => s is not IniUnknownStmt).ToList();

        if (effectiveA.Count != effectiveB.Count)
        {
            mismatch = $"Section [{secName}] statement count mismatch: {effectiveA.Count} vs {effectiveB.Count}";
            return false;
        }

        for (var i = 0; i < effectiveA.Count; i++)
        {
            var x = effectiveA[i];
            var y = effectiveB[i];
            if (x.GetType() != y.GetType())
            {
                mismatch = $"Section [{secName}] stmt[{i}] type mismatch: {x.GetType().Name} vs {y.GetType().Name}";
                return false;
            }

            switch (x)
            {
                case IniVarDeclStmt vx when y is IniVarDeclStmt vy:
                    if (vx.IsGlobal != vy.IsGlobal || vx.IsPersist != vy.IsPersist || vx.IsLocal != vy.IsLocal
                        || !string.Equals(vx.VariableName, vy.VariableName, StringComparison.Ordinal)
                        || !string.Equals(vx.InitialValueExpr, vy.InitialValueExpr, StringComparison.Ordinal))
                    {
                        mismatch = $"Section [{secName}] var decl mismatch: {vx.VariableName}";
                        return false;
                    }
                    break;

                case IniAssignmentStmt ax when y is IniAssignmentStmt ay:
                    if (ax.Phase != ay.Phase
                        || !string.Equals(ax.LeftTarget, ay.LeftTarget, StringComparison.Ordinal)
                        || !string.Equals(ax.RightRawValue, ay.RightRawValue, StringComparison.Ordinal))
                    {
                        mismatch = $"Section [{secName}] assignment mismatch: '{ax.LeftTarget} = {ax.RightRawValue}' vs '{ay.LeftTarget} = {ay.RightRawValue}'";
                        return false;
                    }
                    break;

                case IniRunStmt rx when y is IniRunStmt ry:
                    if (rx.Phase != ry.Phase || !string.Equals(rx.TargetSection, ry.TargetSection, StringComparison.Ordinal))
                    {
                        mismatch = $"Section [{secName}] run mismatch: {rx.TargetSection} vs {ry.TargetSection}";
                        return false;
                    }
                    break;

                case IniDrawStmt dx when y is IniDrawStmt dy:
                    if (dx.Phase != dy.Phase
                        || !string.Equals(dx.DrawCommand, dy.DrawCommand, StringComparison.OrdinalIgnoreCase)
                        || dx.IsAuto != dy.IsAuto)
                    {
                        mismatch = $"Section [{secName}] draw mismatch: {dx.DrawCommand}";
                        return false;
                    }
                    break;

                case IniIfChainStmt ix when y is IniIfChainStmt iy:
                    if (ix.Branches.Count != iy.Branches.Count)
                    {
                        mismatch = $"Section [{secName}] if-branch count mismatch: {ix.Branches.Count} vs {iy.Branches.Count}";
                        return false;
                    }
                    for (var b = 0; b < ix.Branches.Count; b++)
                    {
                        if (!string.Equals(ix.Branches[b].ConditionRaw, iy.Branches[b].ConditionRaw, StringComparison.Ordinal))
                        {
                            mismatch = $"Section [{secName}] if-condition mismatch: '{ix.Branches[b].ConditionRaw}' vs '{iy.Branches[b].ConditionRaw}'";
                            return false;
                        }
                        if (!VerifyStmtListEquivalence(ix.Branches[b].Body, iy.Branches[b].Body, secName, out mismatch))
                        {
                            return false;
                        }
                    }
                    break;
            }
        }

        return true;
    }

    public static V3V4CorpusComparisonReport CompareV3AndV4Corpus(
        IEnumerable<string> targetPaths,
        bool includeConvertedDx12 = false,
        bool runFullV4Conversion = true,
        Action<int, int, string>? progressCallback = null)
    {
        var sw = Stopwatch.StartNew();
        var roots = targetPaths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(Path.GetFullPath).ToList();
        var packages = DiscoverModPackages(roots, includeConvertedDx12);

        var profileSvc = new CharacterProfileService();
        // Warm profile cache once on main thread before parallel read-only package audits.
        _ = profileSvc.LoadAllProfiles();
        var v3Svc = new Dx11AutoConverterService(profileSvc);
        var v4Svc = new V4ConverterService(profileSvc);

        var recordsArr = new V3V4PackageComparisonRecord[packages.Count];
        var completedProgress = 0;
        var parityCount = 0;
        var newlyUnlockedCount = 0;
        var improvedCoverageCount = 0;
        var expectedBlockedCount = 0;
        var alreadyDx12Count = 0;
        var regressionCount = 0;
        var v4Attempted = 0;
        var v4PassedZeroErr = 0;
        var v4Failed = 0;

        var tempOutDir = Path.Combine(Path.GetTempPath(), "pbmm-v3v4-cmp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempOutDir);
        var parallelOpts = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 6)
        };

        try
        {
            Parallel.For(0, packages.Count, parallelOpts, idx =>
            {
                var pkgPath = packages[idx];
                var displayName = Path.GetFileName(pkgPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                var doneNow = Interlocked.Increment(ref completedProgress);
                progressCallback?.Invoke(doneNow, packages.Count, pkgPath);

                try
                {
                    var v3Pre = v3Svc.AnalyzePreflight(pkgPath, engineVersion: ConverterEngineVersion.V3);
                    var v4Pre = v4Svc.AnalyzePreflight(pkgPath);

                    var v3Ready = v3Pre.Readiness is AutoConvertReadiness.Ready or AutoConvertReadiness.ReadyWithWarnings;
                    var v4Ready = v4Pre.Readiness is AutoConvertReadiness.Ready or AutoConvertReadiness.ReadyWithWarnings;

                    if (v3Pre.Readiness == AutoConvertReadiness.AlreadyDx12
                        || v4Pre.Readiness == AutoConvertReadiness.AlreadyDx12)
                    {
                        Interlocked.Increment(ref alreadyDx12Count);
                        recordsArr[idx] = new V3V4PackageComparisonRecord(
                            pkgPath, displayName, "AlreadyDx12",
                            v3Pre.Readiness.ToString(), v4Pre.Readiness.ToString(),
                            null, null, 0, 0, false, false, 0, "Already DX12 Mod");
                        return;
                    }

                    var convAttempted = false;
                    var convSucceeded = false;
                    var diagErrCount = 0;
                    string? convDetail = null;

                    if (v4Ready && runFullV4Conversion)
                    {
                        convAttempted = true;
                        Interlocked.Increment(ref v4Attempted);
                        var outZip = Path.Combine(tempOutDir, $"pkg_{idx:D4}.zip");
                        var convRes = v4Svc.ConvertToDx12Zip(
                            pkgPath,
                            outZip,
                            new AutoConvertOptions(
                                EngineVersion: ConverterEngineVersion.V4,
                                EnableProfileAutoLearn: false));
                        convSucceeded = convRes.Success;
                        diagErrCount = convRes.Diagnostics?.ErrorCount ?? 0;
                        convDetail = convRes.Message;
                        if (File.Exists(outZip)) File.Delete(outZip);

                        if (convSucceeded && diagErrCount == 0)
                        {
                            Interlocked.Increment(ref v4PassedZeroErr);
                        }
                        else
                        {
                            Interlocked.Increment(ref v4Failed);
                        }
                    }

                    string outcome;
                    if (!v3Ready && !v4Ready)
                    {
                        outcome = "ExpectedBlocked";
                        Interlocked.Increment(ref expectedBlockedCount);
                        convDetail = string.Join(" | ", v4Pre.BlockingReasons);
                    }
                    else if (!v3Ready && v4Ready && (!convAttempted || (convSucceeded && diagErrCount == 0)))
                    {
                        outcome = "NewlyUnlockedByV4";
                        Interlocked.Increment(ref newlyUnlockedCount);
                    }
                    else if (v3Ready && v4Ready
                             && v4Pre.MatchedMeshCount > v3Pre.MatchedMeshCount
                             && (!convAttempted || (convSucceeded && diagErrCount == 0)))
                    {
                        outcome = "ImprovedMeshCoverageByV4";
                        Interlocked.Increment(ref improvedCoverageCount);
                    }
                    else if (v3Ready && v4Ready
                             && v4Pre.MatchedMeshCount >= v3Pre.MatchedMeshCount
                             && (!convAttempted || (convSucceeded && diagErrCount == 0)))
                    {
                        outcome = "ParityMaintained";
                        Interlocked.Increment(ref parityCount);
                    }
                    else
                    {
                        outcome = "UnexpectedRegression";
                        Interlocked.Increment(ref regressionCount);
                    }

                    recordsArr[idx] = new V3V4PackageComparisonRecord(
                        pkgPath,
                        displayName,
                        outcome,
                        v3Pre.Readiness.ToString(),
                        v4Pre.Readiness.ToString(),
                        v4Pre.MatchedSkin?.CharacterId ?? v3Pre.MatchedSkin?.CharacterId,
                        v4Pre.MatchedSkin?.SkinId ?? v3Pre.MatchedSkin?.SkinId,
                        v3Pre.MatchedMeshCount,
                        v4Pre.MatchedMeshCount,
                        convAttempted,
                        convSucceeded,
                        diagErrCount,
                        convDetail);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref regressionCount);
                    recordsArr[idx] = new V3V4PackageComparisonRecord(
                        pkgPath,
                        displayName,
                        "UnexpectedRegression",
                        "Exception",
                        "Exception",
                        null,
                        null,
                        0,
                        0,
                        false,
                        false,
                        1,
                        $"{ex.GetType().Name}: {ex.Message}");
                }
            });
        }
        finally
        {
            if (Directory.Exists(tempOutDir))
            {
                try
                {
                    Directory.Delete(tempOutDir, recursive: true);
                }
                catch (IOException)
                {
                    // Best-effort temp cleanup: all per-package audit records are already materialized in memory.
                }
            }
        }

        sw.Stop();
        return new V3V4CorpusComparisonReport(
            ScannedRoots: roots,
            TotalPackagesScanned: packages.Count,
            ParityMaintainedCount: parityCount,
            NewlyUnlockedByV4Count: newlyUnlockedCount,
            ImprovedMeshCoverageByV4Count: improvedCoverageCount,
            ExpectedBlockedCount: expectedBlockedCount,
            AlreadyDx12Count: alreadyDx12Count,
            UnexpectedRegressionCount: regressionCount,
            V4FullConversionsAttempted: v4Attempted,
            V4FullConversionsPassedZeroErrors: v4PassedZeroErr,
            V4FullConversionsFailed: v4Failed,
            ElapsedMilliseconds: sw.ElapsedMilliseconds,
            Packages: recordsArr.ToList());
    }
}
