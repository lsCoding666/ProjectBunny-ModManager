using System.Text.RegularExpressions;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4.Ast;

namespace ProjectBunny.Core.Services.ConverterV4.Graph;

/// <summary>
/// Phase 3 unified control-flow, <c>[Present]</c> partitioning, latch debouncing,
/// active key gating, PureTex <c>$pb_skin_active</c> guarding, and undeclared globals synthesis pass.
/// Operates exclusively on <see cref="IniExprNode"/>, <see cref="IniStmtNode"/>, and <see cref="LoweredDrawOp"/>.
/// </summary>
internal static class PresentAndControlFlowPass
{
    private static readonly Regex VarIdentifierRegex = new(
        @"^\$[A-Za-z_][A-Za-z0-9_]*$",
        RegexOptions.Compiled);

    private static readonly Regex VarTokenRegex = new(
        @"(?<![\\A-Za-z0-9_.])\$[A-Za-z_][A-Za-z0-9_]*",
        RegexOptions.Compiled);

    private static readonly Regex ZeroLiteralRegex = new(
        @"^0(?:\.0+)?$",
        RegexOptions.Compiled);

    private static readonly Regex ActiveVarNameRegex = new(
        @"^\$[A-Za-z0-9_]*active[A-Za-z0-9_]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PositiveIntRegex = new(
        @"^[1-9]\d*$",
        RegexOptions.Compiled);

    private static readonly Regex SavedUiSlotRefRegex = new(
        @"^(?:ps|vs)-t(\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PsSlotTargetRegex = new(
        @"^ps-t(\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ComputeDispatchTargetRegex = new(
        @"^(?:cs-[tu]\d+|dispatch)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static void Apply(V4CompiledPlan plan, int latchGraceFrames = 8)
    {
        // 1. AST predicate rewrite + DNF expansion + typed peephole optimization on all lowered ops.
        foreach (var dp in plan.DrawPlans)
        {
            if (dp.Operations.Count > 0)
            {
                dp.Operations = OptimizeDrawOps(dp.Operations);
            }
        }

        for (var i = 0; i < plan.PureTexPlans.Count; i++)
        {
            var pt = plan.PureTexPlans[i];
            if (pt.Operations is { Count: > 0 })
            {
                plan.PureTexPlans[i] = pt with { Operations = OptimizeDrawOps(pt.Operations) };
            }
        }

        foreach (var helperName in plan.LoweredHelperCommandLists.Keys.ToList())
        {
            var ops = plan.LoweredHelperCommandLists[helperName];
            if (ops.Count > 0)
            {
                plan.LoweredHelperCommandLists[helperName] = OptimizeDrawOps(ops);
            }
        }

        // 2. AST [Present] partitioning preserving every [Present] section instance.
        var strippedSections = new HashSet<string>(
            plan.Semantics.Frontend.StrippedSectionNames.Concat(plan.Graph.PrunedSectionNames),
            StringComparer.OrdinalIgnoreCase);
        var shapePipeResources = new HashSet<string>(
            plan.Semantics.Frontend.ShapeKeyPipelines.Keys,
            StringComparer.OrdinalIgnoreCase);
        var computeCommandLists = CollectComputeCommandLists(plan);
        var uiSavedSlotResources = CollectUiSavedSlotResources(plan.Graph);

        var (partitionedPresents, deferredCompute) = PartitionPresentSectionInstances(
            plan.PresentSections,
            strippedSections,
            shapePipeResources,
            computeCommandLists,
            uiSavedSlotResources);

        plan.PresentSections.Clear();
        plan.PresentSections.AddRange(partitionedPresents);
        plan.DeferredPreSkinComputeStmts.AddRange(deferredCompute);

        // 3. Unified cross-[Present] latch debouncing (single source of truth for DebouncedLatchCount).
        var keyWrittenVars = CollectKeyWrittenVariables(plan.KeySections);
        var persistVars = CollectPersistVariables(plan.MergedConstantsStmts);
        var (debouncedSections, addedLatchGlobals, latchCount) = DebouncePresentSections(
            plan.PresentSections,
            keyWrittenVars,
            persistVars,
            latchGraceFrames);

        plan.PresentSections.Clear();
        plan.PresentSections.AddRange(debouncedSections);
        AppendUniqueGlobals(plan.MergedConstantsStmts, addedLatchGlobals);
        plan.Graph.DebouncedLatchCount = latchCount;

        // 4. AST `$active` key gating across [Key*], [Present], PreSkin, Draw, and PureTex.
        ApplyActiveKeyGating(plan);

        // 5. PureTex `$pb_skin_active` multi-skin coexistence guard.
        ApplySkinActiveGuardToPureTex(plan);

        // 5.5. Unbox single-branch `if` guards referencing undeclared, never-written global `$var`
        // (KB-056: in DX11 3DMigoto/ZZMI, `if $undeclared == 1` fails to parse and is dropped,
        // causing its body `drawindexed` to execute unconditionally; synthesizing `= 0` hides it).
        UnboxUndeclaredReadOnlyIfGuards(plan);

        // 6. `$pb_active` lifecycle wiring & undeclared global `$var` synthesis into MergedConstantsStmts.
        EnsurePbActiveAndDeclaredGlobals(plan);
    }

    // --- 1. AST Predicate Rewrite + DNF + Typed Peephole Optimization ---

    public static IniExprNode RewriteDx11Predicates(IniExprNode expr) =>
        DrawLoweringPass.RewriteDx11Predicates(expr);

    public static IReadOnlyList<LoweredDrawOp> OptimizeDrawOps(
        IReadOnlyList<LoweredDrawOp> ops,
        int maxDnfClauses = 16)
    {
        if (ops.Count == 0)
        {
            return ops;
        }

        // First expand compound boolean conditions to DNF and rewrite predicates recursively.
        var cur = ExpandCompoundIfOps(ops, maxDnfClauses);

        // Fixed-point typed peephole optimization (no sentinel strings!).
        var changed = true;
        while (changed)
        {
            changed = false;
            var next = new List<LoweredDrawOp>(cur.Count);
            var i = 0;
            while (i < cur.Count)
            {
                var op = cur[i];

                if (op is BorrowedSo0ScopeOp bs)
                {
                    var optBody = OptimizeDrawOps(bs.Body, maxDnfClauses).ToList();
                    if (optBody.Count != bs.Body.Count)
                    {
                        changed = true;
                    }
                    next.Add(bs with { Body = optBody });
                    i++;
                    continue;
                }

                if (op is IfChainOp ic)
                {
                    var optBranches = new List<LoweredIfBranch>(ic.Branches.Count);
                    var hasAnyExec = false;
                    foreach (var br in ic.Branches)
                    {
                        var optBody = OptimizeDrawOps(br.Body, maxDnfClauses).ToList();
                        if (optBody.Count > 0)
                        {
                            hasAnyExec = true;
                        }
                        if (optBody.Count != br.Body.Count)
                        {
                            changed = true;
                        }
                        optBranches.Add(br with { Body = optBody });
                    }

                    // 1. Drop empty `if / elif / else / endif` blocks containing zero executable ops.
                    if (!hasAnyExec)
                    {
                        i++;
                        changed = true;
                        continue;
                    }

                    var rebuilt = new IfChainOp(optBranches);

                    // 2. Coalesce consecutive single-branch `if <cond>` blocks with identical conditions
                    //    when the condition contains no `->` resource property and body1 cannot mutate state.
                    if (optBranches.Count == 1
                        && optBranches[0].ConditionAst is { } condAst1
                        && !ConditionContainsResourceProp(condAst1)
                        && i + 1 < cur.Count
                        && cur[i + 1] is IfChainOp ic2
                        && ic2.Branches.Count == 1
                        && ic2.Branches[0].ConditionAst is { } condAst2)
                    {
                        var c1 = IniExprPrinter.Print(condAst1);
                        var c2 = IniExprPrinter.Print(condAst2);
                        if (string.Equals(c1, c2, StringComparison.OrdinalIgnoreCase)
                            && IsSafeToCoalesceIfBody(optBranches[0].Body))
                        {
                            var mergedBody = new List<LoweredDrawOp>(optBranches[0].Body.Count + ic2.Branches[0].Body.Count);
                            mergedBody.AddRange(optBranches[0].Body);
                            mergedBody.AddRange(ic2.Branches[0].Body);
                            next.Add(new IfChainOp([optBranches[0] with { Body = mergedBody }]));
                            i += 2;
                            changed = true;
                            continue;
                        }
                    }

                    next.Add(rebuilt);
                    i++;
                    continue;
                }

                // 3. Drop redundant consecutive SetTexturesFlushOp with identical phase & censor hint.
                if (op is SetTexturesFlushOp f1
                    && i + 1 < cur.Count
                    && cur[i + 1] is SetTexturesFlushOp f2
                    && f1.Phase == f2.Phase
                    && f1.CensorHint == f2.CensorHint)
                {
                    next.Add(f1);
                    i += 2;
                    changed = true;
                    continue;
                }

                // 4. Merge adjacent contiguous RfxDrawOp calls.
                if (op is RfxDrawOp r1 && r1.Count is { } rc1)
                {
                    if (rc1 <= 0)
                    {
                        i++;
                        changed = true;
                        continue;
                    }
                    if (i + 1 < cur.Count && cur[i + 1] is RfxDrawOp r2 && r2.Count is { } rc2)
                    {
                        if (rc2 <= 0)
                        {
                            next.Add(r1);
                            i += 2;
                            changed = true;
                            continue;
                        }
                        if (r1.BaseVertex == r2.BaseVertex
                            && r1.Start + rc1 == r2.Start
                            && rc1 % 3 == 0 && rc2 % 3 == 0 && r1.Start % 3 == 0)
                        {
                            next.Add(new RfxDrawOp(rc1 + rc2, r1.Start, r1.BaseVertex));
                            i += 2;
                            changed = true;
                            continue;
                        }
                    }
                }

                // 5. Merge adjacent contiguous DrawIndexedOp calls.
                if (op is DrawIndexedOp d1 && d1.Count is { } dc1)
                {
                    if (dc1 <= 0)
                    {
                        i++;
                        changed = true;
                        continue;
                    }
                    if (i + 1 < cur.Count && cur[i + 1] is DrawIndexedOp d2 && d2.Count is { } dc2)
                    {
                        if (dc2 <= 0)
                        {
                            next.Add(d1);
                            i += 2;
                            changed = true;
                            continue;
                        }
                        if (d1.BaseVertex == d2.BaseVertex
                            && d1.Start + dc1 == d2.Start
                            && dc1 % 3 == 0 && dc2 % 3 == 0 && d1.Start % 3 == 0)
                        {
                            next.Add(new DrawIndexedOp(dc1 + dc2, d1.Start, d1.BaseVertex));
                            i += 2;
                            changed = true;
                            continue;
                        }
                    }
                }

                next.Add(op);
                i++;
            }

            cur = next;
        }

        return cur;
    }

    /// <summary>
    /// Expands an <see cref="IniExprNode"/> boolean expression into Disjunctive Normal Form (DNF)
    /// clauses (outer list = OR, inner list = AND). Returns <c>null</c> on unary negation of a
    /// binary expression, or when clause count exceeds <paramref name="maxIntermediateClauses"/> /
    /// <paramref name="maxFinalClauses"/>.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<IniExprNode>>? TryExpandExprToDnf(
        IniExprNode expr,
        int maxIntermediateClauses = 32,
        int maxFinalClauses = 16)
    {
        List<List<IniExprNode>>? Expand(IniExprNode node)
        {
            switch (node)
            {
                case IniUnaryExpr { Operator: "!" } u when u.Operand is IniBinaryExpr:
                    return null;

                case IniBinaryExpr { Operator: "||" } b:
                {
                    var left = Expand(b.Left);
                    if (left is null) return null;
                    var right = Expand(b.Right);
                    if (right is null) return null;
                    var merged = new List<List<IniExprNode>>(left.Count + right.Count);
                    merged.AddRange(left);
                    merged.AddRange(right);
                    return merged.Count > maxIntermediateClauses ? null : merged;
                }

                case IniBinaryExpr { Operator: "&&" } b:
                {
                    var left = Expand(b.Left);
                    if (left is null) return null;
                    var right = Expand(b.Right);
                    if (right is null) return null;
                    var combined = new List<List<IniExprNode>>(left.Count * right.Count);
                    foreach (var lc in left)
                    {
                        foreach (var rc in right)
                        {
                            var merged = new List<IniExprNode>(lc.Count + rc.Count);
                            var seenAtomKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            foreach (var atom in lc)
                            {
                                if (seenAtomKeys.Add(IniExprPrinter.Print(atom)))
                                {
                                    merged.Add(atom);
                                }
                            }
                            foreach (var atom in rc)
                            {
                                if (seenAtomKeys.Add(IniExprPrinter.Print(atom)))
                                {
                                    merged.Add(atom);
                                }
                            }
                            combined.Add(merged);
                            if (combined.Count > maxIntermediateClauses) return null;
                        }
                    }
                    return combined;
                }

                default:
                    return [[node]];
            }
        }

        var raw = Expand(expr);
        if (raw is null || raw.Count == 0)
        {
            return null;
        }

        // Deduplicate identical conjunction clauses while preserving order.
        var deduped = new List<IReadOnlyList<IniExprNode>>(raw.Count);
        var seenClauses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var clause in raw)
        {
            var key = string.Join(" && ", clause.Select(IniExprPrinter.Print));
            if (seenClauses.Add(key))
            {
                deduped.Add(clause);
            }
        }

        return deduped.Count == 0 || deduped.Count > maxFinalClauses ? null : deduped;
    }

    private static List<LoweredDrawOp> ExpandCompoundIfOps(
        IReadOnlyList<LoweredDrawOp> ops,
        int maxDnfClauses)
    {
        var result = new List<LoweredDrawOp>(ops.Count);
        foreach (var op in ops)
        {
            if (op is not IfChainOp ic)
            {
                result.Add(op);
                continue;
            }

            // Expand inner bodies and rewrite predicates on every branch.
            var normalizedBranches = new List<LoweredIfBranch>(ic.Branches.Count);
            foreach (var br in ic.Branches)
            {
                var ast = br.ConditionAst;
                if (ast is null && !string.IsNullOrWhiteSpace(br.ConditionRaw))
                {
                    ast = IniExprParser.TryParse(br.ConditionRaw, out _);
                }
                if (ast is not null)
                {
                    ast = RewriteDx11Predicates(ast);
                }
                var raw = ast is not null ? IniExprPrinter.Print(ast) : br.ConditionRaw;
                if (br.ConditionRaw is not null
                    && ast is IniBinaryExpr { Operator: "||" }
                    && br.ConditionRaw.TrimStart().StartsWith('(')
                    && br.ConditionRaw.TrimEnd().EndsWith(')')
                    && raw is not null
                    && !raw.StartsWith('('))
                {
                    raw = $"({raw})";
                }
                var inner = ExpandCompoundIfOps(br.Body, maxDnfClauses);
                normalizedBranches.Add(new LoweredIfBranch(raw, ast, inner));
            }

            // Only expand standalone single-branch `if <cond> ... endif` with mixed `&&`/`||` or nested grouping.
            if (normalizedBranches.Count == 1
                && normalizedBranches[0].ConditionAst is { } condAst
                && NeedsDnfExpansion(condAst))
            {
                var dnf = TryExpandExprToDnf(condAst, maxIntermediateClauses: 32, maxFinalClauses: maxDnfClauses);
                if (dnf is { Count: > 0 })
                {
                    var expandedBranches = new List<LoweredIfBranch>(dnf.Count);
                    foreach (var clause in dnf)
                    {
                        var clauseAst = BuildLeftAssocAnd(clause);
                        var clauseRaw = IniExprPrinter.Print(clauseAst);
                        expandedBranches.Add(new LoweredIfBranch(clauseRaw, clauseAst, normalizedBranches[0].Body));
                    }
                    result.Add(new IfChainOp(expandedBranches));
                    continue;
                }
            }

            result.Add(new IfChainOp(normalizedBranches));
        }

        return result;
    }

    private static bool NeedsDnfExpansion(IniExprNode expr)
    {
        var hasAnd = false;
        var hasOr = false;

        void Walk(IniExprNode n)
        {
            if (n is IniBinaryExpr b)
            {
                if (b.Operator == "&&") hasAnd = true;
                else if (b.Operator == "||") hasOr = true;
                Walk(b.Left);
                Walk(b.Right);
            }
            else if (n is IniUnaryExpr u)
            {
                Walk(u.Operand);
            }
        }

        Walk(expr);
        return hasAnd && hasOr;
    }

    private static IniExprNode BuildLeftAssocAnd(IReadOnlyList<IniExprNode> atoms)
    {
        var acc = atoms[0];
        for (var i = 1; i < atoms.Count; i++)
        {
            acc = new IniBinaryExpr("&&", acc, atoms[i]);
        }
        return acc;
    }

    private static bool ConditionContainsResourceProp(IniExprNode expr) => expr switch
    {
        IniResourcePropExpr => true,
        IniUnaryExpr u => ConditionContainsResourceProp(u.Operand),
        IniBinaryExpr b => ConditionContainsResourceProp(b.Left) || ConditionContainsResourceProp(b.Right),
        _ => false
    };

    private static bool IsSafeToCoalesceIfBody(IReadOnlyList<LoweredDrawOp> body)
    {
        foreach (var op in DrawLoweringPass.EnumerateAllOps(body))
        {
            switch (op)
            {
                case VarDeclOp:
                    return false;
                case AssignOp a when a.Target.TrimStart().StartsWith('$'):
                    return false;
                case RunOp r:
                    var tgt = r.TargetSection.Trim();
                    if (!tgt.Equals(Dx12ModService.SharedSetTexturesCommandListName, StringComparison.OrdinalIgnoreCase)
                        && !tgt.Equals(Dx12ModService.SharedRfxDrawCommandListName, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                    break;
            }
        }
        return true;
    }

    // --- 2. AST [Present] Partitioning ---

    public static (List<IniStmtNode> PresentStmts, List<IniStmtNode> DeferredPreSkinComputeStmts)
        PartitionPresentSections(
            IReadOnlyList<IniSectionNode> presentSections,
            IReadOnlySet<string> strippedSections,
            IReadOnlySet<string> shapePipeResources,
            IReadOnlySet<string> computeCommandLists,
            IReadOnlySet<string>? uiSavedSlotResources = null)
    {
        var (keptSections, deferred) = PartitionPresentSectionInstances(
            presentSections,
            strippedSections,
            shapePipeResources,
            computeCommandLists,
            uiSavedSlotResources);
        var flatPresent = keptSections.SelectMany(s => s.Statements).ToList();
        return (flatPresent, deferred);
    }

    private static (List<IniSectionNode> KeptSections, List<IniStmtNode> DeferredPreSkinComputeStmts)
        PartitionPresentSectionInstances(
            IReadOnlyList<IniSectionNode> presentSections,
            IReadOnlySet<string> strippedSections,
            IReadOnlySet<string> shapePipeResources,
            IReadOnlySet<string> computeCommandLists,
            IReadOnlySet<string>? uiSavedSlotResources)
    {
        var keptSections = new List<IniSectionNode>(presentSections.Count);
        var deferredOut = new List<IniStmtNode>();

        foreach (var sec in presentSections)
        {
            var presentStmts = new List<IniStmtNode>(sec.Statements.Count);
            foreach (var stmt in sec.Statements)
            {
                var (presentPart, deferredPart) = SplitPresentStmt(
                    stmt,
                    strippedSections,
                    shapePipeResources,
                    computeCommandLists,
                    uiSavedSlotResources);
                if (deferredPart is not null)
                {
                    deferredOut.Add(deferredPart);
                }
                if (presentPart is not null)
                {
                    presentStmts.Add(presentPart);
                }
            }

            if (presentStmts.Count > 0)
            {
                keptSections.Add(sec with { Statements = presentStmts });
            }
        }

        return (keptSections, deferredOut);
    }

    private static (IniStmtNode? PresentPart, IniStmtNode? DeferredPart) SplitPresentStmt(
        IniStmtNode stmt,
        IReadOnlySet<string> strippedSections,
        IReadOnlySet<string> shapePipeResources,
        IReadOnlySet<string> computeCommandLists,
        IReadOnlySet<string>? uiSavedSlotResources)
    {
        var callsCompute = DrawLoweringPass.EnumerateAllStmts([stmt])
            .OfType<IniRunStmt>()
            .Any(r => computeCommandLists.Contains(r.TargetSection.Trim()));
        if (!callsCompute)
        {
            return (FilterPresentStmt(stmt, strippedSections, shapePipeResources, uiSavedSlotResources), null);
        }

        var callsNonCompute = DrawLoweringPass.EnumerateAllStmts([stmt])
            .OfType<IniRunStmt>()
            .Any(r =>
            {
                var t = r.TargetSection.Trim();
                return !computeCommandLists.Contains(t) && !strippedSections.Contains(t);
            });
        if (!callsNonCompute)
        {
            return (null, FilterPresentStmt(stmt, strippedSections, shapePipeResources, uiSavedSlotResources: null));
        }

        if (stmt is IniIfChainStmt ic)
        {
            var presentBranches = new List<IniIfBranch>(ic.Branches.Count);
            var deferredBranches = new List<IniIfBranch>(ic.Branches.Count);
            var hasPresent = false;
            var hasDeferred = false;

            foreach (var br in ic.Branches)
            {
                var condRaw = br.ConditionRaw is not null
                    ? ExternalLibraryAdapter.NeutralizeStrippedExternalVarsInExpression(br.ConditionRaw)
                    : null;
                var condAst = br.ConditionAst;
                if (condRaw is not null && !string.Equals(condRaw, br.ConditionRaw, StringComparison.Ordinal))
                {
                    condAst = IniExprParser.TryParse(condRaw, out _) ?? condAst;
                }

                var pBody = new List<IniStmtNode>();
                var dBody = new List<IniStmtNode>();
                foreach (var child in br.Body)
                {
                    var (pChild, dChild) = SplitPresentStmt(
                        child,
                        strippedSections,
                        shapePipeResources,
                        computeCommandLists,
                        uiSavedSlotResources);
                    if (pChild is not null)
                    {
                        pBody.Add(pChild);
                        hasPresent = true;
                    }
                    if (dChild is not null)
                    {
                        dBody.Add(dChild);
                        hasDeferred = true;
                    }
                }

                presentBranches.Add(br with { ConditionRaw = condRaw, ConditionAst = condAst, Body = pBody });
                deferredBranches.Add(br with { ConditionRaw = condRaw, ConditionAst = condAst, Body = dBody });
            }

            return (
                hasPresent ? ic with { Branches = presentBranches } : null,
                hasDeferred ? ic with { Branches = deferredBranches } : null);
        }

        return (null, FilterPresentStmt(stmt, strippedSections, shapePipeResources, uiSavedSlotResources: null));
    }

    private static IniStmtNode? FilterPresentStmt(
        IniStmtNode stmt,
        IReadOnlySet<string> strippedSections,
        IReadOnlySet<string> shapePipeResources,
        IReadOnlySet<string>? uiSavedSlotResources)
    {
        switch (stmt)
        {
            case IniRunStmt r:
            {
                var target = r.TargetSection.Trim();
                if (strippedSections.Contains(target)) return null;
                var syn = $"run = {target}";
                if (ExternalLibraryAdapter.ShouldDropExternalStatementLine(syn, syn, preserveStandardRabbitFxPbrSlots: true))
                {
                    return null;
                }
                return r;
            }

            case IniAssignmentStmt a:
            {
                var lhs = a.LeftTarget.Trim();
                var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                var syn = $"{lhs} = {a.RightRawValue}";
                if (ExternalLibraryAdapter.ShouldDropExternalStatementLine(syn, syn, preserveStandardRabbitFxPbrSlots: true))
                {
                    return null;
                }

                if (a.Modifier == IniBindModifier.CopyDesc && shapePipeResources.Contains(lhs))
                {
                    return null;
                }

                if (a.Modifier == IniBindModifier.Ref && lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                {
                    var m = SavedUiSlotRefRegex.Match(rhs);
                    if (m.Success
                        && int.TryParse(m.Groups[1].Value, out var saveSlot)
                        && saveSlot >= 50
                        && (uiSavedSlotResources is null || uiSavedSlotResources.Contains(lhs)))
                    {
                        return null;
                    }
                }

                if (uiSavedSlotResources is { Count: > 0 })
                {
                    var psM = PsSlotTargetRegex.Match(lhs);
                    if (psM.Success
                        && int.TryParse(psM.Groups[1].Value, out var psSlot)
                        && psSlot >= 50
                        && uiSavedSlotResources.Contains(rhs))
                    {
                        return a with { RightRawValue = "null", Modifier = IniBindModifier.Direct, CleanTargetExpr = "null" };
                    }
                }

                var neutRight = ExternalLibraryAdapter.NeutralizeStrippedExternalVarsInExpression(a.RightRawValue);
                if (!string.Equals(neutRight, a.RightRawValue, StringComparison.Ordinal))
                {
                    var neutClean = a.CleanTargetExpr is not null
                        ? ExternalLibraryAdapter.NeutralizeStrippedExternalVarsInExpression(a.CleanTargetExpr)
                        : neutRight.Trim();
                    return a with { RightRawValue = neutRight, CleanTargetExpr = neutClean };
                }

                return a;
            }

            case IniIfChainStmt ic:
            {
                var newBranches = new List<IniIfBranch>(ic.Branches.Count);
                var hasAnyActionable = false;
                foreach (var br in ic.Branches)
                {
                    var condRaw = br.ConditionRaw is not null
                        ? ExternalLibraryAdapter.NeutralizeStrippedExternalVarsInExpression(br.ConditionRaw)
                        : null;
                    var condAst = br.ConditionAst;
                    if (condRaw is not null && !string.Equals(condRaw, br.ConditionRaw, StringComparison.Ordinal))
                    {
                        condAst = IniExprParser.TryParse(condRaw, out _) ?? condAst;
                    }

                    var body = new List<IniStmtNode>(br.Body.Count);
                    foreach (var child in br.Body)
                    {
                        var filtered = FilterPresentStmt(child, strippedSections, shapePipeResources, uiSavedSlotResources);
                        if (filtered is not null)
                        {
                            body.Add(filtered);
                            hasAnyActionable = true;
                        }
                    }
                    newBranches.Add(br with { ConditionRaw = condRaw, ConditionAst = condAst, Body = body });
                }
                return hasAnyActionable ? ic with { Branches = newBranches } : null;
            }

            default:
                return stmt;
        }
    }

    // --- 3. Unified Cross-[Present] Latch Debouncing ---

    public static (List<IniStmtNode> Rewritten, List<IniVarDeclStmt> AddedGlobals, int LatchCount)
        DebouncePresentLatches(
            IReadOnlyList<IniStmtNode> presentStmts,
            IReadOnlySet<string> keyWrittenVars,
            IReadOnlySet<string> persistVars,
            int graceFrames = 8)
    {
        if (presentStmts.Count < 2 || graceFrames <= 0)
        {
            return (presentStmts.ToList(), [], 0);
        }

        var synthetic = new IniSectionNode("Present", IniSectionKind.Present, 1, 1, presentStmts);
        var (sections, added, count) = DebouncePresentSections([synthetic], keyWrittenVars, persistVars, graceFrames);
        return (sections.Count > 0 ? sections[0].Statements.ToList() : [], added, count);
    }

    private static (List<IniSectionNode> Sections, List<IniVarDeclStmt> AddedGlobals, int LatchCount)
        DebouncePresentSections(
            IReadOnlyList<IniSectionNode> presentSections,
            IReadOnlySet<string> keyWrittenVars,
            IReadOnlySet<string> persistVars,
            int graceFrames)
    {
        if (presentSections.Count == 0 || graceFrames <= 0)
        {
            return (presentSections.ToList(), [], 0);
        }

        // Flatten depth-0 statements with (sectionIndex, stmtIndex) provenance so latches spanning
        // `[Present #1]` -> `[Present #2]` are detected identically to single-section latches!
        var flat = new List<(int SecIdx, int StmtIdx, IniStmtNode Stmt)>();
        for (var si = 0; si < presentSections.Count; si++)
        {
            var stmts = presentSections[si].Statements;
            for (var ti = 0; ti < stmts.Count; ti++)
            {
                flat.Add((si, ti, stmts[ti]));
            }
        }

        var latchCandidates = new Dictionary<int, (string Lhs, string Rhs)>();
        for (var i = 0; i < flat.Count; i++)
        {
            if (flat[i].Stmt is not IniAssignmentStmt copyStmt || copyStmt.Phase != IniStmtPhase.Normal)
            {
                continue;
            }

            var lhs = copyStmt.LeftTarget.Trim();
            var rhs = copyStmt.RightRawValue.Trim();
            if (!VarIdentifierRegex.IsMatch(lhs) || !VarIdentifierRegex.IsMatch(rhs))
            {
                continue;
            }
            if (lhs.Equals(rhs, StringComparison.OrdinalIgnoreCase)
                || persistVars.Contains(rhs)
                || keyWrittenVars.Contains(rhs))
            {
                continue;
            }

            var hasZeroReset = false;
            for (var j = i + 1; j < flat.Count; j++)
            {
                if (flat[j].Stmt is not IniAssignmentStmt nextA
                    || nextA.Phase is not (IniStmtPhase.Normal or IniStmtPhase.Post)
                    || !nextA.LeftTarget.Trim().Equals(rhs, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (ZeroLiteralRegex.IsMatch(nextA.RightRawValue.Trim()))
                {
                    hasZeroReset = true;
                }
                break;
            }

            if (hasZeroReset)
            {
                latchCandidates[i] = (lhs, rhs);
            }
        }

        if (latchCandidates.Count == 0)
        {
            return (presentSections.ToList(), [], 0);
        }

        var addedGlobals = new List<IniVarDeclStmt>();
        var seenGraceVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var perSection = presentSections.Select(s => s.Statements.ToList()).ToArray();
        var latchCount = 0;

        foreach (var (flatIdx, pair) in latchCandidates)
        {
            var (secIdx, stmtIdx, orig) = flat[flatIdx];
            var graceVar = $"$__pb_latch_{pair.Lhs.TrimStart('$')}";
            if (seenGraceVars.Add(graceVar))
            {
                addedGlobals.Add(new IniVarDeclStmt(0, IsGlobal: true, IsPersist: false, IsLocal: false, graceVar, "0"));
            }

            var ln = orig.LineNumber;
            var rhsId = new IniIdentifierExpr(pair.Rhs);
            var graceId = new IniIdentifierExpr(graceVar);
            var zeroLit = new IniNumberLiteralExpr(0, "0");

            var cond1 = new IniBinaryExpr("!=", rhsId, zeroLit);
            var cond2 = new IniBinaryExpr(">", graceId, zeroLit);

            var rewritten = new IniIfChainStmt(ln,
            [
                new IniIfBranch(ln, IniExprPrinter.Print(cond1), cond1,
                [
                    new IniAssignmentStmt(ln, IniStmtPhase.Normal, pair.Lhs, pair.Rhs),
                    new IniAssignmentStmt(ln, IniStmtPhase.Normal, graceVar, graceFrames.ToString())
                ]),
                new IniIfBranch(ln, IniExprPrinter.Print(cond2), cond2,
                [
                    new IniAssignmentStmt(ln, IniStmtPhase.Normal, graceVar, $"{graceVar} - 1")
                ]),
                new IniIfBranch(ln, null, null,
                [
                    new IniAssignmentStmt(ln, IniStmtPhase.Normal, pair.Lhs, "0")
                ])
            ]);

            perSection[secIdx][stmtIdx] = rewritten;
            latchCount++;
        }

        var updatedSections = new List<IniSectionNode>(presentSections.Count);
        for (var si = 0; si < presentSections.Count; si++)
        {
            updatedSections.Add(presentSections[si] with { Statements = perSection[si] });
        }

        return (updatedSections, addedGlobals, latchCount);
    }

    // --- 4. AST `$active` Key Gating ---

    public static void ApplyActiveKeyGating(V4CompiledPlan plan)
    {
        if (plan.KeySections.Count == 0
            || (plan.PreSkinPlans.Count == 0 && plan.DrawPlans.Count == 0 && plan.PureTexPlans.Count == 0))
        {
            return;
        }

        // Discover `$*active*` vars assigned non-zero in PreSkin/Draw/PureTex and reset in `[Present]`.
        var assignedNonZeroVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var assignedOrder = new List<string>();
        void TrackActiveAssign(string target, string value)
        {
            var t = target.Trim();
            if (ActiveVarNameRegex.IsMatch(t) && PositiveIntRegex.IsMatch(value.Trim()))
            {
                if (assignedNonZeroVars.Add(t)) assignedOrder.Add(t);
            }
        }

        foreach (var psPlan in plan.PreSkinPlans)
        {
            if (psPlan.SourceVbSection is null) continue;
            foreach (var stmt in DrawLoweringPass.EnumerateAllStmts(psPlan.SourceVbSection.Statements))
            {
                if (stmt is IniAssignmentStmt a) TrackActiveAssign(a.LeftTarget, a.RightRawValue);
            }
        }
        foreach (var dp in plan.DrawPlans)
        {
            foreach (var op in DrawLoweringPass.EnumerateAllOps(dp.Operations))
            {
                if (op is AssignOp a) TrackActiveAssign(a.Target, a.ValueExpr);
            }
        }
        foreach (var pt in plan.PureTexPlans)
        {
            if (pt.Operations is null) continue;
            foreach (var op in DrawLoweringPass.EnumerateAllOps(pt.Operations))
            {
                if (op is AssignOp a) TrackActiveAssign(a.Target, a.ValueExpr);
            }
        }

        var presentResetVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ps in plan.PresentSections)
        {
            foreach (var stmt in DrawLoweringPass.EnumerateAllStmts(ps.Statements))
            {
                if (stmt is IniAssignmentStmt { Phase: IniStmtPhase.Post } a
                    && ActiveVarNameRegex.IsMatch(a.LeftTarget.Trim()))
                {
                    presentResetVars.Add(a.LeftTarget.Trim());
                }
            }
        }

        var primaryActiveVar = assignedOrder.FirstOrDefault(v => presentResetVars.Contains(v));
        plan.PrimaryActiveVarName = primaryActiveVar;

        bool IsAlreadyGated(string exprText)
        {
            foreach (Match m in VarTokenRegex.Matches(exprText))
            {
                var tok = m.Value;
                if (!ActiveVarNameRegex.IsMatch(tok) || !assignedNonZeroVars.Contains(tok)) continue;
                var after = exprText[(m.Index + m.Length)..];
                if (Regex.IsMatch(after, @"^[ \t]*(?:==|<=)[ \t]*0\b")) continue;
                return true;
            }
            return false;
        }

        var needsGating = new List<int>();
        for (var i = 0; i < plan.KeySections.Count; i++)
        {
            var condStmt = plan.KeySections[i].Statements
                .OfType<IniAssignmentStmt>()
                .FirstOrDefault(a => a.LeftTarget.Trim().Equals("condition", StringComparison.OrdinalIgnoreCase));
            if (condStmt is null || !IsAlreadyGated(condStmt.RightRawValue))
            {
                needsGating.Add(i);
            }
        }

        if (needsGating.Count == 0)
        {
            return;
        }

        var gateVar = primaryActiveVar ?? "$pb_active";
        var gateAst = new IniBinaryExpr(">", new IniIdentifierExpr(gateVar), new IniNumberLiteralExpr(0, "0"));
        var gateText = IniExprPrinter.Print(gateAst);

        foreach (var idx in needsGating)
        {
            var keySec = plan.KeySections[idx];
            var stmts = keySec.Statements.ToList();
            var condIdx = stmts.FindIndex(s =>
                s is IniAssignmentStmt a && a.LeftTarget.Trim().Equals("condition", StringComparison.OrdinalIgnoreCase));

            if (condIdx < 0)
            {
                stmts.Insert(0, new IniAssignmentStmt(keySec.StartLine, IniStmtPhase.Normal, "condition", gateText));
            }
            else
            {
                var origCond = (IniAssignmentStmt)stmts[condIdx];
                var parsed = IniExprParser.TryParse(origCond.RightRawValue, out _);
                string newExpr;
                if (parsed is not null)
                {
                    var replacedDead = false;
                    var rewritten = ReplaceDeadActiveNodes(parsed, assignedNonZeroVars, gateAst, gateVar, ref replacedDead);
                    var gated = DistributeGateAcrossOr(rewritten, gateAst, assignedNonZeroVars, gateText, replacedDead);
                    newExpr = IniExprPrinter.Print(gated);
                }
                else
                {
                    newExpr = $"{gateText} && {origCond.RightRawValue.Trim()}";
                }
                stmts[condIdx] = origCond with { RightRawValue = newExpr, CleanTargetExpr = newExpr };
            }

            plan.KeySections[idx] = keySec with { Statements = stmts };
        }

        if (primaryActiveVar is null)
        {
            plan.PbActiveSynthesized = true;
            EnsureGlobalDeclared(plan.MergedConstantsStmts, "$pb_active");
            EnsurePresentPostReset(plan.PresentSections, "$pb_active");
        }
    }

    private static IniExprNode ReplaceDeadActiveNodes(
        IniExprNode expr,
        HashSet<string> assignedNonZeroVars,
        IniExprNode gateAst,
        string gateVar,
        ref bool replacedDead)
    {
        switch (expr)
        {
            case IniBinaryExpr b when b.Left is IniIdentifierExpr id
                && ActiveVarNameRegex.IsMatch(id.Identifier)
                && !assignedNonZeroVars.Contains(id.Identifier)
                && b.Right is IniNumberLiteralExpr
                && b.Operator is "==" or "<=" or ">=" or ">" or "!=":
                replacedDead = true;
                return gateAst;

            case IniBinaryExpr b when b.Right is IniIdentifierExpr id
                && ActiveVarNameRegex.IsMatch(id.Identifier)
                && !assignedNonZeroVars.Contains(id.Identifier)
                && b.Left is IniNumberLiteralExpr
                && b.Operator is "==" or "<=" or ">=" or ">" or "!=":
                replacedDead = true;
                return gateAst;

            case IniIdentifierExpr id
                when ActiveVarNameRegex.IsMatch(id.Identifier)
                     && !assignedNonZeroVars.Contains(id.Identifier)
                     && !id.Identifier.Equals(gateVar, StringComparison.OrdinalIgnoreCase):
                replacedDead = true;
                return gateAst;

            case IniBinaryExpr b:
                var l = ReplaceDeadActiveNodes(b.Left, assignedNonZeroVars, gateAst, gateVar, ref replacedDead);
                var r = ReplaceDeadActiveNodes(b.Right, assignedNonZeroVars, gateAst, gateVar, ref replacedDead);
                return new IniBinaryExpr(b.Operator, l, r);

            case IniUnaryExpr u:
                return u with { Operand = ReplaceDeadActiveNodes(u.Operand, assignedNonZeroVars, gateAst, gateVar, ref replacedDead) };

            default:
                return expr;
        }
    }

    private static IniExprNode DistributeGateAcrossOr(
        IniExprNode expr,
        IniExprNode gateAst,
        HashSet<string> assignedNonZeroVars,
        string gateText,
        bool alreadyReplacedDead)
    {
        if (expr is IniBinaryExpr { Operator: "||" } orExpr)
        {
            var left = DistributeGateAcrossOr(orExpr.Left, gateAst, assignedNonZeroVars, gateText, alreadyReplacedDead);
            var right = DistributeGateAcrossOr(orExpr.Right, gateAst, assignedNonZeroVars, gateText, alreadyReplacedDead);
            return new IniBinaryExpr("||", left, right);
        }

        if (alreadyReplacedDead)
        {
            var printed = IniExprPrinter.Print(expr);
            if (printed.Contains(gateText, StringComparison.OrdinalIgnoreCase))
            {
                return expr;
            }
            if (VarTokenRegex.Matches(printed).Any(m =>
                    ActiveVarNameRegex.IsMatch(m.Value) && assignedNonZeroVars.Contains(m.Value)))
            {
                return expr;
            }
        }

        return new IniBinaryExpr("&&", gateAst, expr);
    }

    // --- 5. `$pb_skin_active` PureTex Guard ---

    public static void ApplySkinActiveGuardToPureTex(V4CompiledPlan plan)
    {
        if (plan.PreSkinPlans.Count == 0 || plan.PureTexPlans.Count == 0)
        {
            return;
        }

        var skinActiveCond = new IniBinaryExpr(
            "==",
            new IniIdentifierExpr("$pb_skin_active"),
            new IniNumberLiteralExpr(1, "1"));
        var skinActiveRaw = IniExprPrinter.Print(skinActiveCond);
        var guardedAny = false;

        for (var i = 0; i < plan.PureTexPlans.Count; i++)
        {
            var pt = plan.PureTexPlans[i];
            if (pt.Override.IsSkipOnly || pt.Override.IsFlagOnly || pt.Operations is not { Count: > 0 })
            {
                continue;
            }

            // Skip if already wrapped in `if $pb_skin_active ...`.
            if (pt.Operations.Count == 1
                && pt.Operations[0] is IfChainOp existing
                && existing.Branches.Count == 1
                && existing.Branches[0].ConditionRaw?.Contains("$pb_skin_active", StringComparison.OrdinalIgnoreCase) == true)
            {
                continue;
            }

            var wrapped = new List<LoweredDrawOp>
            {
                new IfChainOp([new LoweredIfBranch(skinActiveRaw, skinActiveCond, pt.Operations)])
            };
            plan.PureTexPlans[i] = pt with
            {
                Operations = wrapped,
                NeedsSkinActiveGuard = true,
                AllowDuplicateHash = true
            };
            guardedAny = true;
        }

        if (!guardedAny)
        {
            return;
        }

        plan.PureTexSkinActiveGuarded = true;
        EnsureGlobalDeclared(plan.MergedConstantsStmts, "$pb_skin_active");
        EnsureGlobalDeclared(plan.MergedConstantsStmts, "$pb_skin_seen");
        EnsureSkinActiveLatch(plan.PresentSections);
    }

    // --- 6. `$pb_active` Lifecycle & Undeclared Globals Synthesis ---

    // --- 5.5. Unbox Undeclared Read-Only `if` Guards (DX11 3DMigoto/ZZMI Parity, KB-056) ---

    /// <summary>
    /// In DX11 3DMigoto/ZZMI, when an <c>if</c> condition references an undeclared global <c>$var</c>
    /// (commonly left behind in stripped "Simple Toggle" free editions where the author deleted the
    /// <c>[Constants]</c> declaration and <c>[KeySwap*]</c> section but left <c>if $swapkeyN == 1</c>
    /// around <c>drawindexed</c>), the <c>if</c> line fails expression parsing and is discarded without
    /// pushing onto the flow-control stack, so its body executes unconditionally.
    /// Unboxing such single-branch guards before undeclared-global synthesis preserves DX11 parity
    /// instead of synthesizing <c>global $var = 0</c> and hiding those meshes.
    /// </summary>
    public static void UnboxUndeclaredReadOnlyIfGuards(V4CompiledPlan plan)
    {
        var declaredOrWritten = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "$pb_active",
            "$pb_skin_active"
        };

        foreach (var stmt in plan.MergedConstantsStmts)
        {
            if (stmt is IniVarDeclStmt { IsLocal: false } vd)
            {
                declaredOrWritten.Add(vd.VariableName);
            }
        }

        void CollectWrittenFromStmts(IReadOnlyList<IniStmtNode> stmts)
        {
            var locals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in DrawLoweringPass.EnumerateAllStmts(stmts))
            {
                if (s is IniVarDeclStmt { IsLocal: true } lv) locals.Add(lv.VariableName);
            }
            foreach (var s in DrawLoweringPass.EnumerateAllStmts(stmts))
            {
                if (s is IniAssignmentStmt a)
                {
                    var trimmed = a.LeftTarget.Trim();
                    if (VarIdentifierRegex.IsMatch(trimmed) && !locals.Contains(trimmed))
                    {
                        declaredOrWritten.Add(trimmed);
                    }
                }
            }
        }

        void CollectWrittenFromOps(IReadOnlyList<LoweredDrawOp> ops)
        {
            var locals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var op in DrawLoweringPass.EnumerateAllOps(ops))
            {
                if (op is VarDeclOp { IsLocal: true } lv) locals.Add(lv.VariableName);
            }
            foreach (var op in DrawLoweringPass.EnumerateAllOps(ops))
            {
                if (op is AssignOp a)
                {
                    var trimmed = a.Target.Trim();
                    if (VarIdentifierRegex.IsMatch(trimmed) && !locals.Contains(trimmed))
                    {
                        declaredOrWritten.Add(trimmed);
                    }
                }
            }
        }

        foreach (var ks in plan.KeySections) CollectWrittenFromStmts(ks.Statements);
        foreach (var ps in plan.PresentSections) CollectWrittenFromStmts(ps.Statements);
        CollectWrittenFromStmts(plan.DeferredPreSkinComputeStmts);
        foreach (var dp in plan.DrawPlans) CollectWrittenFromOps(dp.Operations);
        foreach (var pt in plan.PureTexPlans)
        {
            if (pt.Operations is not null) CollectWrittenFromOps(pt.Operations);
        }
        foreach (var helperOps in plan.LoweredHelperCommandLists.Values) CollectWrittenFromOps(helperOps);

        IReadOnlyList<LoweredDrawOp> RewriteOps(IReadOnlyList<LoweredDrawOp> ops, HashSet<string> locals)
        {
            var changed = false;
            var result = new List<LoweredDrawOp>(ops.Count);
            foreach (var op in ops)
            {
                if (op is BorrowedSo0ScopeOp bs)
                {
                    var inner = RewriteOps(bs.Body, locals);
                    if (!ReferenceEquals(inner, bs.Body)) changed = true;
                    result.Add(ReferenceEquals(inner, bs.Body) ? bs : bs with { Body = inner });
                    continue;
                }

                if (op is IfChainOp ic)
                {
                    var newBranches = new List<LoweredIfBranch>(ic.Branches.Count);
                    var branchChanged = false;
                    foreach (var br in ic.Branches)
                    {
                        var inner = RewriteOps(br.Body, locals);
                        if (!ReferenceEquals(inner, br.Body)) branchChanged = true;
                        newBranches.Add(ReferenceEquals(inner, br.Body) ? br : br with { Body = inner });
                    }

                    if (newBranches.Count == 1
                        && (newBranches[0].ConditionAst is not null || !string.IsNullOrWhiteSpace(newBranches[0].ConditionRaw)))
                    {
                        var br = newBranches[0];
                        var condText = br.ConditionAst is not null
                            ? IniExprPrinter.Print(br.ConditionAst)
                            : br.ConditionRaw;
                        var hasUndeclaredReadOnlyVar = !string.IsNullOrWhiteSpace(condText)
                            && VarTokenRegex.Matches(condText).Any(m =>
                                !locals.Contains(m.Value) && !declaredOrWritten.Contains(m.Value));
                        if (hasUndeclaredReadOnlyVar)
                        {
                            result.AddRange(br.Body);
                            changed = true;
                            continue;
                        }
                    }

                    if (branchChanged) changed = true;
                    result.Add(branchChanged ? ic with { Branches = newBranches } : ic);
                    continue;
                }

                result.Add(op);
            }

            return changed ? result : ops;
        }

        IReadOnlyList<LoweredDrawOp> ProcessSectionOps(IReadOnlyList<LoweredDrawOp> ops)
        {
            if (ops.Count == 0) return ops;
            var locals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var op in DrawLoweringPass.EnumerateAllOps(ops))
            {
                if (op is VarDeclOp { IsLocal: true } lv) locals.Add(lv.VariableName);
            }
            return RewriteOps(ops, locals);
        }

        foreach (var dp in plan.DrawPlans)
        {
            dp.Operations = ProcessSectionOps(dp.Operations);
        }

        for (var i = 0; i < plan.PureTexPlans.Count; i++)
        {
            var pt = plan.PureTexPlans[i];
            if (pt.Operations is { Count: > 0 })
            {
                var updated = ProcessSectionOps(pt.Operations);
                if (!ReferenceEquals(updated, pt.Operations))
                {
                    plan.PureTexPlans[i] = pt with { Operations = updated };
                }
            }
        }

        foreach (var helperName in plan.LoweredHelperCommandLists.Keys.ToList())
        {
            var ops = plan.LoweredHelperCommandLists[helperName];
            var updated = ProcessSectionOps(ops);
            if (!ReferenceEquals(updated, ops))
            {
                plan.LoweredHelperCommandLists[helperName] = updated;
            }
        }
    }

    public static void EnsurePbActiveAndDeclaredGlobals(V4CompiledPlan plan)
    {
        var declaredGlobals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var stmt in plan.MergedConstantsStmts)
        {
            if (stmt is IniVarDeclStmt vd && vd.IsGlobal)
            {
                declaredGlobals.Add(vd.VariableName);
            }
        }

        var referencedGlobals = new List<string>();
        var seenRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usesPbActive = plan.PbActiveSynthesized;

        void ScanText(string? text, HashSet<string> locals)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            foreach (Match m in VarTokenRegex.Matches(text))
            {
                var v = m.Value;
                if (v.Equals("$pb_active", StringComparison.OrdinalIgnoreCase))
                {
                    usesPbActive = true;
                }
                if (!locals.Contains(v) && !declaredGlobals.Contains(v) && seenRefs.Add(v))
                {
                    referencedGlobals.Add(v);
                }
            }
        }

        void ScanStmts(IReadOnlyList<IniStmtNode> stmts)
        {
            var locals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in DrawLoweringPass.EnumerateAllStmts(stmts))
            {
                if (s is IniVarDeclStmt { IsLocal: true } vd) locals.Add(vd.VariableName);
            }
            foreach (var s in DrawLoweringPass.EnumerateAllStmts(stmts))
            {
                switch (s)
                {
                    case IniVarDeclStmt vd:
                        ScanText(vd.InitialValueExpr, locals);
                        break;
                    case IniAssignmentStmt a:
                        ScanText(a.LeftTarget, locals);
                        ScanText(a.RightRawValue, locals);
                        break;
                    case IniIfChainStmt ic:
                        foreach (var br in ic.Branches)
                        {
                            ScanText(br.ConditionAst is not null ? IniExprPrinter.Print(br.ConditionAst) : br.ConditionRaw, locals);
                        }
                        break;
                    case IniUnknownStmt u:
                        ScanText(u.RawText, locals);
                        break;
                }
            }
        }

        void ScanOps(IReadOnlyList<LoweredDrawOp> ops)
        {
            var locals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var op in DrawLoweringPass.EnumerateAllOps(ops))
            {
                if (op is VarDeclOp { IsLocal: true } vd) locals.Add(vd.VariableName);
            }
            foreach (var op in DrawLoweringPass.EnumerateAllOps(ops))
            {
                switch (op)
                {
                    case AssignOp a:
                        ScanText(a.Target, locals);
                        ScanText(a.ValueExpr, locals);
                        break;
                    case VarDeclOp vd:
                        ScanText(vd.InitialValueExpr, locals);
                        break;
                    case IfChainOp ic:
                        foreach (var br in ic.Branches)
                        {
                            ScanText(br.ConditionAst is not null ? IniExprPrinter.Print(br.ConditionAst) : br.ConditionRaw, locals);
                        }
                        break;
                    case TtlParamOp tp:
                        ScanText(tp.ValueExpr, locals);
                        break;
                    case RfxParamOp rp:
                        ScanText(rp.ValueExpr, locals);
                        break;
                    case KmcParamOp kp:
                        ScanText(kp.ValueExpr, locals);
                        break;
                    case RawPassthroughOp raw:
                        ScanText(raw.Text, locals);
                        break;
                }
            }
        }

        foreach (var ps in plan.PresentSections) ScanStmts(ps.Statements);
        ScanStmts(plan.DeferredPreSkinComputeStmts);
        foreach (var ks in plan.KeySections) ScanStmts(ks.Statements);
        foreach (var dp in plan.DrawPlans) ScanOps(dp.Operations);
        foreach (var pt in plan.PureTexPlans)
        {
            if (pt.Operations is not null) ScanOps(pt.Operations);
        }
        foreach (var helperOps in plan.LoweredHelperCommandLists.Values) ScanOps(helperOps);
        if (plan.Graph.SalvagedPsEpilogueByOverrideSection.Count > 0)
        {
            var emptyLocals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ep in plan.Graph.SalvagedPsEpilogueByOverrideSection.Values)
            {
                foreach (var preLine in ep.PreDrawCommonLines) ScanText(preLine, emptyLocals);
                foreach (var postLine in ep.PostDrawResetLines) ScanText(postLine, emptyLocals);
            }
        }

        if (usesPbActive)
        {
            EnsureGlobalDeclared(plan.MergedConstantsStmts, "$pb_active");
            EnsurePresentPostReset(plan.PresentSections, "$pb_active");
            declaredGlobals.Add("$pb_active");
        }

        foreach (var v in referencedGlobals)
        {
            if (declaredGlobals.Add(v))
            {
                plan.MergedConstantsStmts.Add(new IniVarDeclStmt(0, IsGlobal: true, IsPersist: false, IsLocal: false, v, "0"));
            }
        }
    }

    // --- Shared Helpers ---

    private static HashSet<string> CollectComputeCommandLists(V4CompiledPlan plan)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var texCsNames = plan.Semantics.Frontend.TextureComputeShaders?.Keys
            .ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var morphSec in plan.Graph.EmittedStandaloneMorphShaderSections)
        {
            texCsNames.Add(morphSec.Name);
        }

        // Collect HLSL files belonging to 2D UI overlay shaders (e.g. Text.hlsl shared by CustomShaderDrawText GS
        // and CustomShaderFormatText CS). Sibling UI text formatter CS shaders run natively in Present via
        // DX12ImmediatePresentGpuRunner and must NOT be hoisted into [CommandList_PreSkin_*].
        var uiOverlayHlslFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in plan.Graph.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind == IniSectionKind.CustomShader
                    && plan.Graph.ClassifiedShaders.TryGetValue(sec.Name, out var ci)
                    && ci.Category == Reflection.HlslSemanticCategory.UiOverlay2D)
                {
                    foreach (var a in DrawLoweringPass.EnumerateAllStmts(sec.Statements).OfType<IniAssignmentStmt>())
                    {
                        var k = a.LeftTarget.Trim();
                        if (k.Equals("vs", StringComparison.OrdinalIgnoreCase)
                            || k.Equals("gs", StringComparison.OrdinalIgnoreCase)
                            || k.Equals("ps", StringComparison.OrdinalIgnoreCase))
                        {
                            var f = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                            if (!string.IsNullOrEmpty(f) && !f.Equals("null", StringComparison.OrdinalIgnoreCase))
                                uiOverlayHlslFiles.Add(f);
                        }
                    }
                }
            }
        }

        var cmdLists = new List<IniSectionNode>();
        foreach (var doc in plan.Graph.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind == IniSectionKind.CommandList)
                {
                    cmdLists.Add(sec);
                }
                else if (sec.Kind == IniSectionKind.CustomShader
                         && DrawLoweringPass.EnumerateAllStmts(sec.Statements).OfType<IniAssignmentStmt>()
                             .FirstOrDefault(a => a.LeftTarget.Trim().Equals("cs", StringComparison.OrdinalIgnoreCase)
                                       && !string.Equals((a.CleanTargetExpr ?? a.RightRawValue).Trim(), "null", StringComparison.OrdinalIgnoreCase)) is { } csAssign)
                {
                    var csFile = (csAssign.CleanTargetExpr ?? csAssign.RightRawValue).Trim();
                    if (!uiOverlayHlslFiles.Contains(csFile))
                    {
                        texCsNames.Add(sec.Name);
                    }
                }
            }
        }

        set.UnionWith(texCsNames);

        foreach (var cmd in cmdLists)
        {
            var hasDispatch = DrawLoweringPass.EnumerateAllStmts(cmd.Statements).Any(s => s switch
            {
                IniAssignmentStmt a => ComputeDispatchTargetRegex.IsMatch(a.LeftTarget.Trim()),
                IniRunStmt r => texCsNames.Contains(r.TargetSection.Trim()),
                _ => false
            });
            if (hasDispatch)
            {
                set.Add(cmd.Name);
            }
        }

        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var cmd in cmdLists)
            {
                if (set.Contains(cmd.Name)) continue;
                if (DrawLoweringPass.EnumerateAllStmts(cmd.Statements)
                    .OfType<IniRunStmt>()
                    .Any(r => set.Contains(r.TargetSection.Trim())))
                {
                    set.Add(cmd.Name);
                    changed = true;
                }
            }
        }

        return set;
    }

    private static HashSet<string> CollectUiSavedSlotResources(ModExecutionGraph meg)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                foreach (var a in DrawLoweringPass.EnumerateAllStmts(sec.Statements).OfType<IniAssignmentStmt>())
                {
                    if (a.Modifier == IniBindModifier.Ref && a.LeftTarget.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                    {
                        var m = SavedUiSlotRefRegex.Match((a.CleanTargetExpr ?? a.RightRawValue).Trim());
                        if (m.Success && int.TryParse(m.Groups[1].Value, out var slot) && slot >= 50)
                        {
                            result.Add(a.LeftTarget.Trim());
                        }
                    }
                }
            }
        }
        return result;
    }

    private static HashSet<string> CollectKeyWrittenVariables(IReadOnlyList<IniSectionNode> keySections)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ks in keySections)
        {
            foreach (var a in DrawLoweringPass.EnumerateAllStmts(ks.Statements).OfType<IniAssignmentStmt>())
            {
                if (a.LeftTarget.StartsWith('$'))
                {
                    result.Add(a.LeftTarget.Trim());
                }
            }
        }
        return result;
    }

    private static HashSet<string> CollectPersistVariables(IReadOnlyList<IniStmtNode> constantsStmts)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var vd in constantsStmts.OfType<IniVarDeclStmt>())
        {
            if (vd.IsPersist)
            {
                result.Add(vd.VariableName);
            }
        }
        return result;
    }

    private static void AppendUniqueGlobals(List<IniStmtNode> constantsStmts, IEnumerable<IniVarDeclStmt> toAdd)
    {
        var existing = constantsStmts
            .OfType<IniVarDeclStmt>()
            .Where(vd => vd.IsGlobal)
            .Select(vd => vd.VariableName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var vd in toAdd)
        {
            if (existing.Add(vd.VariableName))
            {
                constantsStmts.Add(vd);
            }
        }
    }

    private static void EnsureGlobalDeclared(List<IniStmtNode> constantsStmts, string varName)
    {
        if (!constantsStmts.OfType<IniVarDeclStmt>().Any(vd =>
                vd.IsGlobal && vd.VariableName.Equals(varName, StringComparison.OrdinalIgnoreCase)))
        {
            constantsStmts.Add(new IniVarDeclStmt(0, IsGlobal: true, IsPersist: false, IsLocal: false, varName, "0"));
        }
    }

    /// <summary>
    /// 跨帧锁存：持续渲染期间下一帧刚录制时 $pb_skin_active 已是上一帧的 1，
    /// 避免 DX12 多线程 CommandList 录制下 PureTex 段先于 PreSkin/Draw 置位而被挡掉。
    /// [Present] 执行 $pb_skin_active = $pb_skin_seen，并在帧末 post 复位探针 $pb_skin_seen = 0。
    /// </summary>
    internal static void EnsureSkinActiveLatch(List<IniSectionNode> presentSections)
    {
        const string active = "$pb_skin_active";
        const string seen = "$pb_skin_seen";

        if (presentSections.Count == 0)
        {
            presentSections.Add(new IniSectionNode("Present", IniSectionKind.Present, 1, 1,
            [
                new IniAssignmentStmt(0, IniStmtPhase.Normal, active, seen),
                new IniAssignmentStmt(0, IniStmtPhase.Post, seen, "0")
            ]));
            return;
        }

        // 去掉旧的 `post $pb_skin_active = 0`（改为锁存）
        for (var i = 0; i < presentSections.Count; i++)
        {
            var stmts = presentSections[i].Statements
                .Where(s => !(s is IniAssignmentStmt { Phase: IniStmtPhase.Post } a
                              && a.LeftTarget.Trim().Equals(active, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            presentSections[i] = presentSections[i] with { Statements = stmts };
        }

        var first = presentSections[0];
        var newStmts = first.Statements.ToList();
        if (!newStmts.Any(s => s is IniAssignmentStmt a
                               && a.LeftTarget.Trim().Equals(active, StringComparison.OrdinalIgnoreCase)))
        {
            newStmts.Insert(0, new IniAssignmentStmt(0, IniStmtPhase.Normal, active, seen));
        }
        if (!newStmts.Any(s => s is IniAssignmentStmt { Phase: IniStmtPhase.Post } a
                               && a.LeftTarget.Trim().Equals(seen, StringComparison.OrdinalIgnoreCase)))
        {
            newStmts.Add(new IniAssignmentStmt(0, IniStmtPhase.Post, seen, "0"));
        }
        presentSections[0] = first with { Statements = newStmts };
    }

    private static void EnsurePresentPostReset(List<IniSectionNode> presentSections, string varName)
    {
        var hasReset = presentSections.Any(ps => ps.Statements.Any(s =>
            s is IniAssignmentStmt { Phase: IniStmtPhase.Post } a
            && a.LeftTarget.Trim().Equals(varName, StringComparison.OrdinalIgnoreCase)));
        if (hasReset)
        {
            return;
        }

        var resetStmt = new IniAssignmentStmt(0, IniStmtPhase.Post, varName, "0");
        if (presentSections.Count > 0)
        {
            var stmts = presentSections[0].Statements.ToList();
            stmts.Insert(0, resetStmt);
            presentSections[0] = presentSections[0] with { Statements = stmts };
        }
        else
        {
            presentSections.Add(new IniSectionNode("Present", IniSectionKind.Present, 1, 1, [resetStmt]));
        }
    }
}
