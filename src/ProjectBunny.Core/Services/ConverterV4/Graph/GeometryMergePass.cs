using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4.Ast;

namespace ProjectBunny.Core.Services.ConverterV4.Graph;

/// <summary>
/// Phase 2 pure-IR geometry &amp; merge planning pass (ZERO file writes, ZERO string emission).
/// Computes per-draw <see cref="GeometryMergePlan"/> (<see cref="CompiledDrawKind"/>, cross-part <c>so0</c> merge plan,
/// dynamic <c>vb0</c> borrow fallback, sequential multi-IB AST merge plan, auxiliary <c>vb1</c> UV buffers)
/// and plan-level <see cref="V4CompiledPlan.UncoveredSubpartPlans"/> (with shared post-process quad guards
/// and append-only <c>PreserveVanillaSubpart</c> proofs).
/// </summary>
internal static class GeometryMergePass
{
    private static readonly Regex HelperRunTargetRx = new(
        @"^(?:CommandList|CustomShader)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static void Apply(V4CompiledPlan plan)
    {
        plan.UncoveredSubpartPlans.Clear();
        plan.SharedAuxVb1Plans.Clear();

        var vfs = plan.Graph.Vfs;
        var backedPreSkinKeys = CrossPartBorrowPass.ComputeBackedPreSkinKeys(plan);
        var preSkinMetaByKey = BuildPreSkinMetaIndex(plan, backedPreSkinKeys);
        var callableStmtsByName = BuildCallableStatementsIndex(plan);
        var pureTexturesByMatchKey = BuildPureTextureMatchKeySet(plan);
        var ibSkipHashes = plan.LegacyMatch.IbWrapperHasUnconditionalSkipHashes;

        var emittedDrawRangeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var coveredDrawHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dp in plan.DrawPlans)
        {
            var part = dp.TargetPart;
            var range = dp.TargetRange;
            var draw = dp.SourceDraw;
            var drawHash = GetDrawMatchHash(part);
            if (!string.IsNullOrWhiteSpace(drawHash))
            {
                emittedDrawRangeKeys.Add($"{drawHash.ToLowerInvariant()}:{range.FirstIndex}:{range.IndexCount}");
                coveredDrawHashes.Add(drawHash);
            }

            if (draw.IsNullIb)
            {
                dp.GeometryMerge = new GeometryMergePlan(DrawKind: CompiledDrawKind.NullIbSkip);
                continue;
            }
            if (draw.IsSkipOnlyPreSkinProducer)
            {
                dp.GeometryMerge = new GeometryMergePlan(DrawKind: CompiledDrawKind.SkipOnlyPreSkinProducer);
                continue;
            }

            var stmts = CrossPartBorrowPass.GetEffectiveStatements(dp);
            var distinctIbs = CollectDistinctIbResources(stmts, draw.IndexResource)
                .Where(ib => plan.Graph.Resources.TryGetValue(ib, out var ibNode)
                             && (!ibNode.Properties.ContainsKey("filename") || !string.IsNullOrEmpty(ibNode.ResolvedVfsPath)))
                .ToList();
            var hasReplacedPreSkin = part.PreSkin is not null
                && !string.IsNullOrWhiteSpace(part.PreSkin.T0PositionHash)
                && backedPreSkinKeys.Contains(part.PreSkin.T0PositionHash.ToLowerInvariant());
            var hasTransitiveDraw = HasTransitiveDrawCallAst(stmts, callableStmtsByName);
            var hasAnyTextures = ContainsAnyTextureBinding(stmts)
                || (draw.SiblingTextures is { Count: > 0 })
                || (dp.VbGroup?.ExtraTextureBindings is { Count: > 0 })
                || pureTexturesByMatchKey.Contains(drawHash);

            // 1. Try planning cross-part so0 static vertex merge.
            // Skip static concat-merge when the draw uses native in-place `vs-cb1` cross-part borrow
            // (borrowed vertices belong to the producer's skeleton/root matrix, handled via Step 2 dynamic vb0 + vs-cb1).
            CrossPartSo0StaticPlan? so0StaticPlan = null;
            if (!dp.HasInPlaceVsCb1Borrow
                && plan.So0ProducerKeyByAlias.Count > 0
                && part.PreSkin is not null
                && preSkinMetaByKey.TryGetValue(part.PreSkin.T0PositionHash.ToLowerInvariant(), out var consumerMeta))
            {
                so0StaticPlan = TryPlanCrossPartSo0Merge(
                    vfs,
                    draw,
                    stmts,
                    consumerMeta,
                    plan.So0ProducerKeyByAlias,
                    preSkinMetaByKey,
                    plan.Graph.Resources,
                    callableStmtsByName);
            }

            // 2. Dynamic vb0 borrow fallback when producer IS backed but static merge declined (e.g. mismatched strides).
            Dictionary<string, string>? vb0AliasProducers = null;
            var hasCrossPartDynamicVb0Borrow = false;
            if (so0StaticPlan is null && plan.So0ProducerKeyByAlias.Count > 0)
            {
                var consumerKey = part.PreSkin?.T0PositionHash.ToLowerInvariant();
                var vb0Targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                CollectVb0Targets(stmts, vb0Targets);
                foreach (var alias in vb0Targets)
                {
                    if (plan.So0ProducerKeyByAlias.TryGetValue(alias, out var prod)
                        && !prod.PreSkinKey.Equals(consumerKey, StringComparison.OrdinalIgnoreCase)
                        && backedPreSkinKeys.Contains(prod.PreSkinKey))
                    {
                        hasCrossPartDynamicVb0Borrow = true;
                        vb0AliasProducers ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        vb0AliasProducers[alias] = prod.PreSkinKey;
                    }
                }
            }

            // 3. Classify CompiledDrawKind.
            var isReplacedPreSkinEmptySubpartSkip = hasReplacedPreSkin
                && so0StaticPlan is null
                && distinctIbs.Count == 0
                && !hasTransitiveDraw;
            var hasHandlingSkipAny = ContainsHandlingSkip(stmts);
            var isSkipOnlyRangeDraw = (so0StaticPlan is null
                && distinctIbs.Count == 0
                && !hasAnyTextures
                && !hasTransitiveDraw
                && hasHandlingSkipAny)
                || (isReplacedPreSkinEmptySubpartSkip && dp.BorrowedSo0Draws.Count == 0);
            var hasDirectDraw = HasTransitiveDrawCallAst(
                stmts,
                new Dictionary<string, IReadOnlyList<IniStmtNode>>(StringComparer.OrdinalIgnoreCase));
            var isPureTextureRangeDraw = so0StaticPlan is null
                && distinctIbs.Count == 0
                && !hasReplacedPreSkin
                && (!hasTransitiveDraw || (!hasDirectDraw && !hasHandlingSkipAny));
            var isConditionalGeometryDraw = !isPureTextureRangeDraw
                && !isSkipOnlyRangeDraw
                && so0StaticPlan is null
                && distinctIbs.Count > 0
                && !HasTopLevelAssignment(stmts, "ib")
                && !HasTopLevelHandlingSkip(stmts)
                && (ibSkipHashes is null || !ibSkipHashes.Contains(draw.Dx11Hash));

            var drawKind = isSkipOnlyRangeDraw
                ? (isReplacedPreSkinEmptySubpartSkip ? CompiledDrawKind.ReplacedPreSkinEmptySubpartSkip : CompiledDrawKind.SkipOnlyRangeDraw)
                : isPureTextureRangeDraw
                    ? CompiledDrawKind.PureTextureRangeDraw
                    : isConditionalGeometryDraw
                        ? CompiledDrawKind.ConditionalGeometryDraw
                        : CompiledDrawKind.StandardGeometry;

            // 4. Plan sequential multi-IB merge on AST.
            SequentialMultiIbStaticPlan? multiIbPlan = null;
            if (so0StaticPlan is null
                && drawKind != CompiledDrawKind.ConditionalGeometryDraw
                && !hasCrossPartDynamicVb0Borrow
                && distinctIbs.Count > 1)
            {
                multiIbPlan = TryPlanSequentialMultiIbMergeAst(
                    vfs,
                    stmts,
                    distinctIbs,
                    plan.Graph.Resources,
                    callableStmtsByName);
            }
            var keepInPlaceMultiIb = so0StaticPlan is null
                && distinctIbs.Count > 1
                && multiIbPlan is null;

            // 5. Plan auxiliary per-subdraw vb1 UV buffers.
            List<AuxVb1Plan>? auxVb1List = null;
            if (so0StaticPlan is null)
            {
                var fallbackStride = part.PreSkin is not null
                    && preSkinMetaByKey.TryGetValue(part.PreSkin.T0PositionHash.ToLowerInvariant(), out var psMeta)
                    ? psMeta.PrimaryTexcoordStride
                    : 20;
                auxVb1List = PlanAuxVb1Buffers(vfs, stmts, plan.Graph.Resources, fallbackStride, plan.SharedAuxVb1Plans);
            }

            dp.GeometryMerge = new GeometryMergePlan(
                DrawKind: drawKind,
                So0Merge: dp.GeometryMerge?.So0Merge,
                So0StaticPlan: so0StaticPlan,
                MultiIbStaticPlan: multiIbPlan,
                HasCrossPartDynamicVb0Borrow: hasCrossPartDynamicVb0Borrow,
                Vb0AliasProducerPreSkinKeys: vb0AliasProducers,
                AuxVb1Buffers: auxVb1List,
                DistinctIbResources: distinctIbs,
                KeepInPlaceMultiIbLayout: keepInPlaceMultiIb);
        }

        // 6. Plan uncovered subpart auto-skips / append-only VanillaSubpart preserves.
        PlanUncoveredSubparts(plan, vfs, backedPreSkinKeys, callableStmtsByName, emittedDrawRangeKeys, coveredDrawHashes);
    }

    private static CrossPartSo0StaticPlan? TryPlanCrossPartSo0Merge(
        ModSourceVfs vfs,
        IbDrawInfo draw,
        IReadOnlyList<IniStmtNode> stmts,
        PreSkinMeta consumerMeta,
        IReadOnlyDictionary<string, (string PreSkinKey, string PartId)> so0ProducerKeyByAlias,
        IReadOnlyDictionary<string, PreSkinMeta> preSkinMetaByKey,
        IReadOnlyDictionary<string, ResourceGraphNode> resources,
        IReadOnlyDictionary<string, IReadOnlyList<IniStmtNode>> callableStmtsByName)
    {
        if (consumerMeta.PosStride != 40
            || string.IsNullOrEmpty(consumerMeta.PrimaryTexcoordVfs)
            || string.IsNullOrEmpty(consumerMeta.PrimaryBlendVfs))
        {
            return null;
        }

        var vb0Targets = new List<string>();
        CollectVb0TargetsInOrder(stmts, vb0Targets);
        var borrowedAliases = new List<(string Alias, PreSkinMeta Producer)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var alias in vb0Targets)
        {
            if (!seen.Add(alias)) continue;
            if (!so0ProducerKeyByAlias.TryGetValue(alias, out var prodRef)) continue;
            if (prodRef.PreSkinKey.Equals(consumerMeta.PreSkinKey, StringComparison.OrdinalIgnoreCase)) continue;
            if (!preSkinMetaByKey.TryGetValue(prodRef.PreSkinKey, out var prodMeta)) continue;
            if (prodMeta.PosStride != 40
                || prodMeta.PrimaryTexcoordStride != consumerMeta.PrimaryTexcoordStride
                || prodMeta.BlendStride != consumerMeta.BlendStride
                || string.IsNullOrEmpty(prodMeta.PrimaryTexcoordVfs)
                || string.IsNullOrEmpty(prodMeta.PrimaryBlendVfs))
            {
                return null;
            }
            borrowedAliases.Add((alias, prodMeta));
        }

        if (borrowedAliases.Count == 0) return null;

        var loadedIbs = new Dictionary<string, uint[]>(StringComparer.OrdinalIgnoreCase);
        uint[]? LoadIb(string resName)
        {
            if (loadedIbs.TryGetValue(resName, out var cached)) return cached;
            if (!resources.TryGetValue(resName, out var ibNode) || string.IsNullOrEmpty(ibNode.ResolvedVfsPath))
            {
                return null;
            }
            var srcFmt = (ibNode.Properties.TryGetValue("format", out var fmt) ? fmt : "dxgi_format_r32_uint")
                .ToLowerInvariant()
                .Replace("dxgi_format_", string.Empty);
            var arr = Dx11AssetUpgrader.ReadIndices(vfs.ReadBytes(ibNode.ResolvedVfsPath), srcFmt);
            loadedIbs[resName] = arr;
            return arr;
        }

        var borrowedByAlias = borrowedAliases.ToDictionary(x => x.Alias, x => x.Producer, StringComparer.OrdinalIgnoreCase);
        var usedVertsByAlias = borrowedAliases.ToDictionary(x => x.Alias, _ => new HashSet<uint>(), StringComparer.OrdinalIgnoreCase);
        var drawOps = new List<(int LineNo, uint[] SrcIndices, string? Alias, int Count, int Start, int BaseV)>();
        var currentIb = draw.IndexResource;
        string? currentAlias = null;

        bool Walk(IReadOnlyList<IniStmtNode> list)
        {
            foreach (var s in list)
            {
                switch (s)
                {
                    case IniAssignmentStmt a when a.LeftTarget.Equals("ib", StringComparison.OrdinalIgnoreCase):
                        currentIb = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                        break;
                    case IniAssignmentStmt a when a.LeftTarget.Equals("vb0", StringComparison.OrdinalIgnoreCase):
                        var target = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                        currentAlias = borrowedByAlias.ContainsKey(target) ? target : null;
                        break;
                    case IniDrawStmt d when d.ParsedIndexedArgs is { } args:
                        if (string.IsNullOrEmpty(currentIb)) return false;
                        var srcIndices = LoadIb(currentIb);
                        if (srcIndices is null) return false;
                        if (!int.TryParse(args.Count, out var count)
                            || !int.TryParse(args.Start, out var start)
                            || !int.TryParse(args.Base ?? "0", out var baseV))
                        {
                            return false;
                        }
                        drawOps.Add((d.LineNumber, srcIndices, currentAlias, count, start, baseV));
                        if (currentAlias is not null)
                        {
                            var prodVerts = borrowedByAlias[currentAlias].VertexCount;
                            var usedSet = usedVertsByAlias[currentAlias];
                            for (var i = 0; i < count && start + i < srcIndices.Length; i++)
                            {
                                var v = (long)srcIndices[start + i] + baseV;
                                if (v >= 0 && v < prodVerts)
                                {
                                    usedSet.Add((uint)v);
                                }
                            }
                        }
                        break;
                    case IniRunStmt r:
                        var runTarget = r.TargetSection.Trim();
                        if (!runTarget.Contains('\\')
                            && callableStmtsByName.TryGetValue(runTarget, out var runSubStmts)
                            && HasTransitiveDrawCallAst(runSubStmts, callableStmtsByName))
                        {
                            // A helper CommandList or CustomShader issues drawindexed against this draw's IB;
                            // static IB compaction/remapping does not rewrite helper-local draw offsets, so decline
                            // static so0 merge and fall back to dynamic vb0 borrow (which keeps the original IB intact).
                            return false;
                        }
                        break;
                    case IniIfChainStmt ic:
                        foreach (var br in ic.Branches)
                        {
                            if (!Walk(br.Body)) return false;
                        }
                        break;
                }
            }
            return true;
        }

        if (!Walk(stmts) || drawOps.Count == 0) return null;

        var uncompactedTotalBytes = ((long)consumerMeta.VertexCount + borrowedAliases.Sum(b => (long)b.Producer.VertexCount)) * 40L;
        var aliasSteps = new List<CrossPartSo0AliasStep>();
        var aliasMap = new Dictionary<string, (int BaseOffset, Dictionary<uint, int>? OrigToCompact)>(StringComparer.OrdinalIgnoreCase);
        var totalVertices = consumerMeta.VertexCount;

        foreach (var (alias, prod) in borrowedAliases)
        {
            var uniqueVerts = usedVertsByAlias[alias].OrderBy(v => v).ToArray();
            if (uniqueVerts.Length == 0) continue;

            var shouldCompact = uniqueVerts.Length < prod.VertexCount
                && (uncompactedTotalBytes > 4L * 1024 * 1024 || (prod.VertexCount - uniqueVerts.Length) >= 1024);

            if (shouldCompact)
            {
                var map = new Dictionary<uint, int>(uniqueVerts.Length);
                for (var i = 0; i < uniqueVerts.Length; i++) map[uniqueVerts[i]] = i;
                aliasSteps.Add(new CrossPartSo0AliasStep(
                    alias, prod.PreSkinKey, prod.PartId, totalVertices, uniqueVerts.Length, uniqueVerts,
                    "generic_concat_gather_vb40_dx12.cso"));
                aliasMap[alias] = (totalVertices, map);
                totalVertices += uniqueVerts.Length;
            }
            else
            {
                aliasSteps.Add(new CrossPartSo0AliasStep(
                    alias, prod.PreSkinKey, prod.PartId, totalVertices, prod.VertexCount, null,
                    "generic_concat_vb40_dx12.cso"));
                aliasMap[alias] = (totalVertices, null);
                totalVertices += prod.VertexCount;
            }
        }

        if (aliasSteps.Count == 0) return null;

        var lineDrawRemap = new Dictionary<int, (int Count, int Start, int Base)>();
        var runningOffset = 0;
        foreach (var op in drawOps)
        {
            lineDrawRemap[op.LineNo] = (op.Count, runningOffset, 0);
            runningOffset += op.Count;
        }

        return new CrossPartSo0StaticPlan(
            consumerMeta.PreSkinKey,
            consumerMeta.PrimaryTexcoordStride,
            consumerMeta.BlendStride,
            totalVertices,
            aliasSteps,
            lineDrawRemap);
    }

    internal static SequentialMultiIbStaticPlan? TryPlanSequentialMultiIbMergeAst(
        ModSourceVfs vfs,
        IReadOnlyList<IniStmtNode> stmts,
        IReadOnlyList<string> distinctIbResources,
        IReadOnlyDictionary<string, ResourceGraphNode> resources,
        IReadOnlyDictionary<string, IReadOnlyList<IniStmtNode>> callableStmtsByName)
    {
        if (distinctIbResources.Count < 2 || stmts.Count == 0) return null;

        // Bail if any called CommandList transitively binds `ib =` or emits draw calls.
        var calledTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectRunTargets(stmts, calledTargets);
        foreach (var target in calledTargets)
        {
            if (!callableStmtsByName.TryGetValue(target, out var calledStmts)) continue;
            if (CrossPartBorrowPass.HasAnyIbAssignment(calledStmts)
                || HasTransitiveDrawCallAst(calledStmts, callableStmtsByName))
            {
                return null;
            }
        }

        var subIbOffsets = new Dictionary<string, (int Offset, int Count)>(StringComparer.OrdinalIgnoreCase);
        var totalIndices = 0;
        uint maxIndex = 0;
        foreach (var srcIbRes in distinctIbResources)
        {
            if (!resources.TryGetValue(srcIbRes, out var ibNode) || string.IsNullOrEmpty(ibNode.ResolvedVfsPath))
            {
                continue;
            }
            var srcFmt = (ibNode.Properties.TryGetValue("format", out var fmt) ? fmt : "dxgi_format_r32_uint")
                .ToLowerInvariant()
                .Replace("dxgi_format_", string.Empty);
            var indices = Dx11AssetUpgrader.ReadIndices(vfs.ReadBytes(ibNode.ResolvedVfsPath), srcFmt);
            subIbOffsets[srcIbRes] = (totalIndices, indices.Length);
            totalIndices += indices.Length;
            for (var k = 0; k < indices.Length; k++)
            {
                if (indices[k] > maxIndex) maxIndex = indices[k];
            }
        }

        if (subIbOffsets.Count < 2 || totalIndices == 0) return null;

        var lineDrawRemap = new Dictionary<int, (int Count, int Start, int Base)>();
        var usedSubIbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        bool Walk(IReadOnlyList<IniStmtNode> list, ref string? currentIb, ref bool modified)
        {
            foreach (var s in list)
            {
                switch (s)
                {
                    case IniAssignmentStmt a when a.LeftTarget.Equals("ib", StringComparison.OrdinalIgnoreCase):
                        var res = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                        currentIb = res.Equals("null", StringComparison.OrdinalIgnoreCase) ? null : res;
                        modified = true;
                        break;

                    case IniIfChainStmt ic:
                        var outerIb = currentIb;
                        var anyBranchModified = false;
                        foreach (var br in ic.Branches)
                        {
                            var branchIb = outerIb;
                            var branchMod = false;
                            if (!Walk(br.Body, ref branchIb, ref branchMod)) return false;
                            if (branchMod) anyBranchModified = true;
                        }
                        if (anyBranchModified)
                        {
                            // Conservative: matches V3 TryBuildSequentialMultiIbMerge L752-L759.
                            currentIb = null;
                            modified = true;
                        }
                        break;

                    case IniDrawStmt d when d.ParsedIndexedArgs is { } args:
                        if (currentIb is null || !subIbOffsets.TryGetValue(currentIb, out var sub)) return false;
                        if (!int.TryParse(args.Count, out var count)
                            || !int.TryParse(args.Start, out var start)
                            || !int.TryParse(args.Base ?? "0", out var baseV))
                        {
                            return false;
                        }
                        // DX11 silently clamps out-of-bounds tail indices to 0; when concatenating
                        // multiple sub-IBs into one buffer, clamp `count` to the sub-IB's actual
                        // remaining length so a typo/stale author drawindexed count never bleeds
                        // into the next sub-IB or trips IR_DRAWINDEXED_OUT_OF_BOUNDS.
                        if (start >= 0 && start < sub.Count && count > 0 && (long)start + count > sub.Count)
                        {
                            var maxRemain = sub.Count - start;
                            count = (count % 3 == 0) ? (maxRemain - (maxRemain % 3)) : maxRemain;
                        }
                        lineDrawRemap[d.LineNumber] = (count, start + sub.Offset, baseV);
                        usedSubIbs.Add(currentIb);
                        break;

                    case IniDrawStmt d when d.IsAuto && d.DrawCommand.Equals("drawindexed", StringComparison.OrdinalIgnoreCase):
                        if (currentIb is null || !subIbOffsets.TryGetValue(currentIb, out var autoSub)) return false;
                        lineDrawRemap[d.LineNumber] = (autoSub.Count, autoSub.Offset, 0);
                        usedSubIbs.Add(currentIb);
                        break;
                }
            }
            return true;
        }

        string? curIb = null;
        var topMod = false;
        if (!Walk(stmts, ref curIb, ref topMod)) return null;
        if (lineDrawRemap.Count < 2 || usedSubIbs.Count < 2) return null;

        var outFmt = maxIndex > 65535 ? "r32_uint" : "r16_uint";
        return new SequentialMultiIbStaticPlan(distinctIbResources.ToList(), totalIndices, outFmt, lineDrawRemap);
    }

    private static List<AuxVb1Plan>? PlanAuxVb1Buffers(
        ModSourceVfs vfs,
        IReadOnlyList<IniStmtNode> stmts,
        IReadOnlyDictionary<string, ResourceGraphNode> resources,
        int fallbackStride,
        Dictionary<string, AuxVb1Plan> sharedAuxVb1Plans)
    {
        var vb1Refs = new List<string>();
        CollectVb1Targets(stmts, vb1Refs);
        if (vb1Refs.Count == 0) return null;

        List<AuxVb1Plan>? result = null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var srcVb1 in vb1Refs)
        {
            if (srcVb1.Equals("null", StringComparison.OrdinalIgnoreCase) || !seen.Add(srcVb1)) continue;
            if (sharedAuxVb1Plans.TryGetValue(srcVb1, out var existing))
            {
                result ??= [];
                result.Add(existing);
                continue;
            }
            if (!resources.TryGetValue(srcVb1, out var resNode) || string.IsNullOrEmpty(resNode.ResolvedVfsPath)) continue;
            if (!resNode.Properties.TryGetValue("filename", out var rawFile)) continue;

            var isBufferRes = (resNode.Properties.TryGetValue("type", out var auxType)
                    && (auxType.Equals("Buffer", StringComparison.OrdinalIgnoreCase)
                        || auxType.Equals("StructuredBuffer", StringComparison.OrdinalIgnoreCase)))
                || rawFile.EndsWith(".buf", StringComparison.OrdinalIgnoreCase);
            if (!isBufferRes || !vfs.HasBytes(resNode.ResolvedVfsPath)) continue;

            var rawStride = resNode.Properties.TryGetValue("stride", out var stStr) && int.TryParse(stStr, out var st) && st > 0
                ? st
                : fallbackStride;
            var auxPlan = new AuxVb1Plan(srcVb1, resNode.Name, resNode.ResolvedVfsPath, rawStride);
            sharedAuxVb1Plans[srcVb1] = auxPlan;
            result ??= [];
            result.Add(auxPlan);
        }

        return result;
    }

    private static void PlanUncoveredSubparts(
        V4CompiledPlan plan,
        ModSourceVfs vfs,
        HashSet<string> backedPreSkinKeys,
        IReadOnlyDictionary<string, IReadOnlyList<IniStmtNode>> callableStmtsByName,
        HashSet<string> emittedDrawRangeKeys,
        HashSet<string> coveredDrawHashes)
    {
        foreach (var skinPart in plan.SelectedSkin.Parts)
        {
            if (skinPart.PreSkin is null || string.IsNullOrWhiteSpace(skinPart.PreSkin.T0PositionHash))
            {
                continue;
            }
            var preSkinKey = skinPart.PreSkin.T0PositionHash.ToLowerInvariant();
            if (!backedPreSkinKeys.Contains(preSkinKey))
            {
                continue;
            }
            // Critical guard: never emit UncoveredSkip for Unity's shared global post-process quad IB.
            if (CharacterProfileService.IsSharedPostProcessQuadPart(skinPart))
            {
                continue;
            }
            var drawHash = GetDrawMatchHash(skinPart);
            if (string.IsNullOrWhiteSpace(drawHash)
                || CharacterProfileService.IsSharedPostProcessQuadIbHash(skinPart.Dx12IbHash))
            {
                continue;
            }

            var isSiblingUnmatchedIb = !coveredDrawHashes.Contains(drawHash);
            var preservesVanilla = !isSiblingUnmatchedIb
                && PartPreservesVanillaUncoveredSubpartsAst(drawHash, plan, callableStmtsByName, vfs);

            foreach (var rng in skinPart.Ranges)
            {
                if (rng.IndexCount <= 0) continue;
                if (isSiblingUnmatchedIb && rng.FirstIndex == 0 && rng.IndexCount <= 6)
                {
                    continue;
                }
                var rangeKey = $"{drawHash.ToLowerInvariant()}:{rng.FirstIndex}:{rng.IndexCount}";
                if (!emittedDrawRangeKeys.Add(rangeKey)) continue;

                plan.UncoveredSubpartPlans.Add(new UncoveredSubpartPlan(
                    skinPart,
                    rng,
                    preservesVanilla,
                    preSkinKey));
            }
        }
    }

    internal static bool PartPreservesVanillaUncoveredSubpartsAst(
        string drawHash,
        V4CompiledPlan plan,
        IReadOnlyDictionary<string, IReadOnlyList<IniStmtNode>> callableStmtsByName,
        ModSourceVfs vfs)
    {
        var partDraws = plan.DrawPlans
            .Where(dp => !dp.SourceDraw.IsNullIb
                         && !dp.SourceDraw.IsSkipOnlyPreSkinProducer
                         && GetDrawMatchHash(dp.TargetPart).Equals(drawHash, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (partDraws.Count == 0) return false;

        var skipHashes = plan.LegacyMatch.IbWrapperHasUnconditionalSkipHashes;
        if (skipHashes is not null && partDraws.Any(dp => skipHashes.Contains(dp.SourceDraw.Dx11Hash)))
        {
            return false;
        }

        // Proof 1: A sibling draw on this IB transitively executes `drawindexed = auto`.
        foreach (var dp in partDraws)
        {
            if (HasTransitiveDrawIndexedAutoAst(
                    CrossPartBorrowPass.GetEffectiveStatements(dp),
                    callableStmtsByName,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        // Proof 2: Every file-backed custom IB bound transitively on this IB is append-only (minVertexIndex > 0).
        var customIbNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dp in partDraws)
        {
            if (!string.IsNullOrWhiteSpace(dp.SourceDraw.IndexResource)
                && !dp.SourceDraw.IndexResource.Equals("null", StringComparison.OrdinalIgnoreCase))
            {
                customIbNames.Add(dp.SourceDraw.IndexResource);
            }
            CollectTransitiveIbBindingsAst(
                CrossPartBorrowPass.GetEffectiveStatements(dp),
                callableStmtsByName,
                customIbNames,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }

        if (customIbNames.Count == 0) return false;

        var checkedAnyFileIb = false;
        foreach (var ibName in customIbNames)
        {
            if (!plan.Graph.Resources.TryGetValue(ibName, out var resNode)
                || !resNode.Properties.ContainsKey("filename"))
            {
                continue;
            }
            if (string.IsNullOrEmpty(resNode.ResolvedVfsPath))
            {
                return false;
            }
            var ibBytes = vfs.ReadBytes(resNode.ResolvedVfsPath);
            if (ibBytes.Length == 0) continue;

            var isR16 = resNode.Properties.TryGetValue("format", out var fmt)
                        && fmt.Contains("16", StringComparison.OrdinalIgnoreCase);
            var minVertex = ComputeMinVertexIndex(ibBytes, isR16);
            if (minVertex <= 0) return false;
            checkedAnyFileIb = true;
        }

        return checkedAnyFileIb;
    }

    private static uint ComputeMinVertexIndex(byte[] ibBytes, bool isR16)
    {
        var min = uint.MaxValue;
        if (isR16)
        {
            for (var i = 0; i + 1 < ibBytes.Length; i += 2)
            {
                var v = BitConverter.ToUInt16(ibBytes, i);
                if (v < min) min = v;
            }
        }
        else
        {
            for (var i = 0; i + 3 < ibBytes.Length; i += 4)
            {
                var v = BitConverter.ToUInt32(ibBytes, i);
                if (v < min) min = v;
            }
        }
        return min == uint.MaxValue ? 0 : min;
    }

    private sealed record PreSkinMeta(
        string PreSkinKey,
        string PartId,
        int VertexCount,
        int PosStride,
        int BlendStride,
        int PrimaryTexcoordStride,
        string? PrimaryTexcoordVfs,
        string? PrimaryBlendVfs);

    private static Dictionary<string, PreSkinMeta> BuildPreSkinMetaIndex(V4CompiledPlan plan, HashSet<string> backedKeys)
    {
        var map = new Dictionary<string, PreSkinMeta>(StringComparer.OrdinalIgnoreCase);
        foreach (var dp in plan.DrawPlans)
        {
            var part = dp.TargetPart;
            var vg = dp.VbGroup;
            if (part.PreSkin is null || vg is null) continue;
            var key = part.PreSkin.T0PositionHash.ToLowerInvariant();
            if (!backedKeys.Contains(key) || map.ContainsKey(key)) continue;

            var posRes = vg.Variants.Count > 0 ? vg.Variants[0].PositionResource : vg.PositionResource;
            var blRes = vg.Variants.Count > 0 ? vg.Variants[0].BlendResource : vg.BlendResource;
            var tcRes = vg.TexcoordResource ?? dp.SourceDraw.InlineVb1Texcoord;

            var posStride = 40;
            var vCount = 0;
            if (!string.IsNullOrEmpty(posRes) && plan.Graph.Resources.TryGetValue(posRes, out var posNode))
            {
                if (posNode.Properties.TryGetValue("stride", out var psStr) && int.TryParse(psStr, out var ps) && ps > 0)
                {
                    posStride = ps;
                }
                if (posNode.VfsByteLength > 0 && posStride > 0)
                {
                    vCount = (int)(posNode.VfsByteLength / posStride);
                }
            }

            var blStride = 32;
            string? blVfs = null;
            if (!string.IsNullOrEmpty(blRes) && plan.Graph.Resources.TryGetValue(blRes, out var blNode))
            {
                if (blNode.Properties.TryGetValue("stride", out var blStr) && int.TryParse(blStr, out var bs) && bs > 0)
                {
                    blStride = bs;
                }
                blVfs = blNode.ResolvedVfsPath;
            }

            var tcStride = 20;
            string? tcVfs = null;
            if (!string.IsNullOrEmpty(tcRes) && plan.Graph.Resources.TryGetValue(tcRes, out var tcNode))
            {
                if (tcNode.Properties.TryGetValue("stride", out var tcStr) && int.TryParse(tcStr, out var ts) && ts > 0)
                {
                    tcStride = ts;
                }
                tcVfs = tcNode.ResolvedVfsPath;
            }

            map[key] = new PreSkinMeta(key, part.PartId, vCount, posStride, blStride, tcStride, tcVfs, blVfs);
        }
        return map;
    }

    private static Dictionary<string, IReadOnlyList<IniStmtNode>> BuildCallableStatementsIndex(V4CompiledPlan plan)
    {
        var map = new Dictionary<string, IReadOnlyList<IniStmtNode>>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in plan.Graph.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind is IniSectionKind.CommandList or IniSectionKind.CustomShader)
                {
                    map.TryAdd(sec.Name, sec.Statements);
                }
            }
        }
        return map;
    }

    private static HashSet<string> BuildPureTextureMatchKeySet(V4CompiledPlan plan) =>
        plan.PureTexPlans
            .Where(p => !p.Override.IsSkipOnly && !p.Override.IsFlagOnly)
            .Select(p => GetDrawMatchHash(p.TargetPart))
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static string GetDrawMatchHash(CharacterPartProfile part) =>
        !string.IsNullOrWhiteSpace(part.Dx12IbHash) ? part.Dx12IbHash : part.PartId;

    private static List<string> CollectDistinctIbResources(IReadOnlyList<IniStmtNode> stmts, string? fallbackIb)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Walk(IReadOnlyList<IniStmtNode> sList)
        {
            foreach (var s in sList)
            {
                if (s is IniAssignmentStmt a && a.LeftTarget.Equals("ib", StringComparison.OrdinalIgnoreCase))
                {
                    var res = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (!string.IsNullOrEmpty(res) && !res.Equals("null", StringComparison.OrdinalIgnoreCase) && seen.Add(res))
                    {
                        list.Add(res);
                    }
                }
                else if (s is IniIfChainStmt ic)
                {
                    foreach (var br in ic.Branches) Walk(br.Body);
                }
            }
        }

        Walk(stmts);
        if (list.Count == 0 && !string.IsNullOrEmpty(fallbackIb) && !fallbackIb.Equals("null", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(fallbackIb);
        }
        return list;
    }

    private static void CollectVb0Targets(IReadOnlyList<IniStmtNode> stmts, HashSet<string> outTargets)
    {
        foreach (var s in stmts)
        {
            if (s is IniAssignmentStmt a && a.LeftTarget.Equals("vb0", StringComparison.OrdinalIgnoreCase))
            {
                var t = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                if (!string.IsNullOrEmpty(t)) outTargets.Add(t);
            }
            else if (s is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches) CollectVb0Targets(br.Body, outTargets);
            }
        }
    }

    private static void CollectVb0TargetsInOrder(IReadOnlyList<IniStmtNode> stmts, List<string> outTargets)
    {
        foreach (var s in stmts)
        {
            if (s is IniAssignmentStmt a && a.LeftTarget.Equals("vb0", StringComparison.OrdinalIgnoreCase))
            {
                var t = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                if (!string.IsNullOrEmpty(t)) outTargets.Add(t);
            }
            else if (s is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches) CollectVb0TargetsInOrder(br.Body, outTargets);
            }
        }
    }

    private static void CollectVb1Targets(IReadOnlyList<IniStmtNode> stmts, List<string> outTargets)
    {
        foreach (var s in stmts)
        {
            if (s is IniAssignmentStmt a && a.LeftTarget.Equals("vb1", StringComparison.OrdinalIgnoreCase))
            {
                var t = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                if (!string.IsNullOrEmpty(t)) outTargets.Add(t);
            }
            else if (s is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches) CollectVb1Targets(br.Body, outTargets);
            }
        }
    }

    private static void CollectRunTargets(IReadOnlyList<IniStmtNode> stmts, HashSet<string> outTargets)
    {
        foreach (var s in stmts)
        {
            if (s is IniRunStmt r && HelperRunTargetRx.IsMatch(r.TargetSection))
            {
                outTargets.Add(r.TargetSection.Trim());
            }
            else if (s is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches) CollectRunTargets(br.Body, outTargets);
            }
        }
    }

    private static bool HasTransitiveDrawCallAst(
        IReadOnlyList<IniStmtNode> stmts,
        IReadOnlyDictionary<string, IReadOnlyList<IniStmtNode>> callableStmtsByName)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        bool Visit(IReadOnlyList<IniStmtNode> list)
        {
            foreach (var s in list)
            {
                switch (s)
                {
                    case IniDrawStmt:
                        return true;
                    case IniRunStmt r:
                        var tgt = r.TargetSection.Trim();
                        if (Regex.IsMatch(tgt, @"^CommandList\\(?:TTL\\(?:Draw|D|Transparency|T|Component|C)|PB\\(?:TTLDraw|RFXDraw))\b", RegexOptions.IgnoreCase))
                        {
                            return true;
                        }
                        if (tgt.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!callableStmtsByName.TryGetValue(tgt, out var csBody) || Visit(csBody))
                            {
                                return true;
                            }
                        }
                        else if (tgt.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)
                                 && visited.Add(tgt)
                                 && callableStmtsByName.TryGetValue(tgt, out var cmdBody)
                                 && Visit(cmdBody))
                        {
                            return true;
                        }
                        break;
                    case IniIfChainStmt ic:
                        if (ic.Branches.Any(br => Visit(br.Body))) return true;
                        break;
                }
            }
            return false;
        }

        return Visit(stmts);
    }

    private static bool HasTransitiveDrawIndexedAutoAst(
        IReadOnlyList<IniStmtNode> stmts,
        IReadOnlyDictionary<string, IReadOnlyList<IniStmtNode>> callableStmtsByName,
        HashSet<string> visited)
    {
        foreach (var s in stmts)
        {
            switch (s)
            {
                case IniDrawStmt d when d.IsAuto && d.DrawCommand.Equals("drawindexed", StringComparison.OrdinalIgnoreCase):
                    return true;
                case IniRunStmt r:
                    var tgt = r.TargetSection.Trim();
                    if (HelperRunTargetRx.IsMatch(tgt)
                        && visited.Add(tgt)
                        && callableStmtsByName.TryGetValue(tgt, out var sub)
                        && HasTransitiveDrawIndexedAutoAst(sub, callableStmtsByName, visited))
                    {
                        return true;
                    }
                    break;
                case IniIfChainStmt ic:
                    if (ic.Branches.Any(br => HasTransitiveDrawIndexedAutoAst(br.Body, callableStmtsByName, visited)))
                    {
                        return true;
                    }
                    break;
            }
        }
        return false;
    }

    private static void CollectTransitiveIbBindingsAst(
        IReadOnlyList<IniStmtNode> stmts,
        IReadOnlyDictionary<string, IReadOnlyList<IniStmtNode>> callableStmtsByName,
        HashSet<string> outIbNames,
        HashSet<string> visited)
    {
        foreach (var s in stmts)
        {
            switch (s)
            {
                case IniAssignmentStmt a when a.LeftTarget.Equals("ib", StringComparison.OrdinalIgnoreCase):
                    var res = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (!string.IsNullOrEmpty(res) && !res.Equals("null", StringComparison.OrdinalIgnoreCase))
                    {
                        outIbNames.Add(res);
                    }
                    break;
                case IniRunStmt r:
                    var tgt = r.TargetSection.Trim();
                    if (HelperRunTargetRx.IsMatch(tgt)
                        && visited.Add(tgt)
                        && callableStmtsByName.TryGetValue(tgt, out var sub))
                    {
                        CollectTransitiveIbBindingsAst(sub, callableStmtsByName, outIbNames, visited);
                    }
                    break;
                case IniIfChainStmt ic:
                    foreach (var br in ic.Branches)
                    {
                        CollectTransitiveIbBindingsAst(br.Body, callableStmtsByName, outIbNames, visited);
                    }
                    break;
            }
        }
    }

    private static bool ContainsAnyTextureBinding(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var s in stmts)
        {
            if (s is IniAssignmentStmt a)
            {
                if (a.LeftTarget.Equals("this", StringComparison.OrdinalIgnoreCase)
                    || Regex.IsMatch(a.LeftTarget, @"^ps-t(?:\d+|\[[^\]]+\])$", RegexOptions.IgnoreCase)
                    || a.LeftTarget.StartsWith(@"Resource\ZZMI\", StringComparison.OrdinalIgnoreCase)
                    || Regex.IsMatch(a.LeftTarget, @"^Resource\\RabbitFX\\(?:Diffuse|NormalMap|LightMap|MaterialMap)$", RegexOptions.IgnoreCase))
                {
                    return true;
                }
            }
            else if (s is IniIfChainStmt ic && ic.Branches.Any(br => ContainsAnyTextureBinding(br.Body)))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasTopLevelAssignment(IReadOnlyList<IniStmtNode> stmts, string key) =>
        stmts.OfType<IniAssignmentStmt>().Any(a => a.LeftTarget.Equals(key, StringComparison.OrdinalIgnoreCase));

    private static bool HasTopLevelHandlingSkip(IReadOnlyList<IniStmtNode> stmts) =>
        stmts.OfType<IniAssignmentStmt>().Any(a =>
            a.LeftTarget.Equals("handling", StringComparison.OrdinalIgnoreCase)
            && string.Equals((a.CleanTargetExpr ?? a.RightRawValue).Trim(), "skip", StringComparison.OrdinalIgnoreCase));

    private static bool ContainsHandlingSkip(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var s in stmts)
        {
            if (s is IniAssignmentStmt a
                && a.LeftTarget.Equals("handling", StringComparison.OrdinalIgnoreCase)
                && string.Equals((a.CleanTargetExpr ?? a.RightRawValue).Trim(), "skip", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (s is IniIfChainStmt ic && ic.Branches.Any(br => ContainsHandlingSkip(br.Body)))
            {
                return true;
            }
        }
        return false;
    }
}
