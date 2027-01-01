using System.Text.RegularExpressions;
using ProjectBunny.Core.Services.Converter;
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

        // Pass 0: discover & hoist multi-part skeleton assembly chains
        // (`vs-t0` captures across >= 2 parts -> `BonePaletteAssembleCompute` -> `MergedSkeletonLbsCompute`).
        // Runs before VB group extraction so normalized `vb0` Position bindings are visible to downstream passes.
        DiscoverAndHoistMultiPartSkeletonAssemblyChains(meg);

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
        var consumedMorphSectionNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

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
                IniIfChainStmt? inlineDrawType1IfChain = null;
                IniIfBranch? inlineDrawType1Branch = null;
                var cmdVb0Candidates = new List<string>();
                var cmdVb1Candidates = new List<string>();
                var cmdVb2Candidates = new List<string>();
                var calledMorphShaders = new List<string>();

                foreach (var runStmt in EnumerateRunStmtsRecursive(sec.Statements))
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

                // Also inspect inline `if/elif DRAW_TYPE == 1` branches inside VB `[TextureOverride]` sections
                // (e.g. StudioSliders `vb0 = ResourcePos` -> `run = CommandList*Deform` -> `vb0 = ref ResourceWorking unless_null`).
                if (driverCmdSec is null && morphShaderByOutputRes.Count > 0)
                {
                    foreach (var ic in sec.Statements.OfType<IniIfChainStmt>())
                    {
                        var dt1Branch = ic.Branches.FirstOrDefault(b =>
                            b.ConditionRaw is not null
                            && Regex.IsMatch(b.ConditionRaw, @"\bDRAW_TYPE\s*==\s*1\b", RegexOptions.IgnoreCase));
                        if (dt1Branch is null) continue;

                        var localVb0s = new List<string>();
                        var localVb1s = new List<string>();
                        var localVb2s = new List<string>();
                        CollectVbBindingsRecursive(dt1Branch.Body, localVb0s, localVb1s, localVb2s, calledMorphShaders, morphShaderByOutputRes);
                        if (localVb0s.Any(v => morphShaderByOutputRes.ContainsKey(v)))
                        {
                            inlineDrawType1IfChain = ic;
                            inlineDrawType1Branch = dt1Branch;
                            cmdVb0Candidates.AddRange(localVb0s);
                            cmdVb1Candidates.AddRange(localVb1s);
                            cmdVb2Candidates.AddRange(localVb2s);

                            // Collect `vb1` (Texcoord) from sibling `DRAW_TYPE == 2 || DRAW_TYPE == 4` branches if not present in `DRAW_TYPE == 1`.
                            if (cmdVb1Candidates.Count == 0)
                            {
                                foreach (var sib in ic.Branches)
                                {
                                    if (ReferenceEquals(sib, dt1Branch)) continue;
                                    CollectVbBindingsRecursive(sib.Body, [], cmdVb1Candidates, [], [], morphShaderByOutputRes);
                                }
                            }
                            break;
                        }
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
                    // Typed `Buffer<uint>` rest position streams (e.g. `format = R32_UINT`, `stride = 4`) still pack 40 bytes per vertex.
                    var effectiveVertexStride = (posStride < 40 && 40 % posStride == 0 && posNode.VfsByteLength % 40 == 0)
                        ? 40
                        : posStride;
                    var vertexCount = (int)(posNode.VfsByteLength / effectiveVertexStride);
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

                // When a CommandList OR an inline `DRAW_TYPE == 1` branch drives a custom VertexMorphCompute -> `vb0 = ResourceMorphed`
                // alongside rest `vb0 = ResourceRest` (e.g. Night Vine `CommandList002` + `CustomShader001`, or StudioSliders
                // `elif DRAW_TYPE == 1 { run = CommandList*Deform; vb0 = ref ResourceWorking unless_null }`), normalize `[TextureOverride]`
                // to static `vb0`/`vb2` so downstream profile matching & PreSkin discovery see the 3D part cleanly, and build a V4PreSkinMorphChain!
                if ((driverCmdSec is not null || inlineDrawType1Branch is not null)
                    && fileBackedVb0 is not null
                    && morphedVb0 is not null
                    && effectiveVb2 is not null
                    && morphShaderByOutputRes.TryGetValue(morphedVb0, out var morphTarget)
                    && (driverCmdSec is not null || TransitivelyCallsSection(meg, inlineDrawType1Branch!.Body, morphTarget.Section.Name)))
                {
                    var isInlineDt1 = driverCmdSec is null && inlineDrawType1Branch is not null;
                    var driverRawStmts = isInlineDt1 ? inlineDrawType1Branch!.Body : driverCmdSec!.Statements;

                    var compiledChain = BuildPreSkinMorphChain(
                        meg,
                        sec.Name,
                        dx11Hash,
                        fileBackedVb0,
                        morphedVb0,
                        effectiveVb2,
                        effectiveVb1,
                        driverRawStmts,
                        isInlineDt1,
                        morphTarget.Info,
                        morphTarget.Doc,
                        morphTarget.Section);

                    if (compiledChain is not null)
                    {
                        meg.PreSkinMorphChainsByVbHash[dx11Hash] = compiledChain;

                        if (isInlineDt1 && inlineDrawType1IfChain is not null && inlineDrawType1Branch is not null)
                        {
                            // Clean the `DRAW_TYPE == 1` branch to pure static `(vb0, vb2, Draw)` for downstream Dx11ModFrontend matching,
                            // while keeping called helper CommandLists (e.g. `CommandList*Deform`) alive for PreSkin driver emission.
                            var cleanDt1Body = new List<IniStmtNode>
                            {
                                new IniAssignmentStmt(inlineDrawType1Branch.LineNumber, IniStmtPhase.Normal, "vb0", $"ref {fileBackedVb0}",
                                    IniBindModifier.Ref, CleanTargetExpr: fileBackedVb0),
                                new IniAssignmentStmt(inlineDrawType1Branch.LineNumber, IniStmtPhase.Normal, "vb2", $"ref {effectiveVb2}",
                                    IniBindModifier.Ref, CleanTargetExpr: effectiveVb2)
                            };
                            foreach (var ds in inlineDrawType1Branch.Body.OfType<IniDrawStmt>())
                            {
                                cleanDt1Body.Add(ds);
                            }

                            var normalizedVbStmts = sec.Statements.Select(st =>
                                ReferenceEquals(st, inlineDrawType1IfChain)
                                    ? inlineDrawType1IfChain with
                                    {
                                        Branches = inlineDrawType1IfChain.Branches.Select(b =>
                                            ReferenceEquals(b, inlineDrawType1Branch) ? b with { Body = cleanDt1Body } : b).ToList()
                                    }
                                    : st).ToList();

                            meg.ReplaceSectionStatements(sec.Name, normalizedVbStmts);
                            meg.PrunedSectionNames.Add(morphTarget.Section.Name);
                            meg.RemoveSectionsWhere(s => s.Name.Equals(morphTarget.Section.Name, StringComparison.OrdinalIgnoreCase));
                        }
                        else if (driverCmdSec is not null)
                        {
                            // Rewrite the VB TextureOverride section to bind clean static `vb0` + `vb2` (and strip `run = driverCmdName` recursively)
                            var normalizedVbStmts = StripRunTargetRecursive(sec.Statements, driverCmdName!);
                            if (topVb0 is null)
                            {
                                var insertAt = Math.Min(1, normalizedVbStmts.Count);
                                normalizedVbStmts.Insert(insertAt, new IniAssignmentStmt(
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
                            consumedMorphSectionNames.Add(driverCmdSec.Name);
                            consumedMorphSectionNames.Add(morphTarget.Section.Name);
                        }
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

        if (consumedMorphSectionNames.Count > 0)
        {
            meg.RemoveSectionsWhere(s => consumedMorphSectionNames.Contains(s.Name));
        }

        // Second pass over standalone `vb1`-only Texcoord TextureOverride sections: infer exact stride (e.g. 24B Hair Texcoord `b013.buf`)
        // and link obfuscated numeric VLR + VB + Texcoord triplets (`TextureOverride013/014/016`) by exact unique vertex count!
        InferStandaloneTexcoordStrides(meg, knownVertexCountsByPosRes);
        LinkObfuscatedNumericVbTripletsByUniqueVertexCount(meg);

        // Third pass: discover & hoist Post-Skin VertexMorphCompute chains (`so0 -> copy -> PostMorphCS -> copy -> vb0`)
        // from IB Draw sections into `[CommandList_PreSkin_<Part>]` so they execute cleanly in Compute scope before 3D RenderPasses.
        DiscoverAndHoistPostSkinMorphChains(meg);

        // Fourth pass: discover & hoist DX11 `DRAW_TYPE == 1` vs-t0 BonePaletteRewriteCompute chains
        // (`OrigBones = ref vs-t0` -> `OutBones = copy vs-t0` -> `CustomShader` -> `vs-t0 = ref OutBones` -> `Draw = count, start`).
        DiscoverAndHoistBonePaletteRewriteChains(meg);

        // Fifth pass: discover & hoist multi-stage DRAW_TYPE==1 VB-stream (`vb0` stride=40 and/or `vb2` stride=32)
        // static-file-backed Compute pipelines (e.g. shape sliders, blend-weight lerps, LVD1/LVD2 state-table patches).
        DiscoverAndHoistVbStreamPreSkinChains(meg);

        // Sixth pass: precompile any remaining surviving caller-bound copy-back VertexMorphCompute shaders
        // (e.g. `cs-u5 = copy Res_PreSkin` -> `run = Helper` -> `Res_Pos = copy cs-u5`) to retail-signed SM6 `.cso`.
        PrecompileCallerBoundCopyBackMorphShaders(meg);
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
        IReadOnlyList<IniStmtNode> driverRawStmts,
        bool isInlineDrawType1Branch,
        ClassifiedCustomShaderInfo morphInfo,
        IniDocumentNode morphDoc,
        IniSectionNode morphSec)
    {
        var csAssign = morphSec.Statements
            .OfType<IniAssignmentStmt>()
            .FirstOrDefault(a => a.LeftTarget.Equals("cs", StringComparison.OrdinalIgnoreCase));
        if (csAssign is null) return null;

        // If the morph driver initializes `morphedOutRes` via `morphedOutRes = copy vb0/vb2` (in-place delta patching),
        // defer to `HoistVbStreamPreSkinChains`, which emits typed `Vb0U32Base`/`Vb2U32Base` sources and lowers
        // `= copy` into an explicit `generic_copy_u32_dx12.cso` dispatch so DX12 preserves UAV writability.
        var driverCmds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var driverShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectCallsRecursive(meg, driverRawStmts, driverCmds, driverShaders);
        var allDriverAssignments = EnumerateAllAssignments(driverRawStmts).Concat(
            driverCmds.Select(c => meg.FindSection(c))
                .Where(f => f is not null)
                .SelectMany(f => EnumerateAllAssignments(f!.Value.Section.Statements)));
        if (allDriverAssignments.Any(a =>
                a.Modifier == IniBindModifier.Copy
                && a.LeftTarget.Trim().Equals(morphedOutRes, StringComparison.OrdinalIgnoreCase)
                && (a.CleanTargetExpr ?? a.RightRawValue).Trim() is var rhs
                && (rhs.Equals("vb0", StringComparison.OrdinalIgnoreCase) || rhs.Equals("vb2", StringComparison.OrdinalIgnoreCase))))
        {
            return null;
        }

        // If the driver captures game `vb0` (`ResourceTargetCurrent = copy vb0`) and invokes a second
        // CustomShader (e.g. Recover + Apply LiveMorphRetargetPipeline), defer to V4SemanticAnalyzer's
        // LiveMorphRetargetPipeline lowering instead of consuming only the Apply shader and orphaning Recover.
        if (allDriverAssignments.Any(a =>
                a.Modifier == IniBindModifier.Copy
                && a.LeftTarget.Trim().StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                && (a.CleanTargetExpr ?? a.RightRawValue).Trim().Equals("vb0", StringComparison.OrdinalIgnoreCase))
            && driverShaders.Any(s => !s.Equals(morphSec.Name, StringComparison.OrdinalIgnoreCase)
                                      && !meg.PrunedSectionNames.Contains(s)))
        {
            return null;
        }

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
        var uavIsRawByteAddress = csRefl?.BoundResources.Any(b => b.Kind == HlslResourceKind.UavRwByteAddress) == true;
        var uavIsTypedUint = !uavIsRawByteAddress
            && csRefl?.BoundResources.Any(b => b.Kind == HlslResourceKind.UavRwTyped) == true;
        var uavIsRawOrTyped = uavIsRawByteAddress || uavIsTypedUint;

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
            if (uavIsRawByteAddress)
            {
                outStmts.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "type", "RWByteAddressBuffer", CleanTargetExpr: "RWByteAddressBuffer"));
                outStmts.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "stride", "40", CleanTargetExpr: "40"));
                outStmts.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "array", vertexCount.ToString(), CleanTargetExpr: vertexCount.ToString()));
            }
            else if (uavIsTypedUint)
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

        // Rewrite driver statements (`vb0 = ref Resource001` -> `run = __PB_PRESKIN_REST__`, `vb0 = ref Resource044` -> `run = __PB_PRESKIN_MORPHED__`).
        var driverStmts = RewriteDriverStmtsForPreSkin(driverRawStmts, basePosRes, morphedOutRes, isInlineDrawType1Branch);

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
        string morphedOutRes,
        bool isInlineDrawType1Branch = false)
    {
        var hasUnconditionalMorphedVb0 = isInlineDrawType1Branch && stmts.OfType<IniAssignmentStmt>().Any(a =>
            a.LeftTarget.Equals("vb0", StringComparison.OrdinalIgnoreCase)
            && string.Equals(CleanResourceToken(a.CleanTargetExpr ?? a.RightRawValue), morphedOutRes, StringComparison.OrdinalIgnoreCase));

        var outList = new List<IniStmtNode>(stmts.Count);
        foreach (var st in stmts)
        {
            // Never emit DX11 IA draw calls inside `cs_preskin_command_list` compute schedules.
            if (st is IniDrawStmt d && d.DrawCommand.Equals("draw", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (isInlineDrawType1Branch && st is IniDrawStmt)
            {
                continue;
            }
            if (st is IniAssignmentStmt a)
            {
                var lhs = a.LeftTarget.Trim();
                // Strip DX11 IA-only bindings (`vb1`/`vb2`/`vb3`/`handling = skip`) from PreSkin compute drivers.
                if (lhs.Equals("vb1", StringComparison.OrdinalIgnoreCase)
                    || lhs.Equals("vb2", StringComparison.OrdinalIgnoreCase)
                    || lhs.Equals("vb3", StringComparison.OrdinalIgnoreCase)
                    || lhs.Equals("handling", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (lhs.Equals("vb0", StringComparison.OrdinalIgnoreCase))
                {
                    var rhs = CleanResourceToken(a.CleanTargetExpr ?? a.RightRawValue) ?? string.Empty;
                    if (rhs.Equals(basePosRes, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!hasUnconditionalMorphedVb0)
                        {
                            outList.Add(new IniRunStmt(a.LineNumber, IniStmtPhase.Normal, "__PB_PRESKIN_REST__"));
                        }
                        continue;
                    }
                    if (rhs.Equals(morphedOutRes, StringComparison.OrdinalIgnoreCase))
                    {
                        outList.Add(new IniRunStmt(a.LineNumber, IniStmtPhase.Normal, "__PB_PRESKIN_MORPHED__"));
                        continue;
                    }
                }
            }
            else if (st is IniIfChainStmt ic)
            {
                outList.Add(ic with
                {
                    Branches = ic.Branches
                        .Select(b => b with { Body = RewriteDriverStmtsForPreSkin(b.Body, basePosRes, morphedOutRes, isInlineDrawType1Branch) })
                        .ToList()
                });
                continue;
            }
            outList.Add(st);
        }
        return outList;
    }

    private static bool TransitivelyCallsSection(ModExecutionGraph meg, IReadOnlyList<IniStmtNode> startStmts, string targetSectionName)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();

        void EnqueueRuns(IReadOnlyList<IniStmtNode> stmts)
        {
            foreach (var st in stmts)
            {
                if (st is IniRunStmt r)
                {
                    if (visited.Add(r.TargetSection)) queue.Enqueue(r.TargetSection);
                }
                else if (st is IniIfChainStmt ic)
                {
                    foreach (var br in ic.Branches) EnqueueRuns(br.Body);
                }
            }
        }

        EnqueueRuns(startStmts);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur.Equals(targetSectionName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            var found = meg.FindSection(cur);
            if (found is not null)
            {
                EnqueueRuns(found.Value.Section.Statements);
            }
        }
        return false;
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
                foreach (var runStmt in EnumerateRunStmtsRecursive(sec.Statements))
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

    private static IEnumerable<IniRunStmt> EnumerateRunStmtsRecursive(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var st in stmts)
        {
            if (st is IniRunStmt rs)
            {
                yield return rs;
            }
            else if (st is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    foreach (var nested in EnumerateRunStmtsRecursive(br.Body))
                    {
                        yield return nested;
                    }
                }
            }
        }
    }

    private static List<IniStmtNode> StripRunTargetRecursive(IReadOnlyList<IniStmtNode> stmts, string targetSection)
    {
        var outList = new List<IniStmtNode>(stmts.Count);
        foreach (var st in stmts)
        {
            if (st is IniRunStmt rs && rs.TargetSection.Trim().Equals(targetSection, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (st is IniIfChainStmt ic)
            {
                var rebuilt = ic.Branches
                    .Select(br => br with { Body = StripRunTargetRecursive(br.Body, targetSection) })
                    .Where(br => br.Body.Count > 0)
                    .ToList();
                if (rebuilt.Count > 0)
                {
                    outList.Add(ic with { Branches = rebuilt });
                }
                continue;
            }
            outList.Add(st);
        }
        return outList;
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
        if (t.EndsWith(" unless_null", StringComparison.OrdinalIgnoreCase)) t = t[..^12].Trim();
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

    private sealed record VbProducerInfo(
        string VbSectionName,
        string VbDx11Hash,
        string SourceIniPath,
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

    private static readonly Regex LeadingUintRegex = new(
        @"^\s*(\d+)",
        RegexOptions.Compiled);

    private const uint D3dReturnTypeFloat = 5u;

    private static void DiscoverAndHoistPostSkinMorphChains(ModExecutionGraph meg)
    {
        // 1. Collect all `so0 = [ref] <SoBuf>` producers AND standard `vb0 = <PosBuf>` VB producers from VB TextureOverride sections.
        var soProducers = new Dictionary<string, SoProducerInfo>(StringComparer.OrdinalIgnoreCase);
        var vbProducers = new List<VbProducerInfo>();
        var seenVbProducerHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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

                if (soBuf is not null)
                {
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

                if (vertexCount > 0 && seenVbProducerHashes.Add(dx11Hash))
                {
                    vbProducers.Add(new VbProducerInfo(sec.Name, dx11Hash, doc.SourcePath, vertexCount, preSkinVars));
                }
            }
        }

        if (soProducers.Count == 0 && vbProducers.Count == 0)
        {
            return;
        }

        // 2. Collect surviving SM6-verified self-contained VertexMorphCompute shaders not already consumed by Pre-Skin Morph.
        //    Allow caller-bound cs-t*/cs-u* shaders (where slots are assigned in the TextureOverride before `run = CustomShader*`).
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

            if ((srvBySlot.Count > 0 && uavBySlot.Count > 0)
                || (info.ReadSrvSlots.Count > 0 && info.WrittenUavSlots.Count > 0))
            {
                candidateShaders[secName] = new PostSkinCandidateShader(
                    info, found.Value.Doc, found.Value.Section, srvBySlot, uavBySlot);
            }
        }

        if (candidateShaders.Count == 0)
        {
            return;
        }

        // 3. Scan IB Draw TextureOverrides & CommandLists for `copy <so0|vb0> -> [cs-t*/u* = ...] -> run PostMorphCS -> [copy u0 -> vb0]` chains.
        var hoistedShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var strippedResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var strippedResourceSections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var strippedCallerSlotStmts = new HashSet<IniAssignmentStmt>(ReferenceEqualityComparer.Instance);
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
                    doc,
                    sec,
                    meg,
                    soProducers,
                    vbProducers,
                    candidateShaders,
                    enclosingConditions: [],
                    copySrcByDst: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    refSrcByDst: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    hoistedShaders,
                    strippedResources,
                    strippedResourceSections,
                    strippedCallerSlotStmts,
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
                if (sec.Kind == IniSectionKind.Resource
                    && (strippedResources.Contains(sec.Name) || strippedResourceSections.Contains(sec.Name)))
                {
                    continue;
                }
                if (sec.Kind is IniSectionKind.TextureOverride or IniSectionKind.CommandList)
                {
                    var cleaned = StripHoistedPostSkinStatements(
                        sec.Statements,
                        hoistedShaders,
                        strippedResources,
                        strippedCallerSlotStmts,
                        strippedLatchVars);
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
        IniDocumentNode currentDoc,
        IniSectionNode currentSec,
        ModExecutionGraph meg,
        Dictionary<string, SoProducerInfo> soProducers,
        List<VbProducerInfo> vbProducers,
        Dictionary<string, PostSkinCandidateShader> candidateShaders,
        List<string> enclosingConditions,
        Dictionary<string, string> copySrcByDst,
        Dictionary<string, string> refSrcByDst,
        HashSet<string> hoistedShaders,
        HashSet<string> strippedResources,
        HashSet<string> strippedResourceSections,
        HashSet<IniAssignmentStmt> strippedCallerSlotStmts,
        HashSet<string> strippedLatchVars)
    {
        // First record `copy` and `ref` edges in this statement block (including post-run `postVb = copy uavOut`).
        for (var i = 0; i < stmts.Count; i++)
        {
            if (stmts[i] is IniAssignmentStmt a)
            {
                var dst = a.LeftTarget.Trim();
                var src = CleanResourceToken(a.CleanTargetExpr ?? a.RightRawValue);
                if (dst.StartsWith("Resource", StringComparison.OrdinalIgnoreCase) && src is not null)
                {
                    if (a.Modifier == IniBindModifier.Copy)
                    {
                        copySrcByDst[dst] = src;
                    }
                    else if (a.Modifier == IniBindModifier.Ref)
                    {
                        refSrcByDst[dst] = src;
                    }
                }
            }
        }

        // Track caller-bound cs-t* / cs-u* slots before `run = CustomShader*`.
        var callerSrvBySlot = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var callerSrvStmtBySlot = new Dictionary<string, IniAssignmentStmt>(StringComparer.OrdinalIgnoreCase);
        var callerUavBySlot = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var callerUavStmtBySlot = new Dictionary<string, IniAssignmentStmt>(StringComparer.OrdinalIgnoreCase);

        // Inspect runs and nested `if` chains.
        for (var i = 0; i < stmts.Count; i++)
        {
            var st = stmts[i];
            if (st is IniAssignmentStmt assign && assign.Phase != IniStmtPhase.Post)
            {
                var lhs = assign.LeftTarget.Trim();
                var rhs = CleanResourceToken(assign.CleanTargetExpr ?? assign.RightRawValue);
                if (lhs.StartsWith("cs-t", StringComparison.OrdinalIgnoreCase))
                {
                    var key = lhs.ToLowerInvariant();
                    if (rhs is not null && rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                    {
                        callerSrvBySlot[key] = rhs;
                        callerSrvStmtBySlot[key] = assign;
                    }
                    else
                    {
                        callerSrvBySlot.Remove(key);
                        callerSrvStmtBySlot.Remove(key);
                    }
                }
                else if (lhs.StartsWith("cs-u", StringComparison.OrdinalIgnoreCase))
                {
                    var key = lhs.ToLowerInvariant();
                    if (rhs is not null && rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                    {
                        callerUavBySlot[key] = rhs;
                        callerUavStmtBySlot[key] = assign;
                    }
                    else
                    {
                        callerUavBySlot.Remove(key);
                        callerUavStmtBySlot.Remove(key);
                    }
                }
            }

            if (st is IniRunStmt run
                && candidateShaders.TryGetValue(run.TargetSection, out var cand)
                && !hoistedShaders.Contains(cand.Section.Name))
            {
                // Merge shader-internal and caller-bound cs-t* / cs-u* slots.
                var effectiveSrvBySlot = new Dictionary<string, string>(cand.SrvBySlot, StringComparer.OrdinalIgnoreCase);
                foreach (var (slot, res) in callerSrvBySlot)
                {
                    effectiveSrvBySlot[slot] = res;
                }
                var effectiveUavBySlot = new Dictionary<string, string>(cand.UavBySlot, StringComparer.OrdinalIgnoreCase);
                foreach (var (slot, res) in callerUavBySlot)
                {
                    effectiveUavBySlot[slot] = res;
                }

                if (effectiveSrvBySlot.Count == 0 || effectiveUavBySlot.Count == 0)
                {
                    continue;
                }

                // Match any cs-t* input of this shader back to a `so0` producer (directly or via `dst = copy so0`)
                // OR to a standard `vb0` producer via `dst = copy vb0`.
                string? matchedSrvSlot = null;
                string? copiedSrvRes = null;
                SoProducerInfo? matchedProducer = null;
                var matchedViaCopyVb0 = false;

                // Guard `copy vb0` post-skin matching:
                // 1) Must NOT be inside a VB PreSkin TextureOverride (`DRAW_TYPE == 1` LiveMorph captures `ResourceCur = copy vb0` before skinning!).
                // 2) The CS output (`uavRes` or `copiedPostVbRes`) must actually be consumed as a vertex buffer (`vb0 = ...`) in this block.
                var isVbProducerSection = currentSec.Kind == IniSectionKind.TextureOverride
                    && vbProducers.Any(vp => vp.VbSectionName.Equals(currentSec.Name, StringComparison.OrdinalIgnoreCase));

                foreach (var (slot, srvRes) in effectiveSrvBySlot)
                {
                    if (soProducers.TryGetValue(srvRes, out var directProd))
                    {
                        matchedSrvSlot = slot;
                        matchedProducer = directProd;
                        break;
                    }
                    if (copySrcByDst.TryGetValue(srvRes, out var copySrc))
                    {
                        if (soProducers.TryGetValue(copySrc, out var copyProd))
                        {
                            matchedSrvSlot = slot;
                            copiedSrvRes = srvRes;
                            matchedProducer = copyProd;
                            break;
                        }
                        if (!isVbProducerSection && copySrc.Equals("vb0", StringComparison.OrdinalIgnoreCase))
                        {
                            var vbProd = ResolveVbProducerForCopyVb0(currentDoc, currentSec, cand, vbProducers);
                            if (vbProd is not null)
                            {
                                matchedSrvSlot = slot;
                                copiedSrvRes = srvRes;
                                matchedProducer = new SoProducerInfo(
                                    vbProd.VbSectionName,
                                    vbProd.VbDx11Hash,
                                    "vb0",
                                    vbProd.VertexCount,
                                    vbProd.PreSkinAssignedVars);
                                matchedViaCopyVb0 = true;
                                break;
                            }
                        }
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
                var uavEntry = effectiveUavBySlot.ContainsKey("cs-u0")
                    ? new KeyValuePair<string, string>("cs-u0", effectiveUavBySlot["cs-u0"])
                    : effectiveUavBySlot.First();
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

                if (matchedViaCopyVb0)
                {
                    var postVbCandidate = copiedPostVbRes ?? uavRes;
                    var consumedAsVb0 = EnumerateAllAssignments(stmts).Any(a =>
                        a.LeftTarget.Trim().Equals("vb0", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(
                            CleanResourceToken(a.CleanTargetExpr ?? a.RightRawValue),
                            postVbCandidate,
                            StringComparison.OrdinalIgnoreCase));
                    if (!consumedAsVb0)
                    {
                        continue;
                    }
                }

                // Collect any `origAlias = ref vb0` save alias so Draw-stage `origAlias = ref vb0` / `vb0 = ref origAlias`
                // and `vb0 = copiedPostVbRes` statements are cleanly stripped once the CS is hoisted onto the unified
                // `SkinnedRaw -> PostMorph -> SkinnedOut` PreSkin pipeline. Keeping `SkinnedOut` as the sole
                // `cs_preskin_output_resource` preserves runtime previous-frame `vb3` motion vectors (no TAA/DLSS ghosting),
                // enables `compute_scope = command_list` pooling, and keeps IndependentDraw fast-path caching intact.
                string? origVb0Alias = null;
                foreach (var (dst, src) in refSrcByDst)
                {
                    if (src.Equals("vb0", StringComparison.OrdinalIgnoreCase))
                    {
                        origVb0Alias = dst;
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

                var chain = BuildPostSkinMorphChain(
                    meg,
                    matchedProducer,
                    cand,
                    effectiveSrvBySlot,
                    effectiveUavBySlot,
                    matchedSrvSlot,
                    uavSlot,
                    guardExpr);
                if (chain is not null)
                {
                    meg.PostSkinMorphChainsByVbHash[matchedProducer.VbDx11Hash] = chain;
                    hoistedShaders.Add(cand.Section.Name);

                    foreach (var stmt in callerSrvStmtBySlot.Values)
                    {
                        strippedCallerSlotStmts.Add(stmt);
                    }
                    foreach (var stmt in callerUavStmtBySlot.Values)
                    {
                        strippedCallerSlotStmts.Add(stmt);
                    }

                    if (copiedSrvRes is not null && (matchedViaCopyVb0 || IsTransientNonFileResource(meg, copiedSrvRes)))
                    {
                        strippedResources.Add(copiedSrvRes);
                        strippedResourceSections.Add(copiedSrvRes);
                    }
                    if (matchedViaCopyVb0 || IsTransientNonFileResource(meg, uavRes))
                    {
                        strippedResources.Add(uavRes);
                        strippedResourceSections.Add(uavRes);
                    }

                    if (copiedPostVbRes is not null && (matchedViaCopyVb0 || IsTransientNonFileResource(meg, copiedPostVbRes)))
                    {
                        strippedResources.Add(copiedPostVbRes);
                        strippedResourceSections.Add(copiedPostVbRes);
                    }
                    if (origVb0Alias is not null)
                    {
                        strippedResources.Add(origVb0Alias);
                        strippedResourceSections.Add(origVb0Alias);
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
                    var nextRefs = new Dictionary<string, string>(refSrcByDst, StringComparer.OrdinalIgnoreCase);
                    ScanStatementsForPostSkinMorph(
                        br.Body,
                        currentDoc,
                        currentSec,
                        meg,
                        soProducers,
                        vbProducers,
                        candidateShaders,
                        nextConds,
                        nextCopies,
                        nextRefs,
                        hoistedShaders,
                        strippedResources,
                        strippedResourceSections,
                        strippedCallerSlotStmts,
                        strippedLatchVars);
                }
            }
        }
    }

    private static VbProducerInfo? ResolveVbProducerForCopyVb0(
        IniDocumentNode currentDoc,
        IniSectionNode currentSec,
        PostSkinCandidateShader cand,
        List<VbProducerInfo> vbProducers)
    {
        if (vbProducers.Count == 0)
        {
            return null;
        }
        if (vbProducers.Count == 1)
        {
            return vbProducers[0];
        }

        var dispatchX = 0;
        var dispatchStmt = cand.Section.Statements
            .OfType<IniDrawStmt>()
            .FirstOrDefault(d => d.DrawCommand.Equals("dispatch", StringComparison.OrdinalIgnoreCase));
        if (dispatchStmt is not null)
        {
            var m = LeadingUintRegex.Match(dispatchStmt.ArgumentsRaw ?? string.Empty);
            if (m.Success && int.TryParse(m.Groups[1].Value, out var dx))
            {
                dispatchX = dx;
            }
        }

        var csRefl = cand.Info.StageReflections.FirstOrDefault(r => r.Stage == HlslStageKind.Compute);
        var groupX = csRefl is not null && csRefl.ThreadGroupSize.X > 0 ? (int)csRefl.ThreadGroupSize.X : 64;
        var drawStem = ExtractSectionStem(currentSec.Name);

        VbProducerInfo? best = null;
        var bestScore = -1;
        foreach (var vp in vbProducers)
        {
            var score = 0;
            if (dispatchX > 0 && (vp.VertexCount + groupX - 1) / groupX == dispatchX)
            {
                score += 100;
            }
            if (vp.SourceIniPath.Equals(currentDoc.SourcePath, StringComparison.OrdinalIgnoreCase))
            {
                score += 30;
            }
            var vbStem = ExtractSectionStem(vp.VbSectionName);
            if (drawStem.Length >= 3 && vbStem.Length >= 3
                && (drawStem.StartsWith(vbStem, StringComparison.OrdinalIgnoreCase)
                    || vbStem.StartsWith(drawStem, StringComparison.OrdinalIgnoreCase)))
            {
                score += 20;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = vp;
            }
        }

        return bestScore > 0 ? best : null;
    }

    private static string ExtractSectionStem(string sectionName)
    {
        var s = sectionName;
        if (s.StartsWith("TextureOverride", StringComparison.OrdinalIgnoreCase))
        {
            s = s["TextureOverride".Length..];
        }
        s = s.TrimStart('_', '-', ' ');
        foreach (var suffix in new[] { "Blend", "Position", "Texcoord", "VertexLimitRaise", "IB" })
        {
            if (s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && s.Length > suffix.Length)
            {
                s = s[..^suffix.Length];
                break;
            }
        }
        return s;
    }

    private static V4PostSkinMorphChain? BuildPostSkinMorphChain(
        ModExecutionGraph meg,
        SoProducerInfo producer,
        PostSkinCandidateShader cand,
        Dictionary<string, string> effectiveSrvBySlot,
        Dictionary<string, string> effectiveUavBySlot,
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

        var inputBound = csRefl?.BoundResources.FirstOrDefault(b =>
            b.BindPoint == inSlotNum
            && b.Kind == HlslResourceKind.Texture
            && b.Dimension == HlslSrvDimension.Buffer);
        var inputNeedsVb40ToU32 = inputBound is not null;
        var inputTypedFormatIsFloat = inputBound is not null && inputBound.ReturnType == D3dReturnTypeFloat;

        var outputBound = csRefl?.BoundResources.FirstOrDefault(b =>
            b.BindPoint == outSlotNum
            && b.Kind == HlslResourceKind.UavRwTyped
            && b.Dimension == HlslSrvDimension.Buffer);
        var outputNeedsU32ToVb40 = outputBound is not null;
        var outputTypedFormatIsFloat = outputBound is not null && outputBound.ReturnType == D3dReturnTypeFloat;

        var requiredResources = new List<string>();
        var sanitizedStmts = new List<IniStmtNode>
        {
            new IniAssignmentStmt(cand.Section.StartLine, IniStmtPhase.Normal, "cs", compiledRel, CleanTargetExpr: compiledRel)
        };
        var emittedSlots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void EmitInjectedSlot(string slot, string resName, int line)
        {
            if (slot.Equals(inputSrvSlot, StringComparison.OrdinalIgnoreCase))
            {
                sanitizedStmts.Add(new IniAssignmentStmt(line, IniStmtPhase.Normal, slot, "__PB_POSTMORPH_IN__", CleanTargetExpr: "__PB_POSTMORPH_IN__"));
            }
            else if (slot.Equals(outputUavSlot, StringComparison.OrdinalIgnoreCase))
            {
                sanitizedStmts.Add(new IniAssignmentStmt(line, IniStmtPhase.Normal, slot, "__PB_POSTMORPH_OUT__", CleanTargetExpr: "__PB_POSTMORPH_OUT__"));
            }
            else if (resName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
            {
                if (!requiredResources.Contains(resName, StringComparer.OrdinalIgnoreCase))
                {
                    requiredResources.Add(resName);
                    meg.RetainedExtraResourceNames.Add(resName);
                }
                sanitizedStmts.Add(new IniAssignmentStmt(line, IniStmtPhase.Normal, slot, resName, CleanTargetExpr: resName));
            }
        }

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
                    if (hitDispatch || a.Phase == IniStmtPhase.Post)
                    {
                        sanitizedStmts.Add(new IniAssignmentStmt(a.LineNumber, a.Phase, lhs, "null", CleanTargetExpr: "null"));
                        continue;
                    }
                    emittedSlots.Add(lhs);
                    EmitInjectedSlot(lhs, rhs, a.LineNumber);
                    continue;
                }
            }
            else if (st is IniDrawStmt ds && ds.DrawCommand.Equals("dispatch", StringComparison.OrdinalIgnoreCase))
            {
                // Inject any caller-bound cs-t* / cs-u* slots not explicitly written inside the CustomShader section.
                foreach (var (slot, res) in effectiveSrvBySlot.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                {
                    if (emittedSlots.Add(slot))
                    {
                        EmitInjectedSlot(slot, res, ds.LineNumber);
                    }
                }
                foreach (var (slot, res) in effectiveUavBySlot.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                {
                    if (emittedSlots.Add(slot))
                    {
                        EmitInjectedSlot(slot, res, ds.LineNumber);
                    }
                }
                hitDispatch = true;
            }

            sanitizedStmts.Add(st);
        }

        meg.Diagnostics.RecordShaderDecision(
            cand.Section.Name,
            HlslSemanticCategory.VertexMorphCompute,
            "HoistedSm6PostSkinChain",
            SignedDxil(meg, compiledRel),
            $"Hoisted post-skin morph CS into PreSkin ({producer.VbSectionName}, {producer.VertexCount} verts, bridgeIn={inputNeedsVb40ToU32}, bridgeOut={outputNeedsU32ToVb40}, f32Out={outputTypedFormatIsFloat})");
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
            RequiredExtraResources: requiredResources,
            InputTypedFormatIsFloat: inputTypedFormatIsFloat,
            OutputTypedFormatIsFloat: outputTypedFormatIsFloat);
    }

    private static List<IniStmtNode> StripHoistedPostSkinStatements(
        IReadOnlyList<IniStmtNode> stmts,
        HashSet<string> hoistedShaders,
        HashSet<string> strippedResources,
        HashSet<IniAssignmentStmt> strippedCallerSlotStmts,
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
                    if (strippedCallerSlotStmts.Contains(a))
                    {
                        continue;
                    }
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
                        var cleanedBody = StripHoistedPostSkinStatements(
                            br.Body,
                            hoistedShaders,
                            strippedResources,
                            strippedCallerSlotStmts,
                            strippedLatchVars);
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

    private sealed record BoneRewriteShaderProducer(
        ClassifiedCustomShaderInfo Info,
        IniDocumentNode Doc,
        IniSectionNode Section,
        string InputOrigBonesSlot,
        string OutputBonesSlot,
        string OutputBonesResource,
        bool UsesStructuredBones48 = false,
        IReadOnlySet<string>? AlternateOrigSlots = null,
        IReadOnlySet<string>? AlternateOutSlots = null);

    private static void DiscoverAndHoistBonePaletteRewriteChains(ModExecutionGraph meg)
    {
        var boneShaders = new Dictionary<string, (ClassifiedCustomShaderInfo Info, IniDocumentNode Doc, IniSectionNode Section)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (secName, info) in meg.ClassifiedShaders)
        {
            if (meg.PrunedSectionNames.Contains(secName)
                || info.Category != HlslSemanticCategory.BonePaletteRewriteCompute
                || !info.Sm6CompileSucceeded)
            {
                continue;
            }
            var found = meg.FindSection(secName);
            if (found is not null)
            {
                boneShaders[secName] = (info, found.Value.Doc, found.Value.Section);
            }
        }

        if (boneShaders.Count == 0)
        {
            return;
        }

        var hoistedShaderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hoistedWrapperCmdNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var doc in meg.Documents.ToList())
        {
            foreach (var sec in doc.Sections.Where(s => s.Kind == IniSectionKind.TextureOverride).ToList())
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
                var drawType1Body = FindDrawType1Statements(sec.Statements) ?? sec.Statements;

                var origBoneAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var transientBoneResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var producedByRes = new Dictionary<string, BoneRewriteShaderProducer>(StringComparer.OrdinalIgnoreCase);
                string? activeVsT0Res = null;
                string? activeBeginWrapperCmd = null;
                var passes = new List<V4BonePaletteRewritePass>();
                var localHoistedShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var localWrapperCmds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var compiledShaderCache = new Dictionary<string, (string RelPath, IniSectionNode SanitizedSec, List<string> ExtraResources)>(StringComparer.OrdinalIgnoreCase);
                var resourceAliasSetup = new Dictionary<string, (IniAssignmentStmt Stmt, string TargetResource)>(StringComparer.OrdinalIgnoreCase);
                var hoistedAliasHolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                ScanDrawType1BonePasses(
                    drawType1Body,
                    meg,
                    boneShaders,
                    origBoneAliases,
                    transientBoneResources,
                    producedByRes,
                    ref activeVsT0Res,
                    ref activeBeginWrapperCmd,
                    passes,
                    localHoistedShaders,
                    localWrapperCmds,
                    compiledShaderCache,
                    resourceAliasSetup,
                    hoistedAliasHolders,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase));

                if (!passes.Any(p => p.UsesRewrittenPalette))
                {
                    continue;
                }

                var usesStructuredBones48 = producedByRes.Values.Any(p => p.UsesStructuredBones48);
                var maxBoneSlots = 512;
                if (usesStructuredBones48)
                {
                    var declaredArray = producedByRes.Values
                        .Select(p => meg.Resources.TryGetValue(p.OutputBonesResource, out var rNode)
                                     && rNode.Properties.TryGetValue("array", out var arrStr)
                                     && int.TryParse(arrStr, out var arr)
                                     && arr >= 128
                            ? arr
                            : 0)
                        .FirstOrDefault(a => a > 0);
                    if (declaredArray > 0)
                    {
                        maxBoneSlots = Math.Clamp(declaredArray, 128, 512);
                    }
                }

                meg.BonePaletteRewriteChainsByVbHash[dx11Hash] = new V4BonePaletteRewriteChain(
                    VbSectionName: sec.Name,
                    VbDx11Hash: dx11Hash,
                    MaxBoneSlots: maxBoneSlots,
                    Passes: passes,
                    UsesStructuredBones48: usesStructuredBones48);

                foreach (var sh in localHoistedShaders)
                {
                    hoistedShaderNames.Add(sh);
                    var rel = compiledShaderCache[sh].RelPath;
                    meg.Diagnostics.RecordShaderDecision(
                        sh,
                        HlslSemanticCategory.BonePaletteRewriteCompute,
                        "HoistedSm6PreSkinBoneRewrite",
                        SignedDxil(meg, rel),
                        $"Hoisted vs-t0 bone-palette rewrite CS into DX12 PreSkin ({sec.Name}, {passes.Count} pass(es))");
                    meg.Diagnostics.AddInfo(
                        "V4_BONE_PALETTE_REWRITE_LOWERED",
                        nameof(PreSkinChainBuilder),
                        sh,
                        $"已将 DX11 骨骼矩阵改写计算着色器 [{sh}] 预编译为签名 SM6 DXIL，并通过 DX12↔DX11 骨骼布局桥接与分段蒙皮自动降级至 PreSkin 管线。");
                }
                foreach (var wCmd in localWrapperCmds)
                {
                    hoistedWrapperCmdNames.Add(wCmd);
                }

                var strippedTargets = new HashSet<string>(localHoistedShaders, StringComparer.OrdinalIgnoreCase);
                strippedTargets.UnionWith(localWrapperCmds);
                var cleanedStmts = StripHoistedBoneRewriteStatements(sec.Statements, strippedTargets, transientBoneResources, hoistedAliasHolders);
                meg.ReplaceSectionStatements(sec.Name, cleanedStmts);
            }
        }

        if (hoistedShaderNames.Count > 0)
        {
            foreach (var sh in hoistedShaderNames)
            {
                meg.PrunedSectionNames.Add(sh);
            }
            foreach (var wCmd in hoistedWrapperCmdNames)
            {
                meg.PrunedSectionNames.Add(wCmd);
            }
            meg.RemoveSectionsWhere(s =>
                (s.Kind == IniSectionKind.CustomShader && hoistedShaderNames.Contains(s.Name))
                || (s.Kind == IniSectionKind.CommandList && hoistedWrapperCmdNames.Contains(s.Name)));
        }
    }

    private static IReadOnlyList<IniStmtNode>? FindDrawType1Statements(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var st in stmts)
        {
            if (st is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    if (!string.IsNullOrWhiteSpace(br.ConditionRaw)
                        && Regex.IsMatch(br.ConditionRaw, @"\bDRAW_TYPE\s*==\s*1\b", RegexOptions.IgnoreCase))
                    {
                        return br.Body;
                    }
                    var nested = FindDrawType1Statements(br.Body);
                    if (nested is not null)
                    {
                        return nested;
                    }
                }
            }
        }
        return null;
    }

    private static void ScanDrawType1BonePasses(
        IReadOnlyList<IniStmtNode> stmts,
        ModExecutionGraph meg,
        Dictionary<string, (ClassifiedCustomShaderInfo Info, IniDocumentNode Doc, IniSectionNode Section)> boneShaders,
        HashSet<string> origBoneAliases,
        HashSet<string> transientBoneResources,
        Dictionary<string, BoneRewriteShaderProducer> producedByRes,
        ref string? activeVsT0Res,
        ref string? activeBeginWrapperCmd,
        List<V4BonePaletteRewritePass> passes,
        HashSet<string> localHoistedShaders,
        HashSet<string> localWrapperCmds,
        Dictionary<string, (string RelPath, IniSectionNode SanitizedSec, List<string> ExtraResources)> compiledShaderCache,
        Dictionary<string, (IniAssignmentStmt Stmt, string TargetResource)> resourceAliasSetup,
        HashSet<string> hoistedAliasHolders,
        HashSet<string> visitedCmds)
    {
        for (var idx = 0; idx < stmts.Count; idx++)
        {
            var st = stmts[idx];
            switch (st)
            {
                case IniAssignmentStmt a when a.Phase != IniStmtPhase.Post:
                {
                    var lhs = a.LeftTarget.Trim();
                    var rhsClean = CleanResourceToken(a.CleanTargetExpr ?? a.RightRawValue) ?? (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                        && (rhsClean.Equals("vs-t0", StringComparison.OrdinalIgnoreCase) || origBoneAliases.Contains(rhsClean)))
                    {
                        origBoneAliases.Add(lhs);
                        transientBoneResources.Add(lhs);
                    }
                    else if (lhs.Equals("vs-t0", StringComparison.OrdinalIgnoreCase))
                    {
                        var nextActive = rhsClean.Equals("null", StringComparison.OrdinalIgnoreCase)
                            ? null
                            : rhsClean;
                        if (nextActive is not null && nextActive.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                        {
                            transientBoneResources.Add(nextActive);
                        }
                        // Preserve a produced bone-palette binding when scanning multiple mutually-exclusive
                        // layout branches (`if $var == 0: vs-t0 = Pal0; elif ...: vs-t0 = Pal16`).
                        if (nextActive is null
                            || producedByRes.ContainsKey(nextActive)
                            || activeVsT0Res is null
                            || !producedByRes.ContainsKey(activeVsT0Res))
                        {
                            activeVsT0Res = nextActive;
                        }
                    }
                    else if (visitedCmds.Count == 0
                             && lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                             && rhsClean.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                             && meg.Resources.ContainsKey(rhsClean))
                    {
                        resourceAliasSetup[lhs] = (a, rhsClean);
                    }
                    break;
                }

                case IniRunStmt r when r.Phase != IniStmtPhase.Post:
                {
                    var target = r.TargetSection.Trim();
                    if (boneShaders.TryGetValue(target, out var shEntry))
                    {
                        var producer = TryResolveBoneRewriteProducer(meg, shEntry.Info, shEntry.Doc, shEntry.Section, origBoneAliases);
                        if (producer is not null)
                        {
                            producedByRes[producer.OutputBonesResource] = producer;
                            transientBoneResources.Add(producer.OutputBonesResource);
                        }
                    }
                    else if (target.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase) && visitedCmds.Add(target))
                    {
                        var found = meg.FindSection(target);
                        if (found is not null)
                        {
                            var beforeCount = producedByRes.Count;
                            ScanDrawType1BonePasses(
                                found.Value.Section.Statements,
                                meg,
                                boneShaders,
                                origBoneAliases,
                                transientBoneResources,
                                producedByRes,
                                ref activeVsT0Res,
                                ref activeBeginWrapperCmd,
                                passes,
                                localHoistedShaders,
                                localWrapperCmds,
                                compiledShaderCache,
                                resourceAliasSetup,
                                hoistedAliasHolders,
                                visitedCmds);
                            if (producedByRes.Count > beforeCount)
                            {
                                activeBeginWrapperCmd = target;
                                localWrapperCmds.Add(target);
                            }
                            else if (passes.Count > 0 && CommandListRestoresOrigBoneAlias(found.Value.Section.Statements, origBoneAliases))
                            {
                                // Attach End-wrapper cleanup (e.g. `MPhysicsBody1End` calling `RestoreParams`) to the last pass.
                                localWrapperCmds.Add(target);
                                var lastIdx = passes.Count - 1;
                                var lastPass = passes[lastIdx];
                                if (lastPass.UsesRewrittenPalette && lastPass.WrappedDriverStatements is not null)
                                {
                                    var usesBones48 = producedByRes.Values.Any(p => p.UsesStructuredBones48);
                                    var endStmts = FoldBoneWrapperStatements(found.Value.Section.Statements, origBoneAliases, transientBoneResources, usesBones48);
                                    if (endStmts.Count > 0)
                                    {
                                        var merged = lastPass.WrappedDriverStatements.ToList();
                                        merged.AddRange(endStmts);
                                        passes[lastIdx] = lastPass with { WrappedDriverStatements = merged };
                                    }
                                }
                            }
                        }
                    }
                    break;
                }

                case IniIfChainStmt ic:
                {
                    foreach (var br in ic.Branches)
                    {
                        ScanDrawType1BonePasses(
                            br.Body,
                            meg,
                            boneShaders,
                            origBoneAliases,
                            transientBoneResources,
                            producedByRes,
                            ref activeVsT0Res,
                            ref activeBeginWrapperCmd,
                            passes,
                            localHoistedShaders,
                            localWrapperCmds,
                            compiledShaderCache,
                            resourceAliasSetup,
                            hoistedAliasHolders,
                            visitedCmds);
                    }
                    break;
                }

                case IniDrawStmt d when d.Phase != IniStmtPhase.Post
                                        && d.DrawCommand.Equals("draw", StringComparison.OrdinalIgnoreCase):
                {
                    var parts = d.ArgumentsRaw.Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2
                        && int.TryParse(parts[0], out var count) && count > 0
                        && int.TryParse(parts[1], out var start) && start >= 0)
                    {
                        if (activeVsT0Res is not null && producedByRes.TryGetValue(activeVsT0Res, out var prod))
                        {
                            if (!compiledShaderCache.TryGetValue(prod.Section.Name, out var compiled))
                            {
                                var built = BuildSanitizedBoneRewriteShader(meg, prod);
                                if (built is null)
                                {
                                    passes.Add(new V4BonePaletteRewritePass(start, count, false, null, null, null, []));
                                    break;
                                }
                                compiled = built.Value;
                                compiledShaderCache[prod.Section.Name] = compiled;
                            }

                            var passExtraResources = new List<string>(compiled.ExtraResources);
                            var setupDriverPrefix = new List<IniStmtNode>();
                            foreach (var holderRes in compiled.ExtraResources)
                            {
                                if (resourceAliasSetup.TryGetValue(holderRes, out var aliasBinding))
                                {
                                    setupDriverPrefix.Add(aliasBinding.Stmt);
                                    hoistedAliasHolders.Add(holderRes);
                                    if (!passExtraResources.Contains(aliasBinding.TargetResource, StringComparer.OrdinalIgnoreCase))
                                    {
                                        passExtraResources.Add(aliasBinding.TargetResource);
                                    }
                                    meg.RetainedExtraResourceNames.Add(aliasBinding.TargetResource);
                                }
                            }

                            IReadOnlyList<IniStmtNode>? wrappedDriver = null;
                            if (!string.IsNullOrWhiteSpace(activeBeginWrapperCmd)
                                && meg.FindSection(activeBeginWrapperCmd) is { } beginFound)
                            {
                                var folded = FoldBoneWrapperStatements(
                                    beginFound.Section.Statements,
                                    origBoneAliases,
                                    transientBoneResources,
                                    prod.UsesStructuredBones48);
                                if (folded.Count > 0 || setupDriverPrefix.Count > 0)
                                {
                                    var combined = new List<IniStmtNode>(setupDriverPrefix.Count + folded.Count);
                                    combined.AddRange(setupDriverPrefix);
                                    combined.AddRange(folded);
                                    wrappedDriver = combined;
                                }
                            }
                            else if (setupDriverPrefix.Count > 0)
                            {
                                var combined = new List<IniStmtNode>(setupDriverPrefix.Count + 1);
                                combined.AddRange(setupDriverPrefix);
                                combined.Add(new IniRunStmt(d.LineNumber, IniStmtPhase.Normal, prod.Section.Name));
                                wrappedDriver = combined;
                            }

                            localHoistedShaders.Add(prod.Section.Name);
                            passes.Add(new V4BonePaletteRewritePass(
                                StartVertex: start,
                                VertexCount: count,
                                UsesRewrittenPalette: true,
                                RewriteShaderSectionName: prod.Section.Name,
                                CompiledRewriteCsRelPath: compiled.RelPath,
                                EmittedRewriteShaderSection: compiled.SanitizedSec,
                                RequiredExtraResources: passExtraResources,
                                WrappedDriverStatements: wrappedDriver));
                        }
                        else
                        {
                            passes.Add(new V4BonePaletteRewritePass(
                                StartVertex: start,
                                VertexCount: count,
                                UsesRewrittenPalette: false,
                                RewriteShaderSectionName: null,
                                CompiledRewriteCsRelPath: null,
                                EmittedRewriteShaderSection: null,
                                RequiredExtraResources: []));
                        }
                    }
                    break;
                }
            }
        }
    }

    private static bool CommandListRestoresOrigBoneAlias(IReadOnlyList<IniStmtNode> stmts, HashSet<string> origBoneAliases)
    {
        foreach (var st in DrawLoweringPass.EnumerateAllStmts(stmts))
        {
            if (st is IniAssignmentStmt a
                && a.LeftTarget.Trim().Equals("vs-t0", StringComparison.OrdinalIgnoreCase))
            {
                var rhs = CleanResourceToken(a.CleanTargetExpr ?? a.RightRawValue) ?? (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                if (origBoneAliases.Contains(rhs))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static List<IniStmtNode> FoldBoneWrapperStatements(
        IReadOnlyList<IniStmtNode> stmts,
        HashSet<string> origBoneAliases,
        HashSet<string> transientBoneResources,
        bool usesBones48)
    {
        var result = new List<IniStmtNode>();
        foreach (var st in stmts)
        {
            if (st is IniAssignmentStmt a)
            {
                var lhs = a.LeftTarget.Trim();
                var rhs = CleanResourceToken(a.CleanTargetExpr ?? a.RightRawValue) ?? (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                if (lhs.Equals("vs-t0", StringComparison.OrdinalIgnoreCase)
                    || rhs.Equals("vs-t0", StringComparison.OrdinalIgnoreCase)
                    || origBoneAliases.Contains(lhs)
                    || transientBoneResources.Contains(lhs))
                {
                    continue;
                }
                result.Add(a);
            }
            else if (st is IniRunStmt r)
            {
                result.Add(r);
            }
            else if (st is IniIfChainStmt ic)
            {
                // Static-fold DX11 `vs-t0->format / stride / size` predicates based on our chosen DX12 bridge layout.
                var foldedBranches = new List<IniIfBranch>();
                var takenUnconditional = false;
                foreach (var br in ic.Branches)
                {
                    if (takenUnconditional) break;
                    var cond = br.ConditionRaw;
                    if (string.IsNullOrWhiteSpace(cond))
                    {
                        var body = FoldBoneWrapperStatements(br.Body, origBoneAliases, transientBoneResources, usesBones48);
                        if (foldedBranches.Count == 0)
                        {
                            result.AddRange(body);
                            takenUnconditional = true;
                        }
                        else if (body.Count > 0)
                        {
                            foldedBranches.Add(br with { Body = body });
                        }
                        continue;
                    }

                    var eval = TryStaticFoldVsT0Condition(cond, usesBones48, out var rewrittenCond);
                    if (eval == false)
                    {
                        continue;
                    }
                    var foldedBody = FoldBoneWrapperStatements(br.Body, origBoneAliases, transientBoneResources, usesBones48);
                    if (eval == true)
                    {
                        if (foldedBranches.Count == 0)
                        {
                            result.AddRange(foldedBody);
                            takenUnconditional = true;
                        }
                        else if (foldedBody.Count > 0)
                        {
                            foldedBranches.Add(new IniIfBranch(br.LineNumber, null, null, foldedBody));
                            takenUnconditional = true;
                        }
                    }
                    else if (foldedBody.Count > 0)
                    {
                        foldedBranches.Add(new IniIfBranch(br.LineNumber, rewrittenCond, null, foldedBody));
                    }
                }

                if (foldedBranches.Count > 0)
                {
                    result.Add(ic with { Branches = foldedBranches });
                }
            }
        }
        return result;
    }

    private static bool? TryStaticFoldVsT0Condition(string rawCond, bool usesBones48, out string rewrittenCond)
    {
        var c = rawCond;
        // Fold `vs-t0->format == 2` (DXGI_FORMAT_R32G32B32A32_FLOAT) -> 1 for Typed, 0 for Structured48.
        c = Regex.Replace(c, @"\bvs-t0->format\s*==\s*2\b", usesBones48 ? "0" : "1", RegexOptions.IgnoreCase);
        c = Regex.Replace(c, @"\bvs-t0->stride\s*==\s*48\b", usesBones48 ? "1" : "0", RegexOptions.IgnoreCase);
        c = Regex.Replace(c, @"\bvs-t0->stride\s*==\s*16\b", "0", RegexOptions.IgnoreCase);
        // Fold `vs-t0->size >= N / $var` / `<= M / $var` guards to true (PreSkin bridge guarantees valid palette size).
        const string sizeOperand = @"(?:[+-]?\d+(?:\.\d+)?|\$[A-Za-z_][A-Za-z0-9_\\.]*)";
        c = Regex.Replace(c, $@"\(\s*vs-t0->size\s*(?:>=|<=|>|<|==|!=)\s*{sizeOperand}\s*\)", "1", RegexOptions.IgnoreCase);
        c = Regex.Replace(c, $@"\bvs-t0->size\s*(?:>=|<=|>|<|==|!=)\s*{sizeOperand}", "1", RegexOptions.IgnoreCase);
        c = Regex.Replace(c, $@"\(\s*{sizeOperand}\s*(?:>=|<=|>|<|==|!=)\s*vs-t0->size\s*\)", "1", RegexOptions.IgnoreCase);
        c = Regex.Replace(c, $@"(?<!->){sizeOperand}\s*(?:>=|<=|>|<|==|!=)\s*vs-t0->size\b", "1", RegexOptions.IgnoreCase);

        // Simplify trivial `&& 1` / `1 &&` conjunctions.
        for (var pass = 0; pass < 4; pass++)
        {
            c = Regex.Replace(c, @"\s*&&\s*1\b", string.Empty);
            c = Regex.Replace(c, @"\b1\s*&&\s*", string.Empty);
            c = c.Trim();
            if (c.StartsWith('(') && c.EndsWith(')') && !c[1..^1].Contains('('))
            {
                c = c[1..^1].Trim();
            }
        }

        rewrittenCond = c;
        if (c == "1") return true;
        if (c == "0") return false;
        return null;
    }

    private static BoneRewriteShaderProducer? TryResolveBoneRewriteProducer(
        ModExecutionGraph meg,
        ClassifiedCustomShaderInfo info,
        IniDocumentNode doc,
        IniSectionNode sec,
        HashSet<string> origBoneAliases)
    {
        var csRefl = info.StageReflections.FirstOrDefault(r => r.Stage == HlslStageKind.Compute);
        if (csRefl is null) return null;

        var vsT0Rebound = meg.FlowContext.VsT0ReboundResources;
        var typedOrigSlots = new List<string>();
        var struct48OrigSlots = new List<string>();
        var otherOrigSlots = new List<string>();
        var typedOutSlots = new List<(string Slot, string Res)>();
        var struct48OutSlots = new List<(string Slot, string Res)>();
        var otherOutSlots = new List<(string Slot, string Res)>();

        foreach (var a in EnumeratePreDispatchAssignments(sec.Statements))
        {
            var lhs = a.LeftTarget.Trim().ToLowerInvariant();
            var rhs = CleanResourceToken(a.CleanTargetExpr ?? a.RightRawValue) ?? (a.CleanTargetExpr ?? a.RightRawValue).Trim();
            if (lhs.StartsWith("cs-t", StringComparison.Ordinal)
                && uint.TryParse(lhs[4..], out var tSlot)
                && (rhs.Equals("vs-t0", StringComparison.OrdinalIgnoreCase) || origBoneAliases.Contains(rhs)))
            {
                if (csRefl.BoundResources.Any(b =>
                        b.BindPoint == tSlot
                        && b.Kind == HlslResourceKind.Texture
                        && b.Dimension == HlslSrvDimension.Buffer))
                {
                    if (!typedOrigSlots.Contains(lhs)) typedOrigSlots.Add(lhs);
                }
                else if (csRefl.BoundResources.Any(b =>
                             b.BindPoint == tSlot
                             && b.Kind == HlslResourceKind.Structured))
                {
                    // Distinguish stride-48 `Bone` vs stride-16 `float4` if multiple structured inputs exist.
                    if (lhs.EndsWith("32", StringComparison.Ordinal) || csRefl.BoundResources.Any(b => b.BindPoint == tSlot && b.Name.Contains("2", StringComparison.Ordinal)))
                    {
                        if (!struct48OrigSlots.Contains(lhs)) struct48OrigSlots.Add(lhs);
                    }
                    else
                    {
                        if (!otherOrigSlots.Contains(lhs)) otherOrigSlots.Add(lhs);
                    }
                }
            }
            else if (lhs.StartsWith("cs-u", StringComparison.Ordinal)
                     && uint.TryParse(lhs[4..], out var uSlot)
                     && rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
            {
                // Skip persistent state UAVs (e.g. `ResourceMPhysicsBody1State`) that are never rebound to `vs-t0`.
                if (vsT0Rebound is { Count: > 0 } && !vsT0Rebound.Contains(rhs))
                {
                    continue;
                }

                if (csRefl.BoundResources.Any(b =>
                        b.BindPoint == uSlot
                        && b.Kind == HlslResourceKind.UavRwTyped
                        && b.Dimension == HlslSrvDimension.Buffer))
                {
                    typedOutSlots.Add((lhs, rhs));
                }
                else if (csRefl.BoundResources.Any(b =>
                             b.BindPoint == uSlot
                             && b.Kind == HlslResourceKind.UavRwStructured))
                {
                    var stride = meg.Resources.TryGetValue(rhs, out var rn)
                                 && rn.Properties.TryGetValue("stride", out var stStr)
                                 && int.TryParse(stStr, out var stVal)
                        ? stVal
                        : 48;
                    if (stride == 48)
                    {
                        struct48OutSlots.Add((lhs, rhs));
                    }
                    else
                    {
                        otherOutSlots.Add((lhs, rhs));
                    }
                }
            }
        }

        // Prefer Typed Buffer<float4> (matches generic_dx12_palette_to_dx11_bones.cso directly),
        // then StructuredBuffer stride=48 (matches generic_dx12_palette_to_dx11_bones48.cso).
        string? origSlot = null;
        string? outSlot = null;
        string? outRes = null;
        var usesStructured48 = false;

        if (typedOrigSlots.Count > 0 && typedOutSlots.Count > 0)
        {
            origSlot = typedOrigSlots[0];
            (outSlot, outRes) = typedOutSlots[0];
            usesStructured48 = false;
        }
        else if ((struct48OrigSlots.Count > 0 || otherOrigSlots.Count > 0) && struct48OutSlots.Count > 0)
        {
            origSlot = struct48OrigSlots.Count > 0 ? struct48OrigSlots[0] : otherOrigSlots[0];
            (outSlot, outRes) = struct48OutSlots[0];
            usesStructured48 = true;
        }
        else
        {
            var anyOrig = typedOrigSlots.Concat(struct48OrigSlots).Concat(otherOrigSlots).FirstOrDefault();
            var anyOut = typedOutSlots.Concat(struct48OutSlots).Concat(otherOutSlots).FirstOrDefault();
            if (anyOrig is not null && !string.IsNullOrEmpty(anyOut.Slot))
            {
                origSlot = anyOrig;
                outSlot = anyOut.Slot;
                outRes = anyOut.Res;
                usesStructured48 = struct48OutSlots.Any(x => x.Slot == outSlot);
            }
        }

        if (origSlot is null || outSlot is null || outRes is null)
        {
            return null;
        }

        var altOrig = new HashSet<string>(
            typedOrigSlots.Concat(struct48OrigSlots).Concat(otherOrigSlots).Where(s => !s.Equals(origSlot, StringComparison.OrdinalIgnoreCase)),
            StringComparer.OrdinalIgnoreCase);
        var altOut = new HashSet<string>(
            typedOutSlots.Concat(struct48OutSlots).Concat(otherOutSlots).Select(x => x.Slot).Where(s => !s.Equals(outSlot, StringComparison.OrdinalIgnoreCase)),
            StringComparer.OrdinalIgnoreCase);

        return new BoneRewriteShaderProducer(
            info,
            doc,
            sec,
            origSlot,
            outSlot,
            outRes,
            UsesStructuredBones48: usesStructured48,
            AlternateOrigSlots: altOrig.Count > 0 ? altOrig : null,
            AlternateOutSlots: altOut.Count > 0 ? altOut : null);
    }

    private static (string RelPath, IniSectionNode SanitizedSec, List<string> ExtraResources)? BuildSanitizedBoneRewriteShader(
        ModExecutionGraph meg,
        BoneRewriteShaderProducer prod)
    {
        var csAssign = prod.Section.Statements
            .OfType<IniAssignmentStmt>()
            .FirstOrDefault(a => a.LeftTarget.Equals("cs", StringComparison.OrdinalIgnoreCase));
        if (csAssign is null)
        {
            return null;
        }

        var rawCsPath = (csAssign.CleanTargetExpr ?? csAssign.RightRawValue).Trim();
        var safeStem = Regex.Replace(prod.Section.Name, @"[^A-Za-z0-9_]", "_");
        var compiledRel = meg.TryPrecompileShaderToSm6Cso(
            prod.Doc.BaseDirPosix,
            rawCsPath,
            HlslStageKind.Compute,
            $"v4_cs_{safeStem}");
        if (compiledRel is null)
        {
            return null;
        }

        // Identify local slot-backup aliases (`ResourceSaveT10 = ref cs-t10`) so save/restore boilerplate is dropped cleanly.
        var slotBackupAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var st in DrawLoweringPass.EnumerateAllStmts(prod.Section.Statements))
        {
            if (st is IniAssignmentStmt a)
            {
                var lhs = a.LeftTarget.Trim();
                var rhs = CleanResourceToken(a.CleanTargetExpr ?? a.RightRawValue) ?? (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase) && CsSlotRegex.IsMatch(rhs))
                {
                    slotBackupAliases.Add(lhs);
                }
            }
        }

        var extraResources = new List<string>();
        var sanitizedStmts = new List<IniStmtNode>
        {
            new IniAssignmentStmt(prod.Section.StartLine, IniStmtPhase.Normal, "cs", compiledRel, CleanTargetExpr: compiledRel)
        };

        var boundOrigEmitted = false;
        var hitDispatch = false;
        foreach (var st in prod.Section.Statements)
        {
            if (st is IniIfChainStmt ic)
            {
                // Fold DX11 multi-layout `if vs-t0->format / stride` selection blocks into a single direct binding.
                var touchesVsT0Layout = ic.Branches.Any(b =>
                    !string.IsNullOrWhiteSpace(b.ConditionRaw)
                    && b.ConditionRaw.Contains("vs-t0->", StringComparison.OrdinalIgnoreCase));
                if (touchesVsT0Layout)
                {
                    if (!boundOrigEmitted)
                    {
                        sanitizedStmts.Add(new IniAssignmentStmt(ic.LineNumber, IniStmtPhase.Normal, prod.InputOrigBonesSlot, "__PB_DX11_ORIG_BONES__", CleanTargetExpr: "__PB_DX11_ORIG_BONES__"));
                        if (prod.AlternateOrigSlots is not null)
                        {
                            foreach (var alt in prod.AlternateOrigSlots)
                            {
                                sanitizedStmts.Add(new IniAssignmentStmt(ic.LineNumber, IniStmtPhase.Normal, alt, "null", CleanTargetExpr: "null"));
                            }
                        }
                        boundOrigEmitted = true;
                    }
                    continue;
                }
            }
            else if (st is IniAssignmentStmt a)
            {
                var lhs = a.LeftTarget.Trim();
                var lowerLhs = lhs.ToLowerInvariant();
                if (lowerLhs is "cs" or "vs" or "ps" or "hs" or "ds" or "gs" or "flags")
                {
                    continue;
                }
                if (slotBackupAliases.Contains(lhs))
                {
                    continue;
                }

                var rhs = CleanResourceToken(a.CleanTargetExpr ?? a.RightRawValue) ?? (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                if (CsSlotRegex.IsMatch(lhs))
                {
                    if (hitDispatch || a.Phase == IniStmtPhase.Post || slotBackupAliases.Contains(rhs))
                    {
                        sanitizedStmts.Add(new IniAssignmentStmt(a.LineNumber, IniStmtPhase.Post, lhs, "null", CleanTargetExpr: "null"));
                        continue;
                    }
                    if (lhs.Equals(prod.InputOrigBonesSlot, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!boundOrigEmitted)
                        {
                            sanitizedStmts.Add(new IniAssignmentStmt(a.LineNumber, IniStmtPhase.Normal, lhs, "__PB_DX11_ORIG_BONES__", CleanTargetExpr: "__PB_DX11_ORIG_BONES__"));
                            boundOrigEmitted = true;
                        }
                        continue;
                    }
                    if (prod.AlternateOrigSlots is not null && prod.AlternateOrigSlots.Contains(lhs))
                    {
                        sanitizedStmts.Add(new IniAssignmentStmt(a.LineNumber, IniStmtPhase.Normal, lhs, "null", CleanTargetExpr: "null"));
                        continue;
                    }
                    if (lhs.Equals(prod.OutputBonesSlot, StringComparison.OrdinalIgnoreCase))
                    {
                        sanitizedStmts.Add(new IniAssignmentStmt(a.LineNumber, IniStmtPhase.Normal, lhs, "__PB_DX11_OUT_BONES__", CleanTargetExpr: "__PB_DX11_OUT_BONES__"));
                        continue;
                    }
                    if (prod.AlternateOutSlots is not null && prod.AlternateOutSlots.Contains(lhs))
                    {
                        sanitizedStmts.Add(new IniAssignmentStmt(a.LineNumber, IniStmtPhase.Normal, lhs, "null", CleanTargetExpr: "null"));
                        continue;
                    }
                    if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!extraResources.Contains(rhs, StringComparer.OrdinalIgnoreCase))
                        {
                            extraResources.Add(rhs);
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

        return (compiledRel, prod.Section with { Statements = sanitizedStmts }, extraResources);
    }

    private static List<IniStmtNode> StripHoistedBoneRewriteStatements(
        IReadOnlyList<IniStmtNode> stmts,
        HashSet<string> hoistedShaders,
        HashSet<string> transientBoneResources,
        HashSet<string>? hoistedAliasHolders = null)
    {
        var result = new List<IniStmtNode>(stmts.Count);
        foreach (var st in stmts)
        {
            switch (st)
            {
                case IniRunStmt r when hoistedShaders.Contains(r.TargetSection.Trim()):
                    continue;

                case IniAssignmentStmt a:
                {
                    var lhs = a.LeftTarget.Trim();
                    var rhs = CleanResourceToken(a.CleanTargetExpr ?? a.RightRawValue) ?? (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (lhs.Equals("vs-t0", StringComparison.OrdinalIgnoreCase)
                        || rhs.Equals("vs-t0", StringComparison.OrdinalIgnoreCase)
                        || transientBoneResources.Contains(lhs)
                        || transientBoneResources.Contains(rhs)
                        || (hoistedAliasHolders is not null && hoistedAliasHolders.Contains(lhs)))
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
                        var cleanedBody = StripHoistedBoneRewriteStatements(br.Body, hoistedShaders, transientBoneResources, hoistedAliasHolders);
                        if (cleanedBody.Count > 0)
                        {
                            newBranches.Add(br with { Body = cleanedBody });
                        }
                    }
                    if (newBranches.Count > 0)
                    {
                        result.Add(ic with { Branches = newBranches });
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

    private static IEnumerable<IniIfChainStmt> EnumerateIfChainsRecursive(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var st in stmts)
        {
            if (st is IniIfChainStmt ic)
            {
                yield return ic;
                foreach (var br in ic.Branches)
                {
                    foreach (var nested in EnumerateIfChainsRecursive(br.Body))
                    {
                        yield return nested;
                    }
                }
            }
        }
    }

    private static void DiscoverAndHoistVbStreamPreSkinChains(ModExecutionGraph meg)
    {
        var survivingMorphShaders = meg.ClassifiedShaders
            .Where(kv => !meg.PrunedSectionNames.Contains(kv.Key)
                         && kv.Value.Category == HlslSemanticCategory.VertexMorphCompute
                         && kv.Value.Sm6CompileSucceeded)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        if (survivingMorphShaders.Count == 0)
        {
            return;
        }

        // Track sections consumed across hoisted VB-stream pipelines so we strip them cleanly from the normalized AST.
        var consumedSections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var streamIdx = 0;

        foreach (var doc in meg.Documents.ToList())
        {
            foreach (var sec in doc.Sections.Where(s => s.Kind == IniSectionKind.TextureOverride).ToList())
            {
                var props = CollectTopLevelProperties(sec.Statements);
                if (!props.TryGetValue("hash", out var dx11Hash) || string.IsNullOrWhiteSpace(dx11Hash)) continue;
                dx11Hash = dx11Hash.Trim().ToLowerInvariant();
                if (props.ContainsKey("ib") || props.ContainsKey("match_first_index") || props.ContainsKey("match_index_count")) continue;
                if (meg.PreSkinMorphChainsByVbHash.ContainsKey(dx11Hash)
                    || meg.PostSkinMorphChainsByVbHash.ContainsKey(dx11Hash)
                    || meg.BonePaletteRewriteChainsByVbHash.ContainsKey(dx11Hash)
                    || meg.VbStreamPreSkinChainsByVbHash.ContainsKey(dx11Hash))
                {
                    continue;
                }

                // Locate `if DRAW_TYPE == 1` branch inside VB TextureOverride.
                IniIfChainStmt? dt1IfChain = null;
                IniIfBranch? dt1Branch = null;
                foreach (var ic in sec.Statements.OfType<IniIfChainStmt>())
                {
                    var br = ic.Branches.FirstOrDefault(b =>
                        b.ConditionRaw is not null && Regex.IsMatch(b.ConditionRaw, @"\bDRAW_TYPE\s*==\s*1\b", RegexOptions.IgnoreCase));
                    if (br is not null)
                    {
                        dt1IfChain = ic;
                        dt1Branch = br;
                        break;
                    }
                }
                if (dt1IfChain is null || dt1Branch is null) continue;

                // Collect pre-DRAW_TYPE==1 statements (e.g. `$q6a24 = ...`, `run = CommandList<vb2_patch>`) and DRAW_TYPE==1 body.
                var dt1Index = sec.Statements.ToList().IndexOf(dt1IfChain);
                var preDt1Stmts = sec.Statements.Take(dt1Index)
                    .Where(s => s is not IniAssignmentStmt a
                                || (!a.LeftTarget.Equals("hash", StringComparison.OrdinalIgnoreCase)
                                    && !a.LeftTarget.Equals("handling", StringComparison.OrdinalIgnoreCase)
                                    && !a.LeftTarget.Equals("match_priority", StringComparison.OrdinalIgnoreCase)))
                    .ToList();

                var allCmdNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var allShaderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                CollectCallsRecursive(meg, preDt1Stmts, allCmdNames, allShaderNames);
                CollectCallsRecursive(meg, dt1Branch.Body, allCmdNames, allShaderNames);

                var activeMorphNames = allShaderNames
                    .Where(survivingMorphShaders.ContainsKey)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (activeMorphNames.Count == 0) continue;

                // Resolve static file-backed base vb0 (stride=40) and base vb2 (stride=32).
                string? basePosRes = null;
                string? baseBlendRes = null;
                foreach (var st in preDt1Stmts.Concat(dt1Branch.Body))
                {
                    ResolveStaticBaseVbResources(meg, st, ref basePosRes, ref baseBlendRes, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                }
                foreach (var cmdName in allCmdNames)
                {
                    var foundCmd = meg.FindSection(cmdName);
                    if (foundCmd is null) continue;
                    ResolveStaticBaseVbResources(meg, foundCmd.Value.Section.Statements, ref basePosRes, ref baseBlendRes, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                }
                if (basePosRes is null || baseBlendRes is null) continue;
                if (!meg.Resources.TryGetValue(basePosRes, out var posNode) || posNode.ResolvedVfsPath is null || posNode.VfsByteLength < 40) continue;
                if (!meg.Resources.TryGetValue(baseBlendRes, out var blendNode) || blendNode.ResolvedVfsPath is null || blendNode.VfsByteLength < 32) continue;
                if (posNode.VfsByteLength % 40 != 0) continue;

                var vertexCount = (int)(posNode.VfsByteLength / 40);
                if (vertexCount <= 0 || blendNode.VfsByteLength != vertexCount * 32L) continue;

                // Ensure explicit strides on base static resources.
                EnsureResourceExplicitStride(meg, basePosRes, 40);
                EnsureResourceExplicitStride(meg, baseBlendRes, 32);

                // Collect all UAV resources written by activeMorphNames so read-only incoming game `vb0` snapshots
                // (e.g. `ResourceCur = copy vb0` in LiveMorphRetargetPipeline) are never misclassified as VbStream work UAVs.
                var writtenByActiveMorphs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var csName in activeMorphNames)
                {
                    var foundCs = meg.FindSection(csName);
                    if (foundCs is null) continue;
                    foreach (var a in EnumeratePreDispatchAssignments(foundCs.Value.Section.Statements))
                    {
                        var lhs = a.LeftTarget.Trim();
                        var rhs = CleanResourceToken(a.CleanTargetExpr ?? a.RightRawValue);
                        if (lhs.StartsWith("cs-u", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(rhs) && !rhs.Equals("null", StringComparison.OrdinalIgnoreCase))
                        {
                            writtenByActiveMorphs.Add(rhs);
                        }
                    }
                }

                // Classify which working buffers are vb0 (stride=40) vs vb2 (stride=32) across inline DT1 statements and helper CommandLists.
                var vb0WorkRes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var vb2WorkRes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var a in EnumerateAllAssignments(preDt1Stmts.Concat(dt1Branch.Body).ToList()))
                {
                    var lhs = a.LeftTarget.Trim();
                    var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase) && a.Modifier == IniBindModifier.Copy && writtenByActiveMorphs.Contains(lhs))
                    {
                        if (rhs.Equals("vb0", StringComparison.OrdinalIgnoreCase)) vb0WorkRes.Add(lhs);
                        else if (rhs.Equals("vb2", StringComparison.OrdinalIgnoreCase)) vb2WorkRes.Add(lhs);
                    }
                }
                foreach (var cmdName in allCmdNames)
                {
                    var foundCmd = meg.FindSection(cmdName);
                    if (foundCmd is null) continue;
                    foreach (var a in EnumerateAllAssignments(foundCmd.Value.Section.Statements))
                    {
                        var lhs = a.LeftTarget.Trim();
                        var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                        if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase) && a.Modifier == IniBindModifier.Copy && writtenByActiveMorphs.Contains(lhs))
                        {
                            if (rhs.Equals("vb0", StringComparison.OrdinalIgnoreCase)) vb0WorkRes.Add(lhs);
                            else if (rhs.Equals("vb2", StringComparison.OrdinalIgnoreCase)) vb2WorkRes.Add(lhs);
                        }
                    }
                }
                if (vb0WorkRes.Count == 0 && vb2WorkRes.Count == 0) continue;

                // Determine whether vb0 work buffers use R32_FLOAT (RWBuffer<float>) and whether vertices are already custom-skinned.
                var usesFloat32WorkBuf = vb0WorkRes.Any(wr =>
                    meg.Resources.TryGetValue(wr, out var wrNode)
                    && wrNode.Properties.TryGetValue("format", out var fmtVal)
                    && fmtVal.Contains("FLOAT", StringComparison.OrdinalIgnoreCase));

                if (!usesFloat32WorkBuf && vb0WorkRes.Count > 0)
                {
                    foreach (var csName in activeMorphNames)
                    {
                        var foundCs = meg.FindSection(csName);
                        if (foundCs is null || !survivingMorphShaders.TryGetValue(csName, out var csInfo)) continue;
                        var csRefl = csInfo.StageReflections.FirstOrDefault(r => r.Stage == HlslStageKind.Compute);
                        if (csRefl is null) continue;
                        foreach (var a in EnumeratePreDispatchAssignments(foundCs.Value.Section.Statements))
                        {
                            var lhs = a.LeftTarget.Trim().ToLowerInvariant();
                            var rhs = CleanResourceToken(a.CleanTargetExpr ?? a.RightRawValue);
                            if (rhs is null || !vb0WorkRes.Contains(rhs)) continue;
                            if (lhs.StartsWith("cs-u", StringComparison.Ordinal) && uint.TryParse(lhs[4..], out var uSlot))
                            {
                                if (csRefl.BoundResources.Any(b => b.BindPoint == uSlot && b.Kind == HlslResourceKind.UavRwTyped && b.ReturnType == 5))
                                {
                                    usesFloat32WorkBuf = true;
                                    break;
                                }
                            }
                        }
                        if (usesFloat32WorkBuf) break;
                    }
                }

                var isAlreadyCustomSkinned = meg.CustomPreSkinPaletteBypassVbHashes.Contains(dx11Hash)
                    || (vb0WorkRes.Count > 0
                        && vb2WorkRes.Count == 0
                        && IsIdentityBone0PlaceholderBlendBuffer(meg.Vfs, blendNode.ResolvedVfsPath));

                // Collect all UAV resources dynamically written inside this PreSkin pipeline so downstream consumers never enable cache_on_iniparams.
                var dynamicChainUavResources = new HashSet<string>(meg.ExternalSeedResourceNames, StringComparer.OrdinalIgnoreCase);
                foreach (var csName in activeMorphNames)
                {
                    var foundCs = meg.FindSection(csName);
                    if (foundCs is null) continue;
                    foreach (var a in EnumeratePreDispatchAssignments(foundCs.Value.Section.Statements))
                    {
                        var lhs = a.LeftTarget.Trim();
                        var rhs = CleanResourceToken(a.CleanTargetExpr ?? a.RightRawValue);
                        if (lhs.StartsWith("cs-u", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(rhs) && !rhs.Equals("null", StringComparison.OrdinalIgnoreCase))
                        {
                            dynamicChainUavResources.Add(rhs);
                        }
                    }
                }

                // Precompile and sanitize every participating VertexMorphCompute shader.
                var emittedShaders = new List<IniSectionNode>();
                var requiredExtras = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var allShadersOk = true;
                var shaderBackupAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var csName in activeMorphNames)
                {
                    var foundCs = meg.FindSection(csName);
                    if (foundCs is null) { allShadersOk = false; break; }
                    var csInfo = survivingMorphShaders[csName];
                    var csSec = foundCs.Value.Section;
                    var csDoc = foundCs.Value.Doc;
                    var csProps = CollectTopLevelProperties(csSec.Statements);
                    if (!csProps.TryGetValue("cs", out var rawCsPath) || string.IsNullOrWhiteSpace(rawCsPath))
                    {
                        allShadersOk = false;
                        break;
                    }

                    var safeCsStem = Regex.Replace(csSec.Name, @"[^A-Za-z0-9_]", "_");
                    var compiledRel = meg.TryPrecompileShaderToSm6Cso(csDoc.BaseDirPosix, rawCsPath, HlslStageKind.Compute, $"v4_cs_{safeCsStem}");
                    if (compiledRel is null)
                    {
                        allShadersOk = false;
                        break;
                    }

                    var localBackups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var readsDynamicInput = isAlreadyCustomSkinned;
                    foreach (var a in EnumerateAllAssignments(csSec.Statements))
                    {
                        var lhs = a.LeftTarget.Trim();
                        var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                        if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase) && CsSlotRegex.IsMatch(rhs))
                        {
                            localBackups.Add(lhs);
                            shaderBackupAliases.Add(lhs);
                        }
                        if (lhs.StartsWith("cs-t", StringComparison.OrdinalIgnoreCase))
                        {
                            var cleanSrv = CleanResourceToken(rhs);
                            if (!string.IsNullOrEmpty(cleanSrv) && dynamicChainUavResources.Contains(cleanSrv))
                            {
                                readsDynamicInput = true;
                            }
                        }
                    }

                    var sanStmts = new List<IniStmtNode>
                    {
                        new IniAssignmentStmt(csSec.StartLine, IniStmtPhase.Normal, "cs", compiledRel, CleanTargetExpr: compiledRel)
                    };
                    if (!readsDynamicInput)
                    {
                        sanStmts.Add(new IniAssignmentStmt(csSec.StartLine, IniStmtPhase.Normal, "cache_on_iniparams", "auto", CleanTargetExpr: "auto"));
                    }
                    var hitDispatch = false;
                    foreach (var st in csSec.Statements)
                    {
                        if (st is IniAssignmentStmt a)
                        {
                            var lhs = a.LeftTarget.Trim();
                            var rhs = CleanResourceToken(a.CleanTargetExpr ?? a.RightRawValue) ?? (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                            if (lhs.Equals("cs", StringComparison.OrdinalIgnoreCase)) continue;
                            if (localBackups.Contains(lhs) || localBackups.Contains(rhs)) continue;

                            if (CsSlotRegex.IsMatch(lhs))
                            {
                                if (hitDispatch)
                                {
                                    sanStmts.Add(new IniAssignmentStmt(a.LineNumber, IniStmtPhase.Normal, lhs, "null", CleanTargetExpr: "null"));
                                    continue;
                                }
                                if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                                {
                                    if (!vb0WorkRes.Contains(rhs) && !vb2WorkRes.Contains(rhs))
                                    {
                                        requiredExtras.Add(rhs);
                                        meg.RetainedExtraResourceNames.Add(rhs);
                                    }
                                    sanStmts.Add(new IniAssignmentStmt(a.LineNumber, IniStmtPhase.Normal, lhs, rhs, CleanTargetExpr: rhs));
                                    continue;
                                }
                            }
                        }
                        else if (st is IniDrawStmt ds && ds.DrawCommand.Equals("dispatch", StringComparison.OrdinalIgnoreCase))
                        {
                            hitDispatch = true;
                        }
                        sanStmts.Add(st);
                    }

                    emittedShaders.Add(csSec with { Statements = sanStmts });
                    meg.Diagnostics.RecordShaderDecision(
                        csSec.Name,
                        HlslSemanticCategory.VertexMorphCompute,
                        "PrecompiledSm6VbStreamPreSkin",
                        SignedDxil(meg, compiledRel),
                        $"Hoisted into PreSkin VB-stream pipeline for {sec.Name}");
                }
                if (!allShadersOk) continue;

                streamIdx++;
                var safeStem = Regex.Replace(dx11Hash, @"[^A-Za-z0-9_]", "_");
                var vb0CurAlias = $"ResourceV4_{safeStem}_{streamIdx}_Vb0Cur";
                var vb2CurAlias = $"ResourceV4_{safeStem}_{streamIdx}_Vb2Cur";
                var vb0U32Base = $"ResourceV4_{safeStem}_{streamIdx}_Vb0U32Base";
                var vb2U32Base = $"ResourceV4_{safeStem}_{streamIdx}_Vb2U32Base";

                // Detect dirty-cached working buffers (assigned via `vb* = ref ResourceWork` outside the `copy` branch
                // when a cached state flag matches on subsequent frames): those MUST be persistent UAV buffers
                // (never `compute_scope = command_list` transient scratch buffers!).
                var dirtyCachedWorkRes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var cmdName in allCmdNames)
                {
                    var foundCmd = meg.FindSection(cmdName);
                    if (foundCmd is null) continue;
                    foreach (var ic in EnumerateIfChainsRecursive(foundCmd.Value.Section.Statements))
                    {
                        foreach (var br in ic.Branches)
                        {
                            var copiedInBranch = EnumerateAllAssignments(br.Body)
                                .Where(a => a.Modifier == IniBindModifier.Copy)
                                .Select(a => a.LeftTarget.Trim())
                                .ToHashSet(StringComparer.OrdinalIgnoreCase);
                            foreach (var a in EnumerateAllAssignments(br.Body))
                            {
                                var lhs = a.LeftTarget.Trim();
                                var rhs = CleanResourceToken(a.CleanTargetExpr ?? a.RightRawValue);
                                if ((lhs.Equals("vb0", StringComparison.OrdinalIgnoreCase) || lhs.Equals("vb2", StringComparison.OrdinalIgnoreCase))
                                    && rhs is not null
                                    && (vb0WorkRes.Contains(rhs) || vb2WorkRes.Contains(rhs))
                                    && !copiedInBranch.Contains(rhs))
                                {
                                    dirtyCachedWorkRes.Add(rhs);
                                }
                            }
                        }
                    }
                }

                // Emit RWBuffer<uint> work buffers: persistent for dirty-cached buffers, transient command_list for per-frame scratch.
                var emittedWorkBuffers = new List<IniSectionNode>();
                var allWorkRes = new HashSet<string>(vb0WorkRes, StringComparer.OrdinalIgnoreCase);
                allWorkRes.UnionWith(vb2WorkRes);
                var vb0WorkFormat = usesFloat32WorkBuf ? "R32_FLOAT" : "R32_UINT";
                foreach (var wr in vb0WorkRes.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    var stmts = new List<IniStmtNode>
                    {
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "type", "RWBuffer", CleanTargetExpr: "RWBuffer"),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "format", vb0WorkFormat, CleanTargetExpr: vb0WorkFormat),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "array", (vertexCount * 10).ToString(), CleanTargetExpr: (vertexCount * 10).ToString())
                    };
                    if (!dirtyCachedWorkRes.Contains(wr))
                    {
                        stmts.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "compute_scope", "command_list", CleanTargetExpr: "command_list"));
                        stmts.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "compute_full_write", "1", CleanTargetExpr: "1"));
                    }
                    emittedWorkBuffers.Add(new IniSectionNode(wr, IniSectionKind.Resource, 0, 0, stmts));
                }
                foreach (var wr in vb2WorkRes.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    var stmts = new List<IniStmtNode>
                    {
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "type", "RWBuffer", CleanTargetExpr: "RWBuffer"),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "format", "R32_UINT", CleanTargetExpr: "R32_UINT"),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "array", (vertexCount * 8).ToString(), CleanTargetExpr: (vertexCount * 8).ToString())
                    };
                    if (!dirtyCachedWorkRes.Contains(wr))
                    {
                        stmts.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "compute_scope", "command_list", CleanTargetExpr: "command_list"));
                        stmts.Add(new IniAssignmentStmt(0, IniStmtPhase.Normal, "compute_full_write", "1", CleanTargetExpr: "1"));
                    }
                    emittedWorkBuffers.Add(new IniSectionNode(wr, IniSectionKind.Resource, 0, 0, stmts));
                }

                var posBytes = posNode.VfsByteLength;
                var blendBytes = blendNode.VfsByteLength;

                // Lower `ResourceWork = copy <src>` into an explicit `generic_copy_u32_dx12.cso` dispatch.
                // DX12 runtime `copy` (`RecordBufferSnapshot(..., copyDesc=false)`) allocates a non-UAV snapshot
                // (`writableRegionRef = false`) in `session.snapshots`, which causes any subsequent `cs-uN = ResourceWork`
                // morph shader to fail with `status=binding_unavailable,kind=1`. Copying via compute directly into the
                // persistent/command_list `RWBuffer<uint>` guarantees UAV writability across all runtime versions.
                var copyShaderCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                string GetOrCreateU32CopyShader(string srcRes, string dstRes)
                {
                    var key = $"{srcRes}->{dstRes}";
                    if (copyShaderCache.TryGetValue(key, out var existing)) return existing;
                    var copyIdx = copyShaderCache.Count + 1;
                    var isF32Copy = usesFloat32WorkBuf && vb0WorkRes.Contains(dstRes);
                    var csName = isF32Copy
                        ? $"CustomShader_V4_CopyF32_{safeStem}_{streamIdx}_{copyIdx}"
                        : $"CustomShader_V4_CopyU32_{safeStem}_{streamIdx}_{copyIdx}";
                    var copyCso = isF32Copy ? @"shaders\generic_copy_f32_dx12.cso" : @"shaders\generic_copy_u32_dx12.cso";
                    var groups = isF32Copy
                        ? Math.Max(1, (vertexCount + 63) / 64)
                        : Math.Max(1, ((vb0WorkRes.Contains(dstRes) ? vertexCount * 10 : vertexCount * 8) + 255) / 256);
                    var csStmts = new List<IniStmtNode>
                    {
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "cs", copyCso, CleanTargetExpr: copyCso),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "cs-t0", srcRes, CleanTargetExpr: srcRes),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "cs-u0", dstRes, CleanTargetExpr: dstRes),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "dispatch", $"{groups}, 1, 1", CleanTargetExpr: $"{groups}, 1, 1"),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "cs-u0", "null", CleanTargetExpr: "null"),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "cs-t0", "null", CleanTargetExpr: "null")
                    };
                    emittedShaders.Add(new IniSectionNode(csName, IniSectionKind.CustomShader, 0, 0, csStmts));
                    copyShaderCache[key] = csName;
                    return csName;
                }

                // Clone and rewrite participating helper CommandLists to operate on Vb0Cur/Vb2Cur aliases.
                var emittedHelpers = new List<IniSectionNode>();
                var helperCmdMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var cmdName in allCmdNames)
                {
                    helperCmdMap[cmdName] = $"{cmdName}_V4PreSkin";
                }
                foreach (var cmdName in allCmdNames.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    var foundCmd = meg.FindSection(cmdName);
                    if (foundCmd is null) continue;
                    var rewritten = RewriteVbStreamStatements(
                        foundCmd.Value.Section.Statements,
                        basePosRes,
                        baseBlendRes,
                        vb0U32Base,
                        vb2U32Base,
                        vb0CurAlias,
                        vb2CurAlias,
                        allWorkRes,
                        helperCmdMap,
                        posBytes,
                        blendBytes,
                        replaceDrawWithMarker: false,
                        requiredExtras,
                        GetOrCreateU32CopyShader);
                    emittedHelpers.Add(new IniSectionNode(helperCmdMap[cmdName], IniSectionKind.CommandList, 0, 0, rewritten));
                }

                // Rewrite hoisted PreSkin driver statements: init Vb0Cur/Vb2Cur -> pre-DT1 -> DT1 (draw -> __PB_PRESKIN_STREAM__).
                var preSkinDriver = new List<IniStmtNode>
                {
                    new IniAssignmentStmt(0, IniStmtPhase.Normal, vb0CurAlias, $"ref {vb0U32Base}", IniBindModifier.Ref, CleanTargetExpr: vb0U32Base),
                    new IniAssignmentStmt(0, IniStmtPhase.Normal, vb2CurAlias, $"ref {vb2U32Base}", IniBindModifier.Ref, CleanTargetExpr: vb2U32Base)
                };
                preSkinDriver.AddRange(RewriteVbStreamStatements(
                    preDt1Stmts,
                    basePosRes,
                    baseBlendRes,
                    vb0U32Base,
                    vb2U32Base,
                    vb0CurAlias,
                    vb2CurAlias,
                    allWorkRes,
                    helperCmdMap,
                    posBytes,
                    blendBytes,
                    replaceDrawWithMarker: false,
                    requiredExtras,
                    GetOrCreateU32CopyShader));
                preSkinDriver.AddRange(RewriteVbStreamStatements(
                    dt1Branch.Body,
                    basePosRes,
                    baseBlendRes,
                    vb0U32Base,
                    vb2U32Base,
                    vb0CurAlias,
                    vb2CurAlias,
                    allWorkRes,
                    helperCmdMap,
                    posBytes,
                    blendBytes,
                    replaceDrawWithMarker: true,
                    requiredExtras,
                    GetOrCreateU32CopyShader));

                // Normalize the original VB TextureOverride section to clean static (vb0, vb2, draw) for downstream profile matching!
                var cleanDt1Body = new List<IniStmtNode>
                {
                    new IniAssignmentStmt(dt1Branch.LineNumber, IniStmtPhase.Normal, "vb0", $"ref {basePosRes}", IniBindModifier.Ref, CleanTargetExpr: basePosRes),
                    new IniAssignmentStmt(dt1Branch.LineNumber, IniStmtPhase.Normal, "vb2", $"ref {baseBlendRes}", IniBindModifier.Ref, CleanTargetExpr: baseBlendRes)
                };
                foreach (var ds in dt1Branch.Body.OfType<IniDrawStmt>())
                {
                    cleanDt1Body.Add(ds);
                }

                // Keep top-level hash/handling/match_priority plus clean if-chain (strip pre-DT1 run = CommandList<vb2_patch>).
                var normalizedVbStmts = new List<IniStmtNode>();
                foreach (var st in sec.Statements)
                {
                    if (ReferenceEquals(st, dt1IfChain))
                    {
                        normalizedVbStmts.Add(dt1IfChain with
                        {
                            Branches = dt1IfChain.Branches.Select(b =>
                                ReferenceEquals(b, dt1Branch) ? b with { Body = cleanDt1Body } : b).ToList()
                        });
                    }
                    else if (st is IniRunStmt r && allCmdNames.Contains(r.TargetSection.Trim()))
                    {
                        continue;
                    }
                    else
                    {
                        normalizedVbStmts.Add(st);
                    }
                }
                meg.ReplaceSectionStatements(sec.Name, normalizedVbStmts);

                foreach (var csName in activeMorphNames)
                {
                    meg.PrunedSectionNames.Add(csName);
                    consumedSections.Add(csName);
                }
                foreach (var cmdName in allCmdNames)
                {
                    var stillReferencedOutsideVb = meg.Documents
                        .SelectMany(d => d.Sections)
                        .Any(s => !s.Name.Equals(sec.Name, StringComparison.OrdinalIgnoreCase)
                                  && !allCmdNames.Contains(s.Name)
                                  && !meg.PrunedSectionNames.Contains(s.Name)
                                  && !consumedSections.Contains(s.Name)
                                  && EnumerateRunStmtsRecursive(s.Statements).Any(r => r.TargetSection.Trim().Equals(cmdName, StringComparison.OrdinalIgnoreCase)));
                    if (!stillReferencedOutsideVb)
                    {
                        meg.PrunedSectionNames.Add(cmdName);
                        consumedSections.Add(cmdName);
                    }
                }

                // Resolve optional texcoord resource (`vb1`) if referenced inside sibling branches.
                string? tcRes = null;
                foreach (var ic in sec.Statements.OfType<IniIfChainStmt>())
                {
                    foreach (var br in ic.Branches)
                    {
                        if (ReferenceEquals(br, dt1Branch)) continue;
                        var tcs = new List<string>();
                        CollectVbBindingsRecursive(br.Body, [], tcs, [], [], new Dictionary<string, (ClassifiedCustomShaderInfo, IniDocumentNode, IniSectionNode)>());
                        tcRes ??= tcs.FirstOrDefault();
                    }
                }

                meg.VbStreamPreSkinChainsByVbHash[dx11Hash] = new V4VbStreamPreSkinChain(
                    VbSectionName: sec.Name,
                    VbDx11Hash: dx11Hash,
                    SafeStem: safeStem,
                    BasePositionResource: basePosRes,
                    BasePositionVfsPath: posNode.ResolvedVfsPath,
                    BaseBlendResource: baseBlendRes,
                    BaseBlendVfsPath: blendNode.ResolvedVfsPath,
                    TexcoordResource: tcRes,
                    VertexCount: vertexCount,
                    Vb0CurAliasName: vb0CurAlias,
                    Vb2CurAliasName: vb2CurAlias,
                    Vb0U32BaseResourceName: vb0U32Base,
                    Vb2U32BaseResourceName: vb2U32Base,
                    ModifiesVb0: vb0WorkRes.Count > 0,
                    ModifiesVb2: vb2WorkRes.Count > 0,
                    ShaderSectionNames: activeMorphNames,
                    EmittedWorkBufferSections: emittedWorkBuffers,
                    EmittedShaderSections: emittedShaders,
                    EmittedHelperCommandLists: emittedHelpers,
                    PreSkinDriverStatements: preSkinDriver,
                    RequiredExtraResources: requiredExtras.ToList(),
                    IsAlreadyCustomSkinned: isAlreadyCustomSkinned,
                    UsesFloat32WorkBuffer: usesFloat32WorkBuf);

                meg.Diagnostics.AddInfo(
                    "V4_VB_STREAM_PRESKIN_HOISTED",
                    nameof(PreSkinChainBuilder),
                    sec.Name,
                    $"已将 {activeMorphNames.Count} 个 vb0/vb2 顶点/权重计算着色器（含滑块插值与 LVD 状态表补丁）编译为 SM6 DXIL 并完整提升至 DX12 原生 PreSkin 管线。");
            }
        }

        if (consumedSections.Count > 0)
        {
            meg.RemoveSectionsWhere(s => consumedSections.Contains(s.Name));
        }
    }

    private static void CollectCallsRecursive(
        ModExecutionGraph meg,
        IReadOnlyList<IniStmtNode> stmts,
        HashSet<string> cmdNames,
        HashSet<string> csNames)
    {
        foreach (var r in EnumerateRunStmtsRecursive(stmts))
        {
            var tgt = r.TargetSection.Trim();
            if (tgt.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase))
            {
                csNames.Add(tgt);
            }
            else if (tgt.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase) && cmdNames.Add(tgt))
            {
                var found = meg.FindSection(tgt);
                if (found is { Section.Kind: IniSectionKind.CommandList } f)
                {
                    CollectCallsRecursive(meg, f.Section.Statements, cmdNames, csNames);
                }
            }
        }
    }

    private static void ResolveStaticBaseVbResources(
        ModExecutionGraph meg,
        IniStmtNode stmt,
        ref string? basePosRes,
        ref string? baseBlendRes,
        HashSet<string> visitedCmds)
    {
        ResolveStaticBaseVbResources(meg, [stmt], ref basePosRes, ref baseBlendRes, visitedCmds);
    }

    private static void ResolveStaticBaseVbResources(
        ModExecutionGraph meg,
        IReadOnlyList<IniStmtNode> stmts,
        ref string? basePosRes,
        ref string? baseBlendRes,
        HashSet<string> visitedCmds)
    {
        foreach (var st in stmts)
        {
            if (st is IniAssignmentStmt a)
            {
                var lhs = a.LeftTarget.Trim();
                var rhs = CleanResourceToken(a.CleanTargetExpr ?? a.RightRawValue);
                if (rhs is not null && meg.Resources.TryGetValue(rhs, out var rn) && rn.ResolvedVfsPath is not null)
                {
                    if (lhs.Equals("vb0", StringComparison.OrdinalIgnoreCase) && basePosRes is null && rn.VfsByteLength % 40 == 0)
                    {
                        basePosRes = rhs;
                    }
                    else if (lhs.Equals("vb2", StringComparison.OrdinalIgnoreCase) && baseBlendRes is null && rn.VfsByteLength % 32 == 0)
                    {
                        baseBlendRes = rhs;
                    }
                }
            }
            else if (st is IniRunStmt r && r.TargetSection.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase) && visitedCmds.Add(r.TargetSection))
            {
                var found = meg.FindSection(r.TargetSection);
                if (found is { Section.Kind: IniSectionKind.CommandList } f)
                {
                    ResolveStaticBaseVbResources(meg, f.Section.Statements, ref basePosRes, ref baseBlendRes, visitedCmds);
                }
            }
            else if (st is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    ResolveStaticBaseVbResources(meg, br.Body, ref basePosRes, ref baseBlendRes, visitedCmds);
                }
            }
        }
    }

    private static List<IniStmtNode> RewriteVbStreamStatements(
        IReadOnlyList<IniStmtNode> stmts,
        string basePosRes,
        string baseBlendRes,
        string vb0U32Base,
        string vb2U32Base,
        string vb0CurAlias,
        string vb2CurAlias,
        HashSet<string> workResources,
        Dictionary<string, string> helperCmdMap,
        long posBytes,
        long blendBytes,
        bool replaceDrawWithMarker,
        HashSet<string> requiredExtras,
        Func<string, string, string> getOrCreateCopyShader)
    {
        var output = new List<IniStmtNode>(stmts.Count);
        foreach (var st in stmts)
        {
            switch (st)
            {
                case IniDrawStmt when replaceDrawWithMarker:
                    output.Add(new IniRunStmt(st.LineNumber, IniStmtPhase.Normal, "__PB_PRESKIN_STREAM__"));
                    break;

                case IniRunStmt r:
                {
                    var tgt = r.TargetSection.Trim();
                    var mapped = helperCmdMap.TryGetValue(tgt, out var newName) ? newName : tgt;
                    output.Add(r with { TargetSection = mapped });
                    break;
                }

                case IniAssignmentStmt a:
                {
                    var lhs = a.LeftTarget.Trim();
                    var rawRhs = a.RightRawValue.Trim();

                    // Never emit DX11 `handling = skip` inside `cs_preskin_command_list` compute schedules.
                    if (lhs.Equals("handling", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    // Drop `ResourceWork = null` right before `copy` so DX12 reuses persistent RWBuffer UAVs.
                    if (workResources.Contains(lhs) && rawRhs.Equals("null", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    // Rewrite `vb0` / `vb2` LHS to Vb0Cur / Vb2Cur aliases.
                    var newLhs = lhs.Equals("vb0", StringComparison.OrdinalIgnoreCase)
                        ? vb0CurAlias
                        : (lhs.Equals("vb2", StringComparison.OrdinalIgnoreCase) ? vb2CurAlias : lhs);

                    // Rewrite RHS references to vb0/vb2 and base static resources.
                    var newRawRhs = RewriteVbTokensInExpr(rawRhs, basePosRes, baseBlendRes, vb0U32Base, vb2U32Base, vb0CurAlias, vb2CurAlias, workResources, posBytes, blendBytes);
                    var newClean = a.CleanTargetExpr is null
                        ? null
                        : RewriteVbTokensInExpr(a.CleanTargetExpr, basePosRes, baseBlendRes, vb0U32Base, vb2U32Base, vb0CurAlias, vb2CurAlias, workResources, posBytes, blendBytes);

                    // Always bind `ref` for `Vb0Cur` / `Vb2Cur` alias updates (avoids unintended copy of entire VB).
                    var newMod = a.Modifier;
                    if ((newLhs.Equals(vb0CurAlias, StringComparison.OrdinalIgnoreCase) || newLhs.Equals(vb2CurAlias, StringComparison.OrdinalIgnoreCase))
                        && newMod == IniBindModifier.Direct
                        && !newRawRhs.Equals("null", StringComparison.OrdinalIgnoreCase))
                    {
                        newRawRhs = $"ref {newRawRhs}";
                        newMod = IniBindModifier.Ref;
                    }

                    // Track any non-work Resource aliases referenced (e.g. save/restore backup slots).
                    foreach (Match rm in Regex.Matches(newLhs + " " + newRawRhs, @"\b(Resource[A-Za-z0-9_\\]+)\b"))
                    {
                        var tok = rm.Groups[1].Value;
                        if (!workResources.Contains(tok)
                            && !tok.Equals(vb0CurAlias, StringComparison.OrdinalIgnoreCase)
                            && !tok.Equals(vb2CurAlias, StringComparison.OrdinalIgnoreCase)
                            && !tok.Equals(vb0U32Base, StringComparison.OrdinalIgnoreCase)
                            && !tok.Equals(vb2U32Base, StringComparison.OrdinalIgnoreCase))
                        {
                            requiredExtras.Add(tok);
                        }
                    }

                    // Lower `ResourceWork = copy <src>` into an explicit U32 compute copy so DX12 keeps the
                    // destination as a UAV-writable RWBuffer instead of a non-UAV session copy snapshot.
                    if (workResources.Contains(newLhs) && newMod == IniBindModifier.Copy)
                    {
                        var srcToken = CleanResourceToken(newClean ?? newRawRhs);
                        if (!string.IsNullOrEmpty(srcToken))
                        {
                            if (!srcToken.Equals(newLhs, StringComparison.OrdinalIgnoreCase))
                            {
                                var copyCsName = getOrCreateCopyShader(srcToken, newLhs);
                                output.Add(new IniRunStmt(a.LineNumber, IniStmtPhase.Normal, copyCsName));
                            }
                            break;
                        }
                    }

                    output.Add(a with { LeftTarget = newLhs, RightRawValue = newRawRhs, Modifier = newMod, CleanTargetExpr = newClean });
                    break;
                }

                case IniIfChainStmt ic:
                {
                    var newBranches = new List<IniIfBranch>(ic.Branches.Count);
                    foreach (var br in ic.Branches)
                    {
                        var newCond = br.ConditionRaw is null
                            ? null
                            : RewriteVbTokensInExpr(br.ConditionRaw, basePosRes, baseBlendRes, vb0U32Base, vb2U32Base, vb0CurAlias, vb2CurAlias, workResources, posBytes, blendBytes);
                        if (newCond is not null && Regex.IsMatch(newCond.Trim(), @"^(?:0|\(0\))(?:\s*\|\|\s*(?:0|\(0\)))*$", RegexOptions.IgnoreCase))
                        {
                            continue;
                        }
                        var newBody = RewriteVbStreamStatements(
                            br.Body,
                            basePosRes,
                            baseBlendRes,
                            vb0U32Base,
                            vb2U32Base,
                            vb0CurAlias,
                            vb2CurAlias,
                            workResources,
                            helperCmdMap,
                            posBytes,
                            blendBytes,
                            replaceDrawWithMarker,
                            requiredExtras,
                            getOrCreateCopyShader);
                        if (br.ConditionRaw is not null)
                        {
                            foreach (Match rm in Regex.Matches(newCond ?? string.Empty, @"\b(Resource[A-Za-z0-9_\\]+)\b"))
                            {
                                var tok = rm.Groups[1].Value;
                                if (!workResources.Contains(tok)
                                    && !tok.Equals(vb0CurAlias, StringComparison.OrdinalIgnoreCase)
                                    && !tok.Equals(vb2CurAlias, StringComparison.OrdinalIgnoreCase)
                                    && !tok.Equals(vb0U32Base, StringComparison.OrdinalIgnoreCase)
                                    && !tok.Equals(vb2U32Base, StringComparison.OrdinalIgnoreCase))
                                {
                                    requiredExtras.Add(tok);
                                }
                            }
                        }
                        newBranches.Add(br with { ConditionRaw = newCond, Body = newBody });
                    }
                    if (newBranches.Count > 0)
                    {
                        output.Add(ic with { Branches = newBranches });
                    }
                    break;
                }

                default:
                    output.Add(st);
                    break;
            }
        }
        return output;
    }

    private static string RewriteVbTokensInExpr(
        string expr,
        string basePosRes,
        string baseBlendRes,
        string vb0U32Base,
        string vb2U32Base,
        string vb0CurAlias,
        string vb2CurAlias,
        HashSet<string> workResources,
        long posBytes,
        long blendBytes)
    {
        var s = expr;
        // Neutralize DX11-only buffer metadata guards against exact known static byte sizes/strides/zero-offset.
        s = Regex.Replace(s, @"\b(?:vb0|vb2)->Offset\s*==\s*0\b", "1", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\b(?:vb0|Resource[A-Za-z0-9_\\]+)->Stride\s*==\s*40\b", "1", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\b(?:vb0|Resource[A-Za-z0-9_\\]+)->Stride\s*!=\s*40\b", "0", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\b(?:vb2|Resource[A-Za-z0-9_\\]+)->Stride\s*==\s*32\b", "1", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\b(?:vb2|Resource[A-Za-z0-9_\\]+)->Stride\s*!=\s*32\b", "0", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, $@"\b(?:vb0|Resource[A-Za-z0-9_\\]+)->Size\s*==\s*{posBytes}\b", "1", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, $@"\b(?:vb0|Resource[A-Za-z0-9_\\]+)->Size\s*!=\s*{posBytes}\b", "0", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, $@"\b(?:vb2|Resource[A-Za-z0-9_\\]+)->Size\s*==\s*{blendBytes}\b", "1", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, $@"\b(?:vb2|Resource[A-Za-z0-9_\\]+)->Size\s*!=\s*{blendBytes}\b", "0", RegexOptions.IgnoreCase);

        // Replace `@ResourceWork` presence checks (our persistent RWBuffer work buffers are always allocated).
        foreach (var wr in workResources)
        {
            s = Regex.Replace(s, $@"@{Regex.Escape(wr)}\b", "1", RegexOptions.IgnoreCase);
        }

        // Replace base static buffer tokens with typed R32_UINT clones so RWBuffer<uint> copies match format cleanly.
        s = Regex.Replace(s, $@"\b{Regex.Escape(basePosRes)}\b", vb0U32Base, RegexOptions.IgnoreCase);
        s = Regex.Replace(s, $@"\b{Regex.Escape(baseBlendRes)}\b", vb2U32Base, RegexOptions.IgnoreCase);

        // Replace remaining standalone vb0/vb2 tokens with Vb0Cur/Vb2Cur aliases.
        s = Regex.Replace(s, @"\bvb0\b", vb0CurAlias, RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\bvb2\b", vb2CurAlias, RegexOptions.IgnoreCase);
        return s;
    }

    private static bool IsIdentityBone0PlaceholderBlendBuffer(ModSourceVfs vfs, string blendVfsPath)
    {
        if (!vfs.HasBytes(blendVfsPath)) return false;
        var bytes = vfs.ReadBytes(blendVfsPath);
        if (bytes.Length < 32 || bytes.Length % 32 != 0) return false;
        var sawNonZeroWeight = false;
        for (var off = 0; off + 32 <= bytes.Length; off += 32)
        {
            for (var k = 0; k < 4; k++)
            {
                var w = BitConverter.ToSingle(bytes, off + k * 4);
                var b = BitConverter.ToUInt32(bytes, off + 16 + k * 4);
                if (w > 1e-6f)
                {
                    sawNonZeroWeight = true;
                    if (b != 0u) return false;
                }
            }
        }
        return sawNonZeroWeight;
    }

    private static void DiscoverAndHoistMultiPartSkeletonAssemblyChains(ModExecutionGraph meg)
    {
        var assembleShaders = meg.ClassifiedShaders.Values
            .Where(s => !meg.PrunedSectionNames.Contains(s.SectionName)
                        && s.Category == HlslSemanticCategory.BonePaletteAssembleCompute
                        && s.Sm6CompileSucceeded)
            .ToList();
        if (assembleShaders.Count == 0)
        {
            return;
        }

        var mergedLbsShaderNames = meg.ClassifiedShaders.Values
            .Where(s => !meg.PrunedSectionNames.Contains(s.SectionName)
                        && s.Category == HlslSemanticCategory.MergedSkeletonLbsCompute)
            .Select(s => s.SectionName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (mergedLbsShaderNames.Count == 0)
        {
            return;
        }

        // Index VB/Blend [TextureOverride] sections by `copy vs-t0` target resource and by `vb2` Blend resource.
        var captureVbByBoneRes = new Dictionary<string, (string SectionName, string Dx11Hash)>(StringComparer.OrdinalIgnoreCase);
        var vbByBlendRes = new Dictionary<string, (string SectionName, string Dx11Hash)>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind != IniSectionKind.TextureOverride || meg.PrunedSectionNames.Contains(sec.Name))
                {
                    continue;
                }
                var props = CollectTopLevelProperties(sec.Statements);
                if (!props.TryGetValue("hash", out var hash) || string.IsNullOrWhiteSpace(hash)) continue;
                if (props.ContainsKey("ib") || props.ContainsKey("match_first_index") || props.ContainsKey("match_index_count")) continue;
                hash = hash.Trim().ToLowerInvariant();

                foreach (var a in EnumerateAllAssignments(sec.Statements))
                {
                    if (a.Phase == IniStmtPhase.Post) continue;
                    var lhs = a.LeftTarget.Trim();
                    var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                        && rhs.Equals("vs-t0", StringComparison.OrdinalIgnoreCase))
                    {
                        captureVbByBoneRes.TryAdd(lhs, (sec.Name, hash));
                    }
                    else if (lhs.Equals("vb2", StringComparison.OrdinalIgnoreCase)
                             && rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                    {
                        vbByBlendRes.TryAdd(rhs, (sec.Name, hash));
                    }
                }
            }
        }

        var vsT0Captured = meg.FlowContext.VsT0CapturedResources ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var chainIdx = 0;

        foreach (var assembleInfo in assembleShaders)
        {
            var foundAssemble = meg.FindSection(assembleInfo.SectionName);
            if (foundAssemble is null) continue;

            var csAssign = foundAssemble.Value.Section.Statements
                .OfType<IniAssignmentStmt>()
                .FirstOrDefault(a => a.LeftTarget.Equals("cs", StringComparison.OrdinalIgnoreCase));
            if (csAssign is null) continue;

            var rawCsPath = (csAssign.CleanTargetExpr ?? csAssign.RightRawValue).Trim();
            var chainId = $"sa{chainIdx}";
            var compiledRel = meg.TryPrecompileShaderToSm6Cso(
                foundAssemble.Value.Doc.BaseDirPosix,
                rawCsPath,
                HlslStageKind.Compute,
                $"v4_cs_{chainId}_assemble");
            if (compiledRel is null)
            {
                continue;
            }

            // Collect effective cs-t* and cs-u* bindings from the shader section and its caller CommandLists.
            var slotResources = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in EnumeratePreDispatchAssignments(foundAssemble.Value.Section.Statements))
            {
                var lhs = a.LeftTarget.Trim().ToLowerInvariant();
                if (lhs.StartsWith("cs-t", StringComparison.Ordinal) || lhs.StartsWith("cs-u", StringComparison.Ordinal))
                {
                    var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (!rhs.Equals("null", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!slotResources.TryGetValue(lhs, out var set))
                        {
                            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            slotResources[lhs] = set;
                        }
                        set.Add(rhs);
                    }
                }
            }

            var assembleCallerCmds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var doc in meg.Documents)
            {
                foreach (var sec in doc.Sections)
                {
                    if (sec.Kind != IniSectionKind.CommandList || meg.PrunedSectionNames.Contains(sec.Name)) continue;
                    if (!EnumerateRunStmtsRecursive(sec.Statements).Any(r =>
                            r.TargetSection.Equals(assembleInfo.SectionName, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    assembleCallerCmds.Add(sec.Name);
                    foreach (var a in EnumerateAllAssignments(sec.Statements))
                    {
                        if (a.Phase == IniStmtPhase.Post) continue;
                        var lhs = a.LeftTarget.Trim().ToLowerInvariant();
                        if (lhs.StartsWith("cs-t", StringComparison.Ordinal) || lhs.StartsWith("cs-u", StringComparison.Ordinal))
                        {
                            var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                            if (!rhs.Equals("null", StringComparison.OrdinalIgnoreCase))
                            {
                                if (!slotResources.TryGetValue(lhs, out var set))
                                {
                                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                    slotResources[lhs] = set;
                                }
                                set.Add(rhs);
                            }
                        }
                    }
                }
            }

            // Build ordered capture sources from cs-t* slots referencing vs-t0-captured resources.
            var captureSources = new List<V4SkeletonCaptureSource>();
            var seenVbHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in slotResources
                         .Where(kv => kv.Key.StartsWith("cs-t", StringComparison.Ordinal) && int.TryParse(kv.Key[4..], out _))
                         .OrderBy(kv => int.Parse(kv.Key[4..])))
            {
                var slotNum = int.Parse(kv.Key[4..]);
                foreach (var boneRes in kv.Value)
                {
                    if (!vsT0Captured.Contains(boneRes)) continue;
                    if (!captureVbByBoneRes.TryGetValue(boneRes, out var capVb)) continue;
                    if (seenVbHashes.Add(capVb.Dx11Hash))
                    {
                        captureSources.Add(new V4SkeletonCaptureSource(capVb.SectionName, capVb.Dx11Hash, boneRes, slotNum));
                    }
                }
            }

            var mergedBoneRes = slotResources
                .Where(kv => kv.Key.StartsWith("cs-u", StringComparison.Ordinal))
                .SelectMany(kv => kv.Value)
                .FirstOrDefault(r => r.StartsWith("Resource", StringComparison.OrdinalIgnoreCase));

            if (captureSources.Count < 2 || string.IsNullOrWhiteSpace(mergedBoneRes))
            {
                continue;
            }

            var mergedDispatchX = 0;
            if (meg.Resources.TryGetValue(mergedBoneRes, out var mergedResNode)
                && mergedResNode.Properties.TryGetValue("array", out var arrStr)
                && int.TryParse(arrStr.Trim(), out var arrCount)
                && arrCount > 0)
            {
                mergedDispatchX = (arrCount + 63) / 64;
            }

            // Discover all CommandLists invoking a MergedSkeletonLbsCompute shader with mergedBoneRes.
            var lbsTargets = new List<V4MergedLbsTarget>();
            var lbsCallerCmds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var usedLbsShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var doc in meg.Documents)
            {
                foreach (var sec in doc.Sections)
                {
                    if (sec.Kind != IniSectionKind.CommandList || meg.PrunedSectionNames.Contains(sec.Name)) continue;
                    var calledLbs = EnumerateRunStmtsRecursive(sec.Statements)
                        .Select(r => r.TargetSection)
                        .FirstOrDefault(mergedLbsShaderNames.Contains);
                    if (calledLbs is null) continue;

                    var boundT = new List<(int Slot, string Res)>();
                    string? boundU = null;
                    foreach (var a in EnumerateAllAssignments(sec.Statements))
                    {
                        if (a.Phase == IniStmtPhase.Post) continue;
                        var lhs = a.LeftTarget.Trim().ToLowerInvariant();
                        var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                        if (rhs.Equals("null", StringComparison.OrdinalIgnoreCase)
                            || !rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        if (lhs.StartsWith("cs-t", StringComparison.Ordinal) && int.TryParse(lhs[4..], out var tSlot) && tSlot != 120)
                        {
                            boundT.Add((tSlot, rhs));
                        }
                        else if (lhs.StartsWith("cs-u", StringComparison.Ordinal) && boundU is null)
                        {
                            boundU = rhs;
                        }
                    }

                    if (!boundT.Any(x => x.Res.Equals(mergedBoneRes, StringComparison.OrdinalIgnoreCase))
                        || string.IsNullOrWhiteSpace(boundU))
                    {
                        continue;
                    }

                    var otherInputs = boundT
                        .Where(x => !x.Res.Equals(mergedBoneRes, StringComparison.OrdinalIgnoreCase))
                        .OrderBy(x => x.Slot)
                        .Select(x => x.Res)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    string? blendRes = otherInputs.FirstOrDefault(vbByBlendRes.ContainsKey);
                    string? posRes = otherInputs.FirstOrDefault(r => !r.Equals(blendRes, StringComparison.OrdinalIgnoreCase));
                    if (blendRes is null || posRes is null || !vbByBlendRes.TryGetValue(blendRes, out var targetVb))
                    {
                        continue;
                    }

                    lbsCallerCmds.Add(sec.Name);
                    usedLbsShaders.Add(calledLbs);
                    lbsTargets.Add(new V4MergedLbsTarget(
                        targetVb.SectionName,
                        targetVb.Dx11Hash,
                        sec.Name,
                        posRes,
                        blendRes,
                        boundU));
                }
            }

            // Also support direct [CustomShader] MergedSkeletonLbsCompute sections with in-section cs-t*/cs-u* bindings
            // (invoked directly from [TextureOverride] without an intermediate wrapper [CommandList]).
            foreach (var lbsName in mergedLbsShaderNames)
            {
                if (usedLbsShaders.Contains(lbsName)) continue;
                var foundLbs = meg.FindSection(lbsName);
                if (foundLbs is null) continue;

                var boundT = new List<(int Slot, string Res)>();
                string? boundU = null;
                foreach (var a in EnumeratePreDispatchAssignments(foundLbs.Value.Section.Statements))
                {
                    var lhs = a.LeftTarget.Trim().ToLowerInvariant();
                    var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (rhs.Equals("null", StringComparison.OrdinalIgnoreCase)
                        || !rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (lhs.StartsWith("cs-t", StringComparison.Ordinal) && int.TryParse(lhs[4..], out var tSlot) && tSlot != 120)
                    {
                        boundT.Add((tSlot, rhs));
                    }
                    else if (lhs.StartsWith("cs-u", StringComparison.Ordinal) && boundU is null)
                    {
                        boundU = rhs;
                    }
                }

                if (!boundT.Any(x => x.Res.Equals(mergedBoneRes, StringComparison.OrdinalIgnoreCase))
                    || string.IsNullOrWhiteSpace(boundU))
                {
                    continue;
                }

                var otherInputs = boundT
                    .Where(x => !x.Res.Equals(mergedBoneRes, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(x => x.Slot)
                    .Select(x => x.Res)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                string? blendRes = otherInputs.FirstOrDefault(vbByBlendRes.ContainsKey);
                string? posRes = otherInputs.FirstOrDefault(r => !r.Equals(blendRes, StringComparison.OrdinalIgnoreCase));
                if (blendRes is null || posRes is null || !vbByBlendRes.TryGetValue(blendRes, out var targetVb))
                {
                    continue;
                }

                usedLbsShaders.Add(lbsName);
                lbsTargets.Add(new V4MergedLbsTarget(
                    targetVb.SectionName,
                    targetVb.Dx11Hash,
                    lbsName,
                    posRes,
                    blendRes,
                    boundU));
            }

            if (lbsTargets.Count == 0)
            {
                continue;
            }

            var hoistedSections = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { assembleInfo.SectionName };
            hoistedSections.UnionWith(assembleCallerCmds);
            hoistedSections.UnionWith(usedLbsShaders);
            hoistedSections.UnionWith(lbsCallerCmds);

            meg.MultiPartSkeletonAssemblyChains.Add(new V4MultiPartSkeletonAssemblyChain(
                chainId,
                assembleInfo.SectionName,
                compiledRel,
                mergedBoneRes,
                mergedDispatchX,
                captureSources,
                lbsTargets,
                hoistedSections.ToList()));
            chainIdx++;

            // Normalize target VB [TextureOverride] sections so Dx11ModFrontend sees complete (vb0, vb2) pairs,
            // and strip DX11 `Resource* = copy vs-t0` captures from source VB sections.
            var boneResSet = captureSources.Select(s => s.TargetBoneResource).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var cap in captureSources)
            {
                var foundVb = meg.FindSection(cap.VbSectionName);
                if (foundVb is null) continue;
                var stripped = StripVsT0CapturesRecursive(foundVb.Value.Section.Statements, boneResSet);
                meg.ReplaceSectionStatements(cap.VbSectionName, stripped);
            }

            foreach (var target in lbsTargets)
            {
                var foundVb = meg.FindSection(target.VbSectionName);
                if (foundVb is null) continue;
                var hasFileBackedVb0 = EnumerateAllAssignments(foundVb.Value.Section.Statements).Any(a =>
                    a.Phase != IniStmtPhase.Post
                    && a.LeftTarget.Equals("vb0", StringComparison.OrdinalIgnoreCase)
                    && meg.Resources.TryGetValue((a.CleanTargetExpr ?? a.RightRawValue).Trim(), out var r)
                    && r.ResolvedVfsPath is not null);
                if (!hasFileBackedVb0)
                {
                    var updated = InjectVb0IntoDrawType1OrTop(foundVb.Value.Section.Statements, foundVb.Value.Section.StartLine, target.InputPosResource);
                    meg.ReplaceSectionStatements(target.VbSectionName, updated);
                }
            }

            // Strip hoisted sections and all `run = <hoisted>` calls from 3D Draw / CommandLists.
            foreach (var h in hoistedSections)
            {
                meg.PrunedSectionNames.Add(h);
            }
            meg.RemoveSectionsWhere(s => hoistedSections.Contains(s.Name));

            foreach (var doc in meg.Documents.ToList())
            {
                foreach (var sec in doc.Sections.ToList())
                {
                    if (sec.RawPayloadBody is not null || sec.Kind is IniSectionKind.Resource or IniSectionKind.Constants or IniSectionKind.Key)
                    {
                        continue;
                    }
                    var cleaned = sec.Statements;
                    var modified = false;
                    foreach (var h in hoistedSections)
                    {
                        var next = StripRunTargetRecursive(cleaned, h);
                        if (next.Count != cleaned.Count || !ReferenceEquals(next, cleaned))
                        {
                            cleaned = next;
                            modified = true;
                        }
                    }
                    if (modified)
                    {
                        meg.ReplaceSectionStatements(sec, cleaned);
                    }
                }
            }

            meg.Diagnostics.AddInfo(
                "V4_MULTI_PART_SKEL_ASSEMBLE_HOISTED",
                nameof(PreSkinChainBuilder),
                assembleInfo.SectionName,
                $"已识别多部位骨骼合并管线 [{assembleInfo.SectionName}]（{captureSources.Count} 个骨骼源 → {lbsTargets.Count} 个蒙皮目标），将自动提升至 DX12 PreSkin 屏障并接入原生蒙皮。");
        }
    }

    private static List<IniStmtNode> StripVsT0CapturesRecursive(
        IReadOnlyList<IniStmtNode> stmts,
        HashSet<string> boneResSet)
    {
        var output = new List<IniStmtNode>(stmts.Count);
        foreach (var s in stmts)
        {
            switch (s)
            {
                case IniAssignmentStmt a when boneResSet.Contains(a.LeftTarget.Trim())
                    && (a.CleanTargetExpr ?? a.RightRawValue).Trim().Equals("vs-t0", StringComparison.OrdinalIgnoreCase):
                    continue;
                case IniIfChainStmt ic:
                    output.Add(ic with
                    {
                        Branches = ic.Branches.Select(b => b with { Body = StripVsT0CapturesRecursive(b.Body, boneResSet) }).ToList()
                    });
                    break;
                default:
                    output.Add(s);
                    break;
            }
        }
        return output;
    }

    private static List<IniStmtNode> InjectVb0IntoDrawType1OrTop(
        IReadOnlyList<IniStmtNode> stmts,
        int startLine,
        string posResource)
    {
        var vb0Stmt = new IniAssignmentStmt(
            startLine, IniStmtPhase.Normal, "vb0", posResource,
            CleanTargetExpr: posResource);
        var injected = false;
        var output = new List<IniStmtNode>(stmts.Count + 1);
        foreach (var s in stmts)
        {
            if (!injected && s is IniIfChainStmt ic)
            {
                var newBranches = new List<IniIfBranch>(ic.Branches.Count);
                foreach (var br in ic.Branches)
                {
                    if (!injected
                        && br.ConditionRaw is not null
                        && Regex.IsMatch(br.ConditionRaw, @"\bDRAW_TYPE\s*==\s*1\b", RegexOptions.IgnoreCase))
                    {
                        var body = new List<IniStmtNode>(br.Body.Count + 1) { vb0Stmt };
                        body.AddRange(br.Body);
                        newBranches.Add(br with { Body = body });
                        injected = true;
                    }
                    else
                    {
                        newBranches.Add(br);
                    }
                }
                output.Add(ic with { Branches = newBranches });
            }
            else
            {
                output.Add(s);
            }
        }

        if (!injected)
        {
            var insertAt = Math.Min(1, output.Count);
            output.Insert(insertAt, vb0Stmt);
        }

        return output;
    }

    private static readonly Regex HlslStructuredBufferSrvRegex = new(
        @"\bStructuredBuffer\s*<[^>]+>\s+\w+\s*:\s*register\s*\(\s*t(\d+)\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HlslRwFloatBufferUavRegex = new(
        @"\bRWBuffer\s*<\s*float\s*>\s+\w+\s*:\s*register\s*\(\s*u(\d+)\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static void PrecompileCallerBoundCopyBackMorphShaders(ModExecutionGraph meg)
    {
        var remainingMorphs = meg.ClassifiedShaders.Values
            .Where(s => !meg.PrunedSectionNames.Contains(s.SectionName)
                        && s.Category == HlslSemanticCategory.VertexMorphCompute
                        && s.Sm6CompileSucceeded)
            .ToList();
        if (remainingMorphs.Count == 0)
        {
            return;
        }

        var hoistedMorphNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var morphUavSlotByShader = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var morphSectionIdxByShader = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var deferredResourceUpdates = new List<(string Name, Dictionary<string, string> Properties)>();

        foreach (var info in remainingMorphs)
        {
            var found = meg.FindSection(info.SectionName);
            if (found is null) continue;

            // Only handle caller-bound UAV morph shaders (no cs-u* inside the CustomShader itself)
            // that are NOT standard t51 shape-key shaders (which Dx11ModFrontend.BuildShapeKeyPipelines handles).
            var hasInternalUav = EnumeratePreDispatchAssignments(found.Value.Section.Statements)
                .Any(a => a.LeftTarget.StartsWith("cs-u", StringComparison.OrdinalIgnoreCase));
            var hasT51 = EnumeratePreDispatchAssignments(found.Value.Section.Statements)
                .Any(a => a.LeftTarget.Equals("cs-t51", StringComparison.OrdinalIgnoreCase));
            if (hasInternalUav || hasT51)
            {
                continue;
            }

            var csAssign = found.Value.Section.Statements
                .OfType<IniAssignmentStmt>()
                .FirstOrDefault(a => a.LeftTarget.Equals("cs", StringComparison.OrdinalIgnoreCase));
            if (csAssign is null) continue;

            var rawCsPath = (csAssign.CleanTargetExpr ?? csAssign.RightRawValue).Trim();
            var safeStem = Regex.Replace(info.SectionName, @"[^A-Za-z0-9_]", "_");
            var compiledRel = meg.TryPrecompileShaderToSm6Cso(
                found.Value.Doc.BaseDirPosix,
                rawCsPath,
                HlslStageKind.Compute,
                $"v4_cs_{safeStem}");
            if (compiledRel is null)
            {
                continue;
            }

            // Inspect HLSL source for StructuredBuffer SRV slots and RWBuffer<float> UAV slot.
            var structuredSrvSlots = new HashSet<int>();
            int? uavFloatSlot = null;
            var resolvedHlsl = meg.Vfs.ResolvePath(found.Value.Doc.BaseDirPosix, rawCsPath);
            if (!string.IsNullOrEmpty(resolvedHlsl) && meg.Vfs.HasBytes(resolvedHlsl))
            {
                var hlslText = System.Text.Encoding.UTF8.GetString(meg.Vfs.ReadBytes(resolvedHlsl));
                foreach (Match m in HlslStructuredBufferSrvRegex.Matches(hlslText))
                {
                    if (int.TryParse(m.Groups[1].Value, out var tSlot))
                    {
                        structuredSrvSlots.Add(tSlot);
                    }
                }
                var uMatch = HlslRwFloatBufferUavRegex.Match(hlslText);
                if (uMatch.Success && int.TryParse(uMatch.Groups[1].Value, out var uSlot))
                {
                    uavFloatSlot = uSlot;
                }
            }

            var newStmts = new List<IniStmtNode>(found.Value.Section.Statements.Count + 1);
            foreach (var st in found.Value.Section.Statements)
            {
                if (st is IniAssignmentStmt a && a.LeftTarget.Equals("cs", StringComparison.OrdinalIgnoreCase))
                {
                    newStmts.Add(a with { RightRawValue = compiledRel, CleanTargetExpr = compiledRel });
                }
                else if (st is IniAssignmentStmt a2
                         && a2.LeftTarget.StartsWith("cs-t", StringComparison.OrdinalIgnoreCase)
                         && int.TryParse(a2.LeftTarget[4..], out var tSlot))
                {
                    var rhs = CleanResourceToken(a2.CleanTargetExpr ?? a2.RightRawValue) ?? (a2.CleanTargetExpr ?? a2.RightRawValue).Trim();
                    if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                    {
                        meg.RetainedExtraResourceNames.Add(rhs);
                    }

                    if (structuredSrvSlots.Contains(tSlot) && rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                    {
                        // Upgrade `type = Buffer` to `type = StructuredBuffer` and drop DX11 `copy` modifier.
                        if (meg.Resources.TryGetValue(rhs, out var srvNode)
                            && srvNode.Properties.TryGetValue("type", out var tProp)
                            && tProp.Equals("Buffer", StringComparison.OrdinalIgnoreCase))
                        {
                            var updatedProps = new Dictionary<string, string>(srvNode.Properties, StringComparer.OrdinalIgnoreCase)
                            {
                                ["type"] = "StructuredBuffer"
                            };
                            deferredResourceUpdates.Add((rhs, updatedProps));
                        }

                        newStmts.Add(new IniAssignmentStmt(a2.LineNumber, a2.Phase, a2.LeftTarget, rhs, CleanTargetExpr: rhs));
                    }
                    else
                    {
                        newStmts.Add(st);
                    }
                }
                else
                {
                    newStmts.Add(st);
                }
            }

            morphSectionIdxByShader[info.SectionName] = meg.EmittedStandaloneMorphShaderSections.Count;
            meg.EmittedStandaloneMorphShaderSections.Add(found.Value.Section with { Statements = newStmts });
            hoistedMorphNames.Add(info.SectionName);
            if (uavFloatSlot.HasValue)
            {
                morphUavSlotByShader[info.SectionName] = uavFloatSlot.Value;
            }
        }

        if (hoistedMorphNames.Count > 0)
        {
            meg.RemoveSectionsWhere(s => s.Kind == IniSectionKind.CustomShader && hoistedMorphNames.Contains(s.Name));
        }

        if (morphUavSlotByShader.Count == 0)
        {
            foreach (var (resName, newProps) in deferredResourceUpdates)
            {
                if (meg.Resources.TryGetValue(resName, out var existingNode))
                {
                    meg.Resources[resName] = existingNode with { Properties = newProps };
                }
            }
            return;
        }

        // Map helper CommandLists (e.g. `CommandListResizeModifier_*`) -> hoisted morph shader name.
        var morphShaderByCaller = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var shaderName in morphUavSlotByShader.Keys)
        {
            morphShaderByCaller[shaderName] = shaderName;
        }
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections.Where(s => s.Kind == IniSectionKind.CommandList))
            {
                foreach (var r in sec.Statements.OfType<IniRunStmt>())
                {
                    if (morphUavSlotByShader.ContainsKey(r.TargetSection))
                    {
                        morphShaderByCaller[sec.Name] = r.TargetSection;
                        break;
                    }
                }
            }
        }

        // Detect copy-back transform CommandLists:
        //   cs-uN = copy <BasePosRes>
        //   run = <MorphHelperOrShader>
        //   <OutPosRes> = copy cs-uN
        // Rewrite to DX12-native `generic_copy_f32_dx12.cso` -> direct `cs-uN = <OutPosRes>` on `RWBuffer<float>`.
        var copyShadersToAdd = new List<IniSectionNode>();
        foreach (var doc in meg.Documents)
        {
            for (var si = 0; si < doc.Sections.Count; si++)
            {
                var sec = doc.Sections[si];
                if (sec.Kind != IniSectionKind.CommandList) continue;

                string? basePosRes = null;
                string? outPosRes = null;
                string? runTarget = null;
                string? morphShaderName = null;
                int matchedUavSlot = -1;

                foreach (var st in sec.Statements)
                {
                    if (st is IniAssignmentStmt a
                        && a.LeftTarget.StartsWith("cs-u", StringComparison.OrdinalIgnoreCase)
                        && int.TryParse(a.LeftTarget[4..], out var uSlot)
                        && a.Modifier == IniBindModifier.Copy)
                    {
                        var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                        if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                        {
                            basePosRes = rhs;
                            matchedUavSlot = uSlot;
                        }
                    }
                    else if (st is IniRunStmt r && morphShaderByCaller.TryGetValue(r.TargetSection, out var mShader))
                    {
                        runTarget = r.TargetSection;
                        morphShaderName = mShader;
                    }
                    else if (st is IniAssignmentStmt aOut
                             && aOut.LeftTarget.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                             && aOut.Modifier == IniBindModifier.Copy)
                    {
                        var rhs = (aOut.CleanTargetExpr ?? aOut.RightRawValue).Trim();
                        if (matchedUavSlot >= 0 && rhs.Equals($"cs-u{matchedUavSlot}", StringComparison.OrdinalIgnoreCase))
                        {
                            outPosRes = aOut.LeftTarget.Trim();
                        }
                    }
                }

                if (basePosRes is null || outPosRes is null || runTarget is null || morphShaderName is null)
                {
                    continue;
                }
                if (!morphUavSlotByShader.TryGetValue(morphShaderName, out var expectedUavSlot)
                    || expectedUavSlot != matchedUavSlot)
                {
                    continue;
                }
                if (!meg.Resources.TryGetValue(basePosRes, out var baseNode)
                    || !meg.Resources.TryGetValue(outPosRes, out var outNode)
                    || baseNode.VfsByteLength < 40
                    || baseNode.VfsByteLength % 40 != 0)
                {
                    continue;
                }

                var vertCount = (int)(baseNode.VfsByteLength / 40);
                var floatCount = vertCount * 10;
                var dispatch64 = (vertCount + 63) / 64;
                var safeOut = Regex.Replace(outPosRes, @"[^A-Za-z0-9_]", "_");
                var copyShaderName = $"CustomShader_V4_CopyPos_{safeOut}";

                // 1. Bind `cs-u{slot} = {outPosRes}` directly inside the hoisted morph CustomShader (before Dispatch).
                if (morphSectionIdxByShader.TryGetValue(morphShaderName, out var mIdx))
                {
                    var mSec = meg.EmittedStandaloneMorphShaderSections[mIdx];
                    var mStmts = mSec.Statements.ToList();
                    var uavBind = new IniAssignmentStmt(
                        0, IniStmtPhase.Normal, $"cs-u{matchedUavSlot}", outPosRes, CleanTargetExpr: outPosRes);
                    var dispatchIdx = mStmts.FindIndex(s =>
                        (s is IniDrawStmt d && d.DrawCommand.Equals("dispatch", StringComparison.OrdinalIgnoreCase))
                        || (s is IniAssignmentStmt da && da.LeftTarget.Equals("dispatch", StringComparison.OrdinalIgnoreCase)));
                    if (dispatchIdx >= 0) mStmts.Insert(dispatchIdx, uavBind);
                    else mStmts.Add(uavBind);
                    meg.EmittedStandaloneMorphShaderSections[mIdx] = mSec with { Statements = mStmts };
                }

                // 2. Emit `generic_copy_f32_dx12.cso` CustomShader seeding RWBuffer from BasePosRes.
                copyShadersToAdd.Add(new IniSectionNode(
                    copyShaderName,
                    IniSectionKind.CustomShader,
                    0, 0,
                    [
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "cs", @"shaders\generic_copy_f32_dx12.cso", CleanTargetExpr: @"shaders\generic_copy_f32_dx12.cso"),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "cs-t0", basePosRes, CleanTargetExpr: basePosRes),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "cs-u0", outPosRes, CleanTargetExpr: outPosRes),
                        new IniAssignmentStmt(0, IniStmtPhase.Normal, "dispatch", $"{dispatch64}, 1, 1", CleanTargetExpr: $"{dispatch64}, 1, 1")
                    ]));

                // 3. Rewrite `[TransformCmdListName]` to run CopyPos -> MorphHelper cleanly.
                meg.ReplaceSectionStatements(sec.Name,
                [
                    new IniRunStmt(0, IniStmtPhase.Normal, copyShaderName),
                    new IniRunStmt(0, IniStmtPhase.Normal, runTarget)
                ]);

                // 4. Defer `<BasePosRes>` (typed R32_FLOAT Buffer, no stride=40) and `<OutPosRes>` (`RWBuffer<float>`)
                // property updates until AFTER all `ReplaceSectionStatements` calls finish (since ReplaceSectionStatements
                // triggers RebuildIndexes() and would otherwise clobber earlier parts' updates in multi-part loops, while
                // mutating AST `filename` directly would hide VfsByteLength from V4SemanticAnalyzer).
                var newBaseProps = new Dictionary<string, string>(baseNode.Properties, StringComparer.OrdinalIgnoreCase)
                {
                    ["type"] = "Buffer",
                    ["format"] = "DXGI_FORMAT_R32_FLOAT"
                };
                newBaseProps.Remove("stride");
                deferredResourceUpdates.Add((basePosRes, newBaseProps));

                var newOutProps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["type"] = "RWBuffer",
                    ["format"] = "DXGI_FORMAT_R32_FLOAT",
                    ["array"] = floatCount.ToString()
                };
                deferredResourceUpdates.Add((outPosRes, newOutProps));

                meg.RetainedExtraResourceNames.Add(basePosRes);
                meg.RetainedExtraResourceNames.Add(outPosRes);
                meg.CopyBackMorphTargetsByOutPos[outPosRes] = new V4CopyBackMorphTarget(
                    outPosRes,
                    basePosRes,
                    sec.Name,
                    copyShaderName,
                    morphShaderName,
                    matchedUavSlot,
                    vertCount,
                    floatCount,
                    dispatch64);
            }
        }

        foreach (var (resName, newProps) in deferredResourceUpdates)
        {
            if (meg.Resources.TryGetValue(resName, out var existingNode))
            {
                meg.Resources[resName] = existingNode with { Properties = newProps };
            }
        }

        if (copyShadersToAdd.Count > 0)
        {
            meg.EmittedStandaloneMorphShaderSections.AddRange(copyShadersToAdd);
        }
    }
}
