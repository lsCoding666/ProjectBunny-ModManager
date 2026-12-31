using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4.Ast;

namespace ProjectBunny.Core.Services.ConverterV4.Graph;

/// <summary>
/// Phase 4 unified PreSkin &amp; reachability assembly pass.
/// Merges base PreSkin (variants, ShapeKey, LiveMorph, Blend 8/16→32 &amp; bounds clamp, Face 36→48,
/// SkinnedOut pooling heuristic) with ALL 5 V4 advanced chains (<c>PreSkinMorph</c>, <c>PostSkinMorph</c>,
/// <c>BonePaletteRewrite</c>, <c>MultiPartSkeletonAssembly</c>, <c>VbStreamPreSkin</c>), hoisted bakes,
/// standalone CBV-patch/morph CS, 256B CBV UAV alignment, and unified transitive reachability BFS.
/// Eliminates all post-emission regex surgery from <c>V4IniCodeGenerator</c>.
/// </summary>
internal static class PreSkinPlanAssemblyPass
{
    private static readonly Regex LocalResourceTokenRegex = new(
        @"(?<![A-Za-z0-9_\\])(Resource[^\s;=(),]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CsUavTargetRegex = new(
        @"^cs-u\d+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RunDirectiveRegex = new(
        @"^[ \t]*(?:pre[ \t]+|post[ \t]+)?run[ \t]*=[ \t]*([^;\r\n]+)",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VarTokenRegex = new(
        @"(?<![\\A-Za-z0-9_.])\$[A-Za-z_][A-Za-z0-9_]*",
        RegexOptions.Compiled);

    public static void Apply(V4CompiledPlan plan)
    {
        var meg = plan.Graph;
        var vfs = meg.Vfs;
        var analysis = plan.LegacyMatch;
        var frontend = plan.Semantics.Frontend;

        plan.MultiPartSkeletonPlans.Clear();
        plan.ZzmiMergedSkeletonPlan = null;
        plan.OffscreenBakePlans.Clear();
        plan.ComputeBakePlans.Clear();
        plan.StandaloneCbvPatchSections.Clear();
        plan.StandaloneMorphSections.Clear();
        plan.UiOverlayShaderSections.Clear();
        plan.TextureComputeShaders.Clear();
        plan.BlendCustomShaderSections.Clear();
        plan.ReferencedBlendCustomShaders.Clear();
        plan.MergedBoneCeilingsByDx12IbHash.Clear();
        plan.CbPatchAlignedUavResources.Clear();
        plan.RequiredGenericShaders.Clear();
        plan.UiSavedSlotResources.Clear();
        plan.PreSkinKeyToSkinnedOutRes.Clear();
        plan.PreSkinKeyToPartId.Clear();
        plan.ReachableHelperSections.Clear();
        plan.DeferredComputeAttached = false;

        // 1. Collect high-slot UI saved resources & compute merged bone ceilings for multi-part skeletons.
        CollectUiSavedSlotResources(plan);
        ComputeMergedBoneCeilings(plan);

        // 2. Collect flag assignments from FlagOnly overrides by draw hash (parity with V3).
        var sharedIbHashes = plan.SelectedSkin.Parts
            .Where(p => !string.IsNullOrWhiteSpace(p.Dx12IbHash))
            .GroupBy(p => p.Dx12IbHash.ToLowerInvariant(), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(p => p.PartId).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        string GetDrawMatchHash(CharacterPartProfile part) =>
            !string.IsNullOrWhiteSpace(part.Dx12Vb1Hash) && sharedIbHashes.Contains(part.Dx12IbHash.ToLowerInvariant())
                ? part.Dx12Vb1Hash!
                : part.Dx12IbHash;

        var flagAssignmentsByDrawHash = plan.PureTexPlans
            .Where(p => p.Override.IsFlagOnly)
            .GroupBy(p => GetDrawMatchHash(p.TargetPart), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.SelectMany(p => Dx11ModFrontend.ExtractTopLevelFlagAssignments(p.Override.Body))
                      .Distinct(StringComparer.OrdinalIgnoreCase)
                      .ToList(),
                StringComparer.OrdinalIgnoreCase);

        // 3. Build base PreSkin plans ordered Body -> Legs -> Hair -> others, deduplicated by T0PositionHash.
        var drawPreSkinPartIbs = plan.DrawPlans
            .Where(dp => dp.VbGroup is not null && !dp.SourceDraw.IsNullIb)
            .Select(dp => dp.TargetPart.Dx12IbHash)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var standalonePreSkinCandidates = plan.PreSkinPlans
            .Where(psp => psp.TargetPart.PreSkin is not null
                          && psp.VbGroup is not null
                          && !drawPreSkinPartIbs.Contains(psp.TargetPart.Dx12IbHash))
            .Select(psp =>
            {
                var vgRef = psp.VbGroup!;
                var rng = psp.TargetPart.Ranges.FirstOrDefault() ?? new PartDrawRange(psp.TargetPart.PartId + "A", 0, 0, 1);
                var synthDraw = new IbDrawInfo(
                    vgRef.SourceIni,
                    vgRef.SectionName,
                    string.Empty,
                    psp.TargetPart.Dx12IbHash,
                    rng.FirstIndex,
                    rng.IndexCount,
                    null,
                    null,
                    IsSkipOnlyPreSkinProducer: true);
                return new CompiledDrawPlan
                {
                    SourceSections = psp.SourceVbSection is not null ? [psp.SourceVbSection] : [],
                    TargetPart = psp.TargetPart,
                    TargetRange = rng,
                    VbGroup = vgRef,
                    SourceDraw = synthDraw
                };
            });

        var orderedCandidates = plan.DrawPlans
            .Concat(standalonePreSkinCandidates)
            .OrderBy(dp => dp.TargetPart.PartId.Equals("Body", StringComparison.OrdinalIgnoreCase) ? 0
                : dp.TargetPart.PartId.Equals("Legs", StringComparison.OrdinalIgnoreCase) ? 1
                : dp.TargetPart.PartId.Equals("Hair", StringComparison.OrdinalIgnoreCase) ? 2 : 3)
            .ToList();

        var assembledByKey = new Dictionary<string, AssembledPreSkinPlan>(StringComparer.OrdinalIgnoreCase);
        var compiledPreSkins = new List<CompiledPreSkinPlan>();
        var extraResources = new HashSet<string>(meg.RetainedExtraResourceNames, StringComparer.OrdinalIgnoreCase);
        var extraCallables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var declaredGlobals = CollectDeclaredGlobals(plan.MergedConstantsStmts);

        void AddGlobalIfMissing(string name, string initValue = "0")
        {
            if (declaredGlobals.Add(name))
            {
                plan.MergedConstantsStmts.Add(new IniVarDeclStmt(0, true, false, false, name, initValue));
            }
        }

        var isFirstPart = true;
        foreach (var dp in orderedCandidates)
        {
            var part = dp.TargetPart;
            var vg = dp.VbGroup;
            var draw = dp.SourceDraw;
            if (part.PreSkin is null || vg is null || draw.IsNullIb)
            {
                continue;
            }

            var drawHasIb = !string.IsNullOrEmpty(draw.IndexResource)
                || Regex.IsMatch(draw.Body, @"^[ \t]*ib[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            if (!drawHasIb && !draw.IsSkipOnlyPreSkinProducer)
            {
                continue;
            }

            var preSkinKey = part.PreSkin.T0PositionHash.ToLowerInvariant();
            if (assembledByKey.ContainsKey(preSkinKey))
            {
                continue;
            }

            var variants = vg.Variants.Count > 0
                ? vg.Variants
                : (!string.IsNullOrEmpty(vg.PositionResource) && !string.IsNullOrEmpty(vg.BlendResource)
                    ? [new VbVariantPair(null, vg.PositionResource, vg.BlendResource)]
                    : new List<VbVariantPair>());
            if (variants.Count == 0)
            {
                continue;
            }

            var assembledVariants = new List<AssembledPreSkinVariant>();
            var blendRenameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var copyBackTransformRuns = new List<string>();
            var maxVertexCount = 0;
            var sharedPosStride = 40;

            for (var vi = 0; vi < variants.Count; vi++)
            {
                var vpair = variants[vi];
                var hasShapePipe = frontend.ShapeKeyPipelines.TryGetValue(vpair.PositionResource, out var shapePipe);
                LiveMorphRetargetPipeline? liveMorph = null;
                var hasLiveMorph = frontend.LiveMorphPipelines is not null
                    && frontend.LiveMorphPipelines.TryGetValue(vpair.PositionResource, out liveMorph);
                var actualPosKey = hasLiveMorph
                    ? liveMorph!.BasisPosResource
                    : (hasShapePipe ? shapePipe!.BasePosResource : vpair.PositionResource);

                if (!meg.Resources.TryGetValue(actualPosKey, out var posNode)
                    || !meg.Resources.TryGetValue(vpair.BlendResource, out var blendNode)
                    || string.IsNullOrEmpty(posNode.ResolvedVfsPath)
                    || string.IsNullOrEmpty(blendNode.ResolvedVfsPath))
                {
                    continue;
                }

                var posStride = posNode.Properties.TryGetValue("stride", out var psStr) && int.TryParse(psStr, out var ps) && ps > 0 ? ps : 40;
                var rawBlendStride = blendNode.Properties.TryGetValue("stride", out var bsStr) && int.TryParse(bsStr, out var bs) && bs > 0 ? bs : part.PreSkin.BlendStride;
                var posBytes = vfs.ReadBytes(posNode.ResolvedVfsPath);
                // DX11 PreSkin morph base position buffers are sometimes declared as `type = Buffer, format = R32_UINT, stride = 4`
                // so morph CS can index uint words, while actual skinned vertex records remain 40 bytes (float3 pos + float3 normal + float4 tangent).
                if (posStride < 40 && posBytes.Length >= 40 && posBytes.Length % 40 == 0)
                {
                    posStride = 40;
                }
                var vCount = Math.Max(1, posBytes.Length / Math.Max(1, posStride));
                var gX = (vCount + Math.Max(1, part.PreSkin.ThreadsX) - 1) / Math.Max(1, part.PreSkin.ThreadsX);
                var restShaderFile = rawBlendStride == 4 ? "generic_1bone_skin_dx12.cso" : "generic_lbs_skin_dx12.cso";
                plan.RequiredGenericShaders.Add(restShaderFile);

                int? effectiveBoneLimit = part.PreSkin.BoneCount;
                if (effectiveBoneLimit is int baseBones
                    && baseBones > 0
                    && plan.MergedBoneCeilingsByDx12IbHash.TryGetValue(part.Dx12IbHash, out var mergedLimit)
                    && mergedLimit > baseBones)
                {
                    effectiveBoneLimit = mergedLimit;
                }

                var blendUpgradeKind = rawBlendStride is 8 or 16
                    ? PreSkinBlendUpgradeKind.CompactTo32
                    : (rawBlendStride == 32 && effectiveBoneLimit is > 0
                        ? PreSkinBlendUpgradeKind.Sanitize32Bounds
                        : PreSkinBlendUpgradeKind.DirectCopy);
                var effectiveBlendStride = rawBlendStride is 8 or 16 ? 32 : rawBlendStride;

                var suffix = variants.Count == 1 ? string.Empty : $"_v{vi + 1}";
                var basePosOutName = $"Resource_{part.PartId}{suffix}_Position";
                var blendOutName = $"Resource_{part.PartId}{suffix}_Blend";
                var skinShaderName = variants.Count == 1
                    ? $"CustomShader_{part.PartId}_Skin"
                    : $"CustomShader_{part.PartId}_Skin_v{vi + 1}";
                blendRenameMap[vpair.BlendResource] = blendOutName;

                var skinInputPosName = basePosOutName;
                AssembledLiveMorphSpec? liveMorphSpec = null;
                AssembledShapeKeySpec? shapeKeySpec = null;

                if (liveMorph is not null)
                {
                    var slotDims = new Dictionary<(string Kind, int Slot), (int Elements, int Stride)>();
                    var recSrvs = new List<(int Slot, string OrigResName, string OutResName, string VfsPath, int Stride, int ElemCount)>();
                    var appSrvs = new List<(int Slot, string OrigResName, string OutResName, string VfsPath, int Stride)>();
                    var restVertexCount = 0;

                    foreach (var (slot, origRes) in liveMorph.RecoverExtraSrvs)
                    {
                        if (!meg.Resources.TryGetValue(origRes, out var exNode) || string.IsNullOrEmpty(exNode.ResolvedVfsPath))
                        {
                            continue;
                        }
                        var exStride = exNode.Properties.TryGetValue("stride", out var esStr) && int.TryParse(esStr, out var es) && es > 0 ? es : 40;
                        var exLen = (int)exNode.VfsByteLength;
                        var exElems = Math.Max(1, exLen / Math.Max(1, exStride));
                        if (exStride == posStride && restVertexCount == 0)
                        {
                            restVertexCount = exElems;
                        }
                        var outResName = $"Resource_{part.PartId}{suffix}_MorphRecT{slot}";
                        recSrvs.Add((slot, origRes, outResName, exNode.ResolvedVfsPath, exStride, exElems));
                        slotDims[("t", slot)] = (exElems, exStride);
                    }

                    if (restVertexCount <= 0)
                    {
                        restVertexCount = part.PreSkin.OriginalVertexCount is > 0 ? part.PreSkin.OriginalVertexCount.Value : vCount;
                    }
                    slotDims[("t", 0)] = (restVertexCount, posStride);

                    var weightsStride = 4;
                    var weightsCount = Math.Max(1, liveMorph.RecoverDispatch.X);
                    if (meg.Resources.TryGetValue(liveMorph.WeightsResource, out var wNode))
                    {
                        if (wNode.Properties.TryGetValue("stride", out var wsStr) && int.TryParse(wsStr, out var ws) && ws > 0)
                        {
                            weightsStride = ws;
                        }
                        if (!string.IsNullOrEmpty(wNode.ResolvedVfsPath) && wNode.VfsByteLength >= weightsStride)
                        {
                            weightsCount = (int)(wNode.VfsByteLength / weightsStride);
                        }
                    }
                    slotDims[("u", liveMorph.RecoverWeightsUavSlot)] = (weightsCount, weightsStride);

                    foreach (var (slot, origRes) in liveMorph.ApplyExtraSrvs)
                    {
                        if (!meg.Resources.TryGetValue(origRes, out var appNode) || string.IsNullOrEmpty(appNode.ResolvedVfsPath))
                        {
                            continue;
                        }
                        var appStride = appNode.Properties.TryGetValue("stride", out var asStr) && int.TryParse(asStr, out var ast) && ast > 0 ? ast : posStride;
                        var outResName = $"Resource_{part.PartId}{suffix}_MorphAppT{slot}";
                        appSrvs.Add((slot, origRes, outResName, appNode.ResolvedVfsPath, appStride));
                    }

                    var weightsOutName = $"Resource_{part.PartId}{suffix}_MorphWeights";
                    var morphedOutName = $"Resource_{part.PartId}{suffix}_LiveMorphed";
                    var recoverHlsl = $"pb_{part.PartId.ToLowerInvariant()}{suffix}_morph_recover_dx12.hlsl";
                    var applyHlsl = $"pb_{part.PartId.ToLowerInvariant()}{suffix}_morph_apply_dx12.hlsl";
                    var recoverCs = $"CustomShader_{part.PartId}{suffix}_MorphRecover";
                    var applyCs = $"CustomShader_{part.PartId}{suffix}_MorphApply";

                    liveMorphSpec = new AssembledLiveMorphSpec(
                        liveMorph,
                        recSrvs,
                        appSrvs,
                        slotDims,
                        weightsOutName,
                        weightsStride,
                        weightsCount,
                        morphedOutName,
                        recoverCs,
                        recoverHlsl,
                        applyCs,
                        applyHlsl);
                    skinInputPosName = morphedOutName;
                }
                else if (hasShapePipe && shapePipe!.Steps.Count > 0)
                {
                    // Persistent single GPU buffer: NEVER use `compute_scope = command_list` on ShapeKey MorphPos.
                    var morphPosName = $"Resource_{part.PartId}{suffix}_MorphPos";
                    var initShaderName = $"CustomShader_{part.PartId}{suffix}_ShapeInit";
                    var initVar = $"$pb_{part.PartId}{suffix}_morph_init";
                    var dirtyClauses = new List<string> { $"{initVar} == 0" };
                    var updatePrevLines = new List<string> { $"    {initVar} = 1" };
                    var stepSpecs = new List<AssembledShapeKeyStepSpec>();
                    var emittedByRes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                    var stepIdx = 0;
                    foreach (var step in shapePipe.Steps)
                    {
                        if (!meg.Resources.TryGetValue(step.ShapeResource, out var skNode) || string.IsNullOrEmpty(skNode.ResolvedVfsPath))
                        {
                            continue;
                        }
                        stepIdx++;
                        if (!emittedByRes.TryGetValue(step.ShapeResource, out var skOutName))
                        {
                            skOutName = $"Resource_{part.PartId}{suffix}_Shape_{stepIdx}";
                            emittedByRes[step.ShapeResource] = skOutName;
                        }
                        var csFile = step.IsAnim ? "generic_shapekey_anim_dx12.cso" : "generic_shapekey_add_dx12.cso";
                        var skShaderName = $"CustomShader_{part.PartId}{suffix}_{(step.IsAnim ? "Anim" : "Shape")}_{stepIdx}";
                        string? prevVar = null;

                        if (step.IsAnim)
                        {
                            dirtyClauses.Add(!string.IsNullOrWhiteSpace(step.Condition) ? $"({step.Condition})" : "1 == 1");
                        }
                        else
                        {
                            prevVar = $"$pb_{part.PartId}{suffix}_prev_{stepIdx}";
                            dirtyClauses.Add($"{step.ParamExpr} != {prevVar}");
                            updatePrevLines.Add($"    {prevVar} = {step.ParamExpr}");
                        }

                        stepSpecs.Add(new AssembledShapeKeyStepSpec(
                            step,
                            stepIdx,
                            skOutName,
                            skNode.ResolvedVfsPath,
                            skShaderName,
                            csFile,
                            prevVar));
                    }

                    if (stepSpecs.Count > 0)
                    {
                        plan.RequiredGenericShaders.Add("generic_shapekey_init_dx12.cso");
                        AddGlobalIfMissing(initVar, "0");
                        foreach (var sp in stepSpecs)
                        {
                            plan.RequiredGenericShaders.Add(sp.ShaderFile);
                            if (sp.PrevVarName is not null)
                            {
                                AddGlobalIfMissing(sp.PrevVarName, "-99999");
                            }
                        }

                        shapeKeySpec = new AssembledShapeKeySpec(
                            morphPosName,
                            initShaderName,
                            initVar,
                            stepSpecs,
                            dirtyClauses,
                            updatePrevLines);
                        skinInputPosName = morphPosName;
                    }
                }
                else if (liveMorph is null
                         && rawBlendStride != 4
                         && meg.CopyBackMorphTargetsByOutPos.TryGetValue(vpair.PositionResource, out var cbMorph))
                {
                    // Caller-bound copy-back morph (e.g. LL ResizeSystem `RWBuffer<float>`):
                    // wire skinning directly to the morphed RWBuffer<float> via typed `generic_lbs_skin_f32_dx12.cso`.
                    restShaderFile = "generic_lbs_skin_f32_dx12.cso";
                    skinInputPosName = cbMorph.OutPosResource;
                    plan.RequiredGenericShaders.Add("generic_copy_f32_dx12.cso");
                    plan.RequiredGenericShaders.Add("generic_lbs_skin_f32_dx12.cso");
                    extraResources.Add(cbMorph.OutPosResource);
                    extraResources.Add(cbMorph.BasePosResource);
                    extraCallables.Add(cbMorph.TransformCmdListName);
                    extraCallables.Add(cbMorph.CopyShaderName);
                    extraCallables.Add(cbMorph.MorphShaderName);
                    var runLine = $"run = {cbMorph.TransformCmdListName}";
                    if (!copyBackTransformRuns.Contains(runLine, StringComparer.OrdinalIgnoreCase))
                    {
                        copyBackTransformRuns.Add(runLine);
                    }
                }

                maxVertexCount = Math.Max(maxVertexCount, vCount);
                sharedPosStride = posStride;
                assembledVariants.Add(new AssembledPreSkinVariant(
                    vpair,
                    vi,
                    suffix,
                    basePosOutName,
                    skinInputPosName,
                    blendOutName,
                    posNode.ResolvedVfsPath,
                    blendNode.ResolvedVfsPath,
                    posStride,
                    rawBlendStride,
                    effectiveBlendStride,
                    effectiveBoneLimit,
                    blendUpgradeKind,
                    vCount,
                    gX,
                    restShaderFile,
                    skinShaderName,
                    liveMorphSpec,
                    shapeKeySpec));
            }

            if (assembledVariants.Count == 0)
            {
                continue;
            }

            // Texcoord variants (single or multi-variant conditional vb1, e.g. Belle; Face 36B->48B upgrade).
            var tcVariants = new List<AssembledTexcoordVariant>();
            var tcRename = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string? texcoordBlock = null;

            if (!string.IsNullOrWhiteSpace(vg.TexcoordSectionBody))
            {
                var tcMatches = Regex.Matches(vg.TexcoordSectionBody, @"\bvb1\s*=\s*(?:ref\s+)?([^\s;]+)", RegexOptions.IgnoreCase);
                var distinctTcs = tcMatches.Select(m => m.Groups[1].Value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (distinctTcs.Count > 1)
                {
                    var missingTcs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (var ti = 0; ti < distinctTcs.Count; ti++)
                    {
                        var origTc = distinctTcs[ti];
                        if (!meg.Resources.TryGetValue(origTc, out var tcNode)
                            || string.IsNullOrEmpty(tcNode.ResolvedVfsPath)
                            || !meg.Vfs.HasBytes(tcNode.ResolvedVfsPath))
                        {
                            missingTcs.Add(origTc);
                            continue;
                        }
                        var rawStride = tcNode.Properties.TryGetValue("stride", out var tsStr) && int.TryParse(tsStr, out var ts) && ts > 0 ? ts : 20;
                        var upgradeFace = part.PartId.Equals("Face", StringComparison.OrdinalIgnoreCase) && rawStride == 36;
                        var effStride = upgradeFace ? 48 : rawStride;
                        var newTcName = $"Resource_{part.PartId}_v{ti + 1}_Texcoord";
                        tcRename[origTc] = newTcName;
                        tcVariants.Add(new AssembledTexcoordVariant(origTc, newTcName, tcNode.ResolvedVfsPath, rawStride, effStride, upgradeFace));
                    }

                    if (tcRename.Count > 0)
                    {
                        var fallbackTcName = tcVariants[0].OutputResName;
                        if (missingTcs.Count > 0)
                        {
                            foreach (var missingTc in missingTcs)
                            {
                                plan.VerificationDiagnostics.Add(new Emit.V4DiagnosticEntry(
                                    "V4_MISSING_VARIANT_TEXCOORD",
                                    Emit.V4DiagnosticSeverity.Warning,
                                    "PreSkinPlanAssemblyPass",
                                    part.PartId,
                                    $"变体 Texcoord 资源 {missingTc} 对应的 .buf 文件在源包中缺失，已自动回退到 {fallbackTcName} 以避免悬空引用。"));
                            }
                        }

                        var tcBlockLines = new List<string>();
                        foreach (var line in vg.TexcoordSectionBody.Split(['\r', '\n']))
                        {
                            var t = line.Trim();
                            if (string.IsNullOrEmpty(t)
                                || t.StartsWith(';')
                                || t.StartsWith("hash", StringComparison.OrdinalIgnoreCase)
                                || t.StartsWith("match_", StringComparison.OrdinalIgnoreCase)
                                || t.StartsWith("handling", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }
                            var rewritten = line;
                            foreach (var (oldTc, newTc) in tcRename)
                            {
                                rewritten = Regex.Replace(rewritten, $@"\b{Regex.Escape(oldTc)}\b", newTc, RegexOptions.IgnoreCase);
                            }
                            foreach (var missingTc in missingTcs)
                            {
                                rewritten = Regex.Replace(rewritten, $@"\b{Regex.Escape(missingTc)}\b", fallbackTcName, RegexOptions.IgnoreCase);
                            }
                            tcBlockLines.Add(rewritten.TrimEnd());
                        }
                        texcoordBlock = Dx11IniSyntax.SanitizeUnbalancedControlFlow(string.Join(Environment.NewLine, tcBlockLines));
                    }
                }
            }

            if (string.IsNullOrEmpty(texcoordBlock))
            {
                var tcResName = vg.TexcoordResource ?? draw.InlineVb1Texcoord;
                if (!string.IsNullOrEmpty(tcResName)
                    && meg.Resources.TryGetValue(tcResName, out var tcNode)
                    && !string.IsNullOrEmpty(tcNode.ResolvedVfsPath))
                {
                    var rawStride = tcNode.Properties.TryGetValue("stride", out var tsStr) && int.TryParse(tsStr, out var ts) && ts > 0 ? ts : 20;
                    var upgradeFace = part.PartId.Equals("Face", StringComparison.OrdinalIgnoreCase) && rawStride == 36;
                    var effStride = upgradeFace ? 48 : rawStride;
                    var outName = $"Resource_{part.PartId}_Texcoord";
                    tcRename[tcResName] = outName;
                    tcVariants.Add(new AssembledTexcoordVariant(tcResName, outName, tcNode.ResolvedVfsPath, rawStride, effStride, upgradeFace));
                    texcoordBlock = $"vb1 = {outName}";
                }
            }

            var blendBlock = assembledVariants.Count == 1
                ? $"vb2 = {assembledVariants[0].BlendResName}"
                : BuildMultiVariantBlendBlock(assembledVariants);

            var skinnedOutName = $"Resource_{part.PartId}_SkinnedOut";
            var paletteOutName = $"Resource_{part.PartId}_LivePalette";
            var cmdSection = $"CommandList_PreSkin_{part.PartId}";
            var preSkinOvSection = $"TextureOverride_PreSkin_{part.PartId}";

            var isMergedSkeletonPart = !string.IsNullOrEmpty(part.Dx12IbHash)
                && plan.MergedBoneCeilingsByDx12IbHash.ContainsKey(part.Dx12IbHash);
            var useCmdScope = !plan.PersistentSkinnedOutPreSkinKeys.Contains(preSkinKey)
                && !isMergedSkeletonPart
                && (long)maxVertexCount * sharedPosStride <= 4L * 1024 * 1024;

            var flagVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var activeFlagAssignments = new List<string>();
            foreach (var assignment in vg.ActiveFlags)
            {
                var vName = assignment.Split('=')[0].Trim();
                if (flagVars.Add(vName)) activeFlagAssignments.Add(assignment);
            }
            if (flagAssignmentsByDrawHash.TryGetValue(GetDrawMatchHash(part), out var extraFlags))
            {
                foreach (var fl in extraFlags)
                {
                    var vName = fl.Split('=')[0].Trim();
                    if (flagVars.Add(vName)) activeFlagAssignments.Add(fl);
                }
            }

            // 4. Fold ALL V4 advanced PreSkin chains directly onto this part's plan (ZERO post-emission regex!).
            AssembledPreSkinMorphSpec? preSkinMorphSpec = null;
            AssembledPostSkinMorphSpec? postSkinMorphSpec = null;
            AssembledBoneRewriteSpec? boneRewriteSpec = null;
            AssembledVbStreamSpec? vbStreamSpec = null;

            var primaryVar = assembledVariants[0];
            var is1Bone = primaryVar.RestShaderFile.Contains("1bone", StringComparison.OrdinalIgnoreCase);

            if (meg.PreSkinMorphChainsByVbHash.TryGetValue(vg.Dx11Hash, out var pmChain))
            {
                var morphedShaderFile = pmChain.UsesRaw40SkinShader
                    ? (is1Bone ? "generic_1bone_skin_raw40_dx12.cso" : "generic_lbs_skin_raw40_dx12.cso")
                    : Path.GetFileName(primaryVar.RestShaderFile);
                plan.RequiredGenericShaders.Add(morphedShaderFile);

                var restSecName = $"{primaryVar.SkinShaderSectionName}_Rest";
                var morphedSecName = $"{primaryVar.SkinShaderSectionName}_Morphed";
                var resolvedDriver = ReplaceRunTargetsInStmts(pmChain.PreSkinDriverStatements, restSecName, morphedSecName);

                foreach (var mSec in pmChain.EmittedMorphShaderSections)
                {
                    CollectReferencedSymbolsFromStmts(mSec.Statements, extraCallables, extraResources);
                }
                extraResources.Add(pmChain.BasePositionResource);
                CollectReferencedSymbolsFromStmts(pmChain.PreSkinDriverStatements, extraCallables, extraResources);
                extraCallables.Remove("__PB_PRESKIN_REST__");
                extraCallables.Remove("__PB_PRESKIN_MORPHED__");

                preSkinMorphSpec = new AssembledPreSkinMorphSpec(
                    pmChain,
                    restSecName,
                    morphedSecName,
                    morphedShaderFile,
                    resolvedDriver);
            }

            if (meg.PostSkinMorphChainsByVbHash.TryGetValue(vg.Dx11Hash, out var postChain))
            {
                var vCount = maxVertexCount > 0 ? maxVertexCount : postChain.VertexCount;
                if (vCount > 0)
                {
                    var dispatch64 = (vCount + 63) / 64;
                    var skinnedRawRes = $"Resource_{part.PartId}_SkinnedRaw";
                    var inputBridgeFormat = postChain.InputTypedFormatIsFloat ? "R32_FLOAT" : "R32_UINT";
                    var outputBridgeFormat = postChain.OutputTypedFormatIsFloat ? "R32_FLOAT" : "R32_UINT";
                    var inputBridgeShader = postChain.InputTypedFormatIsFloat
                        ? "generic_vb40_to_f32_dx12.cso"
                        : "generic_vb40_to_u32_dx12.cso";
                    var outputBridgeShader = postChain.OutputTypedFormatIsFloat
                        ? "generic_f32_to_vb40_dx12.cso"
                        : "generic_u32_to_vb40_dx12.cso";

                    string? skinnedU32Res = null;
                    string? bridgeInSec = null;
                    string postMorphInRes = skinnedRawRes;
                    var postSteps = new List<string>();

                    if (postChain.InputNeedsVb40ToU32Bridge)
                    {
                        plan.RequiredGenericShaders.Add(inputBridgeShader);
                        skinnedU32Res = postChain.InputTypedFormatIsFloat
                            ? $"Resource_{part.PartId}_SkinnedF32"
                            : $"Resource_{part.PartId}_SkinnedU32";
                        bridgeInSec = postChain.InputTypedFormatIsFloat
                            ? $"CustomShader_{part.PartId}_Vb40ToF32"
                            : $"CustomShader_{part.PartId}_Vb40ToU32";
                        postSteps.Add($"run = {bridgeInSec}");
                        postMorphInRes = skinnedU32Res;
                    }

                    string? postMorphU32Res = null;
                    string? bridgeOutSec = null;
                    string postMorphOutRes = skinnedOutName;
                    if (postChain.OutputNeedsU32ToVb40Bridge)
                    {
                        plan.RequiredGenericShaders.Add(outputBridgeShader);
                        postMorphU32Res = postChain.OutputTypedFormatIsFloat
                            ? $"Resource_{part.PartId}_PostMorphF32"
                            : $"Resource_{part.PartId}_PostMorphU32";
                        bridgeOutSec = postChain.OutputTypedFormatIsFloat
                            ? $"CustomShader_{part.PartId}_F32ToVb40"
                            : $"CustomShader_{part.PartId}_U32ToVb40";
                        postMorphOutRes = postMorphU32Res;
                    }

                    var resolvedMorphText = IniParser.FormatSection(postChain.EmittedMorphShaderSection).TrimEnd()
                        .Replace("__PB_POSTMORPH_IN__", postMorphInRes, StringComparison.Ordinal)
                        .Replace("__PB_POSTMORPH_OUT__", postMorphOutRes, StringComparison.Ordinal);

                    CollectReferencedSymbolsFromStmts(postChain.EmittedMorphShaderSection.Statements, extraCallables, extraResources);
                    extraResources.Remove("__PB_POSTMORPH_IN__");
                    extraResources.Remove("__PB_POSTMORPH_OUT__");
                    foreach (var r in postChain.RequiredExtraResources) extraResources.Add(r);

                    postSteps.Add($"run = {postChain.MorphCustomShaderName}");
                    if (bridgeOutSec is not null)
                    {
                        postSteps.Add($"run = {bridgeOutSec}");
                    }

                    var condRawSec = !string.IsNullOrWhiteSpace(postChain.GuardConditionExpr)
                        ? $"{primaryVar.SkinShaderSectionName}_Raw"
                        : null;

                    postSkinMorphSpec = new AssembledPostSkinMorphSpec(
                        postChain,
                        skinnedRawRes,
                        skinnedU32Res,
                        bridgeInSec,
                        postMorphU32Res,
                        bridgeOutSec,
                        postMorphInRes,
                        postMorphOutRes,
                        condRawSec,
                        dispatch64,
                        resolvedMorphText,
                        postSteps,
                        InputBridgeFormat: inputBridgeFormat,
                        OutputBridgeFormat: outputBridgeFormat,
                        InputBridgeShaderFile: inputBridgeShader,
                        OutputBridgeShaderFile: outputBridgeShader);
                }
            }

            if (meg.BonePaletteRewriteChainsByVbHash.TryGetValue(vg.Dx11Hash, out var brChain)
                && brChain.Passes.Count > 0)
            {
                var isFullMeshRewrite = brChain.Passes.Count == 1
                    && brChain.Passes[0].UsesRewrittenPalette
                    && brChain.Passes[0].StartVertex == 0;

                plan.RequiredGenericShaders.Add(brChain.UsesStructuredBones48
                    ? "generic_dx12_palette_to_dx11_bones48.cso"
                    : "generic_dx12_palette_to_dx11_bones.cso");
                plan.RequiredGenericShaders.Add(brChain.UsesStructuredBones48
                    ? "generic_dx11_bones48_to_dx12_palette.cso"
                    : "generic_dx11_bones_to_dx12_palette.cso");
                if (!isFullMeshRewrite)
                {
                    plan.RequiredGenericShaders.Add("generic_lbs_skin_range_dx12.cso");
                }

                var maxBones = Math.Clamp(brChain.MaxBoneSlots, 128, 512);
                var float4Count = maxBones * 3;
                var boneDispatch = (maxBones + 63) / 64;
                var dx11OrigRes = $"Resource_{part.PartId}_Dx11OrigBones";
                var dx11OutRes = $"Resource_{part.PartId}_Dx11BonesOut";
                var modPaletteRes = $"Resource_{part.PartId}_ModPalette";
                var toDx11Sec = $"CustomShader_{part.PartId}_Dx12ToDx11Bones";
                var toDx12Sec = $"CustomShader_{part.PartId}_Dx11ToDx12Palette";
                var emittedRewriteNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var passSpecs = new List<AssembledBoneRewritePassSpec>();

                for (var pi = 0; pi < brChain.Passes.Count; pi++)
                {
                    var pass = brChain.Passes[pi];
                    var rangeDispatch = (pass.VertexCount + 63) / 64;
                    var rangeSecName = $"CustomShader_{part.PartId}_SkinRange_{pi}";
                    var activePalette = paletteOutName;
                    string? rwText = null;

                    if (pass.UsesRewrittenPalette && pass.EmittedRewriteShaderSection is not null)
                    {
                        var rwSec = pass.EmittedRewriteShaderSection;
                        if (emittedRewriteNames.Add(rwSec.Name))
                        {
                            rwText = IniParser.FormatSection(rwSec).TrimEnd()
                                .Replace("__PB_DX11_ORIG_BONES__", dx11OrigRes, StringComparison.Ordinal)
                                .Replace("__PB_DX11_OUT_BONES__", dx11OutRes, StringComparison.Ordinal);
                            CollectReferencedSymbolsFromStmts(rwSec.Statements, extraCallables, extraResources);
                            extraResources.Remove("__PB_DX11_ORIG_BONES__");
                            extraResources.Remove("__PB_DX11_OUT_BONES__");
                        }
                        foreach (var r in pass.RequiredExtraResources) extraResources.Add(r);
                        if (pass.WrappedDriverStatements is { Count: > 0 })
                        {
                            CollectReferencedSymbolsFromStmts(pass.WrappedDriverStatements, extraCallables, extraResources);
                        }
                        activePalette = modPaletteRes;
                    }

                    passSpecs.Add(new AssembledBoneRewritePassSpec(pass, pi, rangeDispatch, rangeSecName, activePalette, rwText));
                }

                boneRewriteSpec = new AssembledBoneRewriteSpec(
                    brChain,
                    maxBones,
                    float4Count,
                    boneDispatch,
                    dx11OrigRes,
                    dx11OutRes,
                    modPaletteRes,
                    toDx11Sec,
                    toDx12Sec,
                    passSpecs);
            }

            if (meg.VbStreamPreSkinChainsByVbHash.TryGetValue(vg.Dx11Hash, out var vsChain))
            {
                string streamShaderFile;
                if (vsChain.IsAlreadyCustomSkinned)
                {
                    streamShaderFile = vsChain.UsesFloat32WorkBuffer
                        ? "generic_f32_to_vb40_dx12.cso"
                        : "generic_u32_to_vb40_dx12.cso";
                }
                else
                {
                    streamShaderFile = is1Bone
                        ? "generic_1bone_skin_raw40_dx12.cso"
                        : (vsChain.UsesFloat32WorkBuffer ? "generic_lbs_skin_f32_dx12.cso" : "generic_lbs_skin_raw40_dx12.cso");
                }
                plan.RequiredGenericShaders.Add(streamShaderFile);

                var streamSkinSecName = $"{primaryVar.SkinShaderSectionName}_Stream";
                var posOutName = vsChain.UsesFloat32WorkBuffer
                    ? $"v4_{vsChain.SafeStem}_vb0_f32.buf"
                    : $"v4_{vsChain.SafeStem}_vb0_u32.buf";
                var blendOutName = $"v4_{vsChain.SafeStem}_vb2_u32.buf";
                var dispatch64 = (vsChain.VertexCount + 63) / 64;
                string streamBlendInputRes = primaryVar.BlendResName;
                string? blendStructRes = null;
                string? u32ToBlendCsName = null;

                if (vsChain.ModifiesVb2 && !vsChain.IsAlreadyCustomSkinned)
                {
                    plan.RequiredGenericShaders.Add("generic_u32_to_blend32_dx12.cso");
                    blendStructRes = $"ResourceV4_{vsChain.SafeStem}_BlendStruct";
                    u32ToBlendCsName = $"CustomShader_V4_{part.PartId}_U32ToBlend32";
                    streamBlendInputRes = blendStructRes;
                }

                if (vsChain.EmittedShaderSections.Any(s =>
                        s.Statements.OfType<IniAssignmentStmt>().Any(a =>
                            a.LeftTarget.Trim().Equals("cs", StringComparison.OrdinalIgnoreCase)
                            && a.RightRawValue.Contains("generic_copy_u32_dx12.cso", StringComparison.OrdinalIgnoreCase))))
                {
                    plan.RequiredGenericShaders.Add("generic_copy_u32_dx12.cso");
                }
                if (vsChain.EmittedShaderSections.Any(s =>
                        s.Statements.OfType<IniAssignmentStmt>().Any(a =>
                            a.LeftTarget.Trim().Equals("cs", StringComparison.OrdinalIgnoreCase)
                            && a.RightRawValue.Contains("generic_copy_f32_dx12.cso", StringComparison.OrdinalIgnoreCase))))
                {
                    plan.RequiredGenericShaders.Add("generic_copy_f32_dx12.cso");
                }

                foreach (var csSec in vsChain.EmittedShaderSections)
                {
                    CollectReferencedSymbolsFromStmts(csSec.Statements, extraCallables, extraResources);
                }
                foreach (var hSec in vsChain.EmittedHelperCommandLists)
                {
                    CollectReferencedSymbolsFromStmts(hSec.Statements, extraCallables, extraResources);
                }
                foreach (var r in vsChain.RequiredExtraResources) extraResources.Add(r);

                var driverDoc = new IniDocumentNode("driver.ini", string.Empty, null, [],
                    [new IniSectionNode("Tmp", IniSectionKind.CommandList, 0, 0, vsChain.PreSkinDriverStatements)], []);
                var rawDriverLines = IniParser.FormatDocument(driverDoc)
                    .Replace("\r\n", "\n")
                    .Split('\n')
                    .Skip(1)
                    .Where(l => !string.IsNullOrWhiteSpace(l));

                var expanded = new List<string>();
                foreach (var line in rawDriverLines)
                {
                    var trimmed = line.Trim();
                    if (trimmed.Equals("run = __PB_PRESKIN_STREAM__", StringComparison.OrdinalIgnoreCase))
                    {
                        if (u32ToBlendCsName is not null)
                        {
                            expanded.Add($"run = {u32ToBlendCsName}");
                        }
                        expanded.Add($"run = {streamSkinSecName}");
                    }
                    else
                    {
                        expanded.Add(trimmed);
                    }
                }

                vbStreamSpec = new AssembledVbStreamSpec(
                    vsChain,
                    streamSkinSecName,
                    streamShaderFile,
                    posOutName,
                    blendOutName,
                    streamBlendInputRes,
                    blendStructRes,
                    u32ToBlendCsName,
                    dispatch64,
                    expanded);
            }

            var assembled = new AssembledPreSkinPlan(
                preSkinKey,
                part.PartId,
                skinnedOutName,
                paletteOutName,
                cmdSection,
                preSkinOvSection,
                maxVertexCount,
                sharedPosStride,
                useCmdScope,
                IsPrimaryPart: isFirstPart,
                assembledVariants,
                tcVariants,
                texcoordBlock,
                blendBlock,
                tcRename,
                blendRenameMap,
                activeFlagAssignments,
                preSkinMorphSpec,
                postSkinMorphSpec,
                boneRewriteSpec,
                vbStreamSpec,
                SkeletonCaptureInjections: copyBackTransformRuns,
                ExtraPreSkinRunLines: []);

            assembledByKey[preSkinKey] = assembled;
            plan.PreSkinKeyToSkinnedOutRes[preSkinKey] = skinnedOutName;
            plan.PreSkinKeyToPartId[preSkinKey] = part.PartId;
            compiledPreSkins.Add(new CompiledPreSkinPlan(
                part,
                vg,
                plan.Semantics.VbGroupSourceSections.GetValueOrDefault(vg),
                assembled));
            isFirstPart = false;
        }

        plan.PreSkinPlans.Clear();
        plan.PreSkinPlans.AddRange(compiledPreSkins);

        // 5. Assemble Multi-Part Skeleton Assembly chains directly onto PreSkin plans (no regex rewiring!).
        AssembleMultiPartSkeletonPlans(plan, extraCallables, extraResources, AddGlobalIfMissing);
        AssembleZzmiMergedSkeletonPlan(plan, extraCallables, extraResources, AddGlobalIfMissing);

        // 6. Assemble hoisted graphics/compute bakes + standalone CBV-patch & morph CS sections.
        AssembleHoistedBakesAndStandaloneShaders(plan, extraCallables, extraResources);

        // 7. Re-check `$pb_active` / `$pb_skin_active` lifecycle when chains/bakes introduced them.
        EnsurePreSkinLifecycleGlobalsAndResets(plan, AddGlobalIfMissing);

        // 8. Index UI Overlay shaders, Texture Compute CS, and Blend CustomShaders.
        IndexHelperShaders(plan);

        // 9. Run unified transitive reachability BFS & merge surviving resources into LiveResourceNames.
        BuildUnifiedReachabilityClosure(plan, extraCallables, extraResources);

        // 10. Scan global variable declarations for any references introduced by PreSkin / bakes / standalone CS.
        SynthesizeMissingGlobalsFromAssembledPlans(plan, declaredGlobals);
    }

    private static void CollectUiSavedSlotResources(V4CompiledPlan plan)
    {
        var nonFileResources = new HashSet<string>(
            plan.Graph.Resources.Values.Where(r => !r.Properties.ContainsKey("filename")).Select(r => r.Name),
            StringComparer.OrdinalIgnoreCase);

        void ScanStmts(IReadOnlyList<IniStmtNode> stmts)
        {
            foreach (var st in DrawLoweringPass.EnumerateAllStmts(stmts))
            {
                if (st is IniAssignmentStmt a)
                {
                    var m = Regex.Match(a.RightRawValue.Trim(), @"^ref[ \t]+(?:ps|vs)-t(\d+)\b", RegexOptions.IgnoreCase);
                    if (m.Success
                        && int.TryParse(m.Groups[1].Value, out var slot)
                        && slot >= 50
                        && nonFileResources.Contains(a.LeftTarget.Trim()))
                    {
                        plan.UiSavedSlotResources.Add(a.LeftTarget.Trim());
                    }
                }
            }
        }

        foreach (var sec in plan.PresentSections) ScanStmts(sec.Statements);
        foreach (var doc in plan.Graph.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind == IniSectionKind.CommandList)
                {
                    ScanStmts(sec.Statements);
                }
            }
        }
    }

    private static void ComputeMergedBoneCeilings(V4CompiledPlan plan)
    {
        var meg = plan.Graph;
        if (meg.ZzmsMergedPartSpecs.Count > 0)
        {
            foreach (var spec in meg.ZzmsMergedPartSpecs)
            {
                var mp = plan.DrawPlans
                    .FirstOrDefault(dp => dp.VbGroup is not null
                                          && dp.TargetPart.PreSkin is not null
                                          && dp.VbGroup.Dx11Hash.Equals(spec.VbDx11Hash, StringComparison.OrdinalIgnoreCase))
                    ?.TargetPart;
                if (mp is not null
                    && (!plan.MergedBoneCeilingsByDx12IbHash.TryGetValue(mp.Dx12IbHash, out var prev) || spec.TotalSlots > prev))
                {
                    plan.MergedBoneCeilingsByDx12IbHash[mp.Dx12IbHash] = spec.TotalSlots;
                }
            }
        }
        if (meg.MultiPartSkeletonAssemblyChains.Count == 0)
        {
            return;
        }

        foreach (var chain in meg.MultiPartSkeletonAssemblyChains)
        {
            var matchedParts = new List<CharacterPartProfile>();
            var allMatched = true;
            foreach (var src in chain.CaptureSources)
            {
                var mp = plan.DrawPlans
                    .FirstOrDefault(dp => dp.VbGroup is not null
                                          && dp.TargetPart.PreSkin?.BoneCount > 0
                                          && dp.VbGroup.Dx11Hash.Equals(src.VbDx11Hash, StringComparison.OrdinalIgnoreCase))
                    ?.TargetPart;
                if (mp is null)
                {
                    allMatched = false;
                    break;
                }
                matchedParts.Add(mp);
            }

            if (!allMatched || matchedParts.Count < 2)
            {
                continue;
            }

            var totalBones = matchedParts
                .GroupBy(p => p.Dx12IbHash, StringComparer.OrdinalIgnoreCase)
                .Sum(g => g.First().PreSkin!.BoneCount!.Value);

            foreach (var mp in matchedParts)
            {
                if (!plan.MergedBoneCeilingsByDx12IbHash.TryGetValue(mp.Dx12IbHash, out var prev) || totalBones > prev)
                {
                    plan.MergedBoneCeilingsByDx12IbHash[mp.Dx12IbHash] = totalBones;
                }
            }
        }
    }

    private static void AssembleZzmiMergedSkeletonPlan(
        V4CompiledPlan plan,
        HashSet<string> extraCallables,
        HashSet<string> extraResources,
        Action<string, string> addGlobal)
    {
        var meg = plan.Graph;
        if (meg.ZzmiMergedSkeletonDonors.Count == 0 || meg.ZzmiMergedSkeletonTotalSlots <= 0)
        {
            return;
        }

        var donorSpecs = new List<AssembledZzmiMergedSkeletonDonorSpec>();
        var usedPartIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < meg.ZzmiMergedSkeletonDonors.Count; i++)
        {
            var donor = meg.ZzmiMergedSkeletonDonors[i];
            CharacterPartProfile? matchedPart = plan.DrawPlans
                .FirstOrDefault(d => d.VbGroup is not null
                                     && d.TargetPart.PreSkin is not null
                                     && d.VbGroup.Dx11Hash.Equals(donor.VbDx11Hash, StringComparison.OrdinalIgnoreCase))
                ?.TargetPart;

            matchedPart ??= plan.SelectedSkin.Parts.FirstOrDefault(p =>
                p.PreSkin is not null
                && p.KnownDx11VbHashes?.Contains(donor.VbDx11Hash, StringComparer.OrdinalIgnoreCase) == true);

            if (matchedPart?.PreSkin is null || !usedPartIds.Add(matchedPart.PartId))
            {
                continue;
            }

            var existingIdx = plan.PreSkinPlans.FindIndex(p =>
                p.Assembly is not null
                && p.TargetPart.PartId.Equals(matchedPart.PartId, StringComparison.OrdinalIgnoreCase));

            var latchVar = $"$v4_ms_cap_{donorSpecs.Count}";
            var donorRingRes = $"Resource_V4_MergedSkeleton_Donor_{matchedPart.PartId}";
            var donorRingArray = Math.Max(17, 8 * donor.Count + 9);
            var gatherSec = $"CustomShader_V4_MergedSkeleton_Gather_{matchedPart.PartId}";
            const int gatherDispatch = 1;

            if (existingIdx >= 0)
            {
                var asm = plan.PreSkinPlans[existingIdx].Assembly!;
                var injections = asm.SkeletonCaptureInjections?.ToList() ?? [];
                injections.Add($"run = {gatherSec}");
                injections.Add($"{latchVar} = 1");
                plan.PreSkinPlans[existingIdx] = plan.PreSkinPlans[existingIdx] with
                {
                    Assembly = asm with { SkeletonCaptureInjections = injections }
                };

                donorSpecs.Add(new AssembledZzmiMergedSkeletonDonorSpec(
                    donor,
                    donorSpecs.Count,
                    matchedPart,
                    asm.LivePaletteResName,
                    donorRingRes,
                    donorRingArray,
                    gatherSec,
                    gatherDispatch,
                    latchVar,
                    IsDonorOnlyWithoutMeshReplace: false,
                    DonorOnlyCommandListName: null,
                    DonorOnlyTextureOverrideName: null,
                    DonorOnlyStubSkinnedOutName: null));
            }
            else
            {
                var livePal = $"Resource_Palette_{matchedPart.PartId}";
                var cmdName = $"CommandList_PreSkin_{matchedPart.PartId}";
                var ovName = $"TextureOverride_PreSkin_{matchedPart.PartId}";
                var stubOut = $"Resource_SkinnedOut_{matchedPart.PartId}_DonorStub";

                donorSpecs.Add(new AssembledZzmiMergedSkeletonDonorSpec(
                    donor,
                    donorSpecs.Count,
                    matchedPart,
                    livePal,
                    donorRingRes,
                    donorRingArray,
                    gatherSec,
                    gatherDispatch,
                    latchVar,
                    IsDonorOnlyWithoutMeshReplace: true,
                    DonorOnlyCommandListName: cmdName,
                    DonorOnlyTextureOverrideName: ovName,
                    DonorOnlyStubSkinnedOutName: stubOut));
                extraResources.Add(stubOut);
            }
            extraResources.Add(donorRingRes);
        }

        if (donorSpecs.Count == 0)
        {
            return;
        }

        const string prevResName = "Resource_V4_MergedSkeleton_Prev";
        const string assembleSecName = "CustomShader_V4_MergedSkeleton_Assemble";
        var prevArraySize = Math.Max(3, 2 * meg.ZzmiMergedSkeletonTotalSlots + 1);

        plan.RequiredGenericShaders.Add("generic_dx12_palette_to_merged_skeleton_dx12.cso");
        extraResources.Add(prevResName);

        foreach (var d in donorSpecs)
        {
            addGlobal(d.LatchVarName, "0");
            extraCallables.Add(d.GatherSectionName);
            if (d.DonorOnlyCommandListName is not null) extraCallables.Add(d.DonorOnlyCommandListName);
        }

        var allReadyExpr = string.Join(" && ", donorSpecs.Select(d => $"{d.LatchVarName} == 1"));
        var zzmsTargets = new List<AssembledZzmsPaletteTargetSpec>();
        var hasLegacyMergedStoreConsumer = false;

        // Gate every PreSkin plan consuming `Resource_V4_MergedSkeleton_Store` on `allReadyExpr`,
        // and mirror top-level `$var = frame_number` active latches from its 3D Draw section into PreSkin
        // so sibling conditional-skip parts (`if $last_fleur == frame_number`) never suffer GBuffer draw-order races.
        for (var i = 0; i < plan.PreSkinPlans.Count; i++)
        {
            var asm = plan.PreSkinPlans[i].Assembly;
            if (asm is null) continue;

            var zzmsSpec = plan.PreSkinPlans[i].VbGroup is { } pVg
                ? meg.ZzmsMergedPartSpecs.FirstOrDefault(s =>
                    pVg.Dx11Hash.Equals(s.VbDx11Hash, StringComparison.OrdinalIgnoreCase))
                : null;
            if (zzmsSpec is not null)
            {
                var outPaletteRes = $"Resource_V4_ZZMS_Palette_{asm.PartId}";
                var zzmsAssembleSec = $"CustomShader_V4_ZZMS_Assemble_{asm.PartId}";
                plan.RequiredGenericShaders.Add("generic_zzms_palette_assemble_dx12.cso");
                extraResources.Add(outPaletteRes);
                extraResources.Add(zzmsSpec.ComponentsResourceName);
                extraCallables.Add(zzmsAssembleSec);
                plan.LiveResourceNames.Add(zzmsSpec.ComponentsResourceName);

                zzmsTargets.Add(new AssembledZzmsPaletteTargetSpec(
                    asm.PartId,
                    zzmsSpec.TargetTableIndex,
                    zzmsSpec.ComponentsResourceName,
                    zzmsSpec.ComponentCount,
                    zzmsSpec.TotalSlots,
                    outPaletteRes,
                    zzmsAssembleSec));

                var zTargetIbHash = plan.PreSkinPlans[i].TargetPart.Dx12IbHash;
                if (!string.IsNullOrEmpty(zTargetIbHash)
                    && (!plan.MergedBoneCeilingsByDx12IbHash.TryGetValue(zTargetIbHash, out var prevZ) || zzmsSpec.TotalSlots > prevZ))
                {
                    plan.MergedBoneCeilingsByDx12IbHash[zTargetIbHash] = zzmsSpec.TotalSlots;
                }

                plan.PreSkinPlans[i] = plan.PreSkinPlans[i] with
                {
                    Assembly = asm with
                    {
                        PaletteResourceOverride = outPaletteRes,
                        SkeletonSkinGuardExpr = null,
                        UseCommandListScope = true,
                        MergedSkeletonAssembleSectionName = zzmsAssembleSec
                    }
                };
                continue;
            }

            var consumesMergedStore = asm.VbStream?.Chain.RequiredExtraResources.Contains(
                    ZzmiExternalFrameworkPass.MergedSkeletonStoreResourceName, StringComparer.OrdinalIgnoreCase) == true
                || asm.PreSkinMorph?.Chain.RequiredExtraResources.Contains(
                    ZzmiExternalFrameworkPass.MergedSkeletonStoreResourceName, StringComparer.OrdinalIgnoreCase) == true;
            if (!consumesMergedStore) continue;
            hasLegacyMergedStoreConsumer = true;

            var activeFlags = asm.ActiveFlagAssignments.ToList();
            foreach (var dp in plan.DrawPlans.Where(d =>
                         !d.SourceDraw.IsNullIb
                         && d.TargetPart.PartId.Equals(asm.PartId, StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var srcSec in dp.SourceSections)
                {
                    foreach (var st in srcSec.Statements.OfType<IniAssignmentStmt>())
                    {
                        var lhs = st.LeftTarget.Trim();
                        var rhs = (st.CleanTargetExpr ?? st.RightRawValue).Trim();
                        if (lhs.StartsWith("$", StringComparison.Ordinal)
                            && !lhs.StartsWith("$\\", StringComparison.Ordinal)
                            && rhs.Equals("frame_number", StringComparison.OrdinalIgnoreCase))
                        {
                            var line = $"{lhs} = frame_number";
                            if (!activeFlags.Contains(line, StringComparer.OrdinalIgnoreCase))
                            {
                                activeFlags.Add(line);
                            }
                        }
                    }
                }
            }

            var totalMerged = Math.Max(meg.ZzmiMergedSkeletonTotalSlots, donorSpecs.Sum(d => d.Donor.Count));
            var targetIbHash = plan.PreSkinPlans[i].TargetPart.Dx12IbHash;
            if (!string.IsNullOrEmpty(targetIbHash)
                && (!plan.MergedBoneCeilingsByDx12IbHash.TryGetValue(targetIbHash, out var prev) || totalMerged > prev))
            {
                plan.MergedBoneCeilingsByDx12IbHash[targetIbHash] = totalMerged;
            }

            plan.PreSkinPlans[i] = plan.PreSkinPlans[i] with
            {
                Assembly = asm with
                {
                    SkeletonSkinGuardExpr = allReadyExpr,
                    ActiveFlagAssignments = activeFlags,
                    UseCommandListScope = false,
                    MergedSkeletonAssembleSectionName = assembleSecName
                }
            };
        }

        var emitLegacyAssemble = hasLegacyMergedStoreConsumer || zzmsTargets.Count == 0;
        if (emitLegacyAssemble)
        {
            plan.RequiredGenericShaders.Add("generic_merged_skeleton_assemble_dx12.cso");
            extraResources.Add(ZzmiExternalFrameworkPass.MergedSkeletonStoreResourceName);
            extraCallables.Add(assembleSecName);
        }

        plan.ZzmiMergedSkeletonPlan = new AssembledZzmiMergedSkeletonPlan(
            ZzmiExternalFrameworkPass.MergedSkeletonStoreResourceName,
            prevResName,
            emitLegacyAssemble ? prevArraySize : 1,
            assembleSecName,
            meg.ZzmiMergedSkeletonTotalSlots,
            donorSpecs,
            allReadyExpr,
            zzmsTargets.Count > 0 ? zzmsTargets : null,
            emitLegacyAssemble);
    }

    private static void AssembleMultiPartSkeletonPlans(
        V4CompiledPlan plan,
        HashSet<string> extraCallables,
        HashSet<string> extraResources,
        Action<string, string> addGlobal)
    {
        var meg = plan.Graph;
        if (meg.MultiPartSkeletonAssemblyChains.Count == 0)
        {
            return;
        }

        plan.RequiredGenericShaders.Add("generic_dx12_palette_to_dx11_bones.cso");
        plan.RequiredGenericShaders.Add("generic_dx11_bones_to_dx12_palette.cso");

        var byPartId = plan.PreSkinPlans
            .Where(p => p.Assembly is not null)
            .GroupBy(p => p.TargetPart.PartId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var chain in meg.MultiPartSkeletonAssemblyChains)
        {
            var cid = chain.ChainId;
            var sources = new List<AssembledSkeletonSourceSpec>();
            var allSourcesOk = true;

            for (var i = 0; i < chain.CaptureSources.Count; i++)
            {
                var src = chain.CaptureSources[i];
                var dp = plan.DrawPlans.FirstOrDefault(d =>
                    d.VbGroup is not null
                    && d.TargetPart.PreSkin?.BoneCount > 0
                    && d.VbGroup.Dx11Hash.Equals(src.VbDx11Hash, StringComparison.OrdinalIgnoreCase));
                if (dp is null || !byPartId.TryGetValue(dp.TargetPart.PartId, out var psPlan) || psPlan.Assembly is null)
                {
                    allSourcesOk = false;
                    break;
                }

                var liveBones = dp.TargetPart.PreSkin!.BoneCount!.Value;
                sources.Add(new AssembledSkeletonSourceSpec(
                    src,
                    i,
                    dp.TargetPart.PartId,
                    psPlan.Assembly.LivePaletteResName,
                    liveBones,
                    liveBones * 3,
                    (liveBones + 63) / 64,
                    $"Resource_V4_{cid}_Dx11Bones_{i}",
                    $"Resource_V4_{cid}_Dx11BonesScratch_{i}",
                    $"CustomShader_V4_{cid}_Dx12ToDx11_{i}"));
            }

            if (!allSourcesOk || sources.Count < 2)
            {
                continue;
            }

            var targetPartIds = new List<string>();
            var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var tgt in chain.LbsTargets)
            {
                var dp = plan.DrawPlans.FirstOrDefault(d =>
                    d.VbGroup is not null
                    && d.TargetPart.PreSkin is not null
                    && d.VbGroup.Dx11Hash.Equals(tgt.VbDx11Hash, StringComparison.OrdinalIgnoreCase));
                if (dp is not null && seenTargets.Add(dp.TargetPart.PartId) && byPartId.ContainsKey(dp.TargetPart.PartId))
                {
                    targetPartIds.Add(dp.TargetPart.PartId);
                }
            }

            if (targetPartIds.Count == 0)
            {
                continue;
            }

            var totalMergedBones = sources.Sum(s => s.LiveBoneCount);
            var mergedFloat4Count = totalMergedBones * 3;
            var assembleDispatchX = chain.MergedBoneDispatchX > 0 ? chain.MergedBoneDispatchX : (mergedFloat4Count + 63) / 64;
            var toDx12DispatchX = (totalMergedBones + 63) / 64;

            var mergedDx11Res = $"Resource_V4_{cid}_MergedDx11Bones";
            var mergedDx12Res = $"Resource_V4_{cid}_MergedDx12Palette";
            var assembleSec = $"CustomShader_V4_{cid}_Assemble";
            var toDx12Sec = $"CustomShader_V4_{cid}_Dx11ToDx12";
            var barrierCmd = $"CommandList_V4_SkelBarrier_{cid}";

            var targetSkinRuns = new List<string>();
            foreach (var tgtPartId in targetPartIds)
            {
                var idx = plan.PreSkinPlans.FindIndex(p => p.TargetPart.PartId.Equals(tgtPartId, StringComparison.OrdinalIgnoreCase));
                if (idx < 0 || plan.PreSkinPlans[idx].Assembly is null) continue;
                var asm = plan.PreSkinPlans[idx].Assembly!;
                plan.PreSkinPlans[idx] = plan.PreSkinPlans[idx] with
                {
                    Assembly = asm with { PaletteResourceOverride = mergedDx12Res }
                };
                foreach (var v in asm.Variants)
                {
                    if (!targetSkinRuns.Contains(v.SkinShaderSectionName, StringComparer.OrdinalIgnoreCase))
                    {
                        targetSkinRuns.Add(v.SkinShaderSectionName);
                    }
                }
            }

            if (targetSkinRuns.Count == 0)
            {
                continue;
            }

            // Rewire source parts directly in IR (no regex!): capture each source part's live
            // DX12 palette into its persistent DX11 bone buffer before barrier assembly.
            foreach (var src in sources)
            {
                var idx = plan.PreSkinPlans.FindIndex(p => p.TargetPart.PartId.Equals(src.PartId, StringComparison.OrdinalIgnoreCase));
                if (idx < 0 || plan.PreSkinPlans[idx].Assembly is null) continue;
                var asm = plan.PreSkinPlans[idx].Assembly!;
                var injections = asm.SkeletonCaptureInjections?.ToList() ?? [];
                injections.Add($"run = {src.Dx12ToDx11SectionName}");
                injections.Add($"$v4_{cid}_cap_{src.Index} = 1");
                plan.PreSkinPlans[idx] = plan.PreSkinPlans[idx] with
                {
                    Assembly = asm with
                    {
                        SkeletonCaptureInjections = injections
                    }
                };
            }

            // Rewire target parts: run the command-list-local skeleton barrier right before each
            // target part's own skinning schedule, gated on all source palettes having been
            // captured at least once ($v4_<cid>_ever_ready == 1). Never run another part's skin
            // shader from this command list (avoids multi-threaded UAV contention and fallback
            // oscillation when Unity dispatches parts across worker command lists).
            foreach (var tgtPartId in targetPartIds)
            {
                var idx = plan.PreSkinPlans.FindIndex(p => p.TargetPart.PartId.Equals(tgtPartId, StringComparison.OrdinalIgnoreCase));
                if (idx < 0 || plan.PreSkinPlans[idx].Assembly is null) continue;
                var asm = plan.PreSkinPlans[idx].Assembly!;
                var injections = asm.SkeletonCaptureInjections?.ToList() ?? [];
                injections.Add($"run = {barrierCmd}");
                plan.PreSkinPlans[idx] = plan.PreSkinPlans[idx] with
                {
                    Assembly = asm with
                    {
                        SkeletonCaptureInjections = injections,
                        SkeletonSkinGuardExpr = $"$v4_{cid}_ever_ready == 1"
                    }
                };
            }

            // Register latch globals in [Constants] (monotonically latched once each source
            // palette has been captured; no per-Present reset so frame dispatch order never
            // deadlocks readiness).
            for (var i = 0; i < sources.Count; i++)
            {
                addGlobal($"$v4_{cid}_cap_{i}", "0");
            }
            addGlobal($"$v4_{cid}_ever_ready", "0");

            plan.MultiPartSkeletonPlans.Add(new AssembledMultiPartSkeletonPlan(
                chain,
                mergedDx11Res,
                mergedDx12Res,
                assembleSec,
                toDx12Sec,
                barrierCmd,
                totalMergedBones,
                mergedFloat4Count,
                assembleDispatchX,
                toDx12DispatchX,
                sources,
                targetSkinRuns));
        }
    }

    private static void AssembleHoistedBakesAndStandaloneShaders(
        V4CompiledPlan plan,
        HashSet<string> extraCallables,
        HashSet<string> extraResources)
    {
        var meg = plan.Graph;

        // Hoisted Offscreen Graphics MRT bakes.
        var presentHooks = new List<IniStmtNode>();
        foreach (var bake in meg.HoistedOffscreenGraphicsBakes)
        {
            foreach (var r in bake.RenderTargetResources.Concat(bake.InputSrvResources))
            {
                extraResources.Add(r);
            }
            foreach (var bSec in bake.EmittedBakeShaderSections)
            {
                CollectReferencedSymbolsFromStmts(bSec.Statements, extraCallables, extraResources);
            }
            CollectReferencedSymbolsFromStmts(bake.SanitizedCommandListStatements, extraCallables, extraResources);

            var guard = string.IsNullOrWhiteSpace(bake.GuardConditionExpr)
                ? "$pb_active > 0"
                : $"$pb_active > 0 && ({bake.GuardConditionExpr})";
            plan.OffscreenBakePlans.Add(new AssembledOffscreenBakePlan(bake, guard));
            presentHooks.Add(new IniIfChainStmt(
                0,
                [new IniIfBranch(0, guard, IniExprParser.TryParse(guard, out _), [new IniRunStmt(0, IniStmtPhase.Normal, bake.TriggerCommandListName)])]));
        }

        if (presentHooks.Count > 0)
        {
            if (plan.PresentSections.Count > 0)
            {
                var p0 = plan.PresentSections[0];
                var merged = p0.Statements.ToList();
                merged.AddRange(presentHooks);
                plan.PresentSections[0] = p0 with { Statements = merged };
            }
            else
            {
                var stmts = new List<IniStmtNode>
                {
                    new IniAssignmentStmt(0, IniStmtPhase.Post, "$pb_active", "0")
                };
                stmts.AddRange(presentHooks);
                plan.PresentSections.Add(new IniSectionNode("Present", IniSectionKind.Present, 0, 0, stmts));
            }
        }

        // Hoisted Compute RWTexture2D bakes (attached to primary PreSkin).
        foreach (var cBake in meg.HoistedComputeTextureBakes)
        {
            foreach (var bSec in cBake.EmittedBakeShaderSections)
            {
                CollectReferencedSymbolsFromStmts(bSec.Statements, extraCallables, extraResources);
            }
            CollectReferencedSymbolsFromStmts(cBake.HoistedCommandListStatements, extraCallables, extraResources);
            plan.ComputeBakePlans.Add(new AssembledComputeBakePlan(cBake));

            if (cBake.AttachToAllSkinPrimaryParts)
            {
                var attachedAny = false;
                for (var pi = 0; pi < plan.PreSkinPlans.Count; pi++)
                {
                    var asm = plan.PreSkinPlans[pi].Assembly;
                    if (asm is null) continue;
                    var isBodyLike = asm.IsPrimaryPart
                        || plan.PreSkinPlans[pi].TargetPart.PartId.EndsWith("Body", StringComparison.OrdinalIgnoreCase);
                    if (!isBodyLike) continue;
                    var extras = asm.ExtraPreSkinRunLines?.ToList() ?? [];
                    var runLine = $"run = {cBake.HoistedCommandListName}";
                    if (!extras.Contains(runLine, StringComparer.OrdinalIgnoreCase))
                    {
                        extras.Add(runLine);
                    }
                    plan.PreSkinPlans[pi] = plan.PreSkinPlans[pi] with
                    {
                        Assembly = asm with { ExtraPreSkinRunLines = extras }
                    };
                    attachedAny = true;
                }
                if (!attachedAny && plan.PreSkinPlans.Count > 0 && plan.PreSkinPlans[0].Assembly is { } firstAsm)
                {
                    var extras = firstAsm.ExtraPreSkinRunLines?.ToList() ?? [];
                    extras.Add($"run = {cBake.HoistedCommandListName}");
                    plan.PreSkinPlans[0] = plan.PreSkinPlans[0] with
                    {
                        Assembly = firstAsm with { ExtraPreSkinRunLines = extras }
                    };
                }
            }
            else
            {
                var primaryIdx = plan.PreSkinPlans.FindIndex(p => p.Assembly is { IsPrimaryPart: true });
                if (primaryIdx >= 0)
                {
                    var asm = plan.PreSkinPlans[primaryIdx].Assembly!;
                    var extras = asm.ExtraPreSkinRunLines?.ToList() ?? [];
                    extras.Add($"run = {cBake.HoistedCommandListName}");
                    plan.PreSkinPlans[primaryIdx] = plan.PreSkinPlans[primaryIdx] with
                    {
                        Assembly = asm with { ExtraPreSkinRunLines = extras }
                    };
                }
            }
        }

        // Standalone CBV-patch Compute Shaders (with 256B alignment + compute_scope = command_list metadata!).
        var seenCbv = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cbvSec in meg.EmittedCbvPatchShaderSections)
        {
            if (!seenCbv.Add(cbvSec.Name)) continue;
            plan.StandaloneCbvPatchSections.Add(cbvSec);
            CollectReferencedSymbolsFromStmts(cbvSec.Statements, extraCallables, extraResources);

            foreach (var st in DrawLoweringPass.EnumerateAllStmts(cbvSec.Statements))
            {
                if (st is IniAssignmentStmt a && CsUavTargetRegex.IsMatch(a.LeftTarget.Trim()))
                {
                    var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                    {
                        plan.CbPatchAlignedUavResources.Add(rhs);
                    }
                }
            }
        }

        // Standalone caller-bound copy-back VertexMorphCompute Shaders.
        var seenMorph = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var morphSec in meg.EmittedStandaloneMorphShaderSections)
        {
            if (!seenMorph.Add(morphSec.Name)) continue;
            plan.StandaloneMorphSections.Add(morphSec);
            CollectReferencedSymbolsFromStmts(morphSec.Statements, extraCallables, extraResources);
        }
    }

    private static void EnsurePreSkinLifecycleGlobalsAndResets(
        V4CompiledPlan plan,
        Action<string, string> addGlobal)
    {
        if (plan.PureTexSkinActiveGuarded)
        {
            addGlobal("$pb_skin_active", "0");
            addGlobal("$pb_skin_seen", "0");
            PresentAndControlFlowPass.EnsureSkinActiveLatch(plan.PresentSections);
        }

        var hasDynamicPsSkipPart = plan.DrawPlans.Any(dp =>
                dp.TargetPart.MatchViaVb == true
                && !string.IsNullOrWhiteSpace(dp.TargetPart.Dx12PsHash)
                && (dp.GeometryMerge?.DrawKind ?? CompiledDrawKind.StandardGeometry) is CompiledDrawKind.SkipOnlyRangeDraw or CompiledDrawKind.NullIbSkip)
            || plan.PureTexPlans.Any(p =>
                p.Override.IsSkipOnly
                && p.TargetPart.MatchViaVb == true
                && !string.IsNullOrWhiteSpace(p.TargetPart.Dx12PsHash));
        if (hasDynamicPsSkipPart)
        {
            plan.PbActiveSynthesized = true;
        }

        var needsPbActive = plan.PbActiveSynthesized || plan.OffscreenBakePlans.Count > 0;
        if (needsPbActive)
        {
            addGlobal("$pb_active", "0");
            EnsurePresentPostReset(plan, "$pb_active");
        }
    }

    private static void IndexHelperShaders(V4CompiledPlan plan)
    {
        var meg = plan.Graph;
        var stripped = new HashSet<string>(
            plan.Semantics.Frontend.StrippedSectionNames.Concat(meg.PrunedSectionNames),
            StringComparer.OrdinalIgnoreCase);

        var seenUi = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind != IniSectionKind.CustomShader || stripped.Contains(sec.Name))
                {
                    continue;
                }
                var body = IniParser.FormatSectionBody(sec);
                if (HlslDx12Shim.Is2dUiOverlayShader(sec.Name, body))
                {
                    if (seenUi.Add(sec.Name))
                    {
                        plan.UiOverlayShaderSections.Add(sec);
                    }
                }
                else if (!Dx11IniSyntax.HlslShaderBindRegex.IsMatch(body))
                {
                    plan.BlendCustomShaderSections.TryAdd(sec.Name, sec);
                }
            }
        }

        foreach (var uiSec in meg.EmittedUiOverlayShaderSections)
        {
            if (seenUi.Add(uiSec.Name))
            {
                plan.UiOverlayShaderSections.Add(uiSec);
            }
        }

        // Also retain sibling Present UI compute shaders sharing the exact same .hlsl file as a 2D UI overlay
        // (e.g. CustomShaderFormatText CS + CustomShaderDrawText GS in Text.hlsl).
        var uiHlslFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var uiSec in plan.UiOverlayShaderSections)
        {
            foreach (var a in DrawLoweringPass.EnumerateAllStmts(uiSec.Statements).OfType<IniAssignmentStmt>())
            {
                var k = a.LeftTarget.Trim();
                if (k.Equals("vs", StringComparison.OrdinalIgnoreCase)
                    || k.Equals("gs", StringComparison.OrdinalIgnoreCase)
                    || k.Equals("ps", StringComparison.OrdinalIgnoreCase))
                {
                    var f = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (!string.IsNullOrEmpty(f) && !f.Equals("null", StringComparison.OrdinalIgnoreCase))
                        uiHlslFiles.Add(f);
                }
            }
        }
        if (uiHlslFiles.Count > 0)
        {
            foreach (var doc in meg.Documents)
            {
                foreach (var sec in doc.Sections)
                {
                    if (sec.Kind != IniSectionKind.CustomShader || stripped.Contains(sec.Name) || seenUi.Contains(sec.Name))
                        continue;
                    var csAssign = DrawLoweringPass.EnumerateAllStmts(sec.Statements).OfType<IniAssignmentStmt>()
                        .FirstOrDefault(a => a.LeftTarget.Trim().Equals("cs", StringComparison.OrdinalIgnoreCase));
                    if (csAssign is not null && uiHlslFiles.Contains((csAssign.CleanTargetExpr ?? csAssign.RightRawValue).Trim()))
                    {
                        seenUi.Add(sec.Name);
                        plan.UiOverlayShaderSections.Add(sec);
                    }
                }
            }
        }

        if (plan.Semantics.Frontend.TextureComputeShaders is { Count: > 0 })
        {
            foreach (var texCs in plan.Semantics.Frontend.TextureComputeShaders.Values)
            {
                plan.TextureComputeShaders.Add(texCs);
            }
        }
    }

    private static void BuildUnifiedReachabilityClosure(
        V4CompiledPlan plan,
        HashSet<string> seedCallables,
        HashSet<string> extraResources)
    {
        var meg = plan.Graph;
        var stripped = new HashSet<string>(
            plan.Semantics.Frontend.StrippedSectionNames.Concat(meg.PrunedSectionNames),
            StringComparer.OrdinalIgnoreCase);

        var commandListSections = new Dictionary<string, IniSectionNode>(StringComparer.OrdinalIgnoreCase);
        var fallbackCommandListSections = new Dictionary<string, IniSectionNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind == IniSectionKind.CommandList
                    && !sec.Name.Contains(@"\ZZMI", StringComparison.OrdinalIgnoreCase))
                {
                    // Allow fallback resolution for sections flagged by legacy frontend scan (e.g. PreSkin morph helpers),
                    // while strictly respecting explicit V4 graph pruning (e.g. hoisted compute bakes replaced by _V4Bake).
                    if (!meg.PrunedSectionNames.Contains(sec.Name))
                    {
                        fallbackCommandListSections.TryAdd(sec.Name, sec);
                    }
                    if (!stripped.Contains(sec.Name))
                    {
                        commandListSections.TryAdd(sec.Name, sec);
                    }
                }
            }
        }

        var definedByAssembly = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ps in plan.PreSkinPlans)
        {
            if (ps.Assembly is null) continue;
            definedByAssembly.Add(ps.Assembly.CommandListSectionName);
            definedByAssembly.Add(ps.Assembly.TextureOverrideSectionName);
            if (ps.Assembly.VbStream is not null)
            {
                foreach (var h in ps.Assembly.VbStream.Chain.EmittedHelperCommandLists)
                {
                    definedByAssembly.Add(h.Name);
                }
            }
        }
        foreach (var sk in plan.MultiPartSkeletonPlans) definedByAssembly.Add(sk.BarrierCommandListName);
        if (plan.ZzmiMergedSkeletonPlan is { } msPlan)
        {
            foreach (var d in msPlan.Donors)
            {
                definedByAssembly.Add(d.GatherSectionName);
                if (d.DonorOnlyCommandListName is not null) definedByAssembly.Add(d.DonorOnlyCommandListName);
                if (d.DonorOnlyTextureOverrideName is not null) definedByAssembly.Add(d.DonorOnlyTextureOverrideName);
            }
        }
        foreach (var ob in plan.OffscreenBakePlans) definedByAssembly.Add(ob.Source.TriggerCommandListName);
        foreach (var cb in plan.ComputeBakePlans) definedByAssembly.Add(cb.Source.HoistedCommandListName);
        foreach (var cs in plan.StandaloneCbvPatchSections) definedByAssembly.Add(cs.Name);
        foreach (var cs in plan.StandaloneMorphSections) definedByAssembly.Add(cs.Name);

        var queue = new Queue<string>();
        var reachableCmds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Enqueue(string? target, bool allowStrippedFallback = false)
        {
            if (string.IsNullOrWhiteSpace(target)) return;
            var t = target.Trim();
            if (t.StartsWith(@"CommandList\PB\", StringComparison.OrdinalIgnoreCase)
                || t.Equals("CommandListSkinTexture", StringComparison.OrdinalIgnoreCase)
                || definedByAssembly.Contains(t))
            {
                return;
            }
            if (commandListSections.ContainsKey(t) || (allowStrippedFallback && fallbackCommandListSections.ContainsKey(t)))
            {
                if (reachableCmds.Add(t)) queue.Enqueue(t);
                return;
            }
            if (plan.BlendCustomShaderSections.ContainsKey(t))
            {
                if (plan.ReferencedBlendCustomShaders.Add(t)) queue.Enqueue(t);
                return;
            }
            if (t.StartsWith(@"CommandList\", StringComparison.OrdinalIgnoreCase))
            {
                var lastSlash = t.LastIndexOf('\\');
                if (lastSlash >= 0 && lastSlash + 1 < t.Length)
                {
                    var shortName = "CommandList" + t[(lastSlash + 1)..];
                    if ((commandListSections.ContainsKey(shortName) || (allowStrippedFallback && fallbackCommandListSections.ContainsKey(shortName)))
                        && reachableCmds.Add(shortName))
                    {
                        queue.Enqueue(shortName);
                    }
                }
            }
        }

        // Seed from all entry points. V4-assembled PreSkin/bake/CS drivers and [Constants] startup hooks
        // may reference helper CommandLists whose raw DX11 counterparts were marked stripped by the legacy frontend scan.
        foreach (var c in seedCallables) Enqueue(c, allowStrippedFallback: true);
        foreach (var h in plan.LoweredHelperCommandLists.Keys) Enqueue(h, allowStrippedFallback: true);
        foreach (var st in DrawLoweringPass.EnumerateAllStmts(plan.MergedConstantsStmts))
        {
            if (st is IniRunStmt r) Enqueue(r.TargetSection, allowStrippedFallback: true);
        }
        foreach (var ps in plan.PreSkinPlans)
        {
            if (ps.Assembly?.TexcoordBlock is { Length: > 0 } tb)
            {
                foreach (Match rm in RunDirectiveRegex.Matches(tb))
                {
                    Enqueue(rm.Groups[1].Value, allowStrippedFallback: true);
                }
            }
        }
        foreach (var ps in plan.PresentSections)
        {
            foreach (var st in DrawLoweringPass.EnumerateAllStmts(ps.Statements))
            {
                if (st is IniRunStmt r) Enqueue(r.TargetSection);
            }
            CollectResourcesFromStmts(ps.Statements, extraResources, plan.UiSavedSlotResources);
        }
        foreach (var k in plan.KeySections)
        {
            foreach (var st in DrawLoweringPass.EnumerateAllStmts(k.Statements))
            {
                if (st is IniRunStmt r) Enqueue(r.TargetSection);
            }
            CollectResourcesFromStmts(k.Statements, extraResources, plan.UiSavedSlotResources);
        }
        foreach (var dp in plan.DrawPlans)
        {
            foreach (var op in DrawLoweringPass.EnumerateAllOps(dp.Operations))
            {
                if (op is RunOp r) Enqueue(r.TargetSection, allowStrippedFallback: true);
                if (op is LegacyTextureSlotOp leg && leg.PsSlotNumber == 7) plan.NeedsOriginalT7 = true;
                if (op is ResourceBindOp rb)
                {
                    if (rb.ResourceRef.Contains("Resource_V4_CurIb", StringComparison.OrdinalIgnoreCase))
                        plan.NeedsCurrentIbTracker = true;
                    if (rb.ResourceRef.Contains("Resource_V4_CurVb1", StringComparison.OrdinalIgnoreCase))
                        plan.NeedsCurrentVb1Tracker = true;
                }
            }
            if (Regex.IsMatch(dp.SourceDraw.Body, @"^[ \t]*ps-t7[ \t]*=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                plan.NeedsOriginalT7 = true;
            }
        }
        foreach (var pt in plan.PureTexPlans)
        {
            if (pt.Operations is null) continue;
            foreach (var op in DrawLoweringPass.EnumerateAllOps(pt.Operations))
            {
                if (op is RunOp r) Enqueue(r.TargetSection);
            }
        }
        foreach (var ui in plan.UiOverlayShaderSections)
        {
            foreach (var st in DrawLoweringPass.EnumerateAllStmts(ui.Statements))
            {
                if (st is IniRunStmt r) Enqueue(r.TargetSection);
            }
            CollectResourcesFromStmts(ui.Statements, extraResources, plan.UiSavedSlotResources);
        }
        foreach (var texCs in plan.TextureComputeShaders)
        {
            foreach (Match rm in RunDirectiveRegex.Matches(texCs.Body)) Enqueue(rm.Groups[1].Value);
            foreach (Match m in LocalResourceTokenRegex.Matches(texCs.Body)) extraResources.Add(m.Groups[1].Value);
        }
        foreach (var cs in plan.ReferencedBlendCustomShaders.ToList())
        {
            queue.Enqueue(cs);
        }

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            IniSectionNode? curSec = null;
            if (commandListSections.TryGetValue(cur, out var csNode)) curSec = csNode;
            else if (fallbackCommandListSections.TryGetValue(cur, out var fbNode)) curSec = fbNode;
            else if (plan.BlendCustomShaderSections.TryGetValue(cur, out var blNode)) curSec = blNode;
            if (curSec is null) continue;

            if (plan.LoweredHelperCommandLists.TryGetValue(cur, out var loweredOps))
            {
                foreach (var op in DrawLoweringPass.EnumerateAllOps(loweredOps))
                {
                    if (op is RunOp r) Enqueue(r.TargetSection);
                    if (op is ResourceBindOp rb)
                    {
                        if (rb.ResourceRef.Contains("Resource_V4_CurIb", StringComparison.OrdinalIgnoreCase))
                            plan.NeedsCurrentIbTracker = true;
                        if (rb.ResourceRef.Contains("Resource_V4_CurVb1", StringComparison.OrdinalIgnoreCase))
                            plan.NeedsCurrentVb1Tracker = true;
                    }
                    CollectResourcesFromOp(op, extraResources, meg.Resources);
                }
            }
            else
            {
                foreach (var st in DrawLoweringPass.EnumerateAllStmts(curSec.Statements))
                {
                    if (st is IniRunStmt r) Enqueue(r.TargetSection);
                }
                CollectResourcesFromStmts(curSec.Statements, extraResources, plan.UiSavedSlotResources);
            }
            // Note: also preserve non-texture runtime/capture/CB resources from raw helper statements
            // that are still referenced inside the lowered helper body (e.g. `Resource230S` in eldreda).
            if (plan.LoweredHelperCommandLists.ContainsKey(cur))
            {
                foreach (var st in DrawLoweringPass.EnumerateAllStmts(curSec.Statements))
                {
                    if (st is IniAssignmentStmt a
                        && (a.LeftTarget.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                            && !a.LeftTarget.StartsWith(@"Resource\", StringComparison.OrdinalIgnoreCase)))
                    {
                        extraResources.Add(a.LeftTarget.Trim());
                    }
                }
            }
        }

        // Preserve original document order for ReachableHelperSections (including stripped fallback helpers
        // explicitly pulled in by V4 PreSkin/bake/[Constants]/lowered-draw references).
        var emittedHelpers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind == IniSectionKind.CommandList
                    && reachableCmds.Contains(sec.Name)
                    && emittedHelpers.Add(sec.Name))
                {
                    plan.ReachableHelperSections.Add(sec);
                }
            }
        }

        foreach (var r in extraResources)
        {
            if (!r.StartsWith(@"Resource\", StringComparison.OrdinalIgnoreCase) && !plan.UiSavedSlotResources.Contains(r))
            {
                plan.LiveResourceNames.Add(r);
            }
        }

        // Strict liveness: keep ONLY resources genuinely referenced by emitted sections / V4 chains / bakes.
        // Drop dead/unreferenced source resources and superseded PreSkin raw Position/Blend/Texcoord/IB buffers.
        var strictlyLive = new HashSet<string>(extraResources, StringComparer.OrdinalIgnoreCase);
        foreach (var dp in plan.DrawPlans)
        {
            foreach (var op in DrawLoweringPass.EnumerateAllOps(dp.Operations))
            {
                CollectResourcesFromOp(op, strictlyLive, meg.Resources);
            }
        }
        foreach (var pt in plan.PureTexPlans)
        {
            if (pt.Operations is null) continue;
            foreach (var op in DrawLoweringPass.EnumerateAllOps(pt.Operations))
            {
                CollectResourcesFromOp(op, strictlyLive, meg.Resources);
            }
        }
        foreach (var hSec in plan.ReachableHelperSections)
        {
            if (plan.LoweredHelperCommandLists.TryGetValue(hSec.Name, out var hOps))
            {
                foreach (var op in DrawLoweringPass.EnumerateAllOps(hOps))
                {
                    CollectResourcesFromOp(op, strictlyLive, meg.Resources);
                }
            }
        }
        foreach (var csName in plan.ReferencedBlendCustomShaders)
        {
            if (plan.LoweredHelperCommandLists.TryGetValue(csName, out var csOps))
            {
                foreach (var op in DrawLoweringPass.EnumerateAllOps(csOps))
                {
                    CollectResourcesFromOp(op, strictlyLive, meg.Resources);
                }
            }
        }
        foreach (var aux in plan.SharedAuxVb1Plans.Values)
        {
            strictlyLive.Remove(aux.OutputResourceName);
        }
        foreach (var ps in plan.PreSkinPlans)
        {
            if (ps.Assembly is null) continue;
            strictlyLive.Remove(ps.Assembly.SkinnedOutResName);
            strictlyLive.Remove(ps.Assembly.LivePaletteResName);
            foreach (var v in ps.Assembly.Variants)
            {
                strictlyLive.Remove(v.BasePosResName);
                strictlyLive.Remove(v.BlendResName);
            }
            foreach (var tc in ps.Assembly.TexcoordVariants)
            {
                strictlyLive.Remove(tc.OutputResName);
            }
        }
        plan.LiveResourceNames.Clear();
        foreach (var r in strictlyLive)
        {
            if (!r.StartsWith(@"Resource\", StringComparison.OrdinalIgnoreCase)
                && !plan.UiSavedSlotResources.Contains(r)
                && (meg.Resources.ContainsKey(r) || meg.RetainedExtraResourceNames.Contains(r)))
            {
                plan.LiveResourceNames.Add(r);
            }
        }
        foreach (var synthRes in meg.SynthesizedTextureResources.Keys)
        {
            plan.LiveResourceNames.Add(synthRes);
        }

        if (plan.LiveResourceNames.Contains("Resource_PB_FlatNormalMap")) plan.NeedsFlatNormalMap = true;
        if (plan.LiveResourceNames.Contains("Resource_PB_EmptyGlowMap")) plan.NeedsEmptyGlowMap = true;
    }

    private static void SynthesizeMissingGlobalsFromAssembledPlans(V4CompiledPlan plan, HashSet<string> declaredGlobals)
    {
        void ScanText(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            foreach (Match m in VarTokenRegex.Matches(text))
            {
                var v = m.Value;
                if (declaredGlobals.Add(v))
                {
                    plan.MergedConstantsStmts.Add(new IniVarDeclStmt(0, true, false, false, v, "0"));
                }
            }
        }

        void ScanStmts(IReadOnlyList<IniStmtNode> stmts)
        {
            var locals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var st in DrawLoweringPass.EnumerateAllStmts(stmts))
            {
                if (st is IniVarDeclStmt { IsLocal: true } lv) locals.Add(lv.VariableName);
            }
            void WalkText(string? text)
            {
                if (string.IsNullOrWhiteSpace(text)) return;
                foreach (Match m in VarTokenRegex.Matches(text))
                {
                    var v = m.Value;
                    if (!locals.Contains(v) && declaredGlobals.Add(v))
                    {
                        plan.MergedConstantsStmts.Add(new IniVarDeclStmt(0, true, false, false, v, "0"));
                    }
                }
            }
            foreach (var st in DrawLoweringPass.EnumerateAllStmts(stmts))
            {
                switch (st)
                {
                    case IniAssignmentStmt a:
                        WalkText(a.LeftTarget);
                        WalkText(a.RightRawValue);
                        break;
                    case IniVarDeclStmt v:
                        WalkText(v.InitialValueExpr);
                        break;
                    case IniIfChainStmt ic:
                        foreach (var br in ic.Branches) WalkText(br.ConditionRaw);
                        break;
                }
            }
        }

        foreach (var ps in plan.PreSkinPlans)
        {
            var asm = ps.Assembly;
            if (asm is null) continue;
            foreach (var f in asm.ActiveFlagAssignments) ScanText(f);
            if (asm.PreSkinMorph is not null)
            {
                ScanStmts(asm.PreSkinMorph.ResolvedDriverStatements);
                foreach (var ms in asm.PreSkinMorph.Chain.EmittedMorphShaderSections) ScanStmts(ms.Statements);
            }
            if (asm.PostSkinMorph is not null)
            {
                ScanText(asm.PostSkinMorph.Chain.GuardConditionExpr);
                ScanText(asm.PostSkinMorph.ResolvedMorphShaderSectionText);
            }
            if (asm.BoneRewrite is not null)
            {
                foreach (var p in asm.BoneRewrite.Passes) ScanText(p.ResolvedRewriteShaderText);
            }
            if (asm.VbStream is not null)
            {
                foreach (var l in asm.VbStream.ExpandedDriverLines) ScanText(l);
                foreach (var cs in asm.VbStream.Chain.EmittedShaderSections) ScanStmts(cs.Statements);
                foreach (var h in asm.VbStream.Chain.EmittedHelperCommandLists) ScanStmts(h.Statements);
            }
            if (asm.SkeletonCaptureInjections is not null)
            {
                foreach (var l in asm.SkeletonCaptureInjections) ScanText(l);
            }
        }

        foreach (var ob in plan.OffscreenBakePlans)
        {
            ScanText(ob.PresentGuardExpr);
            ScanStmts(ob.Source.SanitizedCommandListStatements);
            foreach (var bs in ob.Source.EmittedBakeShaderSections) ScanStmts(bs.Statements);
        }
        foreach (var cb in plan.ComputeBakePlans)
        {
            ScanStmts(cb.Source.HoistedCommandListStatements);
            foreach (var bs in cb.Source.EmittedBakeShaderSections) ScanStmts(bs.Statements);
        }
        foreach (var sec in plan.StandaloneCbvPatchSections) ScanStmts(sec.Statements);
        foreach (var sec in plan.StandaloneMorphSections) ScanStmts(sec.Statements);
        foreach (var sec in plan.ReachableHelperSections) ScanStmts(sec.Statements);
    }

    private static string BuildMultiVariantBlendBlock(IReadOnlyList<AssembledPreSkinVariant> variants)
    {
        var lines = new List<string>(variants.Count * 2 + 1);
        for (var i = 0; i < variants.Count; i++)
        {
            var v = variants[i];
            var kw = i == 0 ? "if" : "elif";
            var cond = string.IsNullOrWhiteSpace(v.Pair.Condition) ? "1 == 1" : v.Pair.Condition;
            lines.Add($"{kw} {cond}");
            lines.Add($"    vb2 = {v.BlendResName}");
        }
        lines.Add("endif");
        return string.Join(Environment.NewLine, lines);
    }

    private static IReadOnlyList<IniStmtNode> ReplaceRunTargetsInStmts(
        IReadOnlyList<IniStmtNode> stmts,
        string restSecName,
        string morphedSecName)
    {
        var list = new List<IniStmtNode>(stmts.Count);
        foreach (var st in stmts)
        {
            switch (st)
            {
                case IniRunStmt r when r.TargetSection.Equals("__PB_PRESKIN_REST__", StringComparison.Ordinal):
                    list.Add(r with { TargetSection = restSecName });
                    break;
                case IniRunStmt r when r.TargetSection.Equals("__PB_PRESKIN_MORPHED__", StringComparison.Ordinal):
                    list.Add(r with { TargetSection = morphedSecName });
                    break;
                case IniIfChainStmt ic:
                    var branches = ic.Branches
                        .Select(b => b with { Body = ReplaceRunTargetsInStmts(b.Body, restSecName, morphedSecName) })
                        .ToList();
                    list.Add(ic with { Branches = branches });
                    break;
                default:
                    list.Add(st);
                    break;
            }
        }
        return list;
    }

    private static HashSet<string> CollectDeclaredGlobals(IReadOnlyList<IniStmtNode> constStmts)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var st in constStmts)
        {
            if (st is IniVarDeclStmt vd && vd.IsGlobal)
            {
                set.Add(vd.VariableName);
            }
        }
        return set;
    }

    private static void EnsurePresentPostReset(V4CompiledPlan plan, string varName)
    {
        foreach (var ps in plan.PresentSections)
        {
            foreach (var st in DrawLoweringPass.EnumerateAllStmts(ps.Statements))
            {
                if (st is IniAssignmentStmt { Phase: IniStmtPhase.Post } a
                    && a.LeftTarget.Trim().Equals(varName, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
        }

        var resetStmt = new IniAssignmentStmt(0, IniStmtPhase.Post, varName, "0");
        if (plan.PresentSections.Count > 0)
        {
            var p0 = plan.PresentSections[0];
            var stmts = p0.Statements.ToList();
            stmts.Add(resetStmt);
            plan.PresentSections[0] = p0 with { Statements = stmts };
        }
        else
        {
            plan.PresentSections.Add(new IniSectionNode("Present", IniSectionKind.Present, 0, 0, [resetStmt]));
        }
    }

    private static void CollectReferencedSymbolsFromStmts(
        IReadOnlyList<IniStmtNode> stmts,
        HashSet<string> callables,
        HashSet<string> resources)
    {
        void AddResourcesFromText(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            foreach (Match m in LocalResourceTokenRegex.Matches(text))
            {
                resources.Add(m.Groups[1].Value);
            }
        }

        foreach (var st in stmts)
        {
            switch (st)
            {
                case IniRunStmt r:
                    callables.Add(r.TargetSection.Trim());
                    break;
                case IniAssignmentStmt a:
                    var lhs = a.LeftTarget.Trim();
                    if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                        && !lhs.StartsWith(@"Resource\", StringComparison.OrdinalIgnoreCase))
                    {
                        resources.Add(lhs);
                    }
                    var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                        && !rhs.StartsWith(@"Resource\", StringComparison.OrdinalIgnoreCase))
                    {
                        resources.Add(rhs);
                    }
                    else
                    {
                        AddResourcesFromText(a.RightRawValue);
                    }
                    break;
                case IniVarDeclStmt v:
                    AddResourcesFromText(v.InitialValueExpr);
                    break;
                case IniIfChainStmt ic:
                    foreach (var br in ic.Branches)
                    {
                        AddResourcesFromText(br.ConditionRaw);
                        CollectReferencedSymbolsFromStmts(br.Body, callables, resources);
                    }
                    break;
            }
        }
    }

    private static void CollectResourcesFromOp(
        LoweredDrawOp op,
        HashSet<string> resources,
        IReadOnlyDictionary<string, ResourceGraphNode> allResources)
    {
        void AddFromText(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            foreach (Match m in LocalResourceTokenRegex.Matches(text))
            {
                var r = m.Groups[1].Value.TrimEnd('.', ',', ';', ')');
                if (r.Contains("->", StringComparison.Ordinal)) r = r[..r.IndexOf("->", StringComparison.Ordinal)];
                if (!string.IsNullOrEmpty(r) && !r.Equals("Resource", StringComparison.OrdinalIgnoreCase))
                {
                    resources.Add(r);
                }
            }
        }

        switch (op)
        {
            case PbTextureSlotOp pb:
                AddFromText(pb.TargetResourceRef);
                break;
            case LegacyTextureSlotOp leg:
                AddFromText(leg.TargetResourceRef);
                break;
            case ResourceBindOp bind:
                // Always keep vb1 buffers, and keep non-file runtime/UAV ib buffers (e.g. RWBuffer `Resource230S`
                // computed and bound on `ib = ref Resource230S` inside helper CommandLists).
                // File-backed Draw IBs are replaced/materialized by V4AssetPackager as `Resource_<Part>_<Sub>_<idx>_Index`.
                if (bind.TargetSlot.Equals("vb1", StringComparison.OrdinalIgnoreCase)
                    || (bind.TargetSlot.Equals("ib", StringComparison.OrdinalIgnoreCase)
                        && (!allResources.TryGetValue(bind.ResourceRef.Trim(), out var ibNode)
                            || !ibNode.Properties.ContainsKey("filename"))))
                {
                    AddFromText(bind.ResourceRef);
                }
                break;
            case RunOp:
                break;
            case AssignOp a:
                AddFromText(a.Target);
                AddFromText(a.ValueExpr);
                break;
            case VarDeclOp v:
                AddFromText(v.InitialValueExpr);
                break;
            case TtlParamOp tp:
                AddFromText(tp.ValueExpr);
                break;
            case RfxParamOp rp:
                AddFromText(rp.ValueExpr);
                break;
            case KmcParamOp kp:
                AddFromText(kp.ValueExpr);
                break;
            case RawPassthroughOp raw:
                AddFromText(raw.Text);
                break;
            case IfChainOp ic:
                foreach (var br in ic.Branches)
                {
                    AddFromText(br.ConditionRaw);
                    if (br.ConditionAst is not null)
                    {
                        AddFromText(IniExprPrinter.Print(br.ConditionAst));
                    }
                }
                break;
        }
    }

    private static void CollectResourcesFromStmts(
        IReadOnlyList<IniStmtNode> stmts,
        HashSet<string> resources,
        IReadOnlySet<string> uiSavedSlotResources)
    {
        foreach (var st in DrawLoweringPass.EnumerateAllStmts(stmts))
        {
            switch (st)
            {
                case IniAssignmentStmt a:
                    foreach (Match m in LocalResourceTokenRegex.Matches(a.LeftTarget + " " + a.RightRawValue))
                    {
                        var r = m.Groups[1].Value;
                        if (!uiSavedSlotResources.Contains(r)) resources.Add(r);
                    }
                    break;
                case IniIfChainStmt ic:
                    foreach (var br in ic.Branches)
                    {
                        if (string.IsNullOrEmpty(br.ConditionRaw)) continue;
                        foreach (Match m in LocalResourceTokenRegex.Matches(br.ConditionRaw))
                        {
                            var r = m.Groups[1].Value;
                            if (!uiSavedSlotResources.Contains(r)) resources.Add(r);
                        }
                    }
                    break;
            }
        }
    }
}
