using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4.Ast;

namespace ProjectBunny.Core.Services.ConverterV4.Graph;

/// <summary>
/// Phase 2 AST compiler pass handling cross-part borrowed draws and Stream Output (<c>so0</c>) aliasing:
/// <list type="number">
///   <item>Relocates cross-part <c>vs-cb1</c> borrowed sub-draws on <see cref="IniSectionNode"/> / <see cref="IniIfChainStmt"/> AST (zero <c>depthAt[]</c> line counting), carrying explicit <see cref="TextureScopeBinding"/>s and restoring producer textures when needed.</item>
///   <item>Collects <see cref="V4CompiledPlan.So0ProducerKeyByAlias"/> and <see cref="V4CompiledPlan.PersistentSkinnedOutPreSkinKeys"/>.</item>
///   <item>Strips innermost unbacked cross-part <c>so0</c> borrow <c>if</c> blocks (preserving <c>if/else</c> chains) bottom-up.</item>
///   <item>Unwraps mirrored producer skip-guards (<c>if &lt;cond&gt; [empty] else &lt;fallback&gt; endif</c>) across all draw plans bottom-up.</item>
///   <item>Synchronizes modified AST sections back to <see cref="V4CompiledPlan.LegacyMatch"/> for the Phases 2–3 emission bridge.</item>
/// </list>
/// </summary>
internal static class CrossPartBorrowPass
{
    private static readonly Regex HeaderOrHandlingKeyRx = new(
        @"^(?:hash|match_first_index|match_index_count|match_priority|handling)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RealTexSlotTargetRx = new(
        @"^(?:Resource\\(?:ZZMI|PB|RabbitFX)\\[A-Za-z0-9_]+|ps-t\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PsSlotTargetRx = new(
        @"^ps-t\d+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FrameworkTexTargetRx = new(
        @"^Resource\\(?:ZZMI|PB|RabbitFX)\\[A-Za-z0-9_]+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static void Apply(V4CompiledPlan plan)
    {
        plan.So0ProducerKeyByAlias.Clear();
        plan.PersistentSkinnedOutPreSkinKeys.Clear();
        plan.InPlaceVsCb1Aliases.Clear();
        plan.StrippedUnmergedSo0Conditions.Clear();

        // Populate structural BorrowedSo0Draws from matching stage (e.g. RedirectPureSo0BorrowedDrawsToProducerPart).
        foreach (var dp in plan.DrawPlans)
        {
            if (dp.SourceDraw.CrossPartBorrowedDraws is { Count: > 0 })
            {
                dp.BorrowedSo0Draws = dp.SourceDraw.CrossPartBorrowedDraws
                    .Select(b => new BorrowedDrawPlan(b.Draw, b.ProducerPart, b.ProducerRange))
                    .ToList();
            }
            else
            {
                dp.BorrowedSo0Draws = [];
            }
        }

        // Step 1: Relocate cross-part vs-cb1 borrowed sub-draws on AST before so0 scanning.
        RelocateVsCb1BorrowedDraws(plan);

        // Step 2: Collect so0 producer alias map & persistent SkinnedOut keys.
        CollectSo0ProducersAndPersistentKeys(plan);

        // Step 3: Strip unbacked cross-part so0 borrow blocks bottom-up on AST.
        var backedPreSkinKeys = ComputeBackedPreSkinKeys(plan);
        if (plan.So0ProducerKeyByAlias.Count > 0)
        {
            var unbackedSo0Aliases = plan.So0ProducerKeyByAlias
                .Where(kv => !backedPreSkinKeys.Contains(kv.Value.PreSkinKey))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

            if (unbackedSo0Aliases.Count > 0)
            {
                StripUnmergedSo0BorrowBlocksAst(plan, unbackedSo0Aliases);
            }
        }

        // Step 4: Unwrap mirrored skip guards across ALL draw plans when matching consumer borrow was stripped.
        if (plan.StrippedUnmergedSo0Conditions.Count > 0)
        {
            UnwrapMirroredSo0SkipGuardsAst(plan);
        }

        // Step 5: Sync any AST-modified CompiledDrawPlan back to LegacyMatch.MatchedDraws for Phases 2–3 bridge.
        SyncModifiedDrawsToLegacyMatch(plan);
    }

    internal static HashSet<string> ComputeBackedPreSkinKeys(V4CompiledPlan plan)
    {
        var backed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dp in plan.DrawPlans)
        {
            var part = dp.TargetPart;
            var vg = dp.VbGroup;
            var draw = dp.SourceDraw;
            if (part.PreSkin is null || vg is null || draw.IsNullIb) continue;

            var hasIb = !string.IsNullOrEmpty(draw.IndexResource)
                || HasAnyIbAssignment(GetEffectiveStatements(dp));
            if (!hasIb && !draw.IsSkipOnlyPreSkinProducer) continue;

            var hasVariants = vg.Variants.Count > 0
                || (!string.IsNullOrEmpty(vg.PositionResource) && !string.IsNullOrEmpty(vg.BlendResource));
            if (!hasVariants) continue;

            var key = part.PreSkin.T0PositionHash.ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(key))
            {
                backed.Add(key);
            }
        }
        return backed;
    }

    private static void RelocateVsCb1BorrowedDraws(V4CompiledPlan plan)
    {
        if (plan.DrawPlans.Count < 2) return;

        // 1. Discover producer draws that capture `ResourceX = copy vs-cb1`.
        var cb1ProducerByAlias = new Dictionary<string, (int DrawIndex, string PartId)>(StringComparer.OrdinalIgnoreCase);
        var effectiveStmtsCache = new IReadOnlyList<IniStmtNode>[plan.DrawPlans.Count];
        for (var i = 0; i < plan.DrawPlans.Count; i++)
        {
            var dp = plan.DrawPlans[i];
            if (dp.SourceDraw.IsNullIb || dp.TargetPart.PreSkin is null) continue;
            var stmts = GetEffectiveStatements(dp);
            effectiveStmtsCache[i] = stmts;
            CollectCb1CaptureAliases(stmts, i, dp.TargetPart.PartId, cb1ProducerByAlias);
        }

        if (cb1ProducerByAlias.Count == 0) return;

        var appendedByProducer = new Dictionary<int, List<RelocatedVsCb1Block>>();
        var relocatedIbByProducer = new Dictionary<int, string>();
        var producerOwnScopeByIdx = new Dictionary<int, TextureScopeBinding?>();

        for (var cIdx = 0; cIdx < plan.DrawPlans.Count; cIdx++)
        {
            var cPlan = plan.DrawPlans[cIdx];
            var cDraw = cPlan.SourceDraw;
            var cPart = cPlan.TargetPart;
            if (cDraw.IsNullIb || cPart.PreSkin is null) continue;

            var stmts = effectiveStmtsCache[cIdx] ?? GetEffectiveStatements(cPlan);
            if (stmts.Count == 0) continue;

            var removed = new bool[stmts.Count];
            var anyRelocated = false;

            for (var i = 0; i < stmts.Count; i++)
            {
                if (removed[i]) continue;
                if (stmts[i] is not IniAssignmentStmt cb1Assign || !IsVsCb1ResourceAssign(cb1Assign, out var alias))
                {
                    continue;
                }

                if (!cb1ProducerByAlias.TryGetValue(alias, out var prod)
                    || prod.DrawIndex == cIdx
                    || prod.PartId.Equals(cPart.PartId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Walk backward over contiguous top-level borrowed preamble (`ib =`, `vb0..3 =`, `ResourceX = ref|copy vs-cb1`).
                var blockStart = i;
                for (var back = i - 1; back >= 0 && !removed[back]; back--)
                {
                    if (IsBorrowedPreambleStmt(stmts[back]))
                    {
                        blockStart = back;
                    }
                    else
                    {
                        break;
                    }
                }

                // Walk forward until `vs-cb1` restore at top level (inclusive), next top-level `ib =` (exclusive), or end.
                var blockEnd = i;
                var hasDrawCall = false;
                for (var fwd = i + 1; fwd < stmts.Count; fwd++)
                {
                    if (stmts[fwd] is IniAssignmentStmt fwdAssign)
                    {
                        if (IsVsCb1ResourceAssign(fwdAssign, out _))
                        {
                            blockEnd = fwd; // include restore statement in consumer removal
                            break;
                        }
                        if (IsIbAssignment(fwdAssign))
                        {
                            break;
                        }
                    }
                    if (ContainsDrawCall(stmts[fwd]))
                    {
                        hasDrawCall = true;
                    }
                    blockEnd = fwd;
                }

                if (!hasDrawCall) continue;

                var pPlan = plan.DrawPlans[prod.DrawIndex];
                var pDrawOrig = pPlan.SourceDraw;
                var pStmts = effectiveStmtsCache[prod.DrawIndex] ?? GetEffectiveStatements(pPlan);
                var producerLacksIb = string.IsNullOrEmpty(pDrawOrig.IndexResource) && !HasAnyIbAssignment(pStmts);

                var rawSlice = stmts.Skip(blockStart).Take(blockEnd - blockStart + 1).ToList();
                var relocatedHasOwnTex = ContainsTextureBinding(rawSlice);
                var producerHasRealTex = HasRealTextureBinding(pStmts);
                var consumerHasTex = ContainsTextureBinding(stmts);

                // Native DX12 in-place `vs-cb1` cross-part borrow:
                // When producer is a real drawn part (`!producerLacksIb`) with its own PreSkin and the borrowed
                // block inherits the consumer's textures (`!relocatedHasOwnTex`) while borrowing producer's `vb0`,
                // keeping it in-place preserves consumer's Pixel Shader & `ps-cb*` material constants (eliminating
                // waist/body shading seams between mismatched part shaders).
                if (!producerLacksIb
                    && !relocatedHasOwnTex
                    && pPlan.TargetPart.PreSkin is not null
                    && HasProducerVb0BorrowInSlice(rawSlice, pStmts, pPlan))
                {
                    var prodPreSkinKey = pPlan.TargetPart.PreSkin.T0PositionHash.ToLowerInvariant();
                    var consPreSkinKey = cPart.PreSkin.T0PositionHash.ToLowerInvariant();
                    if (!string.IsNullOrWhiteSpace(prodPreSkinKey))
                    {
                        plan.PersistentSkinnedOutPreSkinKeys.Add(prodPreSkinKey);
                    }
                    if (!string.IsNullOrWhiteSpace(consPreSkinKey))
                    {
                        plan.PersistentSkinnedOutPreSkinKeys.Add(consPreSkinKey);
                    }

                    plan.InPlaceVsCb1Aliases.Add(alias);
                    CollectVsCb1AliasesInSlice(rawSlice, plan.InPlaceVsCb1Aliases);
                    cPlan.HasInPlaceVsCb1Borrow = true;
                    i = blockEnd;
                    continue;
                }

                TextureScopeBinding? texScope = null;
                if (producerLacksIb && !producerHasRealTex && consumerHasTex)
                {
                    texScope = BuildFullConsumerPreambleTextureScope(stmts, blockStart, cPart.PartId);
                }
                else if (!relocatedHasOwnTex)
                {
                    texScope = BuildConsumerSiblingAndInlineTextureScope(cDraw, cPart, stmts, blockStart);
                }

                var relocatedStmts = new List<IniStmtNode>();
                for (var k = blockStart; k <= blockEnd; k++)
                {
                    removed[k] = true;
                    var s = stmts[k];
                    if (ShouldStripFromRelocatedBlock(s, producerLacksIb))
                    {
                        continue;
                    }
                    if (producerLacksIb && s is IniAssignmentStmt ibm && IsIbAssignment(ibm) && !relocatedIbByProducer.ContainsKey(prod.DrawIndex))
                    {
                        var ibName = (ibm.CleanTargetExpr ?? ibm.RightRawValue).Trim();
                        if (!string.IsNullOrEmpty(ibName) && !ibName.Equals("null", StringComparison.OrdinalIgnoreCase))
                        {
                            relocatedIbByProducer[prod.DrawIndex] = ibName;
                        }
                    }
                    relocatedStmts.Add(s);
                }

                if (!producerOwnScopeByIdx.ContainsKey(prod.DrawIndex))
                {
                    producerOwnScopeByIdx[prod.DrawIndex] = ExtractOwnTextureScope(pDrawOrig, pPlan.TargetPart, pStmts);
                }

                if (!appendedByProducer.TryGetValue(prod.DrawIndex, out var prodList))
                {
                    prodList = [];
                    appendedByProducer[prod.DrawIndex] = prodList;
                }
                prodList.Add(new RelocatedVsCb1Block(
                    ConsumerPartId: cPart.PartId,
                    ProducerPartId: prod.PartId,
                    Statements: relocatedStmts,
                    ConsumerTextureScope: texScope,
                    ProducerLacksIb: producerLacksIb));

                anyRelocated = true;
                i = blockEnd;
            }

            if (anyRelocated)
            {
                var remaining = new List<IniStmtNode>(stmts.Count);
                for (var i = 0; i < stmts.Count; i++)
                {
                    if (!removed[i]) remaining.Add(stmts[i]);
                }
                UpdateDrawPlanStatements(cPlan, remaining);
            }
        }

        // Apply relocated blocks onto producer DrawPlans with explicit TextureScopeBinding & optional restoration.
        foreach (var (pIdx, blocks) in appendedByProducer)
        {
            var pPlan = plan.DrawPlans[pIdx];
            var pStmts = (effectiveStmtsCache[pIdx] ?? GetEffectiveStatements(pPlan)).ToList();
            var scopes = pPlan.TextureScopes.ToList();
            var producerOwnScope = producerOwnScopeByIdx.GetValueOrDefault(pIdx);

            // Detect whether any relocated block was injected before producer's own draws, or multiple distinct consumers arrived.
            var distinctConsumers = blocks.Select(b => b.ConsumerPartId).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            var producerHasOwnDraws = pStmts.Any(ContainsDrawCall);

            var combined = new List<IniStmtNode>(pStmts);
            var existingRelocated = pPlan.RelocatedBlocks.ToList();

            for (var bi = 0; bi < blocks.Count; bi++)
            {
                var block = blocks[bi];
                var scope = block.ConsumerTextureScope;
                if (scope is not null)
                {
                    var needsRestore = producerHasOwnDraws && distinctConsumers > 1 && bi < blocks.Count - 1;
                    var finalScope = needsRestore ? scope with { RestoreAfterBlock = true } : scope;
                    scopes.Add(finalScope);
                    AppendTextureScopeStatements(combined, finalScope);
                }

                combined.AddRange(block.Statements);
                existingRelocated.Add(block);

                // If another consumer block follows and producer had its own scope with explicit bindings,
                // mark restoration metadata for Phase 3/4 emitters so state stays isolated per block.
                if (producerOwnScope is not null
                    && producerHasOwnDraws
                    && bi + 1 < blocks.Count
                    && blocks[bi + 1].ConsumerTextureScope is null)
                {
                    var restoreScope = producerOwnScope with { RestoreAfterBlock = true };
                    scopes.Add(restoreScope);
                    AppendTextureScopeStatements(combined, restoreScope);
                }
            }

            pPlan.RelocatedBlocks = existingRelocated;
            pPlan.TextureScopes = scopes;

            UpdateDrawPlanStatements(pPlan, combined);
            if (relocatedIbByProducer.TryGetValue(pIdx, out var newIb) && string.IsNullOrEmpty(pPlan.SourceDraw.IndexResource))
            {
                pPlan.SourceDraw = pPlan.SourceDraw with { IndexResource = newIb };
            }
        }
    }

    private static void CollectSo0ProducersAndPersistentKeys(V4CompiledPlan plan)
    {
        foreach (var dp in plan.DrawPlans)
        {
            if (dp.TargetPart.PreSkin is null) continue;
            var key = dp.TargetPart.PreSkin.T0PositionHash.ToLowerInvariant();
            if (dp.VbGroup?.So0AliasResources is { Count: > 0 })
            {
                foreach (var alias in dp.VbGroup.So0AliasResources)
                {
                    plan.So0ProducerKeyByAlias.TryAdd(alias, (key, dp.TargetPart.PartId));
                }
            }
            if (!dp.SourceDraw.IsNullIb)
            {
                CollectSo0AliasAssignments(GetEffectiveStatements(dp), key, dp.TargetPart.PartId, plan.So0ProducerKeyByAlias);
            }
        }

        foreach (var dp in plan.DrawPlans)
        {
            if (dp.BorrowedSo0Draws is { Count: > 0 })
            {
                foreach (var b in dp.BorrowedSo0Draws)
                {
                    if (b.ProducerPart.PreSkin is not null)
                    {
                        plan.PersistentSkinnedOutPreSkinKeys.Add(b.ProducerPart.PreSkin.T0PositionHash.ToLowerInvariant());
                    }
                }
            }
        }

        if (plan.So0ProducerKeyByAlias.Count > 0)
        {
            foreach (var dp in plan.DrawPlans)
            {
                if (dp.TargetPart.PreSkin is null || dp.SourceDraw.IsNullIb) continue;
                var consumerKey = dp.TargetPart.PreSkin.T0PositionHash.ToLowerInvariant();
                var vb0Targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                CollectVb0Targets(GetEffectiveStatements(dp), vb0Targets);
                foreach (var vb0Target in vb0Targets)
                {
                    if (plan.So0ProducerKeyByAlias.TryGetValue(vb0Target, out var prod)
                        && !prod.PreSkinKey.Equals(consumerKey, StringComparison.OrdinalIgnoreCase))
                    {
                        plan.PersistentSkinnedOutPreSkinKeys.Add(prod.PreSkinKey);
                        plan.PersistentSkinnedOutPreSkinKeys.Add(consumerKey);
                    }
                }
            }
        }
    }

    private static void StripUnmergedSo0BorrowBlocksAst(
        V4CompiledPlan plan,
        IReadOnlyDictionary<string, (string PreSkinKey, string PartId)> unbackedSo0Aliases)
    {
        foreach (var dp in plan.DrawPlans)
        {
            if (dp.SourceDraw.IsNullIb || dp.SourceDraw.IsSkipOnlyPreSkinProducer) continue;
            var stmts = GetEffectiveStatements(dp);
            if (stmts.Count == 0) continue;

            var changed = false;
            var newStmts = StripUnmergedSo0FromList(stmts, unbackedSo0Aliases, plan.StrippedUnmergedSo0Conditions, ref changed);
            if (changed)
            {
                UpdateDrawPlanStatements(dp, newStmts);
            }
        }
    }

    private static List<IniStmtNode> StripUnmergedSo0FromList(
        IReadOnlyList<IniStmtNode> stmts,
        IReadOnlyDictionary<string, (string PreSkinKey, string PartId)> unbackedSo0Aliases,
        ISet<string> strippedConditions,
        ref bool changed)
    {
        var result = new List<IniStmtNode>(stmts.Count);
        foreach (var stmt in stmts)
        {
            if (stmt is IniIfChainStmt ic)
            {
                // Post-order: recurse into every branch body first.
                var branchChanged = false;
                var updatedBranches = new List<IniIfBranch>(ic.Branches.Count);
                foreach (var br in ic.Branches)
                {
                    var localChanged = false;
                    var newBody = StripUnmergedSo0FromList(br.Body, unbackedSo0Aliases, strippedConditions, ref localChanged);
                    if (localChanged)
                    {
                        branchChanged = true;
                        updatedBranches.Add(br with { Body = newBody });
                    }
                    else
                    {
                        updatedBranches.Add(br);
                    }
                }

                if (branchChanged)
                {
                    changed = true;
                    ic = ic with { Branches = updatedBranches };
                }

                // Match V3 semantics: only remove pure `if <cond> ... endif` (no elif/else branch).
                if (ic.Branches.Count == 1
                    && ic.Branches[0].ConditionRaw is not null
                    && ContainsDirectUnbackedSo0Bind(ic.Branches[0].Body, unbackedSo0Aliases))
                {
                    var condKey = NormalizeConditionKey(ic.Branches[0]);
                    if (!string.IsNullOrEmpty(condKey))
                    {
                        strippedConditions.Add(condKey);
                    }
                    changed = true;
                    continue;
                }

                result.Add(ic);
            }
            else
            {
                result.Add(stmt);
            }
        }
        return result;
    }

    private static bool ContainsDirectUnbackedSo0Bind(
        IReadOnlyList<IniStmtNode> stmts,
        IReadOnlyDictionary<string, (string PreSkinKey, string PartId)> unbackedSo0Aliases)
    {
        foreach (var stmt in stmts)
        {
            if (stmt is IniAssignmentStmt a
                && a.LeftTarget.Equals("vb0", StringComparison.OrdinalIgnoreCase))
            {
                var target = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                if (unbackedSo0Aliases.ContainsKey(target))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static void UnwrapMirroredSo0SkipGuardsAst(V4CompiledPlan plan)
    {
        foreach (var dp in plan.DrawPlans)
        {
            if (dp.SourceDraw.IsNullIb || dp.SourceDraw.IsSkipOnlyPreSkinProducer) continue;
            var stmts = GetEffectiveStatements(dp);
            if (stmts.Count == 0) continue;

            var changed = false;
            var newStmts = UnwrapMirroredGuardsFromList(stmts, plan.StrippedUnmergedSo0Conditions, ref changed);
            if (changed)
            {
                UpdateDrawPlanStatements(dp, newStmts);
            }
        }
    }

    private static List<IniStmtNode> UnwrapMirroredGuardsFromList(
        IReadOnlyList<IniStmtNode> stmts,
        IReadOnlySet<string> strippedConditions,
        ref bool changed)
    {
        var result = new List<IniStmtNode>(stmts.Count);
        foreach (var stmt in stmts)
        {
            if (stmt is IniIfChainStmt ic)
            {
                // Post-order: unwrap nested guards inside branches first.
                var branchChanged = false;
                var updatedBranches = new List<IniIfBranch>(ic.Branches.Count);
                foreach (var br in ic.Branches)
                {
                    var localChanged = false;
                    var newBody = UnwrapMirroredGuardsFromList(br.Body, strippedConditions, ref localChanged);
                    if (localChanged)
                    {
                        branchChanged = true;
                        updatedBranches.Add(br with { Body = newBody });
                    }
                    else
                    {
                        updatedBranches.Add(br);
                    }
                }

                if (branchChanged)
                {
                    changed = true;
                    ic = ic with { Branches = updatedBranches };
                }

                // Pure `if <cond> [empty] else <fallback> endif` whose condition matches a stripped borrow block.
                if (ic.Branches.Count == 2
                    && ic.Branches[0].ConditionRaw is not null
                    && ic.Branches[1].ConditionRaw is null
                    && IsEmptyExecutableBody(ic.Branches[0].Body)
                    && strippedConditions.Contains(NormalizeConditionKey(ic.Branches[0])))
                {
                    result.AddRange(ic.Branches[1].Body);
                    changed = true;
                    continue;
                }

                result.Add(ic);
            }
            else
            {
                result.Add(stmt);
            }
        }
        return result;
    }

    private static void SyncModifiedDrawsToLegacyMatch(V4CompiledPlan plan)
    {
        var anyModified = false;
        var matched = plan.LegacyMatch.MatchedDraws;
        for (var i = 0; i < plan.DrawPlans.Count && i < matched.Count; i++)
        {
            var dp = plan.DrawPlans[i];
            if (!dp.WasModifiedByPass) continue;

            var newBody = dp.SourceSections.Count > 0
                ? string.Join("\n", dp.SourceSections.Select(s => IniParser.FormatSectionBody(s)))
                : dp.SourceDraw.Body;

            var updatedDraw = dp.SourceDraw with { Body = newBody.TrimEnd('\n') };
            dp.SourceDraw = updatedDraw;
            matched[i] = (updatedDraw, dp.TargetPart, dp.TargetRange, dp.VbGroup);
            anyModified = true;
        }

        if (anyModified)
        {
            // LegacyMatch.MatchedDraws is the same List<> instance, already mutated in place.
        }
    }

    internal static IReadOnlyList<IniStmtNode> GetEffectiveStatements(CompiledDrawPlan dp)
    {
        if (dp.SourceSections.Count == 1)
        {
            var sec = dp.SourceSections[0];
            if (dp.WasModifiedByPass)
            {
                return sec.Statements;
            }
            var secBody = IniParser.FormatSectionBody(sec);
            if (NormalizedBodyEquals(secBody, dp.SourceDraw.Body))
            {
                return sec.Statements;
            }
        }

        if (string.IsNullOrWhiteSpace(dp.SourceDraw.Body))
        {
            return [];
        }

        var synthetic = IniParser.Parse(
            $"[{dp.SourceDraw.SectionName}]\n{dp.SourceDraw.Body}\n",
            dp.SourceDraw.SourceIni);
        return synthetic.Sections.Count > 0 ? synthetic.Sections[0].Statements : [];
    }

    private static bool NormalizedBodyEquals(string a, string b)
    {
        static string Norm(string s) => s.Replace("\r\n", "\n").TrimEnd('\n');
        return string.Equals(Norm(a), Norm(b), StringComparison.Ordinal);
    }

    private static void UpdateDrawPlanStatements(CompiledDrawPlan dp, IReadOnlyList<IniStmtNode> newStmts)
    {
        var baseSec = dp.SourceSections.Count > 0
            ? dp.SourceSections[0]
            : new IniSectionNode(dp.SourceDraw.SectionName, IniSectionKind.TextureOverride, 1, 1, []);
        var updatedSec = baseSec with { Statements = newStmts };
        dp.SourceSections = [updatedSec];
        dp.WasModifiedByPass = true;
    }

    private static TextureScopeBinding? BuildFullConsumerPreambleTextureScope(
        IReadOnlyList<IniStmtNode> consumerStmts,
        int blockStart,
        string consumerPartId)
    {
        var bindings = new List<(string Slot, string ResourceRef)>();
        var rawStmts = new List<IniStmtNode>();
        for (var i = 0; i < blockStart; i++)
        {
            var s = consumerStmts[i];
            if (s is IniDrawStmt) break;
            if (s is IniAssignmentStmt a)
            {
                if (IsIbAssignment(a)) break;
                if (HeaderOrHandlingKeyRx.IsMatch(a.LeftTarget)) continue;
                if (IsBorrowedPreambleStmt(a)) continue;
                if (RealTexSlotTargetRx.IsMatch(a.LeftTarget))
                {
                    bindings.Add((a.LeftTarget.Trim(), a.RightRawValue.Trim()));
                }
                rawStmts.Add(s);
            }
            else if (s is IniIfChainStmt or IniRunStmt)
            {
                rawStmts.Add(s);
            }
        }
        if (bindings.Count == 0 && rawStmts.Count == 0) return null;
        return new TextureScopeBinding(
            $"cb1_borrow_full_{consumerPartId}",
            bindings,
            ConditionalRawStmts: rawStmts,
            SourcePartId: consumerPartId);
    }

    private static TextureScopeBinding? BuildConsumerSiblingAndInlineTextureScope(
        IbDrawInfo cDraw,
        CharacterPartProfile cPart,
        IReadOnlyList<IniStmtNode> consumerStmts,
        int blockStart)
    {
        var bindings = new List<(string Slot, string ResourceRef)>();
        var conditionalStmts = new List<IniStmtNode>();
        var emittedSlots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (cDraw.SiblingTextures is { Count: > 0 })
        {
            foreach (var (slotKind, rawTexBody, _) in cDraw.SiblingTextures)
            {
                var slotName = Dx11IniSyntax.ResolveTextureSlot(slotKind, cPart.TextureSlotMap);
                if (string.IsNullOrEmpty(slotName) || !emittedSlots.Add(slotName)) continue;

                var parsedTex = IniParser.Parse($"[TextureOverride_Tmp]\n{rawTexBody}\n", cDraw.SourceIni);
                if (parsedTex.Sections.Count == 0) continue;

                foreach (var ts in parsedTex.Sections[0].Statements)
                {
                    var rewritten = RewriteSiblingThisBinding(ts, slotName, bindings, isTopLevel: true);
                    if (rewritten is not null)
                    {
                        conditionalStmts.Add(rewritten);
                    }
                }
            }
        }

        // Inline top-level texture bindings before the consumer's first top-level draw statement.
        for (var i = 0; i < blockStart; i++)
        {
            var s = consumerStmts[i];
            if (s is IniDrawStmt) break;
            if (s is not IniAssignmentStmt a) continue;

            var targetVal = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
            if (string.IsNullOrEmpty(targetVal) || targetVal.Equals("null", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (PsSlotTargetRx.IsMatch(a.LeftTarget))
            {
                if (emittedSlots.Add(a.LeftTarget.Trim()))
                {
                    bindings.Add((a.LeftTarget.Trim(), a.RightRawValue.Trim()));
                    conditionalStmts.Add(a);
                }
                continue;
            }

            if (FrameworkTexTargetRx.IsMatch(a.LeftTarget))
            {
                bindings.Add((a.LeftTarget.Trim(), a.RightRawValue.Trim()));
                conditionalStmts.Add(a);
            }
        }

        if (bindings.Count == 0 && conditionalStmts.Count == 0) return null;
        return new TextureScopeBinding(
            $"cb1_borrow_{cPart.PartId}",
            bindings,
            ConditionalRawStmts: conditionalStmts,
            SourcePartId: cPart.PartId);
    }

    private static TextureScopeBinding? ExtractOwnTextureScope(
        IbDrawInfo pDraw,
        CharacterPartProfile pPart,
        IReadOnlyList<IniStmtNode> pStmts)
    {
        var bindings = new List<(string Slot, string ResourceRef)>();
        var rawStmts = new List<IniStmtNode>();
        var seenSlots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (pDraw.SiblingTextures is { Count: > 0 })
        {
            foreach (var (slotKind, rawTexBody, _) in pDraw.SiblingTextures)
            {
                var slotName = Dx11IniSyntax.ResolveTextureSlot(slotKind, pPart.TextureSlotMap);
                if (string.IsNullOrEmpty(slotName) || !seenSlots.Add(slotName)) continue;
                var parsedTex = IniParser.Parse($"[TextureOverride_Tmp]\n{rawTexBody}\n", pDraw.SourceIni);
                if (parsedTex.Sections.Count == 0) continue;
                foreach (var ts in parsedTex.Sections[0].Statements)
                {
                    var rewritten = RewriteSiblingThisBinding(ts, slotName, bindings, isTopLevel: true);
                    if (rewritten is not null) rawStmts.Add(rewritten);
                }
            }
        }

        foreach (var s in pStmts)
        {
            if (s is IniDrawStmt) break;
            if (s is not IniAssignmentStmt a) continue;
            var targetVal = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
            if (string.IsNullOrEmpty(targetVal) || targetVal.Equals("null", StringComparison.OrdinalIgnoreCase)) continue;
            if (PsSlotTargetRx.IsMatch(a.LeftTarget))
            {
                if (seenSlots.Add(a.LeftTarget.Trim()))
                {
                    bindings.Add((a.LeftTarget.Trim(), a.RightRawValue.Trim()));
                    rawStmts.Add(a);
                }
            }
            else if (FrameworkTexTargetRx.IsMatch(a.LeftTarget))
            {
                bindings.Add((a.LeftTarget.Trim(), a.RightRawValue.Trim()));
                rawStmts.Add(a);
            }
        }

        if (bindings.Count == 0 && rawStmts.Count == 0) return null;
        return new TextureScopeBinding(
            $"producer_restore_{pPart.PartId}",
            bindings,
            ConditionalRawStmts: rawStmts,
            SourcePartId: pPart.PartId);
    }

    private static IniStmtNode? RewriteSiblingThisBinding(
        IniStmtNode stmt,
        string slotName,
        List<(string Slot, string ResourceRef)> bindings,
        bool isTopLevel)
    {
        switch (stmt)
        {
            case IniAssignmentStmt a:
                if (Regex.IsMatch(a.LeftTarget, @"^(?:hash|match_priority|filter_index|handling)$", RegexOptions.IgnoreCase))
                {
                    return null;
                }
                if (a.LeftTarget.Equals("this", StringComparison.OrdinalIgnoreCase))
                {
                    var cleanVal = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (isTopLevel)
                    {
                        bindings.Add((slotName, cleanVal));
                    }
                    return a with
                    {
                        LeftTarget = slotName,
                        RightRawValue = cleanVal,
                        Modifier = IniBindModifier.Direct,
                        CleanTargetExpr = cleanVal
                    };
                }
                return a;

            case IniIfChainStmt ic:
                var newBranches = new List<IniIfBranch>(ic.Branches.Count);
                foreach (var br in ic.Branches)
                {
                    var body = new List<IniStmtNode>();
                    foreach (var bs in br.Body)
                    {
                        var r = RewriteSiblingThisBinding(bs, slotName, bindings, isTopLevel: false);
                        if (r is not null) body.Add(r);
                    }
                    newBranches.Add(br with { Body = body });
                }
                return ic with { Branches = newBranches };

            default:
                return stmt;
        }
    }

    private static void AppendTextureScopeStatements(List<IniStmtNode> target, TextureScopeBinding scope)
    {
        if (scope.ConditionalRawStmts is { Count: > 0 })
        {
            target.AddRange(scope.ConditionalRawStmts);
            return;
        }
        foreach (var (slot, resRef) in scope.Bindings)
        {
            target.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, slot, resRef, CleanTargetExpr: resRef));
        }
    }

    private static bool HasProducerVb0BorrowInSlice(
        IReadOnlyList<IniStmtNode> rawSlice,
        IReadOnlyList<IniStmtNode> prodStmts,
        CompiledDrawPlan prodPlan)
    {
        var prodAliases = new Dictionary<string, (string PreSkinKey, string PartId)>(StringComparer.OrdinalIgnoreCase);
        var prodKey = prodPlan.TargetPart.PreSkin?.T0PositionHash.ToLowerInvariant() ?? string.Empty;
        if (prodPlan.VbGroup?.So0AliasResources is { Count: > 0 })
        {
            foreach (var a in prodPlan.VbGroup.So0AliasResources)
            {
                prodAliases.TryAdd(a, (prodKey, prodPlan.TargetPart.PartId));
            }
        }
        CollectSo0AliasAssignments(prodStmts, prodKey, prodPlan.TargetPart.PartId, prodAliases);
        if (prodAliases.Count == 0) return false;

        var sliceVb0s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectVb0Targets(rawSlice, sliceVb0s);
        foreach (var vb0 in sliceVb0s)
        {
            if (prodAliases.ContainsKey(vb0)) return true;
        }
        return false;
    }

    private static void CollectVsCb1AliasesInSlice(IReadOnlyList<IniStmtNode> slice, HashSet<string> outAliases)
    {
        foreach (var s in slice)
        {
            if (s is IniAssignmentStmt a)
            {
                if (IsVsCb1ResourceAssign(a, out var rhsAlias))
                {
                    outAliases.Add(rhsAlias);
                }
                else if (a.LeftTarget.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                         && string.Equals(a.CleanTargetExpr?.Trim(), "vs-cb1", StringComparison.OrdinalIgnoreCase))
                {
                    outAliases.Add(a.LeftTarget.Trim());
                }
            }
            else if (s is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    CollectVsCb1AliasesInSlice(br.Body, outAliases);
                }
            }
        }
    }

    private static void CollectCb1CaptureAliases(
        IReadOnlyList<IniStmtNode> stmts,
        int drawIdx,
        string partId,
        Dictionary<string, (int DrawIndex, string PartId)> outMap)
    {
        foreach (var s in stmts)
        {
            if (s is IniAssignmentStmt a
                && a.LeftTarget.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                && a.Modifier == IniBindModifier.Copy
                && string.Equals(a.CleanTargetExpr?.Trim(), "vs-cb1", StringComparison.OrdinalIgnoreCase))
            {
                outMap.TryAdd(a.LeftTarget.Trim(), (drawIdx, partId));
            }
            else if (s is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    CollectCb1CaptureAliases(br.Body, drawIdx, partId, outMap);
                }
            }
        }
    }

    private static void CollectSo0AliasAssignments(
        IReadOnlyList<IniStmtNode> stmts,
        string preSkinKey,
        string partId,
        Dictionary<string, (string PreSkinKey, string PartId)> outMap)
    {
        foreach (var s in stmts)
        {
            if (s is IniAssignmentStmt a
                && a.LeftTarget.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                && a.Modifier is IniBindModifier.Copy or IniBindModifier.Ref)
            {
                var target = a.CleanTargetExpr?.Trim();
                if (string.Equals(target, "vb0", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(target, "so0", StringComparison.OrdinalIgnoreCase))
                {
                    outMap.TryAdd(a.LeftTarget.Trim(), (preSkinKey, partId));
                }
            }
            else if (s is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    CollectSo0AliasAssignments(br.Body, preSkinKey, partId, outMap);
                }
            }
        }
    }

    private static void CollectVb0Targets(IReadOnlyList<IniStmtNode> stmts, HashSet<string> outTargets)
    {
        foreach (var s in stmts)
        {
            if (s is IniAssignmentStmt a && a.LeftTarget.Equals("vb0", StringComparison.OrdinalIgnoreCase))
            {
                var tgt = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                if (!string.IsNullOrEmpty(tgt)) outTargets.Add(tgt);
            }
            else if (s is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    CollectVb0Targets(br.Body, outTargets);
                }
            }
        }
    }

    internal static bool HasAnyIbAssignment(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var s in stmts)
        {
            if (s is IniAssignmentStmt a && IsIbAssignment(a)) return true;
            if (s is IniIfChainStmt ic && ic.Branches.Any(br => HasAnyIbAssignment(br.Body))) return true;
        }
        return false;
    }

    private static bool IsVsCb1ResourceAssign(IniAssignmentStmt a, out string alias)
    {
        alias = string.Empty;
        if (!a.LeftTarget.Equals("vs-cb1", StringComparison.OrdinalIgnoreCase)) return false;
        var tgt = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
        if (!tgt.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)) return false;
        alias = tgt;
        return true;
    }

    private static bool IsIbAssignment(IniAssignmentStmt a) =>
        a.LeftTarget.Equals("ib", StringComparison.OrdinalIgnoreCase);

    private static bool IsBorrowedPreambleStmt(IniStmtNode s)
    {
        if (s is not IniAssignmentStmt a) return false;
        if (a.LeftTarget is "ib" or "vb0" or "vb1" or "vb2" or "vb3"
            || a.LeftTarget.Equals("ib", StringComparison.OrdinalIgnoreCase)
            || a.LeftTarget.Equals("vb0", StringComparison.OrdinalIgnoreCase)
            || a.LeftTarget.Equals("vb1", StringComparison.OrdinalIgnoreCase)
            || a.LeftTarget.Equals("vb2", StringComparison.OrdinalIgnoreCase)
            || a.LeftTarget.Equals("vb3", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return a.LeftTarget.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
               && a.Modifier is IniBindModifier.Ref or IniBindModifier.Copy
               && string.Equals(a.CleanTargetExpr?.Trim(), "vs-cb1", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ShouldStripFromRelocatedBlock(IniStmtNode s, bool producerLacksIb)
    {
        if (s is not IniAssignmentStmt a) return false;
        if (a.LeftTarget.Equals("vb0", StringComparison.OrdinalIgnoreCase)
            || a.LeftTarget.Equals("vb1", StringComparison.OrdinalIgnoreCase)
            || a.LeftTarget.Equals("vb2", StringComparison.OrdinalIgnoreCase)
            || a.LeftTarget.Equals("vb3", StringComparison.OrdinalIgnoreCase)
            || a.LeftTarget.Equals("vs-cb1", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (!producerLacksIb && a.LeftTarget.Equals("ib", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return a.LeftTarget.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
               && a.Modifier is IniBindModifier.Ref or IniBindModifier.Copy
               && string.Equals(a.CleanTargetExpr?.Trim(), "vs-cb1", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsDrawCall(IniStmtNode s) => s switch
    {
        IniDrawStmt => true,
        IniIfChainStmt ic => ic.Branches.Any(br => br.Body.Any(ContainsDrawCall)),
        _ => false
    };

    private static bool ContainsTextureBinding(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var s in stmts)
        {
            if (s is IniAssignmentStmt a)
            {
                if (a.LeftTarget.Equals("this", StringComparison.OrdinalIgnoreCase)
                    || PsSlotTargetRx.IsMatch(a.LeftTarget)
                    || a.LeftTarget.StartsWith("ps-t[", StringComparison.OrdinalIgnoreCase)
                    || a.LeftTarget.StartsWith(@"Resource\ZZMI\", StringComparison.OrdinalIgnoreCase)
                    || Regex.IsMatch(a.LeftTarget, @"^Resource\\RabbitFX\\(?:Diffuse|NormalMap|LightMap|MaterialMap)$", RegexOptions.IgnoreCase))
                {
                    return true;
                }
            }
            else if (s is IniIfChainStmt ic && ic.Branches.Any(br => ContainsTextureBinding(br.Body)))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasRealTextureBinding(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var s in stmts)
        {
            if (s is IniAssignmentStmt a && RealTexSlotTargetRx.IsMatch(a.LeftTarget))
            {
                var tgt = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                if (!string.IsNullOrEmpty(tgt) && !tgt.Equals("null", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (s is IniIfChainStmt ic && ic.Branches.Any(br => HasRealTextureBinding(br.Body)))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsEmptyExecutableBody(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var s in stmts)
        {
            if (s is IniRawPayloadStmt rp && string.IsNullOrWhiteSpace(rp.RawText)) continue;
            if (s is IniUnknownStmt u && (string.IsNullOrWhiteSpace(u.RawText) || u.RawText.TrimStart().StartsWith(';'))) continue;
            return false;
        }
        return true;
    }

    internal static string NormalizeConditionKey(IniIfBranch br)
    {
        var raw = br.ConditionAst is not null
            ? IniExprPrinter.Print(br.ConditionAst)
            : br.ConditionRaw ?? string.Empty;
        var semi = raw.IndexOf(';');
        var code = semi >= 0 ? raw[..semi] : raw;
        return Regex.Replace(code.Trim(), @"\s+", " ");
    }
}
