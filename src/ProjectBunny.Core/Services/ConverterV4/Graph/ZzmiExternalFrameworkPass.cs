using System.Text.RegularExpressions;
using ProjectBunny.Core.Services.ConverterV4.Ast;

namespace ProjectBunny.Core.Services.ConverterV4.Graph;

/// <summary>
/// Graph Pass 0b (after SaveRestoreEliminationPass, before UnsupportedEffectPruner &amp; PreSkinChainBuilder):
/// Lowers ZZMI ecosystem external framework contracts (<c>MergedSkeleton</c>, <c>Character</c>, <c>Game\UsePalette</c>)
/// and eliminates DX11 Stream-Out (<c>so0</c>) deferred replay CommandLists so downstream PreSkin &amp; verification passes
/// see concrete DX12-portable buffer dataflows with zero unresolved cross-namespace symbols.
/// </summary>
internal static class ZzmiExternalFrameworkPass
{
    public const string MergedSkeletonStoreResourceName = "Resource_V4_MergedSkeleton_Store";

    private static readonly Regex MergedSkeletonStoreTokenRegex = new(
        @"Resource\\MergedSkeleton\\\.?Store\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CharacterPredicateTokenRegex = new(
        @"\$\\Character\\(?:skinning|replaced|shader)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CharacterNoopRunRegex = new(
        @"^CommandList\\Character\\(?:Save|Restore|SaveParams|RestoreParams)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MergedSkeletonApplyRunRegex = new(
        @"^CommandList\\MergedSkeleton\\Apply\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GameUsePaletteRunRegex = new(
        @"^CommandList\\Game\\UsePalette\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GameBindPlacementRunRegex = new(
        @"^CommandList\\Game\\BindPlacement\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static void Apply(ModExecutionGraph meg)
    {
        if (!meg.HasActiveInis || meg.AnyDx12)
        {
            return;
        }

        // Quick scan: check if any document references Character, MergedSkeleton, or Game namespaces.
        var hasZzmiFramework = meg.NamespaceResolution.ExternalNamespaceReferences.Any(ns =>
            ns.Equals("Character", StringComparison.OrdinalIgnoreCase)
            || ns.Equals("MergedSkeleton", StringComparison.OrdinalIgnoreCase)
            || ns.Equals("Game", StringComparison.OrdinalIgnoreCase))
            || meg.Documents.Any(DocMentionsZzmiFramework);

        if (!hasZzmiFramework)
        {
            return;
        }

        // 1. Discover ZZMI MergedSkeleton donor slices across VB [TextureOverride*] sections.
        var seenDonorHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var maxMergedSlot = 0;

        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind != IniSectionKind.TextureOverride) continue;
                var props = CollectTopLevelProperties(sec.Statements);
                if (!props.TryGetValue("hash", out var hash) || string.IsNullOrWhiteSpace(hash)) continue;
                if (props.ContainsKey("ib") || props.ContainsKey("match_first_index") || props.ContainsKey("match_index_count")) continue;
                hash = hash.Trim().ToLowerInvariant();

                if (TryExtractMergedSkeletonSlice(meg, sec.Statements, out var offset, out var count)
                    && count > 0
                    && offset >= 0
                    && seenDonorHashes.Add(hash))
                {
                    meg.ZzmiMergedSkeletonDonors.Add(new V4ZzmiMergedSkeletonDonor(sec.Name, hash, offset, count));
                    maxMergedSlot = Math.Max(maxMergedSlot, offset + count);
                }

                if (ContainsGameUsePalette(meg, sec.Statements))
                {
                    meg.CustomPreSkinPaletteBypassVbHashes.Add(hash);
                }
            }
        }

        // Also check any explicit array size referenced in custom shaders (fallback floor 179 when MergedSkeleton.Store is read without explicit donors).
        var referencesMergedStore = meg.Documents.Any(DocReferencesMergedStore);
        if (referencesMergedStore && maxMergedSlot <= 0)
        {
            maxMergedSlot = 256;
        }
        meg.ZzmiMergedSkeletonTotalSlots = maxMergedSlot;

        // 2. Identify DX11 Stream-Out (`so0`) deferred replay CommandLists (e.g. `CommandListFFinishPose` binding `so0 = ref ...` + `draw = ...`)
        //    and empty placeholder resources used exclusively for `so0` save/capture.
        var soReplayCmds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var soCaptureResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.RawPayloadBody is not null) continue;
                foreach (var a in EnumerateAllAssignments(sec.Statements))
                {
                    var lhs = a.LeftTarget.Trim();
                    var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                        && rhs.Equals("so0", StringComparison.OrdinalIgnoreCase))
                    {
                        soCaptureResources.Add(lhs);
                    }
                }

                if (sec.Kind == IniSectionKind.CommandList
                    && AssignsToSo0(sec.Statements)
                    && ContainsDrawCall(sec.Statements))
                {
                    soReplayCmds.Add(sec.Name);
                    // Also collect local save/restore scratch resources inside the replay CommandList (e.g. ResourceFPrev0/2/T/SO).
                    foreach (var a in EnumerateAllAssignments(sec.Statements))
                    {
                        var lhs = a.LeftTarget.Trim();
                        if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                            && meg.Resources.TryGetValue(lhs, out var rNode)
                            && rNode.ResolvedVfsPath is null
                            && rNode.Properties.Count == 0)
                        {
                            soCaptureResources.Add(lhs);
                        }
                    }
                }
            }
        }

        // Determine CustomShaders referenced ONLY by `soReplayCmds` so duplicate replay-only CS sections don't linger.
        var replayCalledShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nonReplayCalledShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.RawPayloadBody is not null || sec.Kind == IniSectionKind.CustomShader) continue;
                var targetSet = soReplayCmds.Contains(sec.Name) ? replayCalledShaders : nonReplayCalledShaders;
                foreach (var r in EnumerateAllRuns(sec.Statements))
                {
                    var t = r.TargetSection.Trim();
                    if (t.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase))
                    {
                        targetSet.Add(t);
                    }
                }
            }
        }
        var replayExclusiveShaders = replayCalledShaders
            .Where(s => !nonReplayCalledShaders.Contains(s))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 3. Rewrite all documents: fold Character predicates, rewrite MergedSkeleton\.Store, strip framework & so0-replay boilerplate.
        var updatedDocs = new List<IniDocumentNode>(meg.Documents.Count);
        var storeEmitted = false;

        foreach (var doc in meg.Documents)
        {
            var newSections = new List<IniSectionNode>(doc.Sections.Count + 1);
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind == IniSectionKind.CommandList && soReplayCmds.Contains(sec.Name))
                {
                    continue;
                }
                if (sec.Kind == IniSectionKind.CustomShader && replayExclusiveShaders.Contains(sec.Name))
                {
                    meg.ClassifiedShaders.Remove(sec.Name);
                    continue;
                }
                if (sec.Kind == IniSectionKind.Resource && soCaptureResources.Contains(sec.Name))
                {
                    if (meg.Resources.TryGetValue(sec.Name, out var rn) && rn.ResolvedVfsPath is null && rn.Properties.Count == 0)
                    {
                        continue;
                    }
                }

                if (sec.RawPayloadBody is not null || sec.Kind == IniSectionKind.Resource)
                {
                    newSections.Add(sec);
                    continue;
                }

                var isVbOverride = false;
                if (sec.Kind == IniSectionKind.TextureOverride)
                {
                    var props = CollectTopLevelProperties(sec.Statements);
                    isVbOverride = props.ContainsKey("hash")
                        && !props.ContainsKey("ib")
                        && !props.ContainsKey("match_first_index")
                        && !props.ContainsKey("match_index_count");
                }

                var rewritten = RewriteStatements(sec.Statements, isVbOverride, soReplayCmds, soCaptureResources);
                newSections.Add(sec with { Statements = rewritten });
            }

            if (!storeEmitted && referencesMergedStore && maxMergedSlot > 0)
            {
                newSections.Add(new IniSectionNode(
                    MergedSkeletonStoreResourceName,
                    IniSectionKind.Resource,
                    0,
                    0,
                    [
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "type", "RWStructuredBuffer", CleanTargetExpr: "RWStructuredBuffer"),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "stride", "96", CleanTargetExpr: "96"),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "array", maxMergedSlot.ToString(), CleanTargetExpr: maxMergedSlot.ToString()),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "compute_scope", "command_list", CleanTargetExpr: "command_list"),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "compute_full_write", "1", CleanTargetExpr: "1")
                    ]));
                storeEmitted = true;
            }

            updatedDocs.Add(doc with { Sections = newSections });
        }

        if (storeEmitted)
        {
            meg.ExternalSeedResourceNames.Add(MergedSkeletonStoreResourceName);
            meg.RetainedExtraResourceNames.Add(MergedSkeletonStoreResourceName);
        }

        meg.UpdateDocuments(updatedDocs);

        if (meg.ZzmiMergedSkeletonDonors.Count > 0 || meg.CustomPreSkinPaletteBypassVbHashes.Count > 0)
        {
            meg.Diagnostics.AddInfo(
                "V4_ZZMI_MERGED_SKELETON_LOWERED",
                nameof(ZzmiExternalFrameworkPass),
                null,
                $"已消解 ZZMI Character/MergedSkeleton 外部框架契约（共识别 {meg.ZzmiMergedSkeletonDonors.Count} 个供骨部位、{maxMergedSlot} 个合并骨骼槽位，剥离 {soReplayCmds.Count} 个 DX11 Stream-Out 延迟重放段）。");
        }
    }

    private static List<IniStmtNode> RewriteStatements(
        IReadOnlyList<IniStmtNode> stmts,
        bool inVbContext,
        HashSet<string> soReplayCmds,
        HashSet<string> soCaptureResources)
    {
        var list = new List<IniStmtNode>(stmts.Count);
        foreach (var st in stmts)
        {
            switch (st)
            {
                case IniRunStmt r:
                {
                    var tgt = r.TargetSection.Trim();
                    if (soReplayCmds.Contains(tgt)
                        || CharacterNoopRunRegex.IsMatch(tgt)
                        || MergedSkeletonApplyRunRegex.IsMatch(tgt)
                        || GameUsePaletteRunRegex.IsMatch(tgt)
                        || GameBindPlacementRunRegex.IsMatch(tgt))
                    {
                        continue;
                    }
                    list.Add(r);
                    break;
                }

                case IniAssignmentStmt a:
                {
                    var lhs = a.LeftTarget.Trim();
                    var rhsClean = (a.CleanTargetExpr ?? a.RightRawValue).Trim();

                    if (lhs.StartsWith(@"$", StringComparison.Ordinal)
                        && (lhs.StartsWith(@"$\MergedSkeleton\", StringComparison.OrdinalIgnoreCase)
                            || lhs.StartsWith(@"$\Character\", StringComparison.OrdinalIgnoreCase)
                            || lhs.StartsWith(@"$\Game\", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    if (lhs.StartsWith(@"Resource\Character\", StringComparison.OrdinalIgnoreCase)
                        || lhs.StartsWith(@"Resource\Game\", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (soCaptureResources.Contains(lhs) || soCaptureResources.Contains(rhsClean))
                    {
                        continue;
                    }

                    if (inVbContext
                        && lhs.Equals("vs-t0", StringComparison.OrdinalIgnoreCase)
                        && rhsClean.Equals("null", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var newLhs = RewriteFrameworkTokens(a.LeftTarget);
                    var newRhs = RewriteFrameworkTokens(a.RightRawValue);
                    var newClean = a.CleanTargetExpr is null ? null : RewriteFrameworkTokens(a.CleanTargetExpr);
                    list.Add(a with { LeftTarget = newLhs, RightRawValue = newRhs, CleanTargetExpr = newClean });
                    break;
                }

                case IniIfChainStmt ic:
                {
                    var newBranches = new List<IniIfBranch>(ic.Branches.Count);
                    var dropEntireChain = false;
                    foreach (var br in ic.Branches)
                    {
                        var newCond = br.ConditionRaw is null ? null : RewriteFrameworkTokens(br.ConditionRaw);
                        var newBody = RewriteStatements(br.Body, inVbContext, soReplayCmds, soCaptureResources);

                        // If an `if` branch existed solely to capture `so0` or call `soReplayCmds` and is now empty with no `else`, drop it.
                        if (newBody.Count == 0 && ic.Branches.Count == 1)
                        {
                            dropEntireChain = true;
                            break;
                        }

                        var newAst = newCond is null ? null : IniExprParser.TryParse(newCond, out _);
                        newBranches.Add(new IniIfBranch(br.LineNumber, newCond, newAst, newBody));
                    }
                    if (!dropEntireChain && newBranches.Count > 0)
                    {
                        list.Add(ic with { Branches = newBranches });
                    }
                    break;
                }

                default:
                    list.Add(st);
                    break;
            }
        }
        return list;
    }

    private static string RewriteFrameworkTokens(string expr)
    {
        if (string.IsNullOrEmpty(expr)) return expr;
        var s = MergedSkeletonStoreTokenRegex.Replace(expr, MergedSkeletonStoreResourceName);
        s = CharacterPredicateTokenRegex.Replace(s, "1");
        return s;
    }

    private static bool TryExtractMergedSkeletonSlice(
        ModExecutionGraph meg,
        IReadOnlyList<IniStmtNode> stmts,
        out int offset,
        out int count)
    {
        offset = -1;
        count = -1;
        var sawApply = false;
        ScanSliceRecursive(meg, stmts, new HashSet<string>(StringComparer.OrdinalIgnoreCase), ref offset, ref count, ref sawApply);
        return sawApply && offset >= 0 && count > 0;
    }

    private static void ScanSliceRecursive(
        ModExecutionGraph meg,
        IReadOnlyList<IniStmtNode> stmts,
        HashSet<string> visitedCmds,
        ref int offset,
        ref int count,
        ref bool sawApply)
    {
        foreach (var st in stmts)
        {
            switch (st)
            {
                case IniAssignmentStmt a:
                {
                    var lhs = a.LeftTarget.Trim();
                    var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (lhs.Equals(@"$\MergedSkeleton\offset", StringComparison.OrdinalIgnoreCase)
                        && int.TryParse(rhs, out var parsedOff))
                    {
                        offset = parsedOff;
                    }
                    else if (lhs.Equals(@"$\MergedSkeleton\count", StringComparison.OrdinalIgnoreCase)
                             && int.TryParse(rhs, out var parsedCnt))
                    {
                        count = parsedCnt;
                    }
                    break;
                }
                case IniRunStmt r:
                {
                    var tgt = r.TargetSection.Trim();
                    if (MergedSkeletonApplyRunRegex.IsMatch(tgt))
                    {
                        sawApply = true;
                    }
                    else if (tgt.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase) && visitedCmds.Add(tgt))
                    {
                        var found = meg.FindSection(tgt);
                        if (found is { Section.Kind: IniSectionKind.CommandList } f)
                        {
                            ScanSliceRecursive(meg, f.Section.Statements, visitedCmds, ref offset, ref count, ref sawApply);
                        }
                    }
                    break;
                }
                case IniIfChainStmt ic:
                    foreach (var br in ic.Branches)
                    {
                        ScanSliceRecursive(meg, br.Body, visitedCmds, ref offset, ref count, ref sawApply);
                    }
                    break;
            }
        }
    }

    private static bool ContainsGameUsePalette(ModExecutionGraph meg, IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var r in EnumerateAllRuns(stmts))
        {
            var tgt = r.TargetSection.Trim();
            if (GameUsePaletteRunRegex.IsMatch(tgt)) return true;
            if (tgt.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase))
            {
                var found = meg.FindSection(tgt);
                if (found is { Section.Kind: IniSectionKind.CommandList } f
                    && EnumerateAllRuns(f.Section.Statements).Any(ir => GameUsePaletteRunRegex.IsMatch(ir.TargetSection.Trim())))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool DocMentionsZzmiFramework(IniDocumentNode doc)
    {
        foreach (var sec in doc.Sections)
        {
            if (sec.RawPayloadBody is not null) continue;
            foreach (var a in EnumerateAllAssignments(sec.Statements))
            {
                if (ContainsZzmiFrameworkToken(a.LeftTarget) || ContainsZzmiFrameworkToken(a.RightRawValue))
                    return true;
            }
            foreach (var r in EnumerateAllRuns(sec.Statements))
            {
                if (ContainsZzmiFrameworkToken(r.TargetSection))
                    return true;
            }
            foreach (var cond in EnumerateAllConditions(sec.Statements))
            {
                if (ContainsZzmiFrameworkToken(cond))
                    return true;
            }
        }
        return false;
    }

    private static bool DocReferencesMergedStore(IniDocumentNode doc)
    {
        foreach (var sec in doc.Sections)
        {
            if (sec.RawPayloadBody is not null) continue;
            foreach (var a in EnumerateAllAssignments(sec.Statements))
            {
                if (MergedSkeletonStoreTokenRegex.IsMatch(a.RightRawValue) || MergedSkeletonStoreTokenRegex.IsMatch(a.LeftTarget))
                    return true;
            }
            foreach (var cond in EnumerateAllConditions(sec.Statements))
            {
                if (MergedSkeletonStoreTokenRegex.IsMatch(cond))
                    return true;
            }
        }
        return false;
    }

    private static bool ContainsZzmiFrameworkToken(string? s) =>
        !string.IsNullOrEmpty(s)
        && (s.Contains(@"\Character\", StringComparison.OrdinalIgnoreCase)
            || s.Contains(@"\MergedSkeleton\", StringComparison.OrdinalIgnoreCase)
            || s.Contains(@"\Game\", StringComparison.OrdinalIgnoreCase));

    private static bool AssignsToSo0(IReadOnlyList<IniStmtNode> stmts) =>
        EnumerateAllAssignments(stmts).Any(a => a.LeftTarget.Trim().Equals("so0", StringComparison.OrdinalIgnoreCase));

    private static bool ContainsDrawCall(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var st in stmts)
        {
            if (st is IniDrawStmt d && d.DrawCommand.Equals("draw", StringComparison.OrdinalIgnoreCase))
                return true;
            if (st is IniIfChainStmt ic && ic.Branches.Any(b => ContainsDrawCall(b.Body)))
                return true;
        }
        return false;
    }

    private static Dictionary<string, string> CollectTopLevelProperties(IReadOnlyList<IniStmtNode> stmts)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var st in stmts.OfType<IniAssignmentStmt>())
        {
            if (st.Phase == IniStmtPhase.Normal && !dict.ContainsKey(st.LeftTarget.Trim()))
            {
                dict[st.LeftTarget.Trim()] = (st.CleanTargetExpr ?? st.RightRawValue).Trim();
            }
        }
        return dict;
    }

    private static IEnumerable<IniAssignmentStmt> EnumerateAllAssignments(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var st in stmts)
        {
            if (st is IniAssignmentStmt a) yield return a;
            else if (st is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    foreach (var nested in EnumerateAllAssignments(br.Body)) yield return nested;
                }
            }
        }
    }

    private static IEnumerable<IniRunStmt> EnumerateAllRuns(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var st in stmts)
        {
            if (st is IniRunStmt r) yield return r;
            else if (st is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    foreach (var nested in EnumerateAllRuns(br.Body)) yield return nested;
                }
            }
        }
    }

    private static IEnumerable<string> EnumerateAllConditions(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var st in stmts)
        {
            if (st is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    if (!string.IsNullOrEmpty(br.ConditionRaw)) yield return br.ConditionRaw;
                    foreach (var nested in EnumerateAllConditions(br.Body)) yield return nested;
                }
            }
        }
    }
}
