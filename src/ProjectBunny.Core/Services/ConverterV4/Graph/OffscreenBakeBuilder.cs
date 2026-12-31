using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Contracts;
using ProjectBunny.Core.Services.ConverterV4.Reflection;

namespace ProjectBunny.Core.Services.ConverterV4.Graph;

/// <summary>
/// Graph Pass 4:
/// 1) Audits all surviving <see cref="HlslSemanticCategory.SelfContainedOffscreenBake"/> and
///    <see cref="HlslSemanticCategory.UiOverlay2D"/> shaders.
/// 2) Performs dead-render-target elimination on Graphics MRT offscreen bakers (dropping mip-atlas passes whose
///    RT outputs had only pruned <c>ShaderRegex</c> consumers, saving tens of MB of VRAM).
/// 3) Precompiles live Graphics MRT offscreen bakers (<c>vs</c> + <c>ps</c>) to retail-signed SM6 <c>.cso</c>
///    with <c>cache_on_iniparams = auto</c>, cleans up DX11 <c>o0..o7 / ps-t*</c> game-RT capture wrappers,
///    and hoists mid-3D-draw invocations into <c>[Present]</c>.
/// </summary>
internal static class OffscreenBakeBuilder
{
    private static readonly Regex RenderTargetSlotRegex = new(
        @"^o(?:[0-7]|D)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PsSrvSlotRegex = new(
        @"^ps-t\d+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ThreeDDrawSlotRegex = new(
        @"^(?:ib|vb\d+|ps-t\d+|ps-cb\d+|vs-t\d+|vs-cb\d+|gs-t\d+|gs-cb\d+|hs-t\d+|ds-t\d+|o(?:[0-7]|D)|handling)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static void Apply(ModExecutionGraph meg)
    {
        if (!meg.HasActiveInis || meg.AnyDx12)
        {
            return;
        }

        // Promote dimensionless `mode = uav` / `RWTexture2D` resources that DX11 mods size via
        // `ResourceOut = copy ResourceSrc` (or `copy_desc`) before binding `cs-u* = ResourceOut`.
        // In DX12, copying a BCn DDS onto an `RWTexture2D` replaces its backing with a non-UAV
        // compressed texture copy, silently breaking all compute UAV writes (`TanSkin`, `NippleBlend`, etc.).
        PromoteDimensionlessUavCopyTargets(meg);

        // Record UiOverlay2D shaders & retain their referenced texture resources.
        foreach (var (secName, info) in meg.ClassifiedShaders)
        {
            if (meg.PrunedSectionNames.Contains(secName)) continue;

            if (info.Category == HlslSemanticCategory.UiOverlay2D)
            {
                var foundUi = meg.FindSection(secName);
                if (foundUi is not null)
                {
                    foreach (var res in CollectReferencedResources(foundUi.Value.Section.Statements))
                    {
                        meg.RetainedExtraResourceNames.Add(res);
                    }
                }
                meg.Diagnostics.RecordShaderDecision(secName, info.Category, "NativePresent2dUiOverlay", info.Sm6SignedDxil, info.Reason);
                continue;
            }

            if (info.Category == HlslSemanticCategory.CustomLbsSkinning)
            {
                meg.Diagnostics.RecordShaderDecision(secName, info.Category, "UpgradedToNativePreSkinLbs", true, info.Reason);
                continue;
            }

            if (info.Category == HlslSemanticCategory.CbvPatchCompute)
            {
                var foundCbv = meg.FindSection(secName);
                if (foundCbv is not null)
                {
                    var csAssign = foundCbv.Value.Section.Statements.OfType<IniAssignmentStmt>()
                        .FirstOrDefault(a => a.LeftTarget.Equals("cs", StringComparison.OrdinalIgnoreCase));
                    if (csAssign is not null)
                    {
                        var matCapSliceOverrides = meg.ShaderRegexIntents
                            .Where(i => i.Kind == ShaderRegexIntentKind.MatCapArrayOverride
                                        && i.MatCapOverrideCbvRow is not null
                                        && i.MatCapOverrideSlice is not null)
                            .Select(i => (Row: i.MatCapOverrideCbvRow!.Value, Slice: i.MatCapOverrideSlice!.Value))
                            .Distinct()
                            .ToList();
                        Func<byte[], byte[]>? cbvTransform = matCapSliceOverrides.Count > 0
                            ? bytes => InjectMatCapSliceOverridesIntoCbvPatchHlsl(bytes, matCapSliceOverrides)
                            : null;
                        var safeStem = Regex.Replace(secName, @"[^A-Za-z0-9_]", "_");
                        var csRel = meg.TryPrecompileShaderToSm6Cso(
                            foundCbv.Value.Doc.BaseDirPosix,
                            (csAssign.CleanTargetExpr ?? csAssign.RightRawValue).Trim(),
                            HlslStageKind.Compute,
                            $"v4_cs_{safeStem}",
                            sourceTransform: cbvTransform);
                        if (csRel is not null)
                        {
                            var sanitized = SanitizeComputeTextureBakerSection(foundCbv.Value.Section, csRel);
                            foreach (var res in CollectReferencedResources(sanitized.Statements))
                            {
                                meg.RetainedExtraResourceNames.Add(res);
                            }
                            meg.EmittedCbvPatchShaderSections.Add(sanitized);
                            meg.Diagnostics.RecordShaderDecision(
                                secName,
                                info.Category,
                                "NativeDx12CbvPatchCompute",
                                true,
                                $"Precompiled SM6 CS ({csRel}) for in-place CBV patch");
                            continue;
                        }
                    }
                }
                meg.Diagnostics.RecordShaderDecision(secName, info.Category, "NativeDx12CbvPatchCompute", info.Sm6SignedDxil, info.Reason);
                continue;
            }
        }

        if (meg.EmittedCbvPatchShaderSections.Count > 0)
        {
            var compiledCbvNames = meg.EmittedCbvPatchShaderSections
                .Select(s => s.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Remove raw DX11 `.hlsl` CBV patch sections from intermediate AST so Dx11ModFrontend / V3ScheduleEmitter
            // do not flag them as unhandled HLSL; V4IniCodeGenerator emits the precompiled SM6 `.cso` sections directly.
            meg.RemoveSectionsWhere(s => s.Kind == IniSectionKind.CustomShader && compiledCbvNames.Contains(s.Name));
        }

        // Partition surviving SelfContainedOffscreenBake shaders into Graphics MRT vs Compute RWTexture2D.
        var graphicsBakers = new List<(ClassifiedCustomShaderInfo Info, IniDocumentNode Doc, IniSectionNode Section, HashSet<string> OutputRts)>();
        var computeTexBakers = new List<(ClassifiedCustomShaderInfo Info, IniDocumentNode Doc, IniSectionNode Section)>();
        foreach (var (secName, info) in meg.ClassifiedShaders)
        {
            if (meg.PrunedSectionNames.Contains(secName) || info.Category != HlslSemanticCategory.SelfContainedOffscreenBake)
            {
                continue;
            }

            var found = meg.FindSection(secName);
            if (found is null) continue;

            var hasPs = info.StageReflections.Any(r => r.Stage == HlslStageKind.Pixel);
            if (!hasPs)
            {
                // Compute RWTexture2D baker: retain resources and hoist if invoked from 3D Draw.
                foreach (var res in CollectReferencedResources(found.Value.Section.Statements))
                {
                    meg.RetainedExtraResourceNames.Add(res);
                }
                if (info.StageReflections.Any(r => r.Stage == HlslStageKind.Compute))
                {
                    computeTexBakers.Add((info, found.Value.Doc, found.Value.Section));
                }
                else
                {
                    meg.Diagnostics.RecordShaderDecision(secName, info.Category, "NativePreSkinComputeTextureBake", info.Sm6SignedDxil, info.Reason);
                }
                continue;
            }

            var outRts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in EnumerateAllAssignments(found.Value.Section.Statements))
            {
                if (RenderTargetSlotRegex.IsMatch(a.LeftTarget.Trim()))
                {
                    var rtRes = ExtractTrailingResourceName(a.CleanTargetExpr ?? a.RightRawValue);
                    if (rtRes is not null)
                    {
                        outRts.Add(rtRes);
                    }
                }
            }
            graphicsBakers.Add((info, found.Value.Doc, found.Value.Section, outRts));
        }

        if (computeTexBakers.Count > 0)
        {
            Hoist3dDrawComputeTextureBakers(meg, computeTexBakers);
        }

        if (graphicsBakers.Count == 0)
        {
            return;
        }

        var graphicsBakerNames = graphicsBakers.Select(g => g.Section.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allBakerOutputRts = graphicsBakers.SelectMany(g => g.OutputRts).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Identify & prune double-buffer RT ping-pong exchange CommandLists (e.g. `CommandListNvExchange`:
        // `Resource101 = ref ResourceNvExchange`) that swap live baker RTs with unbaked zero/black spare RTs
        // during DX11 transition cross-fades. Once offscreen baking is hoisted to `[Present]` and transition
        // dissolve shaders are pruned, leaving an exchange active swaps live baked textures to pure black on toggle!
        var rtExchangeCmdNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind != IniSectionKind.CommandList || meg.PrunedSectionNames.Contains(sec.Name)) continue;
                var writesBakerRt = EnumerateAllAssignments(sec.Statements).Any(a =>
                    allBakerOutputRts.Contains(a.LeftTarget.Trim())
                    && a.Modifier == IniBindModifier.Ref);
                if (writesBakerRt)
                {
                    rtExchangeCmdNames.Add(sec.Name);
                }
            }
        }

        if (rtExchangeCmdNames.Count > 0)
        {
            foreach (var exName in rtExchangeCmdNames)
            {
                meg.PrunedSectionNames.Add(exName);
            }
            meg.RemoveSectionsWhere(s => s.Kind == IniSectionKind.CommandList && rtExchangeCmdNames.Contains(s.Name));
            foreach (var doc in meg.Documents.ToList())
            {
                foreach (var sec in doc.Sections.Where(s => s.Kind is IniSectionKind.CommandList or IniSectionKind.TextureOverride or IniSectionKind.Present).ToList())
                {
                    var strippedEx = StripCallsToHoistedWrappers(sec.Statements, rtExchangeCmdNames, out var exChanged);
                    if (exChanged)
                    {
                        meg.ReplaceSectionStatements(sec, strippedEx);
                    }
                }
            }
        }

        // Identify wrapper CommandLists that directly call any Graphics MRT baker (`CommandList088`).
        var wrapperCmdNames = meg.CallGraph
            .Where(kv => kv.Key.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)
                         && kv.Value.Overlaps(graphicsBakerNames))
            .Select(kv => kv.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Collect sections transitively reachable from active entry points (Present, Key*, Preset*, TextureOverride*, ShaderOverride*)
        // excluding the graphics bakers and their wrapper CommandLists, so dead uncalled CommandLists cannot keep dead mip-atlas bakers alive!
        var reachableOutsideBakers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reachQueue = new Queue<string>();
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind is IniSectionKind.Present
                    or IniSectionKind.Key
                    or IniSectionKind.Preset
                    or IniSectionKind.TextureOverride
                    or IniSectionKind.ShaderOverride)
                {
                    if (reachableOutsideBakers.Add(sec.Name))
                    {
                        reachQueue.Enqueue(sec.Name);
                    }
                }
            }
        }

        while (reachQueue.Count > 0)
        {
            var cur = reachQueue.Dequeue();
            if (!meg.CallGraph.TryGetValue(cur, out var callees)) continue;
            foreach (var callee in callees)
            {
                if (graphicsBakerNames.Contains(callee)
                    || wrapperCmdNames.Contains(callee)
                    || meg.PrunedSectionNames.Contains(callee))
                {
                    continue;
                }
                if (reachableOutsideBakers.Add(callee))
                {
                    reachQueue.Enqueue(callee);
                }
            }
        }

        // Collect all resources consumed by actual GPU/library slots OUTSIDE the graphics bakers and their wrapper CommandLists,
        // then propagate liveness transitively across `ResourceAlias = ref ResourceTarget` pointer/swap edges.
        var externallyConsumedResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var aliasDependencies = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind == IniSectionKind.Resource
                    || !reachableOutsideBakers.Contains(sec.Name)
                    || graphicsBakerNames.Contains(sec.Name)
                    || wrapperCmdNames.Contains(sec.Name)
                    || meg.PrunedSectionNames.Contains(sec.Name))
                {
                    continue;
                }

                foreach (var a in EnumerateAllAssignments(sec.Statements))
                {
                    var lhs = a.LeftTarget.Trim();
                    var rhsRes = ExtractTrailingResourceName(a.CleanTargetExpr ?? a.RightRawValue);
                    if (rhsRes is null) continue;

                    // Any library-namespaced slot (`Resource\ZZMI\Diffuse`, `Resource\PB\Diffuse`, `Resource\TTL\TransparencyTex`,
                    // `Resource\RabbitFX\*`) is a live external texture consumer, whereas bare `ResourceFoo = ref ResourceBar`
                    // without a namespace separator is a mod-local resource alias edge.
                    var isLocalResourceAlias = lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                                               && !lhs.Contains('\\');
                    if (isLocalResourceAlias)
                    {
                        if (!aliasDependencies.TryGetValue(lhs, out var targets))
                        {
                            targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            aliasDependencies[lhs] = targets;
                        }
                        targets.Add(rhsRes);
                    }
                    else
                    {
                        externallyConsumedResources.Add(rhsRes);
                    }
                }
            }
        }

        var aliasQueue = new Queue<string>(externallyConsumedResources);
        while (aliasQueue.Count > 0)
        {
            var liveAlias = aliasQueue.Dequeue();
            if (!aliasDependencies.TryGetValue(liveAlias, out var targets)) continue;
            foreach (var t in targets)
            {
                if (externallyConsumedResources.Add(t))
                {
                    aliasQueue.Enqueue(t);
                }
            }
        }

        // Dead-output elimination: keep Graphics MRT bakers whose outputs are externally consumed (or transitively feed a live baker).
        var liveGraphicsBakers = new Dictionary<string, (ClassifiedCustomShaderInfo Info, IniDocumentNode Doc, IniSectionNode Section, HashSet<string> OutputRts)>(StringComparer.OrdinalIgnoreCase);
        var neededByLiveBakers = new HashSet<string>(externallyConsumedResources, StringComparer.OrdinalIgnoreCase);
        var addedLive = true;
        while (addedLive)
        {
            addedLive = false;
            foreach (var gb in graphicsBakers)
            {
                if (liveGraphicsBakers.ContainsKey(gb.Section.Name)) continue;
                if (gb.OutputRts.Overlaps(neededByLiveBakers))
                {
                    liveGraphicsBakers[gb.Section.Name] = gb;
                    foreach (var srv in CollectInputSrvResources(gb.Section.Statements))
                    {
                        neededByLiveBakers.Add(srv);
                    }
                    addedLive = true;
                }
            }
        }

        // Prune dead MRT mip-atlas bakers (`CustomShader029`) whose outputs had only pruned ShaderRegex consumers.
        var deadBakerRts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var gb in graphicsBakers)
        {
            if (!liveGraphicsBakers.ContainsKey(gb.Section.Name))
            {
                meg.PrunedSectionNames.Add(gb.Section.Name);
                foreach (var deadRt in gb.OutputRts)
                {
                    if (!neededByLiveBakers.Contains(deadRt))
                    {
                        deadBakerRts.Add(deadRt);
                    }
                }
                meg.Diagnostics.RecordShaderDecision(
                    gb.Section.Name,
                    gb.Info.Category,
                    "PrunedDeadMrtMipAtlasBake",
                    gb.Info.Sm6SignedDxil,
                    "All output render targets had zero surviving consumers after ShaderRegex lowering");
                meg.Diagnostics.AddInfo(
                    "V4_BAKE_DEAD_MIP_PRUNED",
                    nameof(OffscreenBakeBuilder),
                    gb.Section.Name,
                    $"已自动裁减无下游消费者的多级 Mip 离屏烘焙段 [{gb.Section.Name}]，大幅节省显存与烘焙开销。");
            }
        }

        if (deadBakerRts.Count > 0)
        {
            foreach (var r in deadBakerRts)
            {
                meg.PrunedSectionNames.Add(r);
            }

            meg.RemoveSectionsWhere(s => s.Kind == IniSectionKind.Resource && deadBakerRts.Contains(s.Name));

            var sectionsToPatch = new List<(string Name, List<IniStmtNode> NewStmts)>();
            foreach (var doc in meg.Documents)
            {
                foreach (var sec in doc.Sections)
                {
                    var stripped = StripDeadResourceAliases(sec.Statements, deadBakerRts, out var secChanged);
                    if (secChanged)
                    {
                        sectionsToPatch.Add((sec.Name, stripped));
                    }
                }
            }

            foreach (var (secName, newStmts) in sectionsToPatch)
            {
                meg.ReplaceSectionStatements(secName, newStmts);
            }
        }

        meg.RemoveSectionsWhere(s =>
            s.Kind == IniSectionKind.CustomShader
            && graphicsBakerNames.Contains(s.Name)
            && !liveGraphicsBakers.ContainsKey(s.Name));

        if (liveGraphicsBakers.Count == 0)
        {
            return;
        }

        // Precompile each live Graphics MRT baker (`vs` + `ps`) to retail-signed SM6 `.cso` with `cache_on_iniparams = auto`.
        var compiledBakerSections = new Dictionary<string, (IniSectionNode EmittedSection, List<string> Rts, List<string> Srvs)>(StringComparer.OrdinalIgnoreCase);

        foreach (var (bakerName, gb) in liveGraphicsBakers)
        {
            var vsAssign = gb.Section.Statements.OfType<IniAssignmentStmt>()
                .FirstOrDefault(a => a.LeftTarget.Equals("vs", StringComparison.OrdinalIgnoreCase));
            var psAssign = gb.Section.Statements.OfType<IniAssignmentStmt>()
                .FirstOrDefault(a => a.LeftTarget.Equals("ps", StringComparison.OrdinalIgnoreCase));
            if (vsAssign is null || psAssign is null) continue;

            var safeStem = Regex.Replace(bakerName, @"[^A-Za-z0-9_]", "_");
            var vsRel = meg.TryPrecompileShaderToSm6Cso(
                gb.Doc.BaseDirPosix,
                (vsAssign.CleanTargetExpr ?? vsAssign.RightRawValue).Trim(),
                HlslStageKind.Vertex,
                $"v4_vs_{safeStem}");
            var psRel = meg.TryPrecompileShaderToSm6Cso(
                gb.Doc.BaseDirPosix,
                (psAssign.CleanTargetExpr ?? psAssign.RightRawValue).Trim(),
                HlslStageKind.Pixel,
                $"v4_ps_{safeStem}");
            if (vsRel is null || psRel is null)
            {
                continue;
            }

            var sanitized = SanitizeGraphicsBakerSection(gb.Section, vsRel, psRel, out var rts, out var srvs);
            foreach (var r in rts.Concat(srvs))
            {
                meg.RetainedExtraResourceNames.Add(r);
            }

            compiledBakerSections[bakerName] = (sanitized, rts, srvs);
            meg.Diagnostics.RecordShaderDecision(
                bakerName,
                gb.Info.Category,
                "HoistedPresentSm6MrtBake",
                true,
                $"Precompiled SM6 VS+PS ({rts.Count} MRT target(s), {srvs.Count} SRV input(s), cache_on_iniparams=auto)");
            meg.Diagnostics.AddInfo(
                "V4_OFFSCREEN_MRT_HOISTED",
                nameof(OffscreenBakeBuilder),
                bakerName,
                $"已将离屏多渲染目标材质烘焙器 [{bakerName}]（{rts.Count} 路 MRT）预编译为签名 SM6 DXIL 并提升至 [Present] 按需缓存执行。");
        }

        // Sanitize wrapper CommandLists (`CommandList088`) and hoist them out of 3D RenderPass CommandLists into `[Present]`.
        foreach (var wrapperName in wrapperCmdNames)
        {
            var foundWrapper = meg.FindSection(wrapperName);
            if (foundWrapper is null) continue;

            var calledLiveBakers = compiledBakerSections.Keys
                .Where(b => meg.CallGraph.TryGetValue(wrapperName, out var c) && c.Contains(b))
                .ToList();
            if (calledLiveBakers.Count == 0)
            {
                meg.PrunedSectionNames.Add(wrapperName);
                meg.RemoveSectionsWhere(s => s.Name.Equals(wrapperName, StringComparison.OrdinalIgnoreCase));
                continue;
            }

            var (guardCond, cleanStmts) = SanitizeOffscreenWrapperCommandList(
                foundWrapper.Value.Section.Statements,
                liveGraphicsBakers.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase),
                graphicsBakerNames);

            var emittedBakers = calledLiveBakers.Select(b => compiledBakerSections[b].EmittedSection).ToList();
            var allRts = calledLiveBakers.SelectMany(b => compiledBakerSections[b].Rts).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var allSrvs = calledLiveBakers.SelectMany(b => compiledBakerSections[b].Srvs).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            meg.HoistedOffscreenGraphicsBakes.Add(new V4OffscreenGraphicsBakePlan(
                TriggerCommandListName: wrapperName,
                GuardConditionExpr: guardCond,
                SanitizedCommandListStatements: cleanStmts,
                EmittedBakeShaderSections: emittedBakers,
                RenderTargetResources: allRts,
                InputSrvResources: allSrvs));

            // Remove the raw wrapper & raw CustomShader sections from the intermediate AST so V3ScheduleEmitter doesn't double-emit or strip them;
            // V4IniCodeGenerator injects the clean SM6 MRT baker sections + `[Present]` trigger deterministically!
            meg.PrunedSectionNames.Add(wrapperName);
            foreach (var b in calledLiveBakers) meg.PrunedSectionNames.Add(b);

            meg.RemoveSectionsWhere(s =>
                s.Name.Equals(wrapperName, StringComparison.OrdinalIgnoreCase)
                || calledLiveBakers.Contains(s.Name, StringComparer.OrdinalIgnoreCase));
        }

        // Strip remaining mid-3D-draw `run = <wrapperName>` calls (e.g. inside `CommandList089` / `CommandList094`).
        foreach (var doc in meg.Documents.ToList())
        {
            foreach (var sec in doc.Sections.Where(s => s.Kind is IniSectionKind.CommandList or IniSectionKind.TextureOverride).ToList())
            {
                var stripped = StripCallsToHoistedWrappers(sec.Statements, wrapperCmdNames, out var changed);
                if (changed)
                {
                    meg.ReplaceSectionStatements(sec, stripped);
                }
            }
        }
    }

    private static readonly Regex CbvPatchStoreRegex = new(
        @"(?<outBuf>[A-Za-z_][A-Za-z0-9_]*)\s*\[\s*(?<idxVar>[A-Za-z_][A-Za-z0-9_]*)\s*\]\s*=\s*(?<rowVar>[A-Za-z_][A-Za-z0-9_]*)\s*;",
        RegexOptions.Compiled);

    /// <summary>
    /// When a DX11 mod pairs a MatCap <c>Texture2DArray</c> override <c>[ShaderRegex*]</c> (forcing
    /// <c>cb[row+10].x</c> to a specific slice and bypassing the <c>&lt; 50.0</c> gate in the pixel shader)
    /// with a <c>CbvPatchCompute</c> material-palette copy/patch shader, DX12 cannot run the DXBC PS regex.
    /// Injects the corresponding <c>if (index == row) row.x = asuint(slice);</c> directly into the SM6
    /// CBV-patch compute shader before compilation so Overworld / Combat / Character-Screen palettes that
    /// have a different native slice (or disabled MatCap &gt;= 50.0) select the intended MatCap slice cleanly.
    /// </summary>
    private static byte[] InjectMatCapSliceOverridesIntoCbvPatchHlsl(
        byte[] rawBytes,
        IReadOnlyList<(int Row, float Slice)> overrides)
    {
        if (overrides.Count == 0 || rawBytes.Length == 0)
        {
            return rawBytes;
        }

        var text = Encoding.UTF8.GetString(rawBytes);
        if (!text.Contains("RWBuffer<uint4>", StringComparison.OrdinalIgnoreCase))
        {
            return rawBytes;
        }

        var storeMatch = CbvPatchStoreRegex.Match(text);
        if (!storeMatch.Success)
        {
            return rawBytes;
        }

        var idxVar = storeMatch.Groups["idxVar"].Value;
        var rowVar = storeMatch.Groups["rowVar"].Value;

        var pending = new List<(int Row, float Slice)>();
        foreach (var ov in overrides)
        {
            var alreadyPatched = Regex.IsMatch(
                text,
                $@"\b{Regex.Escape(idxVar)}\s*==\s*{ov.Row}\b",
                RegexOptions.CultureInvariant);
            if (!alreadyPatched)
            {
                pending.Add(ov);
            }
        }

        if (pending.Count == 0)
        {
            return rawBytes;
        }

        var injectSb = new StringBuilder();
        foreach (var (row, slice) in pending)
        {
            var sliceLit = slice.ToString("0.0####", CultureInfo.InvariantCulture);
            injectSb.AppendLine($"        if ({idxVar} == {row})");
            injectSb.AppendLine($"            {rowVar}.x = asuint({sliceLit});");
        }
        var snippet = injectSb.ToString();

        var prefix = text[..storeMatch.Index];
        var guardMatch = Regex.Match(
            prefix,
            @"if\s*\([^\r\n;{}]+\)\s*\{(?<body>[^{}]*)\}\s*$",
            RegexOptions.Singleline);
        if (guardMatch.Success
            && guardMatch.Groups["body"].Value.Contains(rowVar, StringComparison.Ordinal))
        {
            var bodyStart = guardMatch.Groups["body"].Index;
            var rewritten = text.Insert(bodyStart, "\n" + snippet);
            return Encoding.UTF8.GetBytes(rewritten);
        }

        var fallback = text.Insert(storeMatch.Index, snippet);
        return Encoding.UTF8.GetBytes(fallback);
    }

    private static IniSectionNode SanitizeGraphicsBakerSection(
        IniSectionNode sec,
        string vsRel,
        string psRel,
        out List<string> rts,
        out List<string> srvs)
    {
        rts = [];
        srvs = [];

        var slotBackupAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in EnumerateAllAssignments(sec.Statements))
        {
            var lhs = a.LeftTarget.Trim();
            var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
            if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                && (PsSrvSlotRegex.IsMatch(rhs) || RenderTargetSlotRegex.IsMatch(rhs)))
            {
                slotBackupAliases.Add(lhs);
            }
        }

        var stmts = new List<IniStmtNode>
        {
            new IniAssignmentStmt(sec.StartLine, IniStmtPhase.Normal, "vs", vsRel, CleanTargetExpr: vsRel),
            new IniAssignmentStmt(sec.StartLine, IniStmtPhase.Normal, "ps", psRel, CleanTargetExpr: psRel),
            new IniAssignmentStmt(sec.StartLine, IniStmtPhase.Normal, "cache_on_iniparams", "auto", CleanTargetExpr: "auto")
        };

        var boundSrvSlots = new List<string>();
        var boundRtSlots = new List<string>();
        var lastDrawIdx = -1;
        for (var idx = sec.Statements.Count - 1; idx >= 0; idx--)
        {
            if (sec.Statements[idx] is IniDrawStmt || StatementContainsDraw(sec.Statements[idx]))
            {
                lastDrawIdx = idx;
                break;
            }
        }

        for (var idx = 0; idx < sec.Statements.Count; idx++)
        {
            var st = sec.Statements[idx];
            var afterFinalDraw = lastDrawIdx >= 0 && idx > lastDrawIdx;

            if (st is IniAssignmentStmt a)
            {
                var lhs = a.LeftTarget.Trim();
                var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                var lowerLhs = lhs.ToLowerInvariant();
                if (lowerLhs is "vs" or "ps" or "cs" or "gs" or "hs" or "ds") continue;
                if (slotBackupAliases.Contains(lhs) || slotBackupAliases.Contains(rhs)) continue;

                if (RenderTargetSlotRegex.IsMatch(lhs))
                {
                    if (afterFinalDraw) continue;
                    if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!rts.Contains(rhs, StringComparer.OrdinalIgnoreCase)) rts.Add(rhs);
                        if (!boundRtSlots.Contains(lhs, StringComparer.OrdinalIgnoreCase)) boundRtSlots.Add(lhs);
                    }
                    else
                    {
                        var trailingRt = ExtractTrailingResourceName(rhs);
                        if (trailingRt is not null)
                        {
                            if (!rts.Contains(trailingRt, StringComparer.OrdinalIgnoreCase)) rts.Add(trailingRt);
                            if (!boundRtSlots.Contains(lhs, StringComparer.OrdinalIgnoreCase)) boundRtSlots.Add(lhs);
                        }
                    }
                    stmts.Add(a);
                    continue;
                }

                if (PsSrvSlotRegex.IsMatch(lhs))
                {
                    if (afterFinalDraw) continue;
                    if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!srvs.Contains(rhs, StringComparer.OrdinalIgnoreCase)) srvs.Add(rhs);
                        if (!boundSrvSlots.Contains(lhs, StringComparer.OrdinalIgnoreCase)) boundSrvSlots.Add(lhs);
                    }
                    stmts.Add(a);
                    continue;
                }
            }
            else if (st is IniDrawStmt)
            {
                stmts.Add(st);
                continue;
            }

            stmts.Add(st);
        }

        // Explicitly unbind high SRV slots & offscreen MRT targets after draw so no resource stays pinned in RTV state.
        foreach (var srvSlot in boundSrvSlots)
        {
            stmts.Add(new IniAssignmentStmt(sec.EndLine, IniStmtPhase.Normal, srvSlot, "null", CleanTargetExpr: "null"));
        }
        foreach (var rtSlot in boundRtSlots)
        {
            stmts.Add(new IniAssignmentStmt(sec.EndLine, IniStmtPhase.Normal, rtSlot, "null", CleanTargetExpr: "null"));
        }
        stmts.Add(new IniRunStmt(sec.EndLine, IniStmtPhase.Post, "BuiltInCommandListUnbindAllRenderTargets"));

        return sec with { Statements = stmts };
    }

    private static (string? GuardCondition, List<IniStmtNode> CleanStatements) SanitizeOffscreenWrapperCommandList(
        IReadOnlyList<IniStmtNode> rawStmts,
        HashSet<string> liveBakerNames,
        HashSet<string> allBakerNames)
    {
        string? guardCond = null;
        var body = rawStmts;

        if (rawStmts.Count == 1
            && rawStmts[0] is IniIfChainStmt topIf
            && topIf.Branches.Count == 1
            && topIf.Branches[0].ConditionRaw is not null)
        {
            guardCond = topIf.Branches[0].ConditionRaw;
            body = topIf.Branches[0].Body;
        }

        // Collect game-RT / game-SRV backup resources (`Resource116 = ref o0`, `Resource125 = ref ps-t10`).
        var backupAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in EnumerateAllAssignments(body))
        {
            var lhs = a.LeftTarget.Trim();
            var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
            if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                && (RenderTargetSlotRegex.IsMatch(rhs) || PsSrvSlotRegex.IsMatch(rhs)))
            {
                backupAliases.Add(lhs);
            }
        }

        List<IniStmtNode> CleanList(IReadOnlyList<IniStmtNode> list)
        {
            var outList = new List<IniStmtNode>();
            foreach (var st in list)
            {
                switch (st)
                {
                    case IniRunStmt r:
                    {
                        var tgt = r.TargetSection.Trim();
                        if (allBakerNames.Contains(tgt) && !liveBakerNames.Contains(tgt))
                        {
                            continue;
                        }
                        outList.Add(r);
                        break;
                    }
                    case IniAssignmentStmt a:
                    {
                        var lhs = a.LeftTarget.Trim();
                        var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                        if (backupAliases.Contains(lhs) || backupAliases.Contains(rhs)) continue;
                        if (RenderTargetSlotRegex.IsMatch(lhs) || PsSrvSlotRegex.IsMatch(lhs)) continue;
                        outList.Add(a);
                        break;
                    }
                    case IniIfChainStmt ic:
                    {
                        // Drop post-bake DX11 `if ps-t10->Width != 4096 ... $v166 = 0` sanity probe blocks (ps-t10 was unbound).
                        if (ic.Branches.Any(b => b.ConditionRaw?.Contains("ps-t", StringComparison.OrdinalIgnoreCase) == true))
                        {
                            continue;
                        }

                        // Collapse `if $ready { $prev = $cur; $retry = -1 } else { ... }` to its success branch.
                        var rebuilt = ic.Branches
                            .Select(b => b with { Body = CleanList(b.Body) })
                            .Where(b => b.Body.Count > 0)
                            .ToList();
                        if (rebuilt.Count > 0)
                        {
                            outList.Add(ic with { Branches = rebuilt });
                        }
                        break;
                    }
                    default:
                        outList.Add(st);
                        break;
                }
            }
            return outList;
        }

        return (guardCond, CleanList(body));
    }

    private static List<IniStmtNode> StripCallsToHoistedWrappers(
        IReadOnlyList<IniStmtNode> stmts,
        HashSet<string> wrapperNames,
        out bool changed)
    {
        changed = false;
        var outList = new List<IniStmtNode>(stmts.Count);
        foreach (var st in stmts)
        {
            if (st is IniRunStmt r && wrapperNames.Contains(r.TargetSection.Trim()))
            {
                changed = true;
                continue;
            }
            if (st is IniIfChainStmt ic)
            {
                var subChanged = false;
                var newBranches = new List<IniIfBranch>(ic.Branches.Count);
                foreach (var br in ic.Branches)
                {
                    var nb = StripCallsToHoistedWrappers(br.Body, wrapperNames, out var bc);
                    subChanged |= bc;
                    if (nb.Count > 0 || br.ConditionRaw is null)
                    {
                        newBranches.Add(br with { Body = nb });
                    }
                }
                if (subChanged)
                {
                    changed = true;
                    if (newBranches.All(b => b.Body.Count == 0)) continue;
                    outList.Add(ic with { Branches = newBranches });
                    continue;
                }
            }
            outList.Add(st);
        }
        return outList;
    }

    private static HashSet<string> CollectInputSrvResources(IReadOnlyList<IniStmtNode> stmts)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in EnumerateAllAssignments(stmts))
        {
            if (!RenderTargetSlotRegex.IsMatch(a.LeftTarget.Trim()))
            {
                var res = ExtractTrailingResourceName(a.CleanTargetExpr ?? a.RightRawValue);
                if (res is not null)
                {
                    set.Add(res);
                }
            }
        }
        return set;
    }

    private static HashSet<string> CollectReferencedResources(IReadOnlyList<IniStmtNode> stmts)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in EnumerateAllAssignments(stmts))
        {
            var res = ExtractTrailingResourceName(a.CleanTargetExpr ?? a.RightRawValue);
            if (res is not null)
            {
                set.Add(res);
            }
        }
        return set;
    }

    private static string? ExtractTrailingResourceName(string? rawExpr)
    {
        if (string.IsNullOrWhiteSpace(rawExpr))
        {
            return null;
        }

        var trimmed = rawExpr.Trim();
        if (trimmed.StartsWith("Resource", StringComparison.OrdinalIgnoreCase) && !trimmed.Any(char.IsWhiteSpace))
        {
            return trimmed;
        }

        var m = Regex.Match(trimmed, @"(?:^|\s)(Resource[^\s;]+)$", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static List<IniStmtNode> StripDeadResourceAliases(
        IReadOnlyList<IniStmtNode> stmts,
        HashSet<string> deadResources,
        out bool changed)
    {
        changed = false;
        var outList = new List<IniStmtNode>(stmts.Count);
        foreach (var st in stmts)
        {
            if (st is IniAssignmentStmt a)
            {
                var lhs = a.LeftTarget.Trim();
                var rhsRes = ExtractTrailingResourceName(a.CleanTargetExpr ?? a.RightRawValue);
                if (deadResources.Contains(lhs) || (rhsRes is not null && deadResources.Contains(rhsRes)))
                {
                    changed = true;
                    continue;
                }
            }
            else if (st is IniIfChainStmt ic)
            {
                var subChanged = false;
                var newBranches = new List<IniIfBranch>(ic.Branches.Count);
                foreach (var br in ic.Branches)
                {
                    var nb = StripDeadResourceAliases(br.Body, deadResources, out var bc);
                    subChanged |= bc;
                    newBranches.Add(br with { Body = nb });
                }
                if (subChanged)
                {
                    changed = true;
                    outList.Add(ic with { Branches = newBranches });
                    continue;
                }
            }
            outList.Add(st);
        }
        return outList;
    }

    private static bool StatementContainsDraw(IniStmtNode stmt)
    {
        if (stmt is IniDrawStmt) return true;
        if (stmt is IniIfChainStmt ic)
        {
            return ic.Branches.Any(b => b.Body.Any(StatementContainsDraw));
        }
        return false;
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

    private static readonly Regex ComputeSlotRegex = new(
        @"^cs-(?:t|u|cb)\d+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Generically splits and hoists Compute <c>RWTexture2D</c> texture bakers (e.g. runtime recolor/re-tone CS)
    /// that are invoked inside 3D Draw <c>[TextureOverride*]</c> paths:
    /// 1) Precompiles the compute shader to retail-signed SM6 <c>.cso</c>.
    /// 2) Splits the 3D-draw wrapper <c>CommandList</c> so the 3D Draw path only captures the live source texture alias
    ///    (<c>ResourceV4TexBakeSrc_* = ref &lt;SrcRes&gt;</c>) and binds the baked output texture when ready.
    /// 3) Hoists the actual dirty-checked compute dispatch into <c>[CommandList_*_V4Bake]</c> scheduled inside
    ///    <c>[CommandList_PreSkin_*]</c>, satisfying strict DX12 zero-compute-in-3D-draw rules.
    /// </summary>
    private static void Hoist3dDrawComputeTextureBakers(
        ModExecutionGraph meg,
        List<(ClassifiedCustomShaderInfo Info, IniDocumentNode Doc, IniSectionNode Section)> computeTexBakers)
    {
        var bakerByName = computeTexBakers.ToDictionary(x => x.Section.Name, x => x, StringComparer.OrdinalIgnoreCase);

        // Collect all sections transitively reachable from 3D Draw `[TextureOverride*]` or `[Present]` sections
        // (DX12 cannot run Compute Dispatch inside 3D Draw OR inside Present 2D overlay passes).
        var reachableFrom3dDraw = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if ((sec.Kind == IniSectionKind.TextureOverride || sec.Kind == IniSectionKind.Present)
                    && !meg.PrunedSectionNames.Contains(sec.Name))
                {
                    if (reachableFrom3dDraw.Add(sec.Name))
                    {
                        queue.Enqueue(sec.Name);
                    }
                }
            }
        }

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!meg.CallGraph.TryGetValue(cur, out var callees)) continue;
            foreach (var callee in callees)
            {
                if (!meg.PrunedSectionNames.Contains(callee) && reachableFrom3dDraw.Add(callee))
                {
                    queue.Enqueue(callee);
                }
            }
        }

        // Find CommandLists reachable from 3D Draw that directly invoke any Compute RWTexture2D baker.
        var drawWrapperCmdNames = meg.CallGraph
            .Where(kv => kv.Key.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)
                         && reachableFrom3dDraw.Contains(kv.Key)
                         && !meg.PrunedSectionNames.Contains(kv.Key)
                         && kv.Value.Any(c => bakerByName.ContainsKey(c)))
            .Select(kv => kv.Key)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (drawWrapperCmdNames.Count == 0)
        {
            foreach (var cb in computeTexBakers)
            {
                meg.Diagnostics.RecordShaderDecision(cb.Section.Name, cb.Info.Category, "NativePreSkinComputeTextureBake", cb.Info.Sm6SignedDxil, cb.Info.Reason);
            }
            return;
        }

        // Precompile every referenced compute texture baker to retail-signed SM6 `.cso`.
        var compiledBakers = new Dictionary<string, IniSectionNode>(StringComparer.OrdinalIgnoreCase);
        var referencedBakerNames = drawWrapperCmdNames
            .SelectMany(w => meg.CallGraph[w].Where(c => bakerByName.ContainsKey(c)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var bakerName in referencedBakerNames)
        {
            var cb = bakerByName[bakerName];
            var csAssign = cb.Section.Statements.OfType<IniAssignmentStmt>()
                .FirstOrDefault(a => a.LeftTarget.Equals("cs", StringComparison.OrdinalIgnoreCase));
            if (csAssign is null) continue;

            var safeStem = Regex.Replace(bakerName, @"[^A-Za-z0-9_]", "_");
            var csRel = meg.TryPrecompileShaderToSm6Cso(
                cb.Doc.BaseDirPosix,
                (csAssign.CleanTargetExpr ?? csAssign.RightRawValue).Trim(),
                HlslStageKind.Compute,
                $"v4_cs_{safeStem}");
            if (csRel is null) continue;

            compiledBakers[bakerName] = SanitizeComputeTextureBakerSection(cb.Section, csRel);
            meg.Diagnostics.RecordShaderDecision(
                bakerName,
                cb.Info.Category,
                "HoistedPreSkinSm6ComputeTextureBake",
                true,
                $"Precompiled SM6 CS ({csRel}) and hoisted from 3D Draw to [CommandList_PreSkin_*]");
        }

        if (compiledBakers.Count == 0)
        {
            return;
        }

        var compiledBakerNames = compiledBakers.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var bakerAliasSlots = ExtractComputeBakerAliasSlots(compiledBakers);
        var promotedCallersByBaker = new Dictionary<string, (int Total, int Promoted)>(StringComparer.OrdinalIgnoreCase);
        var pendingBakeEntries = new List<(
            string CmdName,
            string HoistedCmdName,
            string? AliasResName,
            string? ShadowedPbSlot,
            string? ShadowResName,
            List<string> CalledCompiled,
            List<IniStmtNode> HoistedStmts)>();

        foreach (var cmdName in drawWrapperCmdNames)
        {
            var foundCmd = meg.FindSection(cmdName);
            if (foundCmd is null) continue;
            var cmdSec = foundCmd.Value.Section;

            var calledCompiled = meg.CallGraph[cmdName]
                .Where(c => compiledBakers.ContainsKey(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (calledCompiled.Count == 0) continue;

            var srcRes = DetectComputeBakeSourceResource(cmdSec.Statements, compiledBakers, calledCompiled);
            var safeCmdStem = Regex.Replace(cmdName, @"[^A-Za-z0-9_]", "_");
            var aliasResName = srcRes is not null ? $"ResourceV4TexBakeSrc_{safeCmdStem}" : null;
            var hoistedCmdName = $"{cmdName}_V4Bake";

            // In DX12 pb_core.ini, `Resource\PB\*` aliases use `alias_scope = draw` (executor-local),
            // so `ResourceV4TexBakeSrc_* = ref Resource\PB\Diffuse` cannot resolve via global `gResourceAliases`.
            // Route draw-time reads/captures through a mod-local non-draw-local shadow resource mirrored on PB slot writes.
            string? shadowedPbSlot = null;
            string? shadowResName = null;
            if (srcRes is not null)
            {
                var pbSlotM = Regex.Match(srcRes, @"^Resource\\(?:ZZMI|PB)\\(Diffuse|NormalMap|LightMap|MaterialMap|GlowMap|MaskMap|MatCap|StockingMap|RampMap)$", RegexOptions.IgnoreCase);
                if (pbSlotM.Success)
                {
                    var slotName = pbSlotM.Groups[1].Value;
                    shadowedPbSlot = $@"Resource\PB\{slotName}";
                    shadowResName = $"ResourceV4PbBakeShadow_{slotName}";
                }
            }

            // DX12 Compute UAV binding (`DX12CustomCompute::ResolveTexture`) only allows UAV writes to
            // persistent `RWTexture2D` resources with static dimensions (not dynamic `copy_desc` captures or alias indirections).
            // Statically resolve source image dimensions from VFS to promote the bake target into a persistent `RWTexture2D`
            // and bind `cs-u*` / `cs-t*` directly in the hoisted PreSkin CommandList.
            var promotedDirectOutTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var directAliasToSlot = new Dictionary<string, (string Slot, bool IsUav)>(StringComparer.OrdinalIgnoreCase);
            var outTexRes = DetectComputeBakeOutputResource(cmdSec.Statements, calledCompiled, bakerAliasSlots);
            if (outTexRes is not null
                && srcRes is not null
                && meg.Resources.TryGetValue(outTexRes, out var outResNode)
                && TryResolveBakeSourceDimensions(meg, cmdName, srcRes, out var bakeW, out var bakeH))
            {
                var uavAliases = new List<(string Alias, string Slot)>();
                var srvAliases = new List<(string Alias, string Slot)>();
                foreach (var bName in calledCompiled)
                {
                    if (!bakerAliasSlots.TryGetValue(bName, out var slotInfo)) continue;
                    foreach (var (alias, slot) in slotInfo.UavByAlias) uavAliases.Add((alias, slot));
                    foreach (var (alias, slot) in slotInfo.SrvByAlias) srvAliases.Add((alias, slot));
                }

                if (uavAliases.Count > 0)
                {
                    var updatedProps = new Dictionary<string, string>(outResNode.Properties, StringComparer.OrdinalIgnoreCase)
                    {
                        ["type"] = "RWTexture2D",
                        ["width"] = bakeW.ToString(CultureInfo.InvariantCulture),
                        ["height"] = bakeH.ToString(CultureInfo.InvariantCulture),
                        ["mips"] = "1"
                    };
                    if (!updatedProps.ContainsKey("format"))
                    {
                        updatedProps["format"] = "R8G8B8A8_UNORM";
                    }
                    updatedProps.Remove("bind_flags");
                    var updatedResStmts = updatedProps
                        .Select(kv => (IniStmtNode)new IniAssignmentStmt(
                            outResNode.Section.StartLine,
                            IniStmtPhase.Normal,
                            kv.Key,
                            kv.Value,
                            CleanTargetExpr: kv.Value))
                        .ToList();
                    meg.ReplaceSectionStatements(outTexRes, updatedResStmts);

                    promotedDirectOutTargets.Add(outTexRes);
                    foreach (var (alias, slot) in uavAliases) directAliasToSlot[alias] = (slot, true);
                    foreach (var (alias, slot) in srvAliases) directAliasToSlot[alias] = (slot, false);
                }
            }

            var isPromoted = promotedDirectOutTargets.Count > 0;
            foreach (var bName in calledCompiled)
            {
                promotedCallersByBaker.TryGetValue(bName, out var counts);
                promotedCallersByBaker[bName] = (counts.Total + 1, counts.Promoted + (isPromoted ? 1 : 0));
            }

            var drawStmts = RewriteComputeBakerCallerForDraw(
                cmdSec.Statements,
                compiledBakerNames,
                srcRes,
                aliasResName,
                shadowResName);

            var missingFileResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (rName, rNode) in meg.Resources)
            {
                if (rNode.Properties.ContainsKey("filename")
                    && (string.IsNullOrWhiteSpace(rNode.ResolvedVfsPath) || !meg.Vfs.HasBytes(rNode.ResolvedVfsPath)))
                {
                    missingFileResources.Add(rName);
                }
            }

            var hoistedStmts = RewriteComputeBakerForPreSkin(
                cmdSec.Statements,
                srcRes,
                aliasResName,
                promotedDirectOutTargets,
                directAliasToSlot,
                missingFileResources);

            meg.ReplaceSectionStatements(cmdName, drawStmts);
            pendingBakeEntries.Add((cmdName, hoistedCmdName, aliasResName, shadowedPbSlot, shadowResName, calledCompiled, hoistedStmts));
        }

        // For any compiled compute texture baker whose callers ALL pass direct `cs-u*` / `cs-t*` bindings,
        // strip the now-redundant alias-slot assignments from the `[CustomShader*]` body so caller bindings pass through.
        foreach (var (bName, counts) in promotedCallersByBaker)
        {
            if (counts.Total > 0 && counts.Total == counts.Promoted
                && compiledBakers.TryGetValue(bName, out var bSec)
                && bakerAliasSlots.TryGetValue(bName, out var slotInfo))
            {
                var slotsToStrip = new HashSet<string>(
                    slotInfo.UavByAlias.Values.Concat(slotInfo.SrvByAlias.Values),
                    StringComparer.OrdinalIgnoreCase);
                if (slotsToStrip.Count > 0)
                {
                    var stripped = bSec.Statements
                        .Where(st => st is not IniAssignmentStmt a || !slotsToStrip.Contains(a.LeftTarget.Trim()))
                        .ToList();
                    compiledBakers[bName] = bSec with { Statements = stripped };
                }
            }
        }

        foreach (var entry in pendingBakeEntries)
        {
            meg.HoistedComputeTextureBakes.Add(new V4HoistedComputeTextureBakePlan(
                SourceCommandListName: entry.CmdName,
                HoistedCommandListName: entry.HoistedCmdName,
                CapturedSourceAliasResource: entry.AliasResName,
                HoistedCommandListStatements: entry.HoistedStmts,
                EmittedBakeShaderSections: entry.CalledCompiled.Select(c => compiledBakers[c]).ToList(),
                ShadowedPbSlotResource: entry.ShadowedPbSlot,
                ShadowResourceName: entry.ShadowResName));
        }

        // Remove raw DX11 `.hlsl` Compute baker sections from intermediate AST so V3ScheduleEmitter does not emit them;
        // V4IniCodeGenerator emits the precompiled SM6 `.cso` sections deterministically.
        meg.RemoveSectionsWhere(s => s.Kind == IniSectionKind.CustomShader && compiledBakerNames.Contains(s.Name));

        meg.Diagnostics.AddInfo(
            "V4_COMPUTE_TEX_BAKE_HOISTED",
            nameof(OffscreenBakeBuilder),
            null,
            $"已将 {meg.HoistedComputeTextureBakes.Count} 个 3D 绘制期 Compute 贴图烘焙段拆分并提升至 [CommandList_PreSkin_*] 异步执行（{compiledBakers.Count} 个 SM6 计算着色器）。");
    }

    private static IniSectionNode SanitizeComputeTextureBakerSection(IniSectionNode sec, string csRel)
    {
        var slotBackupAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in EnumerateAllAssignments(sec.Statements))
        {
            var lhs = a.LeftTarget.Trim();
            var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
            if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase) && ComputeSlotRegex.IsMatch(rhs))
            {
                slotBackupAliases.Add(lhs);
            }
        }

        var stmts = new List<IniStmtNode>
        {
            new IniAssignmentStmt(sec.StartLine, IniStmtPhase.Normal, "cs", csRel, CleanTargetExpr: csRel)
        };

        var boundSlots = new List<string>();
        var seenDispatch = false;

        foreach (var st in sec.Statements)
        {
            if (st is IniAssignmentStmt a)
            {
                var lhs = a.LeftTarget.Trim();
                var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                var lowerLhs = lhs.ToLowerInvariant();
                if (lowerLhs is "cs" or "flags") continue;
                if (slotBackupAliases.Contains(lhs) || slotBackupAliases.Contains(rhs)) continue;

                if (ComputeSlotRegex.IsMatch(lhs))
                {
                    if (seenDispatch) continue;
                    if (!boundSlots.Contains(lhs, StringComparer.OrdinalIgnoreCase))
                    {
                        boundSlots.Add(lhs);
                    }
                    stmts.Add(a);
                    continue;
                }

                if (lowerLhs is "dispatch" or "dispatch_indirect")
                {
                    seenDispatch = true;
                }
            }
            stmts.Add(st);
        }

        foreach (var slot in boundSlots)
        {
            stmts.Add(new IniAssignmentStmt(sec.EndLine, IniStmtPhase.Normal, slot, "null", CleanTargetExpr: "null"));
        }

        return sec with { Statements = stmts };
    }

    private static string? DetectComputeBakeSourceResource(
        IReadOnlyList<IniStmtNode> stmts,
        Dictionary<string, IniSectionNode> compiledBakers,
        List<string> calledBakers)
    {
        // Priority 1: `<OutRes> = copy_desc <SrcRes>` unambiguously identifies the source texture being cloned & baked.
        foreach (var a in EnumerateAllAssignments(stmts))
        {
            if (a.Modifier == IniBindModifier.CopyDesc)
            {
                var src = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                if (src.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                {
                    return src;
                }
            }
        }

        // Priority 2: Resource alias assigned into a `cs-t*` input resource of the baker.
        var bakerSrvInputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var bName in calledBakers)
        {
            if (!compiledBakers.TryGetValue(bName, out var bSec)) continue;
            foreach (var a in EnumerateAllAssignments(bSec.Statements))
            {
                if (a.LeftTarget.Trim().StartsWith("cs-t", StringComparison.OrdinalIgnoreCase))
                {
                    var res = ExtractTrailingResourceName(a.CleanTargetExpr ?? a.RightRawValue);
                    if (res is not null) bakerSrvInputs.Add(res);
                }
            }
        }

        foreach (var a in EnumerateAllAssignments(stmts))
        {
            if (bakerSrvInputs.Contains(a.LeftTarget.Trim()) && a.Modifier == IniBindModifier.Ref)
            {
                var src = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                if (src.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                {
                    return src;
                }
            }
        }

        return null;
    }

    private static List<IniStmtNode> RewriteComputeBakerCallerForDraw(
        IReadOnlyList<IniStmtNode> stmts,
        HashSet<string> bakerNames,
        string? srcRes,
        string? aliasResName,
        string? shadowResName)
    {
        var captureSrc = shadowResName ?? srcRes;
        var srcTokenRx = srcRes is not null && shadowResName is not null
            ? new Regex($@"(?<![A-Za-z0-9_\\]){Regex.Escape(srcRes)}(?![A-Za-z0-9_\\])", RegexOptions.IgnoreCase)
            : null;

        string? RewriteReadExpr(string? expr) =>
            expr is null || srcTokenRx is null || shadowResName is null ? expr : srcTokenRx.Replace(expr, shadowResName);

        List<IniStmtNode> Walk(IReadOnlyList<IniStmtNode> list)
        {
            var outList = new List<IniStmtNode>(list.Count);
            foreach (var st in list)
            {
                if (st is IniRunStmt r && bakerNames.Contains(r.TargetSection.Trim()))
                {
                    if (aliasResName is not null && captureSrc is not null)
                    {
                        outList.Add(new IniAssignmentStmt(
                            st.LineNumber,
                            IniStmtPhase.Normal,
                            aliasResName,
                            $"ref {captureSrc}",
                            Modifier: IniBindModifier.Ref,
                            CleanTargetExpr: captureSrc));
                    }
                    continue;
                }

                if (st is IniIfChainStmt ic)
                {
                    if (StatementCallsAny(ic, bakerNames))
                    {
                        var writesSrc = srcRes is not null && StatementWritesTarget(ic, srcRes);
                        if (!writesSrc)
                        {
                            // Inner dirty-check compute dispatch block: replace with lightweight alias capture in 3D Draw.
                            if (aliasResName is not null && captureSrc is not null)
                            {
                                outList.Add(new IniAssignmentStmt(
                                    st.LineNumber,
                                    IniStmtPhase.Normal,
                                    aliasResName,
                                    $"ref {captureSrc}",
                                    Modifier: IniBindModifier.Ref,
                                    CleanTargetExpr: captureSrc));
                            }
                            continue;
                        }
                    }

                    var newBranches = ic.Branches
                        .Select(br =>
                        {
                            var condRaw = RewriteReadExpr(br.ConditionRaw);
                            var condAst = condRaw != br.ConditionRaw && condRaw is not null
                                ? IniExprParser.TryParse(condRaw, out _) ?? br.ConditionAst
                                : br.ConditionAst;
                            return br with
                            {
                                ConditionRaw = condRaw,
                                ConditionAst = condAst,
                                Body = Walk(br.Body)
                            };
                        })
                        .Where(br => br.Body.Count > 0 || br.ConditionRaw is null)
                        .ToList();
                    if (newBranches.Count > 0)
                    {
                        outList.Add(ic with { Branches = newBranches });
                    }
                    continue;
                }

                if (st is IniVarDeclStmt vd && srcTokenRx is not null && vd.InitialValueExpr is not null)
                {
                    var newInit = RewriteReadExpr(vd.InitialValueExpr);
                    outList.Add(newInit != vd.InitialValueExpr ? vd with { InitialValueExpr = newInit } : vd);
                    continue;
                }

                if (st is IniAssignmentStmt a && srcTokenRx is not null)
                {
                    var lhs = a.LeftTarget.Trim();
                    // Keep output bind-back writes targeting `<srcRes>` (`Resource\ZZMI\Diffuse = ref ResourceMSColor_*`) intact,
                    // while rewriting reads of `<srcRes>` on the RHS to `<shadowResName>`.
                    var newRhs = RewriteReadExpr(a.RightRawValue) ?? a.RightRawValue;
                    var newClean = RewriteReadExpr(a.CleanTargetExpr);
                    if (newRhs != a.RightRawValue || newClean != a.CleanTargetExpr)
                    {
                        outList.Add(a with { RightRawValue = newRhs, CleanTargetExpr = newClean });
                        continue;
                    }
                }

                outList.Add(st);
            }
            return outList;
        }

        return Walk(stmts);
    }

    private static List<IniStmtNode> RewriteComputeBakerForPreSkin(
        IReadOnlyList<IniStmtNode> stmts,
        string? srcRes,
        string? aliasResName,
        HashSet<string> promotedDirectOutTargets,
        Dictionary<string, (string Slot, bool IsUav)> directAliasToSlot,
        HashSet<string>? missingFileResources = null)
    {
        var tokenRx = srcRes is not null && aliasResName is not null
            ? new Regex($@"(?<![A-Za-z0-9_\\]){Regex.Escape(srcRes)}(?![A-Za-z0-9_\\])", RegexOptions.IgnoreCase)
            : null;

        string? ReplaceToken(string? text)
        {
            if (text is null || tokenRx is null || aliasResName is null) return text;
            return tokenRx.Replace(text, aliasResName);
        }

        bool IsPromotedOutGuardCondition(string? cond)
        {
            if (string.IsNullOrWhiteSpace(cond) || promotedDirectOutTargets.Count == 0) return false;
            var m = Regex.Match(cond.Trim(), @"^@(Resource[A-Za-z0-9_.-]+)[ \t]*!=[ \t]*0$", RegexOptions.IgnoreCase);
            return m.Success && promotedDirectOutTargets.Contains(m.Groups[1].Value);
        }

        List<IniStmtNode> Walk(IReadOnlyList<IniStmtNode> list)
        {
            var outList = new List<IniStmtNode>(list.Count);
            foreach (var st in list)
            {
                switch (st)
                {
                    case IniDrawStmt d:
                    {
                        // Drop 3D mesh draw commands (`drawindexed`, `draw`, `drawindexedinstanced`) when a compute
                        // texture baker is inlined inside a 3D IB/VB draw CommandList; keep only compute `dispatch`.
                        if (!d.DrawCommand.Trim().StartsWith("dispatch", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        outList.Add(d);
                        break;
                    }
                    case IniRunStmt r:
                    {
                        // Drop 3D material/framework calls (e.g., `CommandList\ZZMI\SetTextures`, `CommandList\PB\SetTextures`,
                        // `BuiltInCommandList*`) that belong exclusively to 3D draw passes.
                        var target = r.TargetSection.Trim();
                        if (target.StartsWith(@"CommandList\ZZMI\", StringComparison.OrdinalIgnoreCase)
                            || target.StartsWith(@"CommandList\PB\", StringComparison.OrdinalIgnoreCase)
                            || target.StartsWith("BuiltInCommandList", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        outList.Add(r);
                        break;
                    }
                    case IniAssignmentStmt a:
                    {
                        var lhs = a.LeftTarget.Trim();
                        var rhsClean = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                        // Drop 3D-draw bind-back assignments that write to `<SrcRes>` (e.g. `Resource\ZZMI\Diffuse = ref Out unless_null`).
                        if (srcRes is not null && lhs.Equals(srcRes, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        // Drop 3D mesh/material pipeline bindings (`ib`, `vb*`, `ps-t*`, `Resource\ZZMI\*`, `Resource\PB\*`)
                        // and 3D slot save/restore aliases (`ResourceTmp = ref vb0`) when hoisted from a 3D draw CommandList.
                        if (ThreeDDrawSlotRegex.IsMatch(lhs)
                            || ThreeDDrawSlotRegex.IsMatch(rhsClean)
                            || lhs.StartsWith(@"Resource\ZZMI\", StringComparison.OrdinalIgnoreCase)
                            || lhs.StartsWith(@"Resource\PB\", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        // Drop `copy_desc` on promoted persistent `RWTexture2D` outputs so DX12 keeps its UAV-capable backing.
                        if (a.Modifier == IniBindModifier.CopyDesc && promotedDirectOutTargets.Contains(lhs))
                        {
                            continue;
                        }
                        // Rewrite alias bindings (`ResourceMSColorTarget = ref ResourceMSColor_*` / `= null`) directly to `cs-u*` / `cs-t*`.
                        if (directAliasToSlot.TryGetValue(lhs, out var directSlot))
                        {
                            var rewrittenClean = ReplaceToken(rhsClean) ?? rhsClean;
                            if (rewrittenClean.Equals("null", StringComparison.OrdinalIgnoreCase))
                            {
                                outList.Add(new IniAssignmentStmt(a.LineNumber, a.Phase, directSlot.Slot, "null", CleanTargetExpr: "null"));
                            }
                            else if (directSlot.IsUav)
                            {
                                outList.Add(new IniAssignmentStmt(a.LineNumber, a.Phase, directSlot.Slot, rewrittenClean, CleanTargetExpr: rewrittenClean));
                            }
                            else
                            {
                                outList.Add(new IniAssignmentStmt(a.LineNumber, a.Phase, directSlot.Slot, $"ref {rewrittenClean}", Modifier: IniBindModifier.Ref, CleanTargetExpr: rewrittenClean));
                            }
                            continue;
                        }
                        var newRaw = ReplaceToken(a.RightRawValue) ?? a.RightRawValue;
                        var newClean = ReplaceToken(a.CleanTargetExpr);
                        if (missingFileResources is not null
                            && ComputeSlotRegex.IsMatch(lhs)
                            && missingFileResources.Contains(newClean ?? newRaw.Trim()))
                        {
                            outList.Add(new IniAssignmentStmt(a.LineNumber, a.Phase, lhs, "null", CleanTargetExpr: "null"));
                            break;
                        }
                        outList.Add(a with { RightRawValue = newRaw, CleanTargetExpr = newClean });
                        break;
                    }
                    case IniVarDeclStmt v:
                    {
                        outList.Add(v with { InitialValueExpr = ReplaceToken(v.InitialValueExpr) });
                        break;
                    }
                    case IniIfChainStmt ic:
                    {
                        // Unwrap `if @ResourceMSColor_* != 0` once promoted to persistent RWTexture2D,
                        // since persistent RWTexture2D is lazily created on first UAV dispatch.
                        if (ic.Branches.Count == 1 && IsPromotedOutGuardCondition(ic.Branches[0].ConditionRaw))
                        {
                            outList.AddRange(Walk(ic.Branches[0].Body));
                            break;
                        }
                        var rebuilt = ic.Branches
                            .Select(br => br with
                            {
                                ConditionRaw = ReplaceToken(br.ConditionRaw),
                                Body = Walk(br.Body)
                            })
                            .Where(br => br.Body.Count > 0)
                            .ToList();
                        if (rebuilt.Count > 0)
                        {
                            outList.Add(ic with { Branches = rebuilt });
                        }
                        break;
                    }
                    default:
                        outList.Add(st);
                        break;
                }
            }
            return outList;
        }

        return Walk(stmts);
    }

    private sealed record ComputeBakerAliasSlots(
        Dictionary<string, string> UavByAlias,
        Dictionary<string, string> SrvByAlias);

    private static Dictionary<string, ComputeBakerAliasSlots> ExtractComputeBakerAliasSlots(
        Dictionary<string, IniSectionNode> compiledBakers)
    {
        var result = new Dictionary<string, ComputeBakerAliasSlots>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, sec) in compiledBakers)
        {
            var uavByAlias = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var srvByAlias = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in EnumerateAllAssignments(sec.Statements))
            {
                var lhs = a.LeftTarget.Trim();
                var rhs = ExtractTrailingResourceName(a.CleanTargetExpr ?? a.RightRawValue);
                if (rhs is null) continue;
                if (lhs.StartsWith("cs-u", StringComparison.OrdinalIgnoreCase))
                {
                    uavByAlias.TryAdd(rhs, lhs);
                }
                else if (lhs.StartsWith("cs-t", StringComparison.OrdinalIgnoreCase))
                {
                    srvByAlias.TryAdd(rhs, lhs);
                }
            }
            result[name] = new ComputeBakerAliasSlots(uavByAlias, srvByAlias);
        }
        return result;
    }

    private static string? DetectComputeBakeOutputResource(
        IReadOnlyList<IniStmtNode> stmts,
        List<string> calledCompiled,
        Dictionary<string, ComputeBakerAliasSlots> bakerAliasSlots)
    {
        foreach (var a in EnumerateAllAssignments(stmts))
        {
            if (a.Modifier == IniBindModifier.CopyDesc)
            {
                var lhs = a.LeftTarget.Trim();
                if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                {
                    return lhs;
                }
            }
        }

        var uavAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var bName in calledCompiled)
        {
            if (bakerAliasSlots.TryGetValue(bName, out var info))
            {
                foreach (var alias in info.UavByAlias.Keys) uavAliases.Add(alias);
            }
        }

        foreach (var a in EnumerateAllAssignments(stmts))
        {
            if (uavAliases.Contains(a.LeftTarget.Trim()))
            {
                var rhs = ExtractTrailingResourceName(a.CleanTargetExpr ?? a.RightRawValue);
                if (rhs is not null) return rhs;
            }
        }

        return null;
    }

    private static bool TryResolveBakeSourceDimensions(
        ModExecutionGraph meg,
        string cmdName,
        string srcRes,
        out int width,
        out int height)
    {
        width = 0;
        height = 0;
        var candidateResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void ScanBlock(IReadOnlyList<IniStmtNode> block, List<string> currentBindings)
        {
            foreach (var st in block)
            {
                switch (st)
                {
                    case IniAssignmentStmt a:
                    {
                        if (a.LeftTarget.Trim().Equals(srcRes, StringComparison.OrdinalIgnoreCase))
                        {
                            var rhs = ExtractTrailingResourceName(a.CleanTargetExpr ?? a.RightRawValue);
                            if (rhs is not null)
                            {
                                currentBindings.Clear();
                                currentBindings.Add(rhs);
                            }
                        }
                        break;
                    }
                    case IniRunStmt r:
                    {
                        if (r.TargetSection.Trim().Equals(cmdName, StringComparison.OrdinalIgnoreCase))
                        {
                            foreach (var c in currentBindings) candidateResources.Add(c);
                        }
                        break;
                    }
                    case IniIfChainStmt ic:
                    {
                        var before = new List<string>(currentBindings);
                        var unionAfter = new HashSet<string>(before, StringComparer.OrdinalIgnoreCase);
                        foreach (var br in ic.Branches)
                        {
                            var branchState = new List<string>(before);
                            ScanBlock(br.Body, branchState);
                            foreach (var c in branchState) unionAfter.Add(c);
                        }
                        currentBindings.Clear();
                        currentBindings.AddRange(unionAfter);
                        break;
                    }
                }
            }
        }

        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (meg.PrunedSectionNames.Contains(sec.Name)) continue;
                if (!sec.Statements.Any(s => StatementCallsAny(s, [cmdName])))
                {
                    continue;
                }
                ScanBlock(sec.Statements, []);
            }
        }

        foreach (var cand in candidateResources)
        {
            if (!meg.Resources.TryGetValue(cand, out var node)
                || string.IsNullOrWhiteSpace(node.ResolvedVfsPath)
                || !meg.Vfs.HasBytes(node.ResolvedVfsPath))
            {
                continue;
            }
            if (TryReadTextureDimensions(meg.Vfs.ReadBytes(node.ResolvedVfsPath), out var w, out var h)
                && w > 0 && h > 0 && w <= 8192 && h <= 8192)
            {
                if (w * h > width * height)
                {
                    width = w;
                    height = h;
                }
            }
        }

        return width > 0 && height > 0;
    }

    private static void PromoteDimensionlessUavCopyTargets(ModExecutionGraph meg)
    {
        var dimensionlessUavs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (resName, rNode) in meg.Resources)
        {
            if (rNode.Properties.ContainsKey("filename")) continue;
            var isUav = (rNode.Properties.TryGetValue("mode", out var modeVal) && modeVal.Equals("uav", StringComparison.OrdinalIgnoreCase))
                        || (rNode.Properties.TryGetValue("type", out var typeVal) && typeVal.StartsWith("RWTexture2D", StringComparison.OrdinalIgnoreCase));
            if (!isUav) continue;
            if (rNode.Properties.ContainsKey("width") && rNode.Properties.ContainsKey("height")) continue;
            dimensionlessUavs.Add(resName);
        }
        if (dimensionlessUavs.Count == 0) return;

        // Collect all copy/copy_desc edges (`dst -> {srcs}`) and track which UAVs are actually bound to `cs-u*`.
        var boundAsComputeUav = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var copySourcesByDst = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var sectionsWithCsUav = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (meg.PrunedSectionNames.Contains(sec.Name)) continue;
                HashSet<string>? secUavs = null;
                foreach (var a in EnumerateAllAssignments(sec.Statements))
                {
                    var lhs = a.LeftTarget.Trim();
                    var rhs = ExtractTrailingResourceName(a.CleanTargetExpr ?? a.RightRawValue);
                    if (rhs is null) continue;

                    if (Regex.IsMatch(lhs, @"^cs-u\d+$", RegexOptions.IgnoreCase) && dimensionlessUavs.Contains(rhs))
                    {
                        boundAsComputeUav.Add(rhs);
                        secUavs ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        secUavs.Add(rhs);
                    }
                    else if ((a.Modifier == IniBindModifier.Copy || a.Modifier == IniBindModifier.CopyDesc)
                             && dimensionlessUavs.Contains(lhs))
                    {
                        if (!copySourcesByDst.TryGetValue(lhs, out var set))
                        {
                            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            copySourcesByDst[lhs] = set;
                        }
                        set.Add(rhs);
                    }
                }
                if (secUavs is not null)
                {
                    sectionsWithCsUav[sec.Name] = secUavs;
                }
            }
        }

        if (boundAsComputeUav.Count == 0 || copySourcesByDst.Count == 0) return;

        // Resolve `(width, height)` per UAV by following copy chains up to depth 4 to any VFS texture or sized resource.
        var resolvedDims = new Dictionary<string, (int Width, int Height)>(StringComparer.OrdinalIgnoreCase);
        bool TryResolveCopyChainDims(string resName, HashSet<string> visited, out int w, out int h)
        {
            w = 0;
            h = 0;
            if (resolvedDims.TryGetValue(resName, out var cached))
            {
                (w, h) = cached;
                return true;
            }
            if (!visited.Add(resName) || visited.Count > 6) return false;

            if (meg.Resources.TryGetValue(resName, out var rNode))
            {
                if (rNode.Properties.TryGetValue("width", out var ws) && int.TryParse(ws, out var pw) && pw > 0
                    && rNode.Properties.TryGetValue("height", out var hs) && int.TryParse(hs, out var ph) && ph > 0)
                {
                    w = pw;
                    h = ph;
                    return true;
                }
                if (!string.IsNullOrWhiteSpace(rNode.ResolvedVfsPath)
                    && meg.Vfs.HasBytes(rNode.ResolvedVfsPath)
                    && TryReadTextureDimensions(meg.Vfs.ReadBytes(rNode.ResolvedVfsPath), out var fw, out var fh)
                    && fw > 0 && fh > 0 && fw <= 8192 && fh <= 8192)
                {
                    w = fw;
                    h = fh;
                    return true;
                }
            }

            if (copySourcesByDst.TryGetValue(resName, out var srcs))
            {
                foreach (var src in srcs)
                {
                    if (TryResolveCopyChainDims(src, new HashSet<string>(visited, StringComparer.OrdinalIgnoreCase), out var sw, out var sh))
                    {
                        if (sw * sh > w * h)
                        {
                            w = sw;
                            h = sh;
                        }
                    }
                }
            }

            return w > 0 && h > 0;
        }

        var promotedUavs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var uavName in boundAsComputeUav)
        {
            if (!copySourcesByDst.ContainsKey(uavName)) continue;
            if (!TryResolveCopyChainDims(uavName, new HashSet<string>(StringComparer.OrdinalIgnoreCase), out var w, out var h))
            {
                continue;
            }
            resolvedDims[uavName] = (w, h);
            if (!meg.Resources.TryGetValue(uavName, out var rNode)) continue;

            var rwType = rNode.Properties.TryGetValue("type", out var origType)
                         && origType.Equals("RWTexture2DArray", StringComparison.OrdinalIgnoreCase)
                ? "RWTexture2DArray"
                : "RWTexture2D";
            var updatedProps = new Dictionary<string, string>(rNode.Properties, StringComparer.OrdinalIgnoreCase)
            {
                ["type"] = rwType,
                ["width"] = w.ToString(CultureInfo.InvariantCulture),
                ["height"] = h.ToString(CultureInfo.InvariantCulture),
                ["mips"] = "1",
                ["array"] = "1",
                ["msaa"] = "1",
                ["mode"] = "uav"
            };
            if (!updatedProps.ContainsKey("format"))
            {
                updatedProps["format"] = "R8G8B8A8_UNORM";
            }
            updatedProps.Remove("bind_flags");

            var updatedResStmts = updatedProps
                .Select(kv => (IniStmtNode)new IniAssignmentStmt(
                    rNode.Section.StartLine,
                    IniStmtPhase.Normal,
                    kv.Key,
                    kv.Value,
                    CleanTargetExpr: kv.Value))
                .ToList();
            meg.ReplaceSectionStatements(uavName, updatedResStmts);
            promotedUavs.Add(uavName);
            meg.Diagnostics.AddInfo(
                "V4_UAV_COPY_PROMOTED",
                nameof(OffscreenBakeBuilder),
                uavName,
                $"已将无尺寸 UAV 贴图资源 [{uavName}] 从 copy 源贴图静态推导为 {w}x{h} 持久 {rwType}，避免 DX12 下 BCn copy 破坏 cs-u* 写入。");
        }

        if (promotedUavs.Count == 0) return;

        // Strip `ResourceUav = copy / copy_desc ...` from sections that write `cs-u* = ResourceUav`,
        // so the compute shader writes directly into its persistent `RWTexture2D` UAV without BCn copy clobbering.
        foreach (var (secName, secUavs) in sectionsWithCsUav)
        {
            var targetsInSec = secUavs.Where(promotedUavs.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (targetsInSec.Count == 0) continue;
            var found = meg.FindSection(secName);
            if (found is null) continue;

            var changed = false;
            List<IniStmtNode> StripCopies(IReadOnlyList<IniStmtNode> block)
            {
                var result = new List<IniStmtNode>(block.Count);
                foreach (var st in block)
                {
                    switch (st)
                    {
                        case IniAssignmentStmt a when (a.Modifier == IniBindModifier.Copy || a.Modifier == IniBindModifier.CopyDesc)
                                                      && targetsInSec.Contains(a.LeftTarget.Trim()):
                            changed = true;
                            continue;
                        case IniIfChainStmt ic:
                        {
                            var rebuilt = ic.Branches
                                .Select(br => br with { Body = StripCopies(br.Body) })
                                .Where(br => br.Body.Count > 0)
                                .ToList();
                            if (rebuilt.Count > 0)
                            {
                                result.Add(ic with { Branches = rebuilt });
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

            var cleaned = StripCopies(found.Value.Section.Statements);
            if (changed)
            {
                meg.ReplaceSectionStatements(secName, cleaned);
            }
        }
    }

    private static bool TryReadTextureDimensions(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = 0;
        height = 0;
        // DDS header: magic "DDS " (0x20534444), dwHeight at offset 12, dwWidth at offset 16 (LE)
        if (bytes.Length >= 20 && BinaryPrimitives.ReadUInt32LittleEndian(bytes[..4]) == 0x20534444u)
        {
            height = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(12, 4));
            width = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(16, 4));
            return width > 0 && height > 0;
        }
        // PNG header: 8-byte signature + IHDR length/type (16 bytes) + width (4B BE) + height (4B BE)
        if (bytes.Length >= 24
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            && bytes[12] == (byte)'I' && bytes[13] == (byte)'H' && bytes[14] == (byte)'D' && bytes[15] == (byte)'R')
        {
            width = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(16, 4));
            height = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(20, 4));
            return width > 0 && height > 0;
        }
        return false;
    }

    private static bool StatementCallsAny(IniStmtNode stmt, HashSet<string> targets)
    {
        if (stmt is IniRunStmt r) return targets.Contains(r.TargetSection.Trim());
        if (stmt is IniIfChainStmt ic)
        {
            return ic.Branches.Any(br => br.Body.Any(s => StatementCallsAny(s, targets)));
        }
        return false;
    }

    private static bool StatementWritesTarget(IniStmtNode stmt, string targetName)
    {
        if (stmt is IniAssignmentStmt a)
        {
            return a.LeftTarget.Trim().Equals(targetName, StringComparison.OrdinalIgnoreCase);
        }
        if (stmt is IniIfChainStmt ic)
        {
            return ic.Branches.Any(br => br.Body.Any(s => StatementWritesTarget(s, targetName)));
        }
        return false;
    }
}
