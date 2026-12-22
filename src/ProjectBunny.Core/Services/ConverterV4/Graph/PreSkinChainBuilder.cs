using System.Text.RegularExpressions;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Reflection;

namespace ProjectBunny.Core.Services.ConverterV4.Graph;

/// <summary>
/// Graph Pass 3:
/// 1) Traverses all VB <c>[TextureOverride]</c> sections and their transitive <c>CommandList</c>s to resolve
///    indirect <c>vb0</c>/<c>vb1</c>/<c>vb2</c> bindings (even when top-level <c>vb2</c> is already present).
/// 2) Infers exact missing <c>stride</c> values on <c>Texcoord</c> (<c>vb1</c>) and <c>Blend</c> (<c>vb2</c>) resources
///    from <c>vfsByteLength / vertexCount</c> (e.g. 24-byte vs 20-byte Texcoord buffers).
/// 3) Extracts custom <c>CommandList</c>-driven <c>VertexMorphCompute</c> chains feeding <c>vb0</c>
///    (such as shape-key / outfit-mask morph CS writing <c>RWBuffer&lt;uint&gt;</c> / <c>RWByteAddressBuffer</c>),
///    precompiles them to retail-signed SM6 <c>.cso</c> with <c>cache_on_iniparams = auto</c>, and prepares
///    zero-copy <c>generic_lbs_skin_raw40_dx12.cso</c> PreSkin chaining plans.
/// </summary>
internal static class PreSkinChainBuilder
{
    private static readonly Regex CsSlotRegex = new(
        @"^cs-(?:t|u|cb)\d+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static void Apply(ModExecutionGraph meg)
    {
        if (!meg.HasActiveInis || meg.AnyDx12)
        {
            return;
        }

        // Index surviving VertexMorphCompute shaders by their written UAV output resource (`cs-u0 = Resource044`).
        var morphShaderByOutputRes = new Dictionary<string, (ClassifiedCustomShaderInfo Info, IniDocumentNode Doc, IniSectionNode Section)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (secName, info) in meg.ClassifiedShaders)
        {
            if (meg.PrunedSectionNames.Contains(secName) || info.Category != HlslSemanticCategory.VertexMorphCompute)
            {
                continue;
            }

            var found = meg.FindSection(secName);
            if (found is null) continue;

            foreach (var a in EnumeratePreDispatchAssignments(found.Value.Section.Statements))
            {
                if (a.LeftTarget.StartsWith("cs-u", StringComparison.OrdinalIgnoreCase))
                {
                    var uavRes = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (uavRes.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                    {
                        morphShaderByOutputRes[uavRes] = (info, found.Value.Doc, found.Value.Section);
                    }
                }
            }
        }

        // Map VertexLimitRaise override_vertex_count by stem or order, and inspect all VB TextureOverride sections.
        var knownVertexCountsByPosRes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var doc in meg.Documents.ToList())
        {
            foreach (var sec in doc.Sections.Where(s => s.Kind == IniSectionKind.TextureOverride).ToList())
            {
                var props = CollectTopLevelProperties(sec.Statements);
                if (!props.TryGetValue("hash", out var dx11Hash) || string.IsNullOrWhiteSpace(dx11Hash))
                {
                    continue;
                }
                dx11Hash = dx11Hash.Trim().ToLowerInvariant();

                // Skip IB draw sections.
                if (props.ContainsKey("ib") || props.ContainsKey("match_first_index") || props.ContainsKey("match_index_count"))
                {
                    continue;
                }

                props.TryGetValue("vb0", out var topVb0);
                props.TryGetValue("vb1", out var topVb1);
                props.TryGetValue("vb2", out var topVb2);
                topVb0 = CleanResourceToken(topVb0);
                topVb1 = CleanResourceToken(topVb1);
                topVb2 = CleanResourceToken(topVb2);

                // Inspect called CommandLists even when top-level `vb2` is already set (fixes Night Vine `[TextureOverride002]`)!
                string? driverCmdName = null;
                IniSectionNode? driverCmdSec = null;
                var cmdVb0Candidates = new List<string>();
                var cmdVb1Candidates = new List<string>();
                var cmdVb2Candidates = new List<string>();
                var calledMorphShaders = new List<string>();

                foreach (var runStmt in sec.Statements.OfType<IniRunStmt>())
                {
                    var foundCmd = meg.FindSection(runStmt.TargetSection);
                    if (foundCmd is null || foundCmd.Value.Section.Kind != IniSectionKind.CommandList)
                    {
                        continue;
                    }

                    var cSec = foundCmd.Value.Section;
                    var localVb0s = new List<string>();
                    var localVb1s = new List<string>();
                    var localVb2s = new List<string>();
                    CollectVbBindingsRecursive(cSec.Statements, localVb0s, localVb1s, localVb2s, calledMorphShaders, morphShaderByOutputRes);
                    if (localVb0s.Count > 0)
                    {
                        driverCmdName = cSec.Name;
                        driverCmdSec = cSec;
                        cmdVb0Candidates.AddRange(localVb0s);
                        cmdVb1Candidates.AddRange(localVb1s);
                        cmdVb2Candidates.AddRange(localVb2s);
                        break;
                    }
                }

                var fileBackedVb0Candidates = new List<string>();
                if (topVb0 is not null)
                {
                    fileBackedVb0Candidates.Add(topVb0);
                }
                string? morphedVb0 = null;

                foreach (var cand in cmdVb0Candidates)
                {
                    if (morphShaderByOutputRes.ContainsKey(cand))
                    {
                        morphedVb0 ??= cand;
                    }
                    else if (meg.Resources.TryGetValue(cand, out var rNode)
                             && rNode.ResolvedVfsPath is not null
                             && !fileBackedVb0Candidates.Contains(cand, StringComparer.OrdinalIgnoreCase))
                    {
                        fileBackedVb0Candidates.Add(cand);
                    }
                }

                var fileBackedVb0 = fileBackedVb0Candidates.FirstOrDefault();

                // If `vb0` was only set to `morphedVb0` (`Resource044`), trace `cs-t0` of the morph shader to find the file-backed rest Position buffer!
                if (fileBackedVb0 is null && morphedVb0 is not null && morphShaderByOutputRes.TryGetValue(morphedVb0, out var mEntry))
                {
                    foreach (var a in EnumeratePreDispatchAssignments(mEntry.Section.Statements))
                    {
                        var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                        if (a.LeftTarget.StartsWith("cs-t", StringComparison.OrdinalIgnoreCase)
                            && meg.Resources.TryGetValue(rhs, out var srNode)
                            && srNode.ResolvedVfsPath is not null
                            && (srNode.VfsByteLength % 40 == 0))
                        {
                            fileBackedVb0 = rhs;
                            fileBackedVb0Candidates.Add(rhs);
                            break;
                        }
                    }
                }

                var cmdVb1 = cmdVb1Candidates.FirstOrDefault();
                var cmdVb2 = cmdVb2Candidates.FirstOrDefault();
                var effectiveVb1 = topVb1 ?? cmdVb1;
                var effectiveVb2 = topVb2 ?? cmdVb2;

                for (var ci = 0; ci < fileBackedVb0Candidates.Count; ci++)
                {
                    var candVb0 = fileBackedVb0Candidates[ci];
                    if (!meg.Resources.TryGetValue(candVb0, out var posNode)
                        || posNode.ResolvedVfsPath is null
                        || posNode.VfsByteLength < 40)
                    {
                        continue;
                    }

                    var posStride = posNode.Properties.TryGetValue("stride", out var psStr) && int.TryParse(psStr, out var ps) && ps > 0
                        ? ps
                        : 40;
                    var vertexCount = (int)(posNode.VfsByteLength / posStride);
                    if (vertexCount <= 0)
                    {
                        continue;
                    }

                    knownVertexCountsByPosRes[candVb0] = vertexCount;
                    EnsureResourceExplicitStride(meg, candVb0, posStride);

                    var pairedVb2 = fileBackedVb0Candidates.Count == 1
                        ? effectiveVb2
                        : (ci < cmdVb2Candidates.Count ? cmdVb2Candidates[ci] : null);
                    if (pairedVb2 is not null)
                    {
                        InferAndEnsureResourceStride(meg, pairedVb2, vertexCount);
                    }

                    var pairedVb1 = fileBackedVb0Candidates.Count == 1
                        ? effectiveVb1
                        : (ci < cmdVb1Candidates.Count ? cmdVb1Candidates[ci] : null);
                    if (pairedVb1 is not null)
                    {
                        InferAndEnsureResourceStride(meg, pairedVb1, vertexCount);
                    }
                }

                // When a CommandList drives a custom VertexMorphCompute -> `vb0 = ResourceMorphed` alongside rest `vb0 = ResourceRest`
                // (e.g. Night Vine `CommandList002` + `CustomShader001`), lift `vb0 = ref <fileBackedVb0>` onto `[TextureOverride]`
                // so downstream profile matching & PreSkin discovery see the 3D part cleanly, and build a V4PreSkinMorphChain!
                if (driverCmdSec is not null
                    && fileBackedVb0 is not null
                    && morphedVb0 is not null
                    && effectiveVb2 is not null
                    && morphShaderByOutputRes.TryGetValue(morphedVb0, out var morphTarget))
                {
                    var compiledChain = BuildPreSkinMorphChain(
                        meg,
                        sec.Name,
                        dx11Hash,
                        fileBackedVb0,
                        morphedVb0,
                        effectiveVb2,
                        effectiveVb1,
                        driverCmdSec,
                        morphTarget.Info,
                        morphTarget.Doc,
                        morphTarget.Section);

                    if (compiledChain is not null)
                    {
                        meg.PreSkinMorphChainsByVbHash[dx11Hash] = compiledChain;

                        // Rewrite the VB TextureOverride section to bind clean static `vb0` + `vb2` (and strip `run = driverCmdName` from VB section)
                        var normalizedVbStmts = new List<IniStmtNode>();
                        var insertedVb0 = false;
                        foreach (var st in sec.Statements)
                        {
                            if (st is IniRunStmt rs && rs.TargetSection.Equals(driverCmdName, StringComparison.OrdinalIgnoreCase))
                            {
                                if (!insertedVb0)
                                {
                                    normalizedVbStmts.Add(new IniAssignmentStmt(
                                        rs.LineNumber, IniStmtPhase.Normal, "vb0", $"ref {fileBackedVb0}",
                                        IniBindModifier.Ref, CleanTargetExpr: fileBackedVb0));
                                    insertedVb0 = true;
                                }
                                continue;
                            }
                            normalizedVbStmts.Add(st);
                        }
                        if (!insertedVb0 && topVb0 is null)
                        {
                            normalizedVbStmts.Insert(1, new IniAssignmentStmt(
                                sec.StartLine, IniStmtPhase.Normal, "vb0", $"ref {fileBackedVb0}",
                                IniBindModifier.Ref, CleanTargetExpr: fileBackedVb0));
                        }
                        if (topVb2 is null && effectiveVb2 is not null)
                        {
                            normalizedVbStmts.Add(new IniAssignmentStmt(
                                sec.StartLine, IniStmtPhase.Normal, "vb2", $"ref {effectiveVb2}",
                                IniBindModifier.Ref, CleanTargetExpr: effectiveVb2));
                        }

                        meg.ReplaceSectionStatements(sec.Name, normalizedVbStmts);
                        meg.PrunedSectionNames.Add(driverCmdSec.Name);
                        meg.PrunedSectionNames.Add(morphTarget.Section.Name);
                        meg.RemoveSectionsWhere(s =>
                            s.Name.Equals(driverCmdSec.Name, StringComparison.OrdinalIgnoreCase)
                            || s.Name.Equals(morphTarget.Section.Name, StringComparison.OrdinalIgnoreCase));
                    }
                }
                else if (topVb0 is null
                         && topVb2 is not null
                         && fileBackedVb0 is not null
                         && fileBackedVb0Candidates.Count == 1
                         && driverCmdSec is not null
                         && !driverCmdSec.Statements.OfType<IniIfChainStmt>().Any())
                {
                    // Single unconditional VB CommandList paired with an already-hoisted top-level `vb2` (without morph shader):
                    // lift `vb0` so the top-level `[TextureOverride]` carries the complete `(vb0, vb2)` pair.
                    // Never hoist onto `merged.ini` multi-variant or conditional CommandLists (`if $swapvar == ...`), which
                    // `Dx11ModFrontend` inlines and expands into full `VbVariantPair` schedules.
                    var lifted = sec.Statements.ToList();
                    lifted.Insert(1, new IniAssignmentStmt(
                        sec.StartLine, IniStmtPhase.Normal, "vb0", $"ref {fileBackedVb0}",
                        IniBindModifier.Ref, CleanTargetExpr: fileBackedVb0));
                    meg.ReplaceSectionStatements(sec.Name, lifted);
                }
            }
        }

        // Second pass over standalone `vb1`-only Texcoord TextureOverride sections: infer exact stride (e.g. 24B Hair Texcoord `b013.buf`)
        // and link obfuscated numeric VLR + VB + Texcoord triplets (`TextureOverride013/014/016`) by exact unique vertex count!
        InferStandaloneTexcoordStrides(meg, knownVertexCountsByPosRes);
        LinkObfuscatedNumericVbTripletsByUniqueVertexCount(meg);

        // Third pass: discover & hoist Post-Skin VertexMorphCompute chains (`so0 -> copy -> PostMorphCS -> copy -> vb0`)
        // from IB Draw sections into `[CommandList_PreSkin_<Part>]` so they execute cleanly in Compute scope before 3D RenderPasses.
        DiscoverAndHoistPostSkinMorphChains(meg);
    }

    private static void LinkObfuscatedNumericVbTripletsByUniqueVertexCount(ModExecutionGraph meg)
    {
        var numericStemRx = new Regex(@"^TextureOverride_?\d+$", RegexOptions.IgnoreCase);

        foreach (var doc in meg.Documents.ToList())
        {
            var vbByVerts = new Dictionary<int, List<string>>();
            var vlrByVerts = new Dictionary<int, List<string>>();
            var tcByVerts = new Dictionary<int, List<string>>();

            foreach (var sec in doc.Sections.Where(s => s.Kind == IniSectionKind.TextureOverride))
            {
                if (!numericStemRx.IsMatch(sec.Name)) continue;
                var props = CollectTopLevelProperties(sec.Statements);
                if (props.ContainsKey("ib") || props.ContainsKey("match_first_index") || props.ContainsKey("match_index_count"))
                {
                    continue;
                }

                if (props.TryGetValue("override_vertex_count", out var ovcStr) && int.TryParse(ovcStr, out var ovc) && ovc > 0)
                {
                    if (!vlrByVerts.TryGetValue(ovc, out var vList)) vlrByVerts[ovc] = vList = [];
                    vList.Add(sec.Name);
                    continue;
                }

                var vb0 = CleanResourceToken(props.GetValueOrDefault("vb0"));
                var vb1 = CleanResourceToken(props.GetValueOrDefault("vb1"));

                if (vb0 is not null && meg.Resources.TryGetValue(vb0, out var posNode) && posNode.VfsByteLength >= 40)
                {
                    var pStride = posNode.Properties.TryGetValue("stride", out var psStr) && int.TryParse(psStr, out var ps) && ps > 0 ? ps : 40;
                    var vc = (int)(posNode.VfsByteLength / pStride);
                    if (vc > 0)
                    {
                        if (!vbByVerts.TryGetValue(vc, out var bList)) vbByVerts[vc] = bList = [];
                        bList.Add(sec.Name);
                    }
                }
                else if (vb1 is not null && vb0 is null && meg.Resources.TryGetValue(vb1, out var tcNode) && tcNode.VfsByteLength > 0)
                {
                    if (tcNode.Properties.TryGetValue("stride", out var tsStr) && int.TryParse(tsStr, out var ts) && ts > 0 && tcNode.VfsByteLength % ts == 0)
                    {
                        var vc = (int)(tcNode.VfsByteLength / ts);
                        if (vc > 0)
                        {
                            if (!tcByVerts.TryGetValue(vc, out var tList)) tcByVerts[vc] = tList = [];
                            tList.Add(sec.Name);
                        }
                    }
                }
            }

            var renameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (vc, vbNames) in vbByVerts)
            {
                if (vbNames.Count != 1) continue;
                var hasUniqueVlr = vlrByVerts.TryGetValue(vc, out var vlrNames) && vlrNames.Count == 1;
                var hasUniqueTc = tcByVerts.TryGetValue(vc, out var tcNames) && tcNames.Count == 1;
                if (!hasUniqueVlr && !hasUniqueTc) continue;

                var stem = $"V4Mesh{vc}";
                renameMap[vbNames[0]] = $"TextureOverride_{stem}Position";
                if (hasUniqueVlr) renameMap[vlrNames![0]] = $"TextureOverride_{stem}VertexLimitRaise";
                if (hasUniqueTc) renameMap[tcNames![0]] = $"TextureOverride_{stem}Texcoord";
            }

            if (renameMap.Count > 0)
            {
                var updatedDocs = meg.Documents.Select(d =>
                    !d.SourcePath.Equals(doc.SourcePath, StringComparison.OrdinalIgnoreCase)
                        ? d
                        : d with
                        {
                            Sections = d.Sections.Select(s =>
                                renameMap.TryGetValue(s.Name, out var newName) ? s with { Name = newName } : s).ToList()
                        }).ToList();
                meg.UpdateDocuments(updatedDocs);
            }
        }
    }

    private static V4PreSkinMorphChain? BuildPreSkinMorphChain(
        ModExecutionGraph meg,
        string vbSectionName,
        string vbDx11Hash,
        string basePosRes,
        string morphedOutRes,
        string blendRes,
        string? texcoordRes,
        IniSectionNode driverCmdSec,
        ClassifiedCustomShaderInfo morphInfo,
        IniDocumentNode morphDoc,
        IniSectionNode morphSec)
    {
        var csAssign = morphSec.Statements
            .OfType<IniAssignmentStmt>()
            .FirstOrDefault(a => a.LeftTarget.Equals("cs", StringComparison.OrdinalIgnoreCase));
        if (csAssign is null) return null;

        var rawCsPath = (csAssign.CleanTargetExpr ?? csAssign.RightRawValue).Trim();
        var safeStem = Regex.Replace(morphSec.Name, @"[^A-Za-z0-9_]", "_");
        var compiledRel = meg.TryPrecompileShaderToSm6Cso(
            morphDoc.BaseDirPosix,
            rawCsPath,
            HlslStageKind.Compute,
            $"v4_cs_{safeStem}");
        if (compiledRel is null)
        {
            return null;
        }

        var csRefl = morphInfo.StageReflections.FirstOrDefault(r => r.Stage == HlslStageKind.Compute);
        var uavIsRawOrTyped = csRefl?.BoundResources.Any(b =>
            b.Kind is HlslResourceKind.UavRwTyped or HlslResourceKind.UavRwByteAddress) == true;

        // Collect backup resources used inside the morph CustomShader (`Resource045 = ref cs-t0`) so we strip them cleanly.
        var slotBackupAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in EnumerateAllAssignments(morphSec.Statements))
        {
            var lhs = a.LeftTarget.Trim();
            var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
            if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase) && CsSlotRegex.IsMatch(rhs))
            {
                slotBackupAliases.Add(lhs);
            }
        }

        var requiredResources = new List<string>();
        var sanitizedShaderStmts = new List<IniStmtNode>
        {
            new IniAssignmentStmt(morphSec.StartLine, IniStmtPhase.Normal, "cs", compiledRel, CleanTargetExpr: compiledRel),
            new IniAssignmentStmt(morphSec.StartLine, IniStmtPhase.Normal, "cache_on_iniparams", "auto", CleanTargetExpr: "auto")
        };

        var hitDispatch = false;
        foreach (var st in morphSec.Statements)
        {
            if (st is IniAssignmentStmt a)
            {
                var lhs = a.LeftTarget.Trim();
                var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                if (lhs.Equals("cs", StringComparison.OrdinalIgnoreCase)) continue;
                if (slotBackupAliases.Contains(lhs) || slotBackupAliases.Contains(rhs)) continue;

                if (CsSlotRegex.IsMatch(lhs))
                {
                    if (hitDispatch)
                    {
                        sanitizedShaderStmts.Add(new IniAssignmentStmt(a.LineNumber, IniStmtPhase.Normal, lhs, "null", CleanTargetExpr: "null"));
                        continue;
                    }

                    if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!rhs.Equals(morphedOutRes, StringComparison.OrdinalIgnoreCase)
                            && !requiredResources.Contains(rhs, StringComparer.OrdinalIgnoreCase))
                        {
                            requiredResources.Add(rhs);
                            meg.RetainedExtraResourceNames.Add(rhs);
                        }
                        sanitizedShaderStmts.Add(new IniAssignmentStmt(a.LineNumber, IniStmtPhase.Normal, lhs, rhs, CleanTargetExpr: rhs));
                        continue;
                    }
                }
            }
            else if (st is IniDrawStmt ds && ds.DrawCommand.Equals("dispatch", StringComparison.OrdinalIgnoreCase))
            {
                hitDispatch = true;
            }

            sanitizedShaderStmts.Add(st);
        }

        // Build clean Morphed Output Resource section (`[Resource044]`).
        IniSectionNode? emittedMorphedSection = null;
        if (meg.Resources.TryGetValue(morphedOutRes, out var outResNode)
            && meg.Resources.TryGetValue(basePosRes, out var posNode)
            && posNode.VfsByteLength >= 40)
        {
            var vertexCount = (int)(posNode.VfsByteLength / 40);
            var outStmts = new List<IniStmtNode>();
            if (uavIsRawOrTyped)
            {
                outStmts.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "type", "RWBuffer", CleanTargetExpr: "RWBuffer"));
                outStmts.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "format", "R32_UINT", CleanTargetExpr: "R32_UINT"));
                outStmts.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "array", (vertexCount * 10).ToString(), CleanTargetExpr: (vertexCount * 10).ToString()));
            }
            else
            {
                outStmts.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "type", "RWStructuredBuffer", CleanTargetExpr: "RWStructuredBuffer"));
                outStmts.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "stride", "40", CleanTargetExpr: "40"));
                outStmts.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "array", vertexCount.ToString(), CleanTargetExpr: vertexCount.ToString()));
            }
            emittedMorphedSection = new IniSectionNode(outResNode.Name, IniSectionKind.Resource, 0, 0, outStmts);
        }

        // Ensure `basePosRes` carries `format = R32_UINT` if `cs-t0` expects `Buffer<uint>` (`D3D_SIT_TEXTURE`).
        var t0NeedsTypedUint = csRefl?.BoundResources.Any(b =>
            b.BindPoint == 0 && b.Kind == HlslResourceKind.Texture && b.Dimension == HlslSrvDimension.Buffer) == true;
        if (t0NeedsTypedUint && meg.Resources.TryGetValue(basePosRes, out var baseNode) && !baseNode.Properties.ContainsKey("format"))
        {
            var updatedBaseStmts = baseNode.Section.Statements.ToList();
            updatedBaseStmts.Insert(0, new IniAssignmentStmt(0, IniStmtPhase.Normal, "format", "R32_UINT", CleanTargetExpr: "R32_UINT"));
            if (!baseNode.Properties.ContainsKey("type"))
            {
                updatedBaseStmts.Insert(0, new IniAssignmentStmt(0, IniStmtPhase.Normal, "type", "Buffer", CleanTargetExpr: "Buffer"));
            }
            meg.ReplaceSectionStatements(basePosRes, updatedBaseStmts);
        }

        // Rewrite driver CommandList statements (`vb0 = ref Resource001` -> `run = __PB_SKIN_REST__`, `vb0 = ref Resource044` -> `run = __PB_SKIN_MORPHED__`).
        var driverStmts = RewriteDriverStmtsForPreSkin(driverCmdSec.Statements, basePosRes, morphedOutRes);

        meg.Diagnostics.RecordShaderDecision(
            morphSec.Name,
            HlslSemanticCategory.VertexMorphCompute,
            "PrecompiledSm6PreSkinChain",
            SignedDxil(meg, compiledRel),
            $"Chained into PreSkin via {(uavIsRawOrTyped ? "generic_lbs_skin_raw40_dx12.cso" : "generic_lbs_skin_dx12.cso")}");
        meg.Diagnostics.AddInfo(
            "V4_PRESKIN_MORPH_CHAINED",
            nameof(PreSkinChainBuilder),
            morphSec.Name,
            $"已将顶点形态计算着色器 [{morphSec.Name}] 编译为签名 SM6 DXIL 并串联至 DX12 原生 PreSkin 零拷贝蒙皮管线。");

        return new V4PreSkinMorphChain(
            VbSectionName: vbSectionName,
            VbDx11Hash: vbDx11Hash,
            BasePositionResource: basePosRes,
            MorphedOutputResource: morphedOutRes,
            BlendResource: blendRes,
            TexcoordResource: texcoordRes,
            UsesRaw40SkinShader: uavIsRawOrTyped,
            MorphCustomShaderNames: [morphSec.Name],
            PreSkinDriverStatements: driverStmts,
            EmittedMorphedBufferSection: emittedMorphedSection,
            EmittedMorphShaderSections: [morphSec with { Statements = sanitizedShaderStmts }],
            RequiredExtraResources: requiredResources);
    }

    private static List<IniStmtNode> RewriteDriverStmtsForPreSkin(
        IReadOnlyList<IniStmtNode> stmts,
        string basePosRes,
        string morphedOutRes)
    {
        var outList = new List<IniStmtNode>(stmts.Count);
        foreach (var st in stmts)
        {
            if (st is IniAssignmentStmt a && a.LeftTarget.Equals("vb0", StringComparison.OrdinalIgnoreCase))
            {
                var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                if (rhs.Equals(basePosRes, StringComparison.OrdinalIgnoreCase))
                {
                    outList.Add(new IniRunStmt(a.LineNumber, IniStmtPhase.Normal, "__PB_PRESKIN_REST__"));
                    continue;
                }
                if (rhs.Equals(morphedOutRes, StringComparison.OrdinalIgnoreCase))
                {
                    outList.Add(new IniRunStmt(a.LineNumber, IniStmtPhase.Normal, "__PB_PRESKIN_MORPHED__"));
                    continue;
                }
            }
            else if (st is IniIfChainStmt ic)
            {
                outList.Add(ic with
                {
                    Branches = ic.Branches
                        .Select(b => b with { Body = RewriteDriverStmtsForPreSkin(b.Body, basePosRes, morphedOutRes) })
                        .ToList()
                });
                continue;
            }
            outList.Add(st);
        }
        return outList;
    }

    private static void InferStandaloneTexcoordStrides(
        ModExecutionGraph meg,
        Dictionary<string, int> knownVertexCountsByPosRes)
    {
        if (knownVertexCountsByPosRes.Count == 0) return;
        var distinctCounts = knownVertexCountsByPosRes.Values.Distinct().OrderByDescending(x => x).ToList();
        int[] validTexcoordStrides = [20, 24, 16, 28, 32, 36, 40, 44, 48, 12];

        foreach (var doc in meg.Documents.ToList())
        {
            foreach (var sec in doc.Sections.Where(s => s.Kind == IniSectionKind.TextureOverride).ToList())
            {
                var props = CollectTopLevelProperties(sec.Statements);
                if (props.ContainsKey("vb0") || props.ContainsKey("ib"))
                {
                    continue;
                }

                var vb1Candidates = new List<string>();
                if (props.TryGetValue("vb1", out var rawVb1))
                {
                    var topTc = CleanResourceToken(rawVb1);
                    if (topTc is not null) vb1Candidates.Add(topTc);
                }
                foreach (var runStmt in sec.Statements.OfType<IniRunStmt>())
                {
                    var foundCmd = meg.FindSection(runStmt.TargetSection);
                    if (foundCmd is null || foundCmd.Value.Section.Kind != IniSectionKind.CommandList) continue;
                    CollectVbBindingsRecursive(foundCmd.Value.Section.Statements, [], vb1Candidates, [], [], []);
                }

                foreach (var vb1Res in vb1Candidates)
                {
                    if (!meg.Resources.TryGetValue(vb1Res, out var rNode)
                        || rNode.VfsByteLength <= 0
                        || rNode.Properties.ContainsKey("stride"))
                    {
                        continue;
                    }

                    // Match exact integer quotient against known part vertex counts in the package.
                    var matches = new List<(int VCount, int Stride)>();
                    foreach (var vc in distinctCounts)
                    {
                        if (vc <= 0 || rNode.VfsByteLength % vc != 0) continue;
                        var candStride = (int)(rNode.VfsByteLength / vc);
                        if (validTexcoordStrides.Contains(candStride))
                        {
                            matches.Add((vc, candStride));
                        }
                    }

                    if (matches.Count == 1)
                    {
                        EnsureResourceExplicitStride(meg, vb1Res, matches[0].Stride);
                    }
                }
            }
        }
    }

    private static void InferAndEnsureResourceStride(ModExecutionGraph meg, string resName, int vertexCount)
    {
        if (vertexCount <= 0 || !meg.Resources.TryGetValue(resName, out var node) || node.VfsByteLength <= 0)
        {
            return;
        }
        if (node.Properties.ContainsKey("stride"))
        {
            return;
        }
        if (node.VfsByteLength % vertexCount == 0)
        {
            var stride = (int)(node.VfsByteLength / vertexCount);
            if (stride is >= 4 and <= 128 && stride % 4 == 0)
            {
                EnsureResourceExplicitStride(meg, resName, stride);
            }
        }
    }

    private static void EnsureResourceExplicitStride(ModExecutionGraph meg, string resName, int stride)
    {
        if (!meg.Resources.TryGetValue(resName, out var node) || node.Properties.ContainsKey("stride"))
        {
            return;
        }
        var updated = node.Section.Statements.ToList();
        updated.Insert(0, new IniAssignmentStmt(0, IniStmtPhase.Normal, "stride", stride.ToString(), CleanTargetExpr: stride.ToString()));
        meg.ReplaceSectionStatements(resName, updated);
    }

    private static void CollectVbBindingsRecursive(
        IReadOnlyList<IniStmtNode> stmts,
        List<string> vb0List,
        List<string> vb1List,
        List<string> vb2List,
        List<string> morphShaders,
        Dictionary<string, (ClassifiedCustomShaderInfo Info, IniDocumentNode Doc, IniSectionNode Section)> morphByOutRes)
    {
        foreach (var st in stmts)
        {
            switch (st)
            {
                case IniAssignmentStmt a:
                {
                    var lhs = a.LeftTarget.Trim().ToLowerInvariant();
                    var rhs = CleanResourceToken(a.CleanTargetExpr ?? a.RightRawValue);
                    if (rhs is null) break;
                    if (lhs == "vb0" && !vb0List.Contains(rhs, StringComparer.OrdinalIgnoreCase))
                    {
                        vb0List.Add(rhs);
                    }
                    else if (lhs == "vb1" && !vb1List.Contains(rhs, StringComparer.OrdinalIgnoreCase))
                    {
                        vb1List.Add(rhs);
                    }
                    else if (lhs == "vb2" && !vb2List.Contains(rhs, StringComparer.OrdinalIgnoreCase))
                    {
                        vb2List.Add(rhs);
                    }
                    break;
                }
                case IniRunStmt r:
                    if (morphByOutRes.Values.Any(x => x.Section.Name.Equals(r.TargetSection, StringComparison.OrdinalIgnoreCase)))
                    {
                        morphShaders.Add(r.TargetSection);
                    }
                    break;
                case IniIfChainStmt ic:
                    foreach (var br in ic.Branches)
                    {
                        CollectVbBindingsRecursive(br.Body, vb0List, vb1List, vb2List, morphShaders, morphByOutRes);
                    }
                    break;
            }
        }
    }

    private static Dictionary<string, string> CollectTopLevelProperties(IReadOnlyList<IniStmtNode> stmts)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var st in stmts)
        {
            if (st is IniAssignmentStmt a)
            {
                map[a.LeftTarget.Trim()] = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
            }
        }
        return map;
    }

    private static string? CleanResourceToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var t = raw.Trim();
        if (t.StartsWith("ref ", StringComparison.OrdinalIgnoreCase)) t = t[4..].Trim();
        if (t.Equals("null", StringComparison.OrdinalIgnoreCase)) return null;
        return t;
    }

    private static bool SignedDxil(ModExecutionGraph meg, string relPath) =>
        meg.PrecompiledShaders.Any(p => p.RelativePackagePath.Equals(relPath, StringComparison.OrdinalIgnoreCase) && p.IsSignedDxil);

    private static IEnumerable<IniAssignmentStmt> EnumeratePreDispatchAssignments(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var s in stmts)
        {
            if (s is IniDrawStmt) yield break;
            if (s is IniAssignmentStmt a && a.Phase != IniStmtPhase.Post) yield return a;
            else if (s is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    foreach (var child in EnumeratePreDispatchAssignments(br.Body)) yield return child;
                }
            }
        }
    }

    private sealed record SoProducerInfo(
        string VbSectionName,
        string VbDx11Hash,
        string SoResourceName,
        int VertexCount,
        HashSet<string> PreSkinAssignedVars);

    private sealed record PostSkinCandidateShader(
        ClassifiedCustomShaderInfo Info,
        IniDocumentNode Doc,
        IniSectionNode Section,
        Dictionary<string, string> SrvBySlot,
        Dictionary<string, string> UavBySlot);

    private static readonly Regex VarTokenRegex = new(
        @"\$[A-Za-z0-9_]+",
        RegexOptions.Compiled);

    private static void DiscoverAndHoistPostSkinMorphChains(ModExecutionGraph meg)
    {
        // 1. Collect all `so0 = [ref] <SoBuf>` producers from VB TextureOverride sections.
        var soProducers = new Dictionary<string, SoProducerInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections.Where(s => s.Kind == IniSectionKind.TextureOverride))
            {
                var props = CollectTopLevelProperties(sec.Statements);
                if (!props.TryGetValue("hash", out var dx11Hash) || string.IsNullOrWhiteSpace(dx11Hash))
                {
                    continue;
                }
                if (props.ContainsKey("ib") || props.ContainsKey("match_first_index") || props.ContainsKey("match_index_count"))
                {
                    continue;
                }

                dx11Hash = dx11Hash.Trim().ToLowerInvariant();
                string? soBuf = null;
                var vertexCount = 0;
                var preSkinVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var a in EnumerateAllAssignments(sec.Statements))
                {
                    var lhs = a.LeftTarget.Trim();
                    var rhs = CleanResourceToken(a.CleanTargetExpr ?? a.RightRawValue);
                    if (lhs.Equals("so0", StringComparison.OrdinalIgnoreCase) && rhs is not null)
                    {
                        soBuf ??= rhs;
                    }
                    else if (lhs.Equals("vb0", StringComparison.OrdinalIgnoreCase)
                             && rhs is not null
                             && vertexCount == 0
                             && meg.Resources.TryGetValue(rhs, out var posNode)
                             && posNode.ResolvedVfsPath is not null
                             && posNode.VfsByteLength >= 40)
                    {
                        var stride = posNode.Properties.TryGetValue("stride", out var psStr) && int.TryParse(psStr, out var ps) && ps > 0
                            ? ps
                            : 40;
                        vertexCount = (int)(posNode.VfsByteLength / stride);
                    }
                    else if (lhs.StartsWith('$'))
                    {
                        preSkinVars.Add(lhs);
                    }
                }

                if (soBuf is null)
                {
                    continue;
                }

                if (vertexCount == 0
                    && meg.Resources.TryGetValue(soBuf, out var soNode)
                    && soNode.Properties.TryGetValue("array", out var arrStr)
                    && int.TryParse(arrStr, out var arrCount)
                    && arrCount > 0)
                {
                    vertexCount = arrCount;
                }

                if (vertexCount > 0 && !soProducers.ContainsKey(soBuf))
                {
                    soProducers[soBuf] = new SoProducerInfo(sec.Name, dx11Hash, soBuf, vertexCount, preSkinVars);
                }
            }
        }

        if (soProducers.Count == 0)
        {
            return;
        }

        // 2. Collect surviving SM6-verified self-contained VertexMorphCompute shaders not already consumed by Pre-Skin Morph.
        var candidateShaders = new Dictionary<string, PostSkinCandidateShader>(StringComparer.OrdinalIgnoreCase);
        foreach (var (secName, info) in meg.ClassifiedShaders)
        {
            if (meg.PrunedSectionNames.Contains(secName)
                || info.Category != HlslSemanticCategory.VertexMorphCompute
                || !info.Sm6CompileSucceeded)
            {
                continue;
            }

            var found = meg.FindSection(secName);
            if (found is null)
            {
                continue;
            }

            var srvBySlot = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var uavBySlot = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in EnumeratePreDispatchAssignments(found.Value.Section.Statements))
            {
                var lhs = a.LeftTarget.Trim();
                var rhs = CleanResourceToken(a.CleanTargetExpr ?? a.RightRawValue);
                if (rhs is null || !rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (lhs.StartsWith("cs-t", StringComparison.OrdinalIgnoreCase))
                {
                    srvBySlot[lhs.ToLowerInvariant()] = rhs;
                }
                else if (lhs.StartsWith("cs-u", StringComparison.OrdinalIgnoreCase))
                {
                    uavBySlot[lhs.ToLowerInvariant()] = rhs;
                }
            }

            if (srvBySlot.Count > 0 && uavBySlot.Count > 0)
            {
                candidateShaders[secName] = new PostSkinCandidateShader(
                    info, found.Value.Doc, found.Value.Section, srvBySlot, uavBySlot);
            }
        }

        if (candidateShaders.Count == 0)
        {
            return;
        }

        // 3. Scan IB Draw TextureOverrides & CommandLists for `copy <so0> -> run PostMorphCS -> [copy u0 -> vb0]` chains.
        var hoistedShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var strippedResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var strippedLatchVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var doc in meg.Documents.ToList())
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind is not (IniSectionKind.TextureOverride or IniSectionKind.CommandList))
                {
                    continue;
                }

                ScanStatementsForPostSkinMorph(
                    sec.Statements,
                    meg,
                    soProducers,
                    candidateShaders,
                    enclosingConditions: [],
                    copySrcByDst: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    hoistedShaders,
                    strippedResources,
                    strippedLatchVars);
            }
        }

        if (hoistedShaders.Count == 0)
        {
            return;
        }

        // 4. Prune hoisted CustomShader sections and DX11-only transient copy resources, and strip lazy invocations from IB draws.
        foreach (var hs in hoistedShaders)
        {
            meg.PrunedSectionNames.Add(hs);
        }

        var updatedDocs = new List<IniDocumentNode>(meg.Documents.Count);
        foreach (var doc in meg.Documents)
        {
            var newSecs = new List<IniSectionNode>(doc.Sections.Count);
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind == IniSectionKind.CustomShader && hoistedShaders.Contains(sec.Name))
                {
                    continue;
                }
                if (sec.Kind == IniSectionKind.Resource && strippedResources.Contains(sec.Name))
                {
                    continue;
                }
                if (sec.Kind is IniSectionKind.TextureOverride or IniSectionKind.CommandList)
                {
                    var cleaned = StripHoistedPostSkinStatements(sec.Statements, hoistedShaders, strippedResources, strippedLatchVars);
                    newSecs.Add(sec with { Statements = cleaned });
                    continue;
                }
                newSecs.Add(sec);
            }
            updatedDocs.Add(doc with { Sections = newSecs });
        }

        meg.UpdateDocuments(updatedDocs);
    }

    private static void ScanStatementsForPostSkinMorph(
        IReadOnlyList<IniStmtNode> stmts,
        ModExecutionGraph meg,
        Dictionary<string, SoProducerInfo> soProducers,
        Dictionary<string, PostSkinCandidateShader> candidateShaders,
        List<string> enclosingConditions,
        Dictionary<string, string> copySrcByDst,
        HashSet<string> hoistedShaders,
        HashSet<string> strippedResources,
        HashSet<string> strippedLatchVars)
    {
        // First record `copy` edges in this statement block (including post-run `postVb = copy uavOut`).
        for (var i = 0; i < stmts.Count; i++)
        {
            if (stmts[i] is IniAssignmentStmt a && a.Modifier == IniBindModifier.Copy)
            {
                var dst = a.LeftTarget.Trim();
                var src = CleanResourceToken(a.CleanTargetExpr ?? a.RightRawValue);
                if (dst.StartsWith("Resource", StringComparison.OrdinalIgnoreCase) && src is not null)
                {
                    copySrcByDst[dst] = src;
                }
            }
        }

        // Inspect runs and nested `if` chains.
        for (var i = 0; i < stmts.Count; i++)
        {
            var st = stmts[i];
            if (st is IniRunStmt run
                && candidateShaders.TryGetValue(run.TargetSection, out var cand)
                && !hoistedShaders.Contains(cand.Section.Name))
            {
                // Match any cs-t* input of this shader back to a `so0` producer (either directly or via `dst = copy so0`).
                string? matchedSrvSlot = null;
                string? copiedSrvRes = null;
                SoProducerInfo? matchedProducer = null;

                foreach (var (slot, srvRes) in cand.SrvBySlot)
                {
                    if (soProducers.TryGetValue(srvRes, out var directProd))
                    {
                        matchedSrvSlot = slot;
                        matchedProducer = directProd;
                        break;
                    }
                    if (copySrcByDst.TryGetValue(srvRes, out var copySrc)
                        && soProducers.TryGetValue(copySrc, out var copyProd))
                    {
                        matchedSrvSlot = slot;
                        copiedSrvRes = srvRes;
                        matchedProducer = copyProd;
                        break;
                    }
                }

                if (matchedProducer is null || matchedSrvSlot is null)
                {
                    continue;
                }

                if (meg.PostSkinMorphChainsByVbHash.ContainsKey(matchedProducer.VbDx11Hash))
                {
                    continue;
                }

                // Identify the UAV output slot (prefer cs-u0).
                var uavEntry = cand.UavBySlot.ContainsKey("cs-u0")
                    ? new KeyValuePair<string, string>("cs-u0", cand.UavBySlot["cs-u0"])
                    : cand.UavBySlot.First();
                var uavSlot = uavEntry.Key;
                var uavRes = uavEntry.Value;

                // Collect any downstream `postVb = copy uavRes` in the same block.
                string? copiedPostVbRes = null;
                foreach (var (dst, src) in copySrcByDst)
                {
                    if (src.Equals(uavRes, StringComparison.OrdinalIgnoreCase))
                    {
                        copiedPostVbRes = dst;
                        break;
                    }
                }

                // Collect true once-per-frame latch variables: written in this block AND tested in an enclosing condition
                // (e.g. `if $done == 0 { ... run = PostMorphCS; $done = 1 }`).
                var enclosingCondVars = new HashSet<string>(
                    enclosingConditions.SelectMany(c => VarTokenRegex.Matches(c).Select(m => m.Value)),
                    StringComparer.OrdinalIgnoreCase);
                var localLatchVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var sibling in stmts)
                {
                    if (sibling is IniAssignmentStmt la)
                    {
                        var varName = la.LeftTarget.Trim();
                        if (varName.StartsWith('$') && enclosingCondVars.Contains(varName))
                        {
                            localLatchVars.Add(varName);
                        }
                    }
                }

                // Filter enclosing conditions: strip pure PreSkin-active / once-per-frame latch guards; preserve user toggles.
                var userGuards = new List<string>();
                foreach (var cond in enclosingConditions)
                {
                    var varsInCond = VarTokenRegex.Matches(cond).Select(m => m.Value).ToList();
                    var isPureLatch = varsInCond.Count > 0 && varsInCond.All(v =>
                        matchedProducer.PreSkinAssignedVars.Contains(v) || localLatchVars.Contains(v));
                    if (!isPureLatch)
                    {
                        userGuards.Add(cond);
                    }
                }
                var guardExpr = userGuards.Count > 0 ? string.Join(" && ", userGuards.Select(g => $"({g})")) : null;

                var chain = BuildPostSkinMorphChain(meg, matchedProducer, cand, matchedSrvSlot, uavSlot, guardExpr);
                if (chain is not null)
                {
                    meg.PostSkinMorphChainsByVbHash[matchedProducer.VbDx11Hash] = chain;
                    hoistedShaders.Add(cand.Section.Name);

                    if (copiedSrvRes is not null && IsTransientNonFileResource(meg, copiedSrvRes))
                    {
                        strippedResources.Add(copiedSrvRes);
                    }
                    if (IsTransientNonFileResource(meg, uavRes))
                    {
                        strippedResources.Add(uavRes);
                    }
                    if (copiedPostVbRes is not null && IsTransientNonFileResource(meg, copiedPostVbRes))
                    {
                        strippedResources.Add(copiedPostVbRes);
                    }
                    foreach (var lv in localLatchVars)
                    {
                        strippedLatchVars.Add(lv);
                    }
                }
            }
            else if (st is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    var nextConds = new List<string>(enclosingConditions);
                    if (!string.IsNullOrWhiteSpace(br.ConditionRaw))
                    {
                        nextConds.Add(br.ConditionRaw.Trim());
                    }
                    var nextCopies = new Dictionary<string, string>(copySrcByDst, StringComparer.OrdinalIgnoreCase);
                    ScanStatementsForPostSkinMorph(
                        br.Body,
                        meg,
                        soProducers,
                        candidateShaders,
                        nextConds,
                        nextCopies,
                        hoistedShaders,
                        strippedResources,
                        strippedLatchVars);
                }
            }
        }
    }

    private static V4PostSkinMorphChain? BuildPostSkinMorphChain(
        ModExecutionGraph meg,
        SoProducerInfo producer,
        PostSkinCandidateShader cand,
        string inputSrvSlot,
        string outputUavSlot,
        string? guardExpr)
    {
        var csAssign = cand.Section.Statements
            .OfType<IniAssignmentStmt>()
            .FirstOrDefault(a => a.LeftTarget.Equals("cs", StringComparison.OrdinalIgnoreCase));
        if (csAssign is null)
        {
            return null;
        }

        var rawCsPath = (csAssign.CleanTargetExpr ?? csAssign.RightRawValue).Trim();
        var safeStem = Regex.Replace(cand.Section.Name, @"[^A-Za-z0-9_]", "_");
        var compiledRel = meg.TryPrecompileShaderToSm6Cso(
            cand.Doc.BaseDirPosix,
            rawCsPath,
            HlslStageKind.Compute,
            $"v4_cs_{safeStem}");
        if (compiledRel is null)
        {
            return null;
        }

        var csRefl = cand.Info.StageReflections.FirstOrDefault(r => r.Stage == HlslStageKind.Compute);
        var inSlotNum = ParseRegisterIndex(inputSrvSlot);
        var outSlotNum = ParseRegisterIndex(outputUavSlot);

        var inputNeedsVb40ToU32 = csRefl?.BoundResources.Any(b =>
            b.BindPoint == inSlotNum
            && b.Kind == HlslResourceKind.Texture
            && b.Dimension == HlslSrvDimension.Buffer) == true;

        var outputNeedsU32ToVb40 = csRefl?.BoundResources.Any(b =>
            b.BindPoint == outSlotNum
            && b.Kind == HlslResourceKind.UavRwTyped
            && b.Dimension == HlslSrvDimension.Buffer) == true;

        var requiredResources = new List<string>();
        var sanitizedStmts = new List<IniStmtNode>
        {
            new IniAssignmentStmt(cand.Section.StartLine, IniStmtPhase.Normal, "cs", compiledRel, CleanTargetExpr: compiledRel)
        };

        var hitDispatch = false;
        foreach (var st in cand.Section.Statements)
        {
            if (st is IniAssignmentStmt a)
            {
                var lhs = a.LeftTarget.Trim();
                var rhs = CleanResourceToken(a.CleanTargetExpr ?? a.RightRawValue) ?? (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                if (lhs.Equals("cs", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (CsSlotRegex.IsMatch(lhs))
                {
                    if (hitDispatch)
                    {
                        sanitizedStmts.Add(new IniAssignmentStmt(a.LineNumber, IniStmtPhase.Normal, lhs, "null", CleanTargetExpr: "null"));
                        continue;
                    }
                    if (lhs.Equals(inputSrvSlot, StringComparison.OrdinalIgnoreCase))
                    {
                        sanitizedStmts.Add(new IniAssignmentStmt(a.LineNumber, IniStmtPhase.Normal, lhs, "__PB_POSTMORPH_IN__", CleanTargetExpr: "__PB_POSTMORPH_IN__"));
                        continue;
                    }
                    if (lhs.Equals(outputUavSlot, StringComparison.OrdinalIgnoreCase))
                    {
                        sanitizedStmts.Add(new IniAssignmentStmt(a.LineNumber, IniStmtPhase.Normal, lhs, "__PB_POSTMORPH_OUT__", CleanTargetExpr: "__PB_POSTMORPH_OUT__"));
                        continue;
                    }
                    if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!requiredResources.Contains(rhs, StringComparer.OrdinalIgnoreCase))
                        {
                            requiredResources.Add(rhs);
                            meg.RetainedExtraResourceNames.Add(rhs);
                        }
                        sanitizedStmts.Add(new IniAssignmentStmt(a.LineNumber, IniStmtPhase.Normal, lhs, rhs, CleanTargetExpr: rhs));
                        continue;
                    }
                }
            }
            else if (st is IniDrawStmt ds && ds.DrawCommand.Equals("dispatch", StringComparison.OrdinalIgnoreCase))
            {
                hitDispatch = true;
            }

            sanitizedStmts.Add(st);
        }

        meg.Diagnostics.RecordShaderDecision(
            cand.Section.Name,
            HlslSemanticCategory.VertexMorphCompute,
            "HoistedSm6PostSkinChain",
            SignedDxil(meg, compiledRel),
            $"Hoisted post-skin morph CS into PreSkin ({producer.VbSectionName}, {producer.VertexCount} verts, bridgeIn={inputNeedsVb40ToU32}, bridgeOut={outputNeedsU32ToVb40})");
        meg.Diagnostics.AddInfo(
            "V4_POSTSKIN_MORPH_HOISTED",
            nameof(PreSkinChainBuilder),
            cand.Section.Name,
            $"已将后置蒙皮顶点形变着色器 [{cand.Section.Name}] 预编译为签名 SM6 DXIL 并提升至 DX12 PreSkin 蒙皮管线末尾执行。");

        return new V4PostSkinMorphChain(
            VbSectionName: producer.VbSectionName,
            VbDx11Hash: producer.VbDx11Hash,
            SoResourceName: producer.SoResourceName,
            VertexCount: producer.VertexCount,
            MorphCustomShaderName: cand.Section.Name,
            MorphInputSrvSlot: inputSrvSlot,
            InputNeedsVb40ToU32Bridge: inputNeedsVb40ToU32,
            MorphOutputUavSlot: outputUavSlot,
            OutputNeedsU32ToVb40Bridge: outputNeedsU32ToVb40,
            GuardConditionExpr: guardExpr,
            EmittedMorphShaderSection: cand.Section with { Statements = sanitizedStmts },
            RequiredExtraResources: requiredResources);
    }

    private static List<IniStmtNode> StripHoistedPostSkinStatements(
        IReadOnlyList<IniStmtNode> stmts,
        HashSet<string> hoistedShaders,
        HashSet<string> strippedResources,
        HashSet<string> strippedLatchVars)
    {
        var result = new List<IniStmtNode>(stmts.Count);
        foreach (var st in stmts)
        {
            switch (st)
            {
                case IniRunStmt r when hoistedShaders.Contains(r.TargetSection):
                    continue;

                case IniAssignmentStmt a:
                {
                    var lhs = a.LeftTarget.Trim();
                    var rhs = CleanResourceToken(a.CleanTargetExpr ?? a.RightRawValue);
                    if (strippedResources.Contains(lhs) || (rhs is not null && strippedResources.Contains(rhs)))
                    {
                        continue;
                    }
                    if (strippedLatchVars.Contains(lhs))
                    {
                        continue;
                    }
                    result.Add(a);
                    break;
                }

                case IniIfChainStmt ic:
                {
                    var newBranches = new List<IniIfBranch>(ic.Branches.Count);
                    foreach (var br in ic.Branches)
                    {
                        var cleanedBody = StripHoistedPostSkinStatements(br.Body, hoistedShaders, strippedResources, strippedLatchVars);
                        if (cleanedBody.Count > 0)
                        {
                            newBranches.Add(br with { Body = cleanedBody });
                        }
                    }
                    if (newBranches.Count > 0)
                    {
                        if (newBranches.Count == 1 && string.IsNullOrWhiteSpace(newBranches[0].ConditionRaw))
                        {
                            result.AddRange(newBranches[0].Body);
                        }
                        else
                        {
                            result.Add(ic with { Branches = newBranches });
                        }
                    }
                    break;
                }

                default:
                    result.Add(st);
                    break;
            }
        }
        return result;
    }

    private static bool IsTransientNonFileResource(ModExecutionGraph meg, string resName) =>
        meg.Resources.TryGetValue(resName, out var node) && node.ResolvedVfsPath is null;

    private static int ParseRegisterIndex(string slot)
    {
        var m = Regex.Match(slot, @"(\d+)$");
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : 0;
    }

    private static IEnumerable<IniAssignmentStmt> EnumerateAllAssignments(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var s in stmts)
        {
            if (s is IniAssignmentStmt a) yield return a;
            else if (s is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    foreach (var child in EnumerateAllAssignments(br.Body)) yield return child;
                }
            }
        }
    }
}
