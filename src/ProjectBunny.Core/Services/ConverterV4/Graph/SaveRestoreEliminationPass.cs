using System.Text.RegularExpressions;
using ProjectBunny.Core.Services.ConverterV4.Ast;

namespace ProjectBunny.Core.Services.ConverterV4.Graph;

/// <summary>
/// Graph Pass 0 (before UnsupportedEffectPruner &amp; PreSkinChainBuilder):
/// Eliminates epilogue register save/restore boilerplate pairs such as:
/// <code>
///   ResourceTmp = ref vb0
///   ...
///   draw = 16165, 0
///   vb0 = ref ResourceTmp
/// </code>
/// where <c>ResourceTmp</c> is an empty placeholder resource and the restore assignment occurs strictly
/// after the last draw/dispatch/run in the section (so legitimate mid-section restores such as
/// <c>ps-t7 = ref Resource_OriginalT7</c> followed by another <c>drawindexed</c> are preserved intact).
/// </summary>
internal static class SaveRestoreEliminationPass
{
    private static readonly Regex PipelineSlotRegex = new(
        @"^(?:vb\d+|so\d+|ib|cs-[tu]\d+|cs-cb\d+|vs-cb\d+|ps-cb\d+|vs-t\d+|ps-t\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ResourceTokenRegex = new(
        @"\bResource[A-Za-z0-9_\\.\-]+\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> ConcreteResourceKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "filename",
        "data",
        "type",
        "format",
        "stride",
        "array",
        "byte_width",
        "width",
        "height",
        "bind_flags",
        "mode",
        "compute_scope",
        "max_copies_per_frame"
    };

    public static void Apply(ModExecutionGraph meg)
    {
        if (!meg.HasActiveInis || meg.AnyDx12)
        {
            return;
        }

        // 1. Identify empty placeholder `[Resource*]` sections (no file/data/type/layout properties).
        var emptyResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (resName, node) in meg.Resources)
        {
            if (node.ResolvedVfsPath is not null)
            {
                continue;
            }
            if (node.Properties.Keys.Any(ConcreteResourceKeys.Contains))
            {
                continue;
            }
            emptyResources.Add(resName);
        }

        if (emptyResources.Count == 0)
        {
            return;
        }

        // 2. Analyze every executable section to find candidate save/restore pairs on empty placeholder resources.
        //    A resource is globally safe to strip ONLY IF every reference to it across ALL sections is a valid
        //    epilogue save/restore pair (preventing accidental removal of cross-section backups like `vs-cb1`).
        var taintedPlaceholders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sectionPairs = new Dictionary<(string DocPath, string SectionName), HashSet<(string ResName, string Slot)>>();

        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.RawPayloadBody is not null
                    || sec.Kind is IniSectionKind.Resource or IniSectionKind.Constants or IniSectionKind.Key or IniSectionKind.Include)
                {
                    continue;
                }

                var lastExecIdx = FindLastExecutionIndex(sec.Statements);
                var savedSlotByRes = new Dictionary<string, (string Slot, int Index)>(StringComparer.OrdinalIgnoreCase);
                var restoredSlotByRes = new Dictionary<string, (string Slot, int Index)>(StringComparer.OrdinalIgnoreCase);
                var localPairs = new HashSet<(string ResName, string Slot)>();

                // Walk top-level statements for save/restore pairs, and scan nested branches for any other reference.
                for (var i = 0; i < sec.Statements.Count; i++)
                {
                    var stmt = sec.Statements[i];
                    if (stmt is IniAssignmentStmt a)
                    {
                        var lhs = a.LeftTarget.Trim();
                        var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();

                        // Save form: `ResourceTmp = ref <slot>` (normal phase, not copy)
                        if (emptyResources.Contains(lhs)
                            && a.Modifier == IniBindModifier.Ref
                            && PipelineSlotRegex.IsMatch(rhs)
                            && i <= (lastExecIdx >= 0 ? lastExecIdx : sec.Statements.Count - 1))
                        {
                            if (savedSlotByRes.TryGetValue(lhs, out var existing)
                                && !existing.Slot.Equals(rhs, StringComparison.OrdinalIgnoreCase))
                            {
                                taintedPlaceholders.Add(lhs);
                            }
                            else
                            {
                                savedSlotByRes[lhs] = (rhs, i);
                            }
                            continue;
                        }

                        // Epilogue restore form: `<slot> = ref ResourceTmp` (or `<slot> = ResourceTmp`) strictly after last draw/dispatch/run
                        if (PipelineSlotRegex.IsMatch(lhs)
                            && emptyResources.Contains(rhs)
                            && a.Modifier is IniBindModifier.Ref or IniBindModifier.Direct
                            && (lastExecIdx < 0 || i > lastExecIdx))
                        {
                            if (restoredSlotByRes.TryGetValue(rhs, out var existing)
                                && !existing.Slot.Equals(lhs, StringComparison.OrdinalIgnoreCase))
                            {
                                taintedPlaceholders.Add(rhs);
                            }
                            else
                            {
                                restoredSlotByRes[rhs] = (lhs, i);
                            }
                            continue;
                        }

                        // Any other use of an empty placeholder resource taints it.
                        MarkAnyEmptyResourceRefsTainted(stmt, emptyResources, taintedPlaceholders);
                    }
                    else
                    {
                        MarkAnyEmptyResourceRefsTainted(stmt, emptyResources, taintedPlaceholders);
                    }
                }

                // Pair check within this section: every saved placeholder must be restored to the SAME slot (and vice versa).
                foreach (var (res, (slot, saveIdx)) in savedSlotByRes)
                {
                    if (restoredSlotByRes.TryGetValue(res, out var rest)
                        && rest.Slot.Equals(slot, StringComparison.OrdinalIgnoreCase)
                        && rest.Index > saveIdx)
                    {
                        localPairs.Add((res, slot));
                    }
                    else
                    {
                        taintedPlaceholders.Add(res);
                    }
                }

                foreach (var (res, _) in restoredSlotByRes)
                {
                    if (!savedSlotByRes.ContainsKey(res))
                    {
                        taintedPlaceholders.Add(res);
                    }
                }

                if (localPairs.Count > 0)
                {
                    sectionPairs[(doc.SourcePath, sec.Name)] = localPairs;
                }
            }
        }

        // 3. Collect all globally clean placeholder resources that participate in at least one valid pair.
        var eliminableResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pairs in sectionPairs.Values)
        {
            foreach (var (res, _) in pairs)
            {
                if (!taintedPlaceholders.Contains(res))
                {
                    eliminableResources.Add(res);
                }
            }
        }

        if (eliminableResources.Count == 0)
        {
            return;
        }

        // 4. Strip paired save/restore statements and remove the now-unused empty `[Resource*]` definitions.
        var removedStmtCount = 0;
        var updatedDocs = new List<IniDocumentNode>(meg.Documents.Count);
        foreach (var doc in meg.Documents)
        {
            var newSecs = new List<IniSectionNode>(doc.Sections.Count);
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind == IniSectionKind.Resource && eliminableResources.Contains(sec.Name))
                {
                    continue;
                }

                if (sectionPairs.TryGetValue((doc.SourcePath, sec.Name), out var pairs))
                {
                    var activePairRes = pairs
                        .Where(p => eliminableResources.Contains(p.ResName))
                        .Select(p => p.ResName)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    if (activePairRes.Count > 0)
                    {
                        var filtered = new List<IniStmtNode>(sec.Statements.Count);
                        foreach (var st in sec.Statements)
                        {
                            if (st is IniAssignmentStmt a)
                            {
                                var lhs = a.LeftTarget.Trim();
                                var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                                if (activePairRes.Contains(lhs) || activePairRes.Contains(rhs))
                                {
                                    removedStmtCount++;
                                    continue;
                                }
                            }
                            filtered.Add(st);
                        }
                        newSecs.Add(sec with { Statements = filtered });
                        continue;
                    }
                }

                newSecs.Add(sec);
            }

            updatedDocs.Add(doc with { Sections = newSecs });
        }

        meg.UpdateDocuments(updatedDocs);
        meg.Diagnostics.AddInfo(
            "V4_SAVE_RESTORE_ELIMINATED",
            nameof(SaveRestoreEliminationPass),
            null,
            $"已从 AST 消除 {eliminableResources.Count} 个寄存器备份占位资源（共 {removedStmtCount} 条保存/还原样板语句），恢复真实顶点与着色器槽位数据流。");
    }

    private static int FindLastExecutionIndex(IReadOnlyList<IniStmtNode> stmts)
    {
        var last = -1;
        for (var i = 0; i < stmts.Count; i++)
        {
            if (ContainsExecutionStmt(stmts[i]))
            {
                last = i;
            }
        }
        return last;
    }

    private static bool ContainsExecutionStmt(IniStmtNode stmt) => stmt switch
    {
        IniDrawStmt => true,
        IniRunStmt => true,
        IniIfChainStmt ic => ic.Branches.Any(b => b.Body.Any(ContainsExecutionStmt)),
        _ => false
    };

    private static void MarkAnyEmptyResourceRefsTainted(
        IniStmtNode stmt,
        HashSet<string> emptyResources,
        HashSet<string> tainted)
    {
        switch (stmt)
        {
            case IniAssignmentStmt a:
                ScanTextForEmptyResources(a.LeftTarget, emptyResources, tainted);
                ScanTextForEmptyResources(a.RightRawValue, emptyResources, tainted);
                break;

            case IniRunStmt r:
                ScanTextForEmptyResources(r.TargetSection, emptyResources, tainted);
                break;

            case IniRawPayloadStmt raw:
                ScanTextForEmptyResources(raw.RawText, emptyResources, tainted);
                break;

            case IniUnknownStmt unk:
                ScanTextForEmptyResources(unk.RawText, emptyResources, tainted);
                break;

            case IniIfChainStmt ic:
                foreach (var br in ic.Branches)
                {
                    if (!string.IsNullOrEmpty(br.ConditionRaw))
                    {
                        ScanTextForEmptyResources(br.ConditionRaw, emptyResources, tainted);
                    }
                    foreach (var inner in br.Body)
                    {
                        MarkAnyEmptyResourceRefsTainted(inner, emptyResources, tainted);
                    }
                }
                break;
        }
    }

    private static void ScanTextForEmptyResources(
        string text,
        HashSet<string> emptyResources,
        HashSet<string> tainted)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains("Resource", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        foreach (Match m in ResourceTokenRegex.Matches(text))
        {
            var token = m.Value;
            if (emptyResources.Contains(token))
            {
                tainted.Add(token);
            }
        }
    }
}
