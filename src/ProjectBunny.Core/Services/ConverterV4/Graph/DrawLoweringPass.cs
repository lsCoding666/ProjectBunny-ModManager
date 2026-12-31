using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4.Ast;

namespace ProjectBunny.Core.Services.ConverterV4.Graph;

internal enum DrawLoweringMode
{
    Draw3D = 0,
    Helper3D = 1,
    HelperUi = 2,
    SiblingTexture = 3,
    PureTexture = 4
}

internal sealed record DrawLoweringContext(
    DrawLoweringMode Mode,
    Dictionary<string, string>? SlotMap,
    IReadOnlyDictionary<(int Count, int Start, int Base), (int Count, int Start, int Base)>? DrawRemap,
    IReadOnlyDictionary<int, (int Count, int Start, int Base)>? LineDrawRemap,
    IReadOnlyDictionary<string, string>? IbRenameMap,
    IReadOnlyDictionary<string, string>? Vb0RenameMap,
    IReadOnlyDictionary<string, string>? Vb1RenameMap,
    IReadOnlyDictionary<string, string>? Vb2RenameMap,
    IReadOnlySet<string>? KnownResourceNames,
    IReadOnlySet<string>? StrippedSections,
    IReadOnlySet<string>? CopyBlockedResources,
    IReadOnlySet<string>? UiSavedSlotResources,
    IReadOnlySet<string>? PreservedCbPatchResources,
    IReadOnlySet<string>? PbSlotSettingCmdLists,
    IReadOnlySet<string>? DrawingCmdLists,
    IReadOnlySet<string>? TtlDrawingHelpers,
    IReadOnlySet<string>? TtlNeedsCallerMaskHelpers,
    IReadOnlyList<LoweredDrawOp>? ConditionalIbPrependedOps,
    bool AppendDrawAutoAfterConditionalIb,
    bool UseFaceOutlineRouting,
    bool UseSharedCoreFallbackResources,
    bool EnableRabbitFxRouting,
    bool IsTopLevelDrawOverride,
    bool InitialHasPendingPbSlots,
    string? TargetSlotOverride,
    HashSet<string> ReferencedResources,
    HashSet<string> ReferencedCustomShaders,
    List<TextureScopeBinding>? ScopeRecorder = null,
    string? ScopePrefix = null,
    IReadOnlySet<string>? CapturedAuxPsSlotResources = null,
    bool? HasCensorSlotOffset = null,
    IReadOnlyDictionary<string, string>? PbBakeShadowBySlot = null,
    IReadOnlySet<string>? MatCapArrayResourceNames = null,
    bool IbWrapperHasDrawAuto = false,
    IReadOnlySet<string>? DefinedCallables = null,
    HashSet<string>? DroppedUndefinedCallables = null,
    IReadOnlySet<string>? SkipPbSlots = null,
    IReadOnlyDictionary<string, int>? SavedRawPsSlotResources = null,
    int? SingleIbIndexCount = null,
    string? SingleIbResourceName = null,
    List<Emit.V4DiagnosticEntry>? Diagnostics = null,
    int? VanillaVb0ByteSize = null,
    IReadOnlySet<int>? StrippedSkipFilterIndices = null,
    IReadOnlySet<string>? FoldedActiveFrameLatchVars = null,
    bool EnableKatMatcapFxRouting = false);

/// <summary>
/// Phase 3 unified AST draw lowering engine replacing the three parallel regex translators
/// (<c>TranslateDrawBody</c>, <c>TranslateSiblingTextureBody</c>, <c>TranslatePureTextureBody</c>),
/// the TTL transparency state machine, RabbitFX wrapping, and DX11 condition predicate rewrites.
/// </summary>
internal static class DrawLoweringPass
{
    private static readonly Regex ResourceTokenRegex = new(
        @"\b(Resource[A-Za-z0-9_.-]+)\b",
        RegexOptions.Compiled);

    private static readonly Regex PsSlotTargetRegex = new(
        @"^ps-t(\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CsSrvTargetRegex = new(
        @"^cs-t\d+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PsFilterTargetRegex = new(
        @"^ps-t\[([^\]]+)\]$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TtlAlphaVarRegex = new(
        @"^\$\\TTL\\(enabled|alpha|mask_channel|mask_invert|split_sheer|v|mask_discard_threshold)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TtlArgVarRegex = new(
        @"^\$\\TTL\\(_1|_2|_3|use_auto_draw)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RfxParamVarRegex = new(
        @"^\$\\RabbitFX\\(brightness|interpolate|h|s|v)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CbRegisterRegex = new(
        @"^(?:vs|ps)-cb\d+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HeaderDropKeyRegex = new(
        @"^(?:hash|match_first_index|match_index_count|match_priority|handling|vb[0-3]|checktextureoverride)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SiblingDropKeyRegex = new(
        @"^(?:hash|match_priority|filter_index|handling)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PureTexDropKeyRegex = new(
        @"^(?:hash|match_priority|match_first_index|match_index_count|filter_index|checktextureoverride)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AtVbSoRegex = new(
        @"@(?:vb\d+|so\d+)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AtPsTIdentRegex = new(
        @"^ps-t(\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DrawTypeIdentRegex = new(
        @"^DRAW_TYPE$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DecorativeSeparatorRegex = new(
        @"[-_*]{3,}",
        RegexOptions.Compiled);

    private static readonly Regex MalformedDrawIndexedRegex = new(
        @"^(?:,|[^0-9a-zA-Z_$])",
        RegexOptions.Compiled);

    private static readonly Regex SavedUiSlotRefRegex = new(
        @"^(?:ps|vs)-t(\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ZzmiSlotTargetRegex = new(
        @"^(?!Resource\\RabbitFX\\GlowMap\b)Resource\\(?:ZZMI|RabbitFX)\\(Diffuse|NormalMap|LightMap|MaterialMap|GlowMap\d*|GlowGradient|WengineFx\d*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GlowDisableHintRegex = new(
        @"(?:is_disable_glow[ \t]*=[ \t]*1\b|Resource\\ZZMI\\(?:GlowGradient|WengineFx\d*)[ \t]*=[ \t]*(?:ref[ \t]+|copy[ \t]+)?Resource\\ZZMI\\EmptyGlowMap\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ZzmiSetTexturesRunTargetRegex = new(
        @"^CommandList\\(?:ZZMI|SlotFix)\\SetTextures\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TtlDrawRunTargetRegex = new(
        @"^CommandList\\TTL\\(?:Draw|D|Transparency|T|Component|C)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Dictionary<string, IReadOnlyList<IniStmtNode>> EmptyCallableStmts =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex RfxRunTargetRegex = new(
        @"^CommandList\\RabbitFX\\Run\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RfxClearTargetRegex = new(
        @"^CommandList\\RabbitFX\\Clear\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex KmcClearTargetRegex = new(
        @"^CommandList\\KatMatcapFX\\Clear\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex KmcSetParamsTargetRegex = new(
        @"^CommandList\\KatMatcapFX\\SetParams\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex KmcParamVarRegex = new(
        @"^\$\\KatMatcapFX\\matcap([123])_(blend|opacity|strength|mask_opacity)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static void Apply(V4CompiledPlan plan, bool useSharedCoreFallbackResources = true)
    {
        var meg = plan.Graph;
        var frontend = plan.Semantics.Frontend;
        var knownResources = BuildKnownResourceNames(plan);
        var pbBakeShadowBySlot = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var hoistedBakerDrawStubs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cb in meg.HoistedComputeTextureBakes)
        {
            hoistedBakerDrawStubs.Add(cb.SourceCommandListName);
            if (!string.IsNullOrWhiteSpace(cb.CapturedSourceAliasResource))
            {
                knownResources.Add(cb.CapturedSourceAliasResource);
            }
            if (!string.IsNullOrWhiteSpace(cb.ShadowedPbSlotResource)
                && !string.IsNullOrWhiteSpace(cb.ShadowResourceName))
            {
                pbBakeShadowBySlot[cb.ShadowedPbSlotResource] = cb.ShadowResourceName;
                knownResources.Add(cb.ShadowResourceName);
            }
        }
        IReadOnlyDictionary<string, string>? activePbBakeShadows = pbBakeShadowBySlot.Count > 0 ? pbBakeShadowBySlot : null;
        var copyBlockedResources = BuildCopyBlockedResources(meg);
        var uiSavedSlotResources = BuildUiSavedSlotResources(meg, copyBlockedResources);
        var capturedAuxPsSlotResources = BuildCapturedAuxPsSlotResources(meg, copyBlockedResources);
        var savedRawPsSlotResources = BuildSavedRawPsSlotResources(meg);
        var preservedCbPatch = plan.InPlaceVsCb1Aliases.Count > 0
            ? new HashSet<string>(meg.PreservedCbPatchAliases.Concat(plan.InPlaceVsCb1Aliases), StringComparer.OrdinalIgnoreCase)
            : (IReadOnlySet<string>)meg.PreservedCbPatchAliases;
        var strippedSections = new HashSet<string>(
            frontend.StrippedSectionNames.Concat(meg.PrunedSectionNames),
            StringComparer.OrdinalIgnoreCase);

        var callableStmts = BuildCallableStatementsMap(meg);
        var definedCallables = new HashSet<string>(callableStmts.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind is IniSectionKind.CommandList or IniSectionKind.CustomShader)
                {
                    definedCallables.Add(sec.Name);
                }
            }
        }
        foreach (var k in meg.ClassifiedShaders.Keys) definedCallables.Add(k);
        foreach (var s in meg.EmittedCbvPatchShaderSections) definedCallables.Add(s.Name);
        foreach (var s in meg.EmittedStandaloneMorphShaderSections) definedCallables.Add(s.Name);
        foreach (var s in meg.EmittedInlinePsShaderSections) definedCallables.Add(s.Name);
        foreach (var s in plan.StandaloneCbvPatchSections) definedCallables.Add(s.Name);
        foreach (var s in plan.StandaloneMorphSections) definedCallables.Add(s.Name);
        foreach (var ob in plan.OffscreenBakePlans)
        {
            if (!string.IsNullOrWhiteSpace(ob.Source.TriggerCommandListName))
                definedCallables.Add(ob.Source.TriggerCommandListName);
        }
        foreach (var cb in meg.HoistedComputeTextureBakes)
        {
            if (!string.IsNullOrWhiteSpace(cb.HoistedCommandListName))
                definedCallables.Add(cb.HoistedCommandListName);
            if (!string.IsNullOrWhiteSpace(cb.SourceCommandListName))
                definedCallables.Add(cb.SourceCommandListName);
        }
        var droppedUndefinedCallables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        plan.RfxCalledBlendCustomShaders.Clear();
        var (faceCalledCmdLists, nonFaceCalledCmdLists, rfxCalledCmdLists, kmcCalledCmdLists, uiCalledCmdLists) =
            ClassifyHelperCallers(plan, callableStmts);
        var drawOnly3dCmdLists = new HashSet<string>(faceCalledCmdLists, StringComparer.OrdinalIgnoreCase);
        drawOnly3dCmdLists.UnionWith(nonFaceCalledCmdLists);
        drawOnly3dCmdLists.ExceptWith(uiCalledCmdLists);
        faceCalledCmdLists.ExceptWith(nonFaceCalledCmdLists);

        var (pbSlotSettingCmdLists, drawingCmdLists, ttlDrawingHelpers, ttlNeedsCallerMaskHelpers) =
            AnalyzeHelperCommandLists(callableStmts, drawOnly3dCmdLists);

        var hasFaceOutlineFilter = plan.SelectedSkin.ShaderFilters?.Any(f => f.FilterIndex == 4) == true;

        var pureTexByPartKey = plan.PureTexPlans
            .Where(p => !p.Override.IsSkipOnly && !p.Override.IsFlagOnly)
            .GroupBy(p => GetDrawMatchKey(p.TargetPart), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var referencedResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var referencedCustomShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inlinedPureTexPlans = new HashSet<CompiledPureTexPlan>(ReferenceEqualityComparer.Instance);
        var strippedSkipFilterIndices = CollectStrippedSourceFilterIndices(meg, plan.SelectedSkin);
        var activeFrameLatchVars = CollectActiveFrameLatchVariables(plan);

        // 1. Lower every matched Draw plan.
        foreach (var dp in plan.DrawPlans)
        {
            var part = dp.TargetPart;
            var draw = dp.SourceDraw;
            var effStmts = CrossPartBorrowPass.GetEffectiveStatements(dp);
            var drawKey = GetDrawMatchKey(part);
            var drawKind = dp.GeometryMerge?.DrawKind ?? CompiledDrawKind.StandardGeometry;
            if (drawKind == CompiledDrawKind.SkipOnlyRangeDraw
                && !HasTopLevelHandlingSkip(effStmts)
                && effStmts.Any(s => s is IniIfChainStmt))
            {
                var foldLatchVars = part.MatchViaVb == true && !string.IsNullOrWhiteSpace(part.Dx12PsHash) && activeFrameLatchVars.Count > 0
                    ? activeFrameLatchVars
                    : null;
                var skipCtx = CreateSubContext(
                    DrawLoweringMode.PureTexture,
                    part.TextureSlotMap,
                    knownResources,
                    strippedSections,
                    copyBlockedResources,
                    uiSavedSlotResources,
                    preservedCbPatch,
                    useSharedCoreFallbackResources,
                    targetSlotOverride: null,
                    referencedResources,
                    referencedCustomShaders,
                    part.HasCensorSlotOffset,
                    definedCallables: definedCallables,
                    droppedUndefinedCallables: droppedUndefinedCallables) with
                {
                    VanillaVb0ByteSize = part.PreSkin?.OriginalVertexCount is int skipOrigV && skipOrigV > 0 ? skipOrigV * 40 : null,
                    StrippedSkipFilterIndices = strippedSkipFilterIndices.Count > 0 ? strippedSkipFilterIndices : null,
                    FoldedActiveFrameLatchVars = foldLatchVars
                };
                dp.Operations = LowerSection(effStmts, skipCtx).ToList();
                continue;
            }

            var isPureTexRangeDraw = drawKind == CompiledDrawKind.PureTextureRangeDraw;
            var isConditionalGeomDraw = drawKind == CompiledDrawKind.ConditionalGeometryDraw;
            var isFaceDrawWithOutline = hasFaceOutlineFilter && part.PartId.Equals("Face", StringComparison.OrdinalIgnoreCase);
            var usesRabbitFx = BodyUsesRabbitFxTransitively(effStmts, callableStmts);
            var usesKatMatcapFx = BodyUsesKatMatcapFxTransitively(effStmts, callableStmts);

            var ibRenameMap = BuildIbRenameMap(dp, draw, knownResources);
            var vb0RenameMap = BuildVbRenameMap(dp.GeometryMerge?.Vb0AliasProducerPreSkinKeys);
            var vb1RenameMap = BuildVb1RenameMap(dp.GeometryMerge?.AuxVb1Buffers);
            var vb2RenameMap = (dp.HasInPlaceVsCb1Borrow || dp.GeometryMerge?.HasCrossPartDynamicVb0Borrow == true)
                ? BuildKnownBlendRenameMap(plan)
                : null;

            var boundPsSlots = CollectPreFirstDrawBoundPsSlots(effStmts, part.TextureSlotMap, callableStmts);
            var anyBoundPsSlots = CollectBoundPsSlots(effStmts, part.TextureSlotMap);
            var preambleOps = new List<LoweredDrawOp>();
            var hasInitialPendingPb = false;

            // 1a. Classic XXMI sibling texture overrides (with automatic swapped LightMap/MaterialMap repair).
            if (draw.SiblingTextures is { Count: > 0 })
            {
                var resolvedSiblings = ResolveAndNormalizeSiblingTextures(
                    plan,
                    draw,
                    part,
                    draw.SiblingTextures);

                foreach (var (slotKind, rawTexBody, _) in resolvedSiblings)
                {
                    var slotName = Dx11IniSyntax.ResolveTextureSlot(slotKind, part.TextureSlotMap);
                    if (boundPsSlots.Contains(slotName)) continue;

                    var sibStmts = ParseSyntheticBody(draw.SectionName + "_Sib", rawTexBody, draw.SourceIni);
                    var sibCtx = CreateSubContext(
                        DrawLoweringMode.SiblingTexture,
                        part.TextureSlotMap,
                        knownResources,
                        strippedSections,
                        copyBlockedResources,
                        uiSavedSlotResources,
                        preservedCbPatch,
                        useSharedCoreFallbackResources,
                        slotKind,
                        referencedResources,
                        referencedCustomShaders);
                    var sibOps = LowerSection(sibStmts, sibCtx);
                    if (sibOps.Count == 0) continue;

                    boundPsSlots.Add(slotName);
                    preambleOps.AddRange(sibOps);
                    if (useSharedCoreFallbackResources && ContainsPbTextureSlotOp(sibOps))
                    {
                        hasInitialPendingPb = true;
                    }
                }
            }

            // 1b. Inline matching PureTex overrides onto non-null IB draws.
            if (!draw.IsNullIb && pureTexByPartKey.TryGetValue(drawKey, out var partPureTexList))
            {
                var seenInlinedSlots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var seenTopLevelKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var hasInlinedRabbitFxOverlay = false;
                foreach (var ptPlan in partPureTexList)
                {
                    var pt = ptPlan.Override;
                    var ptStmts = ptPlan.SourceSection?.Statements
                        ?? ParseSyntheticBody(pt.SectionName, pt.Body, pt.SourceIni);
                    var ptUsesRabbitFx = BodyUsesRabbitFxTransitively(ptStmts, callableStmts);
                    var ptHasThisAssign = EnumerateAllStmts(ptStmts).OfType<IniAssignmentStmt>().Any(a =>
                        a.LeftTarget.Trim().Equals("this", StringComparison.OrdinalIgnoreCase));
                    var isAdditiveRfx = ptUsesRabbitFx && !ptHasThisAssign;

                    if (isAdditiveRfx)
                    {
                        inlinedPureTexPlans.Add(ptPlan);
                        if (hasInlinedRabbitFxOverlay)
                        {
                            continue;
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(ptPlan.TargetSlot))
                    {
                        if (boundPsSlots.Contains(ptPlan.TargetSlot) || !seenInlinedSlots.Add(ptPlan.TargetSlot))
                        {
                            inlinedPureTexPlans.Add(ptPlan);
                            continue;
                        }
                    }
                    else
                    {
                        var ptSlots = Dx11IniSyntax.CollectBoundPsSlots(pt.Body, part.TextureSlotMap);
                        if (ptSlots.Count > 0 && ptSlots.All(boundPsSlots.Contains))
                        {
                            inlinedPureTexPlans.Add(ptPlan);
                            continue;
                        }
                    }

                    var ptCtx = CreateSubContext(
                        DrawLoweringMode.PureTexture,
                        part.TextureSlotMap,
                        knownResources,
                        strippedSections,
                        copyBlockedResources,
                        uiSavedSlotResources,
                        preservedCbPatch,
                        useSharedCoreFallbackResources,
                        isAdditiveRfx ? null : ptPlan.TargetSlot,
                        referencedResources,
                        referencedCustomShaders,
                        enableRabbitFxRouting: ptUsesRabbitFx,
                        definedCallables: definedCallables,
                        droppedUndefinedCallables: droppedUndefinedCallables);
                    var ptOps = LowerSection(ptStmts, ptCtx);
                    if (ptOps.Count == 0) continue;

                    inlinedPureTexPlans.Add(ptPlan);
                    if (isAdditiveRfx && ContainsRfxOp(ptOps))
                    {
                        usesRabbitFx = true;
                        hasInlinedRabbitFxOverlay = true;
                    }

                    if (!isAdditiveRfx)
                    {
                        if (!string.IsNullOrWhiteSpace(ptPlan.TargetSlot))
                        {
                            boundPsSlots.Add(ptPlan.TargetSlot);
                        }
                        else
                        {
                            foreach (var s in Dx11IniSyntax.CollectBoundPsSlots(pt.Body, part.TextureSlotMap))
                            {
                                boundPsSlots.Add(s);
                            }
                        }
                    }

                    foreach (var op in ptOps)
                    {
                        var dedupKey = GetTopLevelSlotDedupKey(op);
                        if (dedupKey is not null && !seenTopLevelKeys.Add(dedupKey))
                        {
                            continue;
                        }
                        preambleOps.Add(op);
                        if (useSharedCoreFallbackResources && op is PbTextureSlotOp)
                        {
                            hasInitialPendingPb = true;
                        }
                    }
                }
            }

            // 1c. VbGroup ExtraTextureBindings.
            if (dp.VbGroup?.ExtraTextureBindings is { Count: > 0 })
            {
                foreach (var (slotNum, resName) in dp.VbGroup.ExtraTextureBindings)
                {
                    var slotName = $"ps-t{slotNum}";
                    if (boundPsSlots.Contains(slotName)) continue;
                    if (resName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                        && !knownResources.Contains(resName))
                    {
                        continue;
                    }
                    referencedResources.Add(resName);
                    boundPsSlots.Add(slotName);
                    if (useSharedCoreFallbackResources && TryMapPsSlotNumToPbResource(slotNum, out var pbSlot))
                    {
                        preambleOps.Add(new PbTextureSlotOp(pbSlot, resName));
                        if (activePbBakeShadows is not null && activePbBakeShadows.TryGetValue(pbSlot, out var shadowRes))
                        {
                            preambleOps.Add(new AssignOp(LoweredDrawPhase.Normal, shadowRes, $"ref {resName}"));
                        }
                        hasInitialPendingPb = true;
                    }
                    else
                    {
                        preambleOps.Add(new LegacyTextureSlotOp(
                            LoweredDrawPhase.Normal,
                            slotNum,
                            resName,
                            GuardNonOutline: true));
                    }
                }
            }

            // 1c-bis. Cross-part `so0` producer texture inheritance:
            // When a consumer draw merges borrowed `so0` geometry from a producer part (e.g. Legs borrowing Body's
            // `ResourceBodyVB0 = ref so0`) and binds NO Diffuse (`ps-t3`) of its own, DX11 relied on both parts
            // sharing the producer's classic `this =` texture atlas. Inherit missing slots from the producer's
            // normalized SiblingTextures and VbGroup ExtraTextureBindings even when the profile lacks consumer
            // KnownDx11TextureHashes (and also inherit missing NormalMap `ps-t4` from the producer when both share
            // the same Diffuse atlas).
            if (!draw.IsNullIb && !isPureTexRangeDraw)
            {
                var producerPreSkinKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (dp.GeometryMerge?.So0StaticPlan?.AliasSteps is { Count: > 0 } aliasSteps)
                {
                    foreach (var step in aliasSteps)
                    {
                        if (!string.IsNullOrWhiteSpace(step.ProducerPreSkinKey))
                        {
                            producerPreSkinKeys.Add(step.ProducerPreSkinKey);
                        }
                    }
                }
                if (dp.GeometryMerge?.Vb0AliasProducerPreSkinKeys is { Count: > 0 } producerKeysMap)
                {
                    foreach (var pk in producerKeysMap.Values)
                    {
                        if (!string.IsNullOrWhiteSpace(pk))
                        {
                            producerPreSkinKeys.Add(pk);
                        }
                    }
                }

                var missingOwnDiffuse = !boundPsSlots.Contains("ps-t3")
                    && !anyBoundPsSlots.Contains("ps-t3")
                    && !HasTransitivePsSlotBinding(effStmts, "ps-t3", callableStmts, part.TextureSlotMap);
                var missingOwnNormal = !boundPsSlots.Contains("ps-t4")
                    && !anyBoundPsSlots.Contains("ps-t4")
                    && !HasTransitivePsSlotBinding(effStmts, "ps-t4", callableStmts, part.TextureSlotMap);

                var producerDp = producerPreSkinKeys.Count > 0 && (missingOwnDiffuse || missingOwnNormal)
                    ? plan.DrawPlans.FirstOrDefault(cand =>
                        !ReferenceEquals(cand, dp)
                        && !cand.SourceDraw.IsNullIb
                        && cand.SourceDraw.SourceIni.Equals(draw.SourceIni, StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(cand.TargetPart.PreSkin?.T0PositionHash)
                        && producerPreSkinKeys.Contains(cand.TargetPart.PreSkin!.T0PositionHash)
                        && ((cand.SourceDraw.SiblingTextures is { Count: > 0 }
                             && cand.SourceDraw.SiblingTextures.Any(t =>
                                 Dx11IniSyntax.ResolveTextureSlot(t.SlotKind, cand.TargetPart.TextureSlotMap)
                                     .Equals("ps-t3", StringComparison.OrdinalIgnoreCase)))
                            || cand.VbGroup?.ExtraTextureBindings?.Any(b => b.Slot == 4) == true))
                    : null;

                if (producerDp is not null)
                {
                    if (missingOwnDiffuse && producerDp.SourceDraw.SiblingTextures is { Count: > 0 })
                    {
                        var prodSiblings = ResolveAndNormalizeSiblingTextures(
                            plan,
                            producerDp.SourceDraw,
                            producerDp.TargetPart,
                            producerDp.SourceDraw.SiblingTextures);

                        foreach (var (slotKind, rawTexBody, _) in prodSiblings)
                        {
                            var slotName = Dx11IniSyntax.ResolveTextureSlot(slotKind, part.TextureSlotMap);
                            if (boundPsSlots.Contains(slotName)) continue;

                            var sibStmts = ParseSyntheticBody(draw.SectionName + "_So0ProdSib", rawTexBody, producerDp.SourceDraw.SourceIni);
                            var sibCtx = CreateSubContext(
                                DrawLoweringMode.SiblingTexture,
                                part.TextureSlotMap,
                                knownResources,
                                strippedSections,
                                copyBlockedResources,
                                uiSavedSlotResources,
                                preservedCbPatch,
                                useSharedCoreFallbackResources,
                                slotKind,
                                referencedResources,
                                referencedCustomShaders);
                            var sibOps = LowerSection(sibStmts, sibCtx);
                            if (sibOps.Count == 0) continue;

                            boundPsSlots.Add(slotName);
                            preambleOps.AddRange(sibOps);
                            if (useSharedCoreFallbackResources && ContainsPbTextureSlotOp(sibOps))
                            {
                                hasInitialPendingPb = true;
                            }
                        }
                    }

                    if (producerDp.VbGroup?.ExtraTextureBindings is { Count: > 0 })
                    {
                        foreach (var (slotNum, resName) in producerDp.VbGroup.ExtraTextureBindings)
                        {
                            if (!missingOwnDiffuse && slotNum != 4) continue;
                            var slotName = $"ps-t{slotNum}";
                            if (boundPsSlots.Contains(slotName)) continue;
                            if (resName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                                && !knownResources.Contains(resName))
                            {
                                continue;
                            }
                            referencedResources.Add(resName);
                            boundPsSlots.Add(slotName);
                            if (useSharedCoreFallbackResources && TryMapPsSlotNumToPbResource(slotNum, out var pbSlot))
                            {
                                preambleOps.Add(new PbTextureSlotOp(pbSlot, resName));
                                if (activePbBakeShadows is not null && activePbBakeShadows.TryGetValue(pbSlot, out var shadowRes))
                                {
                                    preambleOps.Add(new AssignOp(LoweredDrawPhase.Normal, shadowRes, $"ref {resName}"));
                                }
                                hasInitialPendingPb = true;
                            }
                            else
                            {
                                preambleOps.Add(new LegacyTextureSlotOp(
                                    LoweredDrawPhase.Normal,
                                    slotNum,
                                    resName,
                                    GuardNonOutline: true));
                            }
                        }
                    }
                }
            }

            // 1d. ZZMI SlotFix FlatNormalMap / EmptyGlowMap parity.
            var flatNormalRes = useSharedCoreFallbackResources
                ? Dx12ModService.SharedFlatNormalResourceName
                : "Resource_PB_FlatNormalMap";
            var emptyGlowRes = useSharedCoreFallbackResources
                ? Dx12ModService.SharedEmptyGlowResourceName
                : "Resource_PB_EmptyGlowMap";

            if (!isPureTexRangeDraw
                && !draw.IsNullIb
                && !part.PartId.Equals("Face", StringComparison.OrdinalIgnoreCase))
            {
                if (!useSharedCoreFallbackResources)
                {
                    var hasDiffuse = boundPsSlots.Contains("ps-t3")
                        || HasTransitivePsSlotBinding(effStmts, "ps-t3", callableStmts, part.TextureSlotMap);
                    var hasNormal = boundPsSlots.Contains("ps-t4")
                        || HasTransitivePsSlotBinding(effStmts, "ps-t4", callableStmts, part.TextureSlotMap);
                    if (hasDiffuse && !hasNormal)
                    {
                        boundPsSlots.Add("ps-t4");
                        preambleOps.Add(new LegacyTextureSlotOp(
                            LoweredDrawPhase.Normal,
                            4,
                            flatNormalRes,
                            GuardNonOutline: true));
                    }
                }

                if (!meg.SuppressEmptyGlowMapOnPsT7
                    && GlowDisableHintRegex.IsMatch(draw.Body)
                    && !boundPsSlots.Contains("ps-t7")
                    && !anyBoundPsSlots.Contains("ps-t7")
                    && !HasTransitivePsSlotBinding(effStmts, "ps-t7", callableStmts, part.TextureSlotMap))
                {
                    boundPsSlots.Add("ps-t7");
                    if (useSharedCoreFallbackResources)
                    {
                        preambleOps.Add(new PbTextureSlotOp(Dx12ModService.SharedGlowMapResourceName, emptyGlowRes));
                        hasInitialPendingPb = true;
                    }
                    else
                    {
                        preambleOps.Add(new LegacyTextureSlotOp(
                            LoweredDrawPhase.Normal,
                            7,
                            emptyGlowRes,
                            GuardNonOutline: true));
                    }
                }
            }

            var scopes = dp.TextureScopes.ToList();
            var lineDrawRemap = dp.GeometryMerge?.So0StaticPlan?.LineDrawRemap
                ?? dp.GeometryMerge?.MultiIbStaticPlan?.LineDrawRemap;
            var conditionalIbPrep = isConditionalGeomDraw
                ? new List<LoweredDrawOp> { new AssignOp(LoweredDrawPhase.Normal, "handling", "skip") }
                : null;
            var appendAutoAfterCondIb = isConditionalGeomDraw
                && !HasTransitiveDrawCallAst(effStmts, callableStmts);
            var ibWrapperHasDrawAuto = !appendAutoAfterCondIb
                && ibRenameMap.Count > 1
                && frontend.IbWrapperHasDrawAutoHashes.Contains(draw.Dx11Hash);

            int? singleIbIndexCount = null;
            string? singleIbResourceName = null;
            if (dp.GeometryMerge is { } singleGm
                && singleGm.So0StaticPlan is null
                && singleGm.MultiIbStaticPlan is null
                && !singleGm.HasCrossPartDynamicVb0Borrow
                && singleGm.DistinctIbResources is { Count: 1 } singleIbList
                && TryGetIbIndexCount(meg.Vfs, meg.Resources, singleIbList[0], out var ibCount))
            {
                singleIbIndexCount = ibCount;
                singleIbResourceName = singleIbList[0];
            }

            var bodyCtx = new DrawLoweringContext(
                Mode: DrawLoweringMode.Draw3D,
                SlotMap: part.TextureSlotMap,
                DrawRemap: null,
                LineDrawRemap: lineDrawRemap,
                IbRenameMap: dp.GeometryMerge?.So0StaticPlan is null && dp.GeometryMerge?.MultiIbStaticPlan is null
                    ? ibRenameMap
                    : null,
                Vb0RenameMap: vb0RenameMap,
                Vb1RenameMap: vb1RenameMap,
                Vb2RenameMap: vb2RenameMap,
                KnownResourceNames: knownResources,
                StrippedSections: strippedSections,
                CopyBlockedResources: copyBlockedResources,
                UiSavedSlotResources: uiSavedSlotResources,
                PreservedCbPatchResources: preservedCbPatch,
                PbSlotSettingCmdLists: pbSlotSettingCmdLists,
                DrawingCmdLists: drawingCmdLists,
                TtlDrawingHelpers: ttlDrawingHelpers,
                TtlNeedsCallerMaskHelpers: ttlNeedsCallerMaskHelpers,
                ConditionalIbPrependedOps: conditionalIbPrep,
                AppendDrawAutoAfterConditionalIb: appendAutoAfterCondIb,
                IbWrapperHasDrawAuto: ibWrapperHasDrawAuto,
                UseFaceOutlineRouting: isFaceDrawWithOutline,
                UseSharedCoreFallbackResources: useSharedCoreFallbackResources,
                EnableRabbitFxRouting: usesRabbitFx,
                IsTopLevelDrawOverride: true,
                InitialHasPendingPbSlots: hasInitialPendingPb,
                TargetSlotOverride: null,
                ReferencedResources: referencedResources,
                ReferencedCustomShaders: referencedCustomShaders,
                ScopeRecorder: scopes,
                ScopePrefix: $"{part.PartId}:{draw.SectionName}",
                CapturedAuxPsSlotResources: capturedAuxPsSlotResources,
                HasCensorSlotOffset: part.HasCensorSlotOffset,
                PbBakeShadowBySlot: activePbBakeShadows,
                MatCapArrayResourceNames: meg.MatCapArrayResourceNames,
                DefinedCallables: definedCallables,
                DroppedUndefinedCallables: droppedUndefinedCallables,
                SkipPbSlots: dp.TargetRange.SkipPbSlots is { Count: > 0 } skipSlots
                    ? new HashSet<string>(skipSlots, StringComparer.OrdinalIgnoreCase)
                    : null,
                SavedRawPsSlotResources: savedRawPsSlotResources,
                SingleIbIndexCount: singleIbIndexCount,
                SingleIbResourceName: singleIbResourceName,
                Diagnostics: plan.VerificationDiagnostics,
                VanillaVb0ByteSize: part.PreSkin?.OriginalVertexCount is int origVerts && origVerts > 0 ? origVerts * 40 : null,
                EnableKatMatcapFxRouting: usesKatMatcapFx);

            var loweredBody = LowerSection(effStmts, bodyCtx);
            var combinedOps = new List<LoweredDrawOp>(preambleOps.Count + loweredBody.Count + 4);
            combinedOps.AddRange(preambleOps);
            combinedOps.AddRange(loweredBody);

            if (preambleOps.Count > 0 && loweredBody.Count == 0 && hasInitialPendingPb)
            {
                combinedOps.Add(new SetTexturesFlushOp(CensorHint: ToCensorHint(part.HasCensorSlotOffset)));
            }

            // Explicit draw fallback when DX11 relied on an outer wrapper `drawindexed = auto`,
            // or when a PureTexRangeDraw (`isPureTexRangeDraw`) calls a conditional auxiliary helper
            // (e.g. `FxBodyRedraw`) without itself issuing the primary range draw.
            var hasDirectDraw = HasTransitiveDrawCallInOps(combinedOps, EmptyCallableStmts);
            var hasExplicitDraw = hasDirectDraw || HasTransitiveDrawCallInOps(combinedOps, callableStmts);
            if (!hasDirectDraw && isPureTexRangeDraw && dp.TargetRange.IndexCount > 0)
            {
                combinedOps.Add(usesRabbitFx
                    ? new RfxDrawOp(dp.TargetRange.IndexCount, dp.TargetRange.FirstIndex, 0)
                    : (usesKatMatcapFx
                        ? new KmcDrawOp(dp.TargetRange.IndexCount, dp.TargetRange.FirstIndex, 0)
                        : new DrawIndexedOp(dp.TargetRange.IndexCount, dp.TargetRange.FirstIndex, 0)));
            }
            else if (!hasExplicitDraw
                     && !isPureTexRangeDraw
                     && !isConditionalGeomDraw
                     && (ibRenameMap.Count > 0 || dp.GeometryMerge?.So0StaticPlan is not null))
            {
                combinedOps.Add(usesRabbitFx
                    ? new RfxDrawOp(null)
                    : (usesKatMatcapFx ? new KmcDrawOp(null) : new DrawIndexedOp(null)));
            }

            // Borrowed so0 draws attached to this draw plan (scoped so emitter binds producer vb0/vb1/vb2/vb3 + per-borrow IB/DrawRemap).
            // NOTE: `CommandList\PB\RFXDraw` invokes `scope = caller` CustomShaders (`RFXCutoutDepth/Color`) which in d3d12.dll
            // do not capture mid-section `vb0`/`ib` rebinds from the outer TextureOverride. Keep borrowed draws on direct
            // `drawindexed` (`EnableRabbitFxRouting = false`) so the mid-section producer `vb0 = Resource_*_SkinnedOut` takes effect.
            var anyRfx = usesRabbitFx;
            for (var bi = 0; bi < dp.BorrowedSo0Draws.Count; bi++)
            {
                var bPlan = dp.BorrowedSo0Draws[bi];
                var bStmts = ParseSyntheticBody(bPlan.Draw.SectionName, bPlan.Draw.Body, bPlan.Draw.SourceIni);

                var bIbRename = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(bPlan.Draw.IndexResource) && knownResources.Contains(bPlan.Draw.IndexResource))
                {
                    bIbRename[bPlan.Draw.IndexResource] = bPlan.Draw.IndexResource;
                }

                var bCtx = bodyCtx with
                {
                    IbRenameMap = bIbRename,
                    LineDrawRemap = null,
                    ConditionalIbPrependedOps = null,
                    AppendDrawAutoAfterConditionalIb = false,
                    IbWrapperHasDrawAuto = false,
                    EnableRabbitFxRouting = false,
                    IsTopLevelDrawOverride = false,
                    InitialHasPendingPbSlots = false,
                    ScopePrefix = $"{part.PartId}:borrow:{bPlan.ProducerPart.PartId}",
                    HasCensorSlotOffset = bPlan.ProducerPart.HasCensorSlotOffset,
                    SingleIbIndexCount = null,
                    SingleIbResourceName = null
                };

                var bOps = LowerSection(bStmts, bCtx).ToList();
                if (!HasTransitiveDrawCallInOps(bOps, callableStmts) && bIbRename.Count > 0)
                {
                    bOps.Add(new DrawIndexedOp(null));
                }
                combinedOps.Add(new BorrowedSo0ScopeOp(bi, bOps));
            }

            if (anyRfx)
            {
                combinedOps.Add(new RfxResetOp());
            }

            if (usesKatMatcapFx)
            {
                combinedOps.Add(new KmcResetOp());
            }

            dp.Operations = combinedOps;
            dp.TextureScopes = scopes;
        }

        // 2. Lower PureTex override plans (including conditional `IsSkipOnly` overrides like `if $Tail == 1 / handling = skip / endif`).
        for (var i = 0; i < plan.PureTexPlans.Count; i++)
        {
            var ptPlan = plan.PureTexPlans[i];
            if (ptPlan.Override.IsFlagOnly || inlinedPureTexPlans.Contains(ptPlan))
            {
                continue;
            }

            var ptStmts = ptPlan.SourceSection?.Statements
                ?? ParseSyntheticBody(ptPlan.Override.SectionName, ptPlan.Override.Body, ptPlan.Override.SourceIni);

            if (ptPlan.Override.IsSkipOnly)
            {
                var hasConditionalSkip = ptStmts.Any(s => s is IniIfChainStmt)
                    && EnumerateAllStmts(ptStmts).Any(s =>
                        s is IniAssignmentStmt a
                        && a.LeftTarget.Trim().Equals("handling", StringComparison.OrdinalIgnoreCase)
                        && (a.CleanTargetExpr ?? a.RightRawValue).Trim().Equals("skip", StringComparison.OrdinalIgnoreCase));
                if (!hasConditionalSkip)
                {
                    continue;
                }
            }

            var useSharedCoreForPt = useSharedCoreFallbackResources && ptPlan.TargetPart.PureTextureFilterIndex is null;
            var ptCtx = CreateSubContext(
                DrawLoweringMode.PureTexture,
                ptPlan.TargetPart.TextureSlotMap,
                knownResources,
                strippedSections,
                copyBlockedResources,
                uiSavedSlotResources,
                preservedCbPatch,
                useSharedCoreForPt,
                ptPlan.TargetSlot,
                referencedResources,
                referencedCustomShaders,
                ptPlan.TargetPart.HasCensorSlotOffset,
                definedCallables: definedCallables,
                droppedUndefinedCallables: droppedUndefinedCallables) with
            {
                VanillaVb0ByteSize = ptPlan.TargetPart.PreSkin?.OriginalVertexCount is int ptOrigV && ptOrigV > 0 ? ptOrigV * 40 : null,
                StrippedSkipFilterIndices = ptPlan.Override.IsSkipOnly && strippedSkipFilterIndices.Count > 0 ? strippedSkipFilterIndices : null,
                FoldedActiveFrameLatchVars = ptPlan.Override.IsSkipOnly
                                             && ptPlan.TargetPart.MatchViaVb == true
                                             && !string.IsNullOrWhiteSpace(ptPlan.TargetPart.Dx12PsHash)
                                             && activeFrameLatchVars.Count > 0
                    ? activeFrameLatchVars
                    : null
            };
            var loweredPt = LowerSection(ptStmts, ptCtx).ToList();
            if (useSharedCoreForPt && ContainsPbTextureSlotOp(loweredPt))
            {
                loweredPt.Add(new SetTexturesFlushOp(CensorHint: ToCensorHint(ptPlan.TargetPart.HasCensorSlotOffset)));
            }
            plan.PureTexPlans[i] = ptPlan with { Operations = loweredPt };
        }

        // 3. Lower reachable helper CommandLists and referenced caller-blend CustomShaders.
        var pureTexHelperSlotByName = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var pureTexHelperAmbiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pt in plan.PureTexPlans)
        {
            if (pt.Override.IsSkipOnly || pt.Override.IsFlagOnly || pt.Operations is not { Count: > 0 }) continue;
            var slot = string.IsNullOrWhiteSpace(pt.TargetSlot) ? "ps-t3" : pt.TargetSlot;
            var ptQ = new Queue<string>();
            CollectRunTargetsFromOps(pt.Operations, ptQ);
            var visitedPt = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (ptQ.Count > 0)
            {
                var h = ptQ.Dequeue();
                if (!visitedPt.Add(h) || !callableStmts.TryGetValue(h, out var hBody)) continue;
                var hasThisAssign = EnumerateAllStmts(hBody).OfType<IniAssignmentStmt>().Any(a =>
                    a.LeftTarget.Trim().Equals("this", StringComparison.OrdinalIgnoreCase));
                if (hasThisAssign && !drawOnly3dCmdLists.Contains(h) && !uiCalledCmdLists.Contains(h))
                {
                    if (!pureTexHelperSlotByName.TryGetValue(h, out var prevSlot))
                    {
                        pureTexHelperSlotByName[h] = slot;
                    }
                    else if (!string.Equals(prevSlot, slot, StringComparison.OrdinalIgnoreCase))
                    {
                        pureTexHelperAmbiguous.Add(h);
                    }
                }
                CollectRunTargetsFromStmts(hBody, ptQ);
            }
        }
        foreach (var amb in pureTexHelperAmbiguous) pureTexHelperSlotByName.Remove(amb);

        var loweredHelperNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var helperQueue = new Queue<string>();
        foreach (var dp in plan.DrawPlans)
        {
            CollectRunTargetsFromOps(dp.Operations, helperQueue);
        }
        foreach (var pt in plan.PureTexPlans)
        {
            if (pt.Operations is not null) CollectRunTargetsFromOps(pt.Operations, helperQueue);
        }
        foreach (var sec in plan.PresentSections)
        {
            CollectRunTargetsFromStmts(sec.Statements, helperQueue);
        }
        foreach (var sec in plan.KeySections)
        {
            CollectRunTargetsFromStmts(sec.Statements, helperQueue);
        }
        foreach (var rcs in referencedCustomShaders)
        {
            helperQueue.Enqueue(rcs);
            if (rfxCalledCmdLists.Contains(rcs))
            {
                plan.RfxCalledBlendCustomShaders.Add(rcs);
            }
        }

        while (helperQueue.Count > 0)
        {
            var helperName = helperQueue.Dequeue();
            if (string.IsNullOrWhiteSpace(helperName)
                || helperName.Contains('\\')
                || strippedSections.Contains(helperName)
                || !loweredHelperNames.Add(helperName))
            {
                continue;
            }
            if (!callableStmts.TryGetValue(helperName, out var hStmts))
            {
                continue;
            }

            var isFaceHelper = faceCalledCmdLists.Contains(helperName);
            var isCustomShaderHelper = helperName.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase);
            // Caller-PSO `[CustomShader*]` helpers (e.g., BLEND_FACTOR heels/bra, cull=none) own their PSO state override
            // and must execute direct `drawindexed`; routing them into `CommandList\PB\RFXDraw` invokes `RFXCutoutDepth/Color`
            // which clobbers their blend/cull/depth state.
            var isRfxHelper = !isCustomShaderHelper
                && (rfxCalledCmdLists.Contains(helperName)
                    || BodyUsesRabbitFxTransitively(hStmts, callableStmts));
            var isKmcHelper = !isCustomShaderHelper
                && (kmcCalledCmdLists.Contains(helperName)
                    || BodyUsesKatMatcapFxTransitively(hStmts, callableStmts));
            var isPureTexThisHelper = pureTexHelperSlotByName.TryGetValue(helperName, out var pureTexTargetSlot);
            var is3dHelper = isFaceHelper
                || isRfxHelper
                || isKmcHelper
                || drawOnly3dCmdLists.Contains(helperName)
                || isCustomShaderHelper
                || ContainsAnyDrawOrTtlOrPbSlot(hStmts, callableStmts);

            var hCtx = new DrawLoweringContext(
                Mode: isPureTexThisHelper
                    ? DrawLoweringMode.PureTexture
                    : (is3dHelper ? DrawLoweringMode.Helper3D : DrawLoweringMode.HelperUi),
                SlotMap: null,
                DrawRemap: null,
                LineDrawRemap: null,
                IbRenameMap: null,
                Vb0RenameMap: null,
                Vb1RenameMap: null,
                Vb2RenameMap: null,
                KnownResourceNames: knownResources,
                StrippedSections: strippedSections,
                CopyBlockedResources: copyBlockedResources,
                UiSavedSlotResources: uiSavedSlotResources,
                PreservedCbPatchResources: preservedCbPatch,
                PbSlotSettingCmdLists: pbSlotSettingCmdLists,
                DrawingCmdLists: drawingCmdLists,
                TtlDrawingHelpers: ttlDrawingHelpers,
                TtlNeedsCallerMaskHelpers: ttlNeedsCallerMaskHelpers,
                ConditionalIbPrependedOps: null,
                AppendDrawAutoAfterConditionalIb: false,
                IbWrapperHasDrawAuto: false,
                UseFaceOutlineRouting: isFaceHelper,
                UseSharedCoreFallbackResources: useSharedCoreFallbackResources,
                EnableRabbitFxRouting: isRfxHelper,
                IsTopLevelDrawOverride: false,
                InitialHasPendingPbSlots: false,
                TargetSlotOverride: isPureTexThisHelper ? pureTexTargetSlot : null,
                ReferencedResources: referencedResources,
                ReferencedCustomShaders: referencedCustomShaders,
                CapturedAuxPsSlotResources: capturedAuxPsSlotResources,
                PbBakeShadowBySlot: hoistedBakerDrawStubs.Contains(helperName) ? null : activePbBakeShadows,
                MatCapArrayResourceNames: meg.MatCapArrayResourceNames,
                DefinedCallables: definedCallables,
                DroppedUndefinedCallables: droppedUndefinedCallables,
                SavedRawPsSlotResources: savedRawPsSlotResources,
                EnableKatMatcapFxRouting: isKmcHelper);

            var loweredHelper = LowerSection(hStmts, hCtx);
            plan.LoweredHelperCommandLists[helperName] = loweredHelper;
            CollectRunTargetsFromOps(loweredHelper, helperQueue);
        }

        if (droppedUndefinedCallables.Count > 0)
        {
            plan.VerificationDiagnostics.Add(new Emit.V4DiagnosticEntry(
                "V4_DROPPED_UNDEFINED_CALLABLE",
                Emit.V4DiagnosticSeverity.Warning,
                "DrawLoweringPass",
                null,
                $"已自动忽略源 Mod 中 {droppedUndefinedCallables.Count} 个未定义的空悬调用（DX11 原生为空操作）：{string.Join(", ", droppedUndefinedCallables.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))}"));
        }

        // 4. Merge all surviving referenced resources into LiveResourceNames.
        foreach (var r in referencedResources)
        {
            plan.LiveResourceNames.Add(r);
        }
    }

    public static IReadOnlyList<LoweredDrawOp> LowerSection(
        IReadOnlyList<IniStmtNode> stmts,
        DrawLoweringContext ctx)
    {
        var state = new LoweringState(ctx);
        var ops = LowerBlock(stmts, ctx, state, depth: 0);
        state.FlushPendingConditionalAutoDraw(ops);
        if (Is3dMode(ctx.Mode)
            && (ctx.Mode != DrawLoweringMode.Helper3D
                || HasTransitiveDrawCallInOps(ops, EmptyCallableStmts)))
        {
            state.FlushPendingPbSlots(ops, LoweredDrawPhase.Normal);
        }
        return ops;
    }

    /// <summary>
    /// Rewrites surviving DX11-only draw condition predicates (<c>@ps-tN</c>, <c>DRAW_TYPE</c>)
    /// directly on <see cref="IniExprNode"/> trees and folds boolean constants (<c>x &amp;&amp; 1 → x</c>, etc.).
    /// </summary>
    internal static IniExprNode RewriteDx11Predicates(
        IniExprNode expr,
        IReadOnlySet<int>? strippedSkipFilterIndices = null,
        IReadOnlySet<string>? foldedActiveFrameLatchVars = null)
    {
        switch (expr)
        {
            case IniUnaryExpr { Operator: "@" } u:
                if (u.Operand is IniIdentifierExpr id && AtPsTIdentRegex.IsMatch(id.Identifier))
                {
                    return new IniBinaryExpr(
                        ">",
                        new IniResourcePropExpr(id.Identifier, "width"),
                        new IniNumberLiteralExpr(0, "0"));
                }
                return u with { Operand = RewriteDx11Predicates(u.Operand, strippedSkipFilterIndices, foldedActiveFrameLatchVars) };

            case IniUnaryExpr u:
                return u with { Operand = RewriteDx11Predicates(u.Operand, strippedSkipFilterIndices, foldedActiveFrameLatchVars) };

            case IniBinaryExpr b:
            {
                // Rewrite DRAW_TYPE == 2|4 / != 1 -> 1, DRAW_TYPE == 1 -> 0.
                if (TryRewriteDrawTypeComparison(b, out var foldedDrawType))
                {
                    return foldedDrawType;
                }

                if (strippedSkipFilterIndices is { Count: > 0 }
                    && TryRewriteStrippedFilterComparison(b, strippedSkipFilterIndices, out var foldedFilter))
                {
                    return foldedFilter;
                }

                if (foldedActiveFrameLatchVars is { Count: > 0 }
                    && TryRewriteActiveFrameLatchOrIndexCountComparison(b, foldedActiveFrameLatchVars, out var foldedLatch))
                {
                    return foldedLatch;
                }

                var left = RewriteDx11Predicates(b.Left, strippedSkipFilterIndices, foldedActiveFrameLatchVars);
                var right = RewriteDx11Predicates(b.Right, strippedSkipFilterIndices, foldedActiveFrameLatchVars);

                if (b.Operator == "&&")
                {
                    if (IsConstOne(right)) return left;
                    if (IsConstOne(left)) return right;
                    if (IsConstZero(left) || IsConstZero(right))
                    {
                        return new IniNumberLiteralExpr(0, "0");
                    }
                }
                else if (b.Operator == "||")
                {
                    if (IsConstOne(left) || IsConstOne(right))
                    {
                        return new IniNumberLiteralExpr(1, "1");
                    }
                    if (IsConstZero(right)) return left;
                    if (IsConstZero(left)) return right;
                }

                return new IniBinaryExpr(b.Operator, left, right);
            }

            default:
                return expr;
        }
    }

    private static HashSet<int> CollectStrippedSourceFilterIndices(ModExecutionGraph meg, CharacterSkinProfile skin)
    {
        var activeFilters = new HashSet<int> { 1, 2, 3, 4 };
        if (skin.ShaderFilters is not null)
        {
            foreach (var sf in skin.ShaderFilters) activeFilters.Add(sf.FilterIndex);
        }

        var result = new HashSet<int>();
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind is not (IniSectionKind.ShaderOverride or IniSectionKind.TextureOverride)) continue;
                foreach (var st in sec.Statements.OfType<IniAssignmentStmt>())
                {
                    if (!st.LeftTarget.Trim().Equals("filter_index", StringComparison.OrdinalIgnoreCase)) continue;
                    var raw = (st.CleanTargetExpr ?? st.RightRawValue).Trim();
                    if (int.TryParse(raw, out var fi) && fi > 4 && !activeFilters.Contains(fi))
                    {
                        result.Add(fi);
                    }
                }
            }
        }
        return result;
    }

    private static readonly Regex StageOrSlotFilterIdentRegex = new(
        @"^(?:ps|vs|cs|gs|hs|ds|(?:ps|vs|cs)-t\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static bool TryRewriteStrippedFilterComparison(
        IniBinaryExpr b,
        IReadOnlySet<int> strippedSkipFilterIndices,
        out IniExprNode folded)
    {
        folded = b;
        if (b.Operator is not ("==" or "!=" or "===" or "!==")) return false;

        int? filterVal = null;
        if (b.Left is IniIdentifierExpr lid && StageOrSlotFilterIdentRegex.IsMatch(lid.Identifier)
            && b.Right is IniNumberLiteralExpr rnum && int.TryParse(rnum.RawText, out var rInt))
        {
            filterVal = rInt;
        }
        else if (b.Right is IniIdentifierExpr rid && StageOrSlotFilterIdentRegex.IsMatch(rid.Identifier)
                 && b.Left is IniNumberLiteralExpr lnum && int.TryParse(lnum.RawText, out var lInt))
        {
            filterVal = lInt;
        }

        if (filterVal is not int fv || !strippedSkipFilterIndices.Contains(fv))
        {
            return false;
        }

        var isEq = b.Operator is "==" or "===";
        folded = isEq ? new IniNumberLiteralExpr(1, "1") : new IniNumberLiteralExpr(0, "0");
        return true;
    }

    private static HashSet<string> CollectActiveFrameLatchVariables(V4CompiledPlan plan)
    {
        var vars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dp in plan.DrawPlans)
        {
            if (dp.SourceDraw.IsNullIb) continue;
            var kind = dp.GeometryMerge?.DrawKind ?? CompiledDrawKind.StandardGeometry;
            if (kind is CompiledDrawKind.NullIbSkip or CompiledDrawKind.SkipOnlyRangeDraw or CompiledDrawKind.SkipOnlyPreSkinProducer) continue;
            foreach (var sec in dp.SourceSections)
            {
                foreach (var st in sec.Statements.OfType<IniAssignmentStmt>())
                {
                    var lhs = st.LeftTarget.Trim();
                    var rhs = (st.CleanTargetExpr ?? st.RightRawValue).Trim();
                    if (lhs.StartsWith("$", StringComparison.Ordinal)
                        && !lhs.StartsWith("$\\", StringComparison.Ordinal)
                        && rhs.Equals("frame_number", StringComparison.OrdinalIgnoreCase))
                    {
                        vars.Add(lhs);
                    }
                }
            }
        }
        return vars;
    }

    private static bool TryRewriteActiveFrameLatchOrIndexCountComparison(
        IniBinaryExpr b,
        IReadOnlySet<string> foldedActiveFrameLatchVars,
        out IniExprNode folded)
    {
        folded = b;
        if (b.Operator is not ("==" or "!=" or "===" or "!==")) return false;

        var matchesLatch =
            (b.Left is IniIdentifierExpr lv && foldedActiveFrameLatchVars.Contains(lv.Identifier)
             && b.Right is IniIdentifierExpr rid && rid.Identifier.Equals("frame_number", StringComparison.OrdinalIgnoreCase))
            || (b.Right is IniIdentifierExpr rv && foldedActiveFrameLatchVars.Contains(rv.Identifier)
                && b.Left is IniIdentifierExpr lid && lid.Identifier.Equals("frame_number", StringComparison.OrdinalIgnoreCase));

        var matchesIndexCount =
            (b.Left is IniIdentifierExpr lid2 && lid2.Identifier.Equals("INDEX_COUNT", StringComparison.OrdinalIgnoreCase)
             && b.Right is IniNumberLiteralExpr)
            || (b.Right is IniIdentifierExpr rid2 && rid2.Identifier.Equals("INDEX_COUNT", StringComparison.OrdinalIgnoreCase)
                && b.Left is IniNumberLiteralExpr);

        if (!matchesLatch && !matchesIndexCount)
        {
            return false;
        }

        var isEq = b.Operator is "==" or "===";
        folded = isEq ? new IniNumberLiteralExpr(1, "1") : new IniNumberLiteralExpr(0, "0");
        return true;
    }

    private static List<LoweredDrawOp> LowerBlock(
        IReadOnlyList<IniStmtNode> stmts,
        DrawLoweringContext ctx,
        LoweringState state,
        int depth)
    {
        var ops = new List<LoweredDrawOp>(stmts.Count);

        foreach (var stmt in stmts)
        {
            switch (stmt)
            {
                case IniVarDeclStmt vd:
                    LowerVarDecl(vd, ctx, ops);
                    break;

                case IniIfChainStmt ic:
                    LowerIfChain(ic, ctx, state, depth, ops);
                    break;

                case IniRunStmt run:
                    LowerRunStmt(run, ctx, state, depth, ops);
                    break;

                case IniDrawStmt draw:
                    LowerDrawStmt(draw, ctx, state, ops);
                    break;

                case IniAssignmentStmt assign:
                    LowerAssignment(assign, ctx, state, depth, ops);
                    break;

                case IniClearStmt clr:
                    if (ctx.Mode is not DrawLoweringMode.SiblingTexture)
                    {
                        AddResourceRefs(clr.ArgumentsRaw, ctx.ReferencedResources);
                        ops.Add(new RawPassthroughOp($"{FormatPhasePrefix(clr.Phase)}clear = {clr.ArgumentsRaw}"));
                    }
                    break;

                case IniRawPayloadStmt raw:
                    LowerRawOrUnknown(raw.RawText, ctx, ops);
                    break;

                case IniUnknownStmt unk:
                    LowerRawOrUnknown(unk.RawText, ctx, ops);
                    break;
            }
        }

        return ops;
    }

    private static void LowerVarDecl(IniVarDeclStmt vd, DrawLoweringContext ctx, List<LoweredDrawOp> ops)
    {
        if (ctx.Mode == DrawLoweringMode.SiblingTexture)
        {
            return;
        }

        var init = vd.InitialValueExpr;
        if (!string.IsNullOrEmpty(init))
        {
            init = ExternalLibraryAdapter.NeutralizeStrippedExternalVarsInExpression(init);
            if (Is3dMode(ctx.Mode) && vd.IsLocal && AtVbSoRegex.IsMatch(init))
            {
                init = AtVbSoRegex.Replace(init, "0");
            }
            AddResourceRefs(init, ctx.ReferencedResources);
        }

        ops.Add(new VarDeclOp(vd.IsLocal, vd.VariableName, init));
    }

    private static void LowerIfChain(
        IniIfChainStmt ic,
        DrawLoweringContext ctx,
        LoweringState state,
        int depth,
        List<LoweredDrawOp> ops)
    {
        // Flush pending depth-0 PB slots before entering `if` if any branch draws before binding a PB slot.
        if (Is3dMode(ctx.Mode)
            && state.HasPendingPbSlots
            && depth == 0
            && ic.Branches.Any(br => BranchDrawsBeforePbSlotWrite(br.Body, ctx.DrawingCmdLists)))
        {
            state.FlushPendingPbSlots(ops, LoweredDrawPhase.Normal);
        }

        var entrySnapshot = state.CaptureBranchSnapshot();
        var anyBranchConsumedMask = false;
        var anyBranchStagedPbSlots = false;
        var loweredBranches = new List<LoweredIfBranch>(ic.Branches.Count);
        var unwrappedLeadingTrueBranch = false;

        foreach (var br in ic.Branches)
        {
            state.FlushPendingConditionalAutoDraw(ops);
            state.RestoreBranchSnapshot(entrySnapshot);

            var origCondRaw = br.ConditionRaw;
            var condAst = br.ConditionAst;
            var condRaw = origCondRaw;
            var hadDrawTypeInCond = origCondRaw is not null
                && origCondRaw.Contains("DRAW_TYPE", StringComparison.OrdinalIgnoreCase);

            if (condRaw is not null)
            {
                condRaw = ExternalLibraryAdapter.NeutralizeStrippedExternalVarsInExpression(condRaw);
                if (ctx.VanillaVb0ByteSize is int expectedVb0Bytes && condRaw.Contains("vb0->", StringComparison.OrdinalIgnoreCase))
                {
                    condRaw = Regex.Replace(condRaw, @"\bvb0->Stride\s*==\s*40\b", "1", RegexOptions.IgnoreCase);
                    condRaw = Regex.Replace(condRaw, $@"\bvb0->Size\s*==\s*{expectedVb0Bytes}\b", "1", RegexOptions.IgnoreCase);
                }
                AddResourceRefs(condRaw, ctx.ReferencedResources);
            }

            if (condAst is null && !string.IsNullOrWhiteSpace(condRaw))
            {
                condAst = IniExprParser.TryParse(condRaw, out _);
            }
            else if (condAst is not null
                     && condRaw is not null
                     && !string.Equals(condRaw, origCondRaw, StringComparison.Ordinal))
            {
                condAst = IniExprParser.TryParse(condRaw, out _) ?? condAst;
            }

            if (condAst is not null)
            {
                var origWasWrappedOr = condRaw is not null
                    && condAst is IniBinaryExpr { Operator: "||" }
                    && condRaw.TrimStart().StartsWith('(')
                    && condRaw.TrimEnd().EndsWith(')');
                condAst = RewriteDx11Predicates(condAst, ctx.StrippedSkipFilterIndices, ctx.FoldedActiveFrameLatchVars);
                if (hadDrawTypeInCond && IsConstZero(condAst))
                {
                    continue;
                }
                condRaw = IniExprPrinter.Print(condAst);
                if (origWasWrappedOr
                    && condAst is IniBinaryExpr { Operator: "||" }
                    && !condRaw.StartsWith('('))
                {
                    condRaw = $"({condRaw})";
                }
            }

            var brOps = LowerBlock(br.Body, ctx, state, depth + 1);
            if (state.PendingConditionalAutoDraw && state.PendingConditionalAutoDrawDepth > depth)
            {
                state.FlushPendingConditionalAutoDraw(brOps);
            }
            else if (ctx.IbWrapperHasDrawAuto
                     && depth == 0
                     && EnumerateAllOps(brOps).Any(o => o is ResourceBindOp b && b.TargetSlot.Equals("ib", StringComparison.OrdinalIgnoreCase))
                     && !HasTransitiveDrawCallInOps(brOps, EmptyCallableStmts))
            {
                state.FlushPendingPbSlots(brOps, LoweredDrawPhase.Normal);
                EmitDrawOrRfx(ctx, brOps, null);
            }

            if (ctx.ConditionalIbPrependedOps is not null
                && HasDirectHandlingSkip(br.Body)
                && !HasTopLevelHandlingSkipOrIbBind(brOps))
            {
                brOps.Insert(0, new AssignOp(LoweredDrawPhase.Normal, "handling", "skip"));
            }

            if (hadDrawTypeInCond && condAst is not null && IsConstOne(condAst))
            {
                if (loweredBranches.Count == 0)
                {
                    ops.AddRange(brOps);
                    unwrappedLeadingTrueBranch = true;
                    break;
                }
                loweredBranches.Add(new LoweredIfBranch(null, null, brOps));
                break;
            }

            if (entrySnapshot.TtlMaskEmittedForCurrentDraw && !state.TtlMaskEmittedForCurrentDraw)
            {
                anyBranchConsumedMask = true;
            }
            if (state.HasPendingPbSlots)
            {
                anyBranchStagedPbSlots = true;
            }

            loweredBranches.Add(new LoweredIfBranch(condRaw, condAst, brOps));
        }

        if (unwrappedLeadingTrueBranch)
        {
            return;
        }

        state.RestoreBranchSnapshot(entrySnapshot);
        if (anyBranchStagedPbSlots)
        {
            state.HasPendingPbSlots = true;
        }
        if (anyBranchConsumedMask)
        {
            state.TtlMaskEmittedForCurrentDraw = false;
        }

        if (loweredBranches.Count > 0)
        {
            ops.Add(new IfChainOp(loweredBranches));
        }
    }

    private static bool HasDirectHandlingSkip(IReadOnlyList<IniStmtNode> stmts) =>
        stmts.Any(s => s is IniAssignmentStmt a
            && a.LeftTarget.Trim().Equals("handling", StringComparison.OrdinalIgnoreCase)
            && (a.CleanTargetExpr ?? a.RightRawValue).Trim().Equals("skip", StringComparison.OrdinalIgnoreCase));

    private static bool HasTopLevelHandlingSkipOrIbBind(IReadOnlyList<LoweredDrawOp> ops) =>
        ops.Any(o =>
            (o is AssignOp a
             && a.Target.Equals("handling", StringComparison.OrdinalIgnoreCase)
             && a.ValueExpr.Equals("skip", StringComparison.OrdinalIgnoreCase))
            || (o is ResourceBindOp b
                && b.TargetSlot.Equals("ib", StringComparison.OrdinalIgnoreCase)));

    private static void LowerRunStmt(
        IniRunStmt run,
        DrawLoweringContext ctx,
        LoweringState state,
        int depth,
        List<LoweredDrawOp> ops)
    {
        if (ctx.Mode == DrawLoweringMode.SiblingTexture)
        {
            return;
        }

        var target = run.TargetSection.Trim();
        var phase = MapPhase(run.Phase);
        var syntheticLine = $"{FormatPhasePrefix(run.Phase)}run = {target}";

        // ZZMI / SlotFix SetTextures rewrite.
        if (ZzmiSetTexturesRunTargetRegex.IsMatch(target))
        {
            if (ctx.UseSharedCoreFallbackResources)
            {
                var isPhased = phase != LoweredDrawPhase.Normal;
                var shouldEmit = !ctx.IsTopLevelDrawOverride
                    || isPhased
                    || state.HasPendingPbSlots
                    || (!state.HasFlushedPbSlotsOnce && (ctx.EnableRabbitFxRouting || state.BodyUsesTtl));
                if (shouldEmit)
                {
                    state.RecordTextureScope(ctx.ScopePrefix, "SetTextures");
                    ops.Add(new SetTexturesFlushOp(phase, ToCensorHint(ctx.HasCensorSlotOffset)));
                    state.HasPendingPbSlots = false;
                    if (!isPhased && depth == 0)
                    {
                        state.HasFlushedPbSlotsOnce = true;
                    }
                }
            }
            return;
        }

        // TTL draw invocation.
        if (TtlDrawRunTargetRegex.IsMatch(target))
        {
            state.FlushPendingPbSlots(ops, LoweredDrawPhase.Normal);
            EmitTtlDrawInvocation(ctx, state, ops);
            return;
        }

        // RabbitFX run / clear invocation.
        if (ctx.EnableRabbitFxRouting && ctx.UseSharedCoreFallbackResources && RfxRunTargetRegex.IsMatch(target))
        {
            state.FlushPendingPbSlots(ops, LoweredDrawPhase.Normal);
            ops.Add(new RfxRunOp());
            return;
        }

        if (ctx.EnableRabbitFxRouting && ctx.UseSharedCoreFallbackResources && RfxClearTargetRegex.IsMatch(target))
        {
            ops.Add(new RfxResetOp());
            return;
        }

        // KatMatcapFX Clear / SetParams invocation.
        if (ctx.EnableKatMatcapFxRouting && ctx.UseSharedCoreFallbackResources)
        {
            if (KmcClearTargetRegex.IsMatch(target))
            {
                ops.Add(new KmcClearOp());
                return;
            }
            if (KmcSetParamsTargetRegex.IsMatch(target))
            {
                ops.Add(new KmcSetParamsOp());
                return;
            }
        }

        if (ExternalLibraryAdapter.ShouldDropExternalStatementLine(syntheticLine, syntheticLine, preserveStandardRabbitFxPbrSlots: true))
        {
            return;
        }

        if (ctx.StrippedSections is not null && ctx.StrippedSections.Contains(target))
        {
            return;
        }

        // DX11 3DMigoto/XXMI treats `run = CommandListFoo` targeting an undefined section
        // as a silent no-op. Prune such dangling source calls so V4 IR verification and
        // PortIniValidator do not hard-fail on author-leftover dead `run =` lines.
        if (ctx.DefinedCallables is not null && !IsKnownCallableTarget(target, ctx.DefinedCallables))
        {
            ctx.DroppedUndefinedCallables?.Add(target);
            return;
        }

        if (target.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase))
        {
            ctx.ReferencedCustomShaders.Add(target);
        }

        if (ctx.UseSharedCoreFallbackResources && ctx.DrawingCmdLists is not null && ctx.DrawingCmdLists.Contains(target))
        {
            state.FlushPendingPbSlots(ops, LoweredDrawPhase.Normal);
        }

        if (ctx.UseSharedCoreFallbackResources && ctx.TtlDrawingHelpers is not null && ctx.TtlDrawingHelpers.Contains(target))
        {
            state.FlushPendingPbSlots(ops, LoweredDrawPhase.Normal);
            if (state.PersistentTtlMaskExpr is not null
                && !state.TtlMaskEmittedForCurrentDraw
                && (ctx.TtlNeedsCallerMaskHelpers is null || ctx.TtlNeedsCallerMaskHelpers.Contains(target)))
            {
                ops.Add(new TtlParamOp(Dx12ModService.SharedTtlMaskTexResourceName, state.PersistentTtlMaskExpr));
                ops.Add(new TtlParamOp(Dx12ModService.SharedTtlHasMaskVarName, "1"));
            }

            if (state.TtlArg1 is > 0)
            {
                var key = (state.TtlArg1.Value, state.TtlArg2 ?? 0, state.TtlArg3 ?? 0);
                var (fc, fs, fb) = ctx.DrawRemap is not null && ctx.DrawRemap.TryGetValue(key, out var mapped)
                    ? mapped
                    : key;
                ops.Add(new TtlParamOp(Dx12ModService.SharedTtlCountVarName, fc.ToString()));
                ops.Add(new TtlParamOp(Dx12ModService.SharedTtlStartVarName, fs.ToString()));
                ops.Add(new TtlParamOp(Dx12ModService.SharedTtlBaseVarName, fb.ToString()));
                ops.Add(new TtlParamOp(Dx12ModService.SharedTtlAutoVarName, "0"));
                state.ResetTtlArgs();
            }
            else if (state.TtlUseAutoDraw)
            {
                ops.Add(new TtlParamOp(Dx12ModService.SharedTtlAutoVarName, "1"));
                state.TtlUseAutoDraw = false;
            }

            state.TtlMaskEmittedForCurrentDraw = false;
        }

        if (ctx.UseSharedCoreFallbackResources && ctx.PbSlotSettingCmdLists is not null && ctx.PbSlotSettingCmdLists.Contains(target))
        {
            state.HasPendingPbSlots = true;
        }

        ops.Add(new RunOp(phase, target));
    }

    private static void LowerDrawStmt(
        IniDrawStmt draw,
        DrawLoweringContext ctx,
        LoweringState state,
        List<LoweredDrawOp> ops)
    {
        if (ctx.Mode is DrawLoweringMode.SiblingTexture or DrawLoweringMode.PureTexture)
        {
            return;
        }

        if (!draw.DrawCommand.Equals("drawindexed", StringComparison.OrdinalIgnoreCase))
        {
            ops.Add(new RawPassthroughOp($"{FormatPhasePrefix(draw.Phase)}{draw.DrawCommand} = {draw.ArgumentsRaw}"));
            return;
        }

        var argsRaw = draw.ArgumentsRaw.Trim();
        if (draw.IsAuto || argsRaw.StartsWith("auto", StringComparison.OrdinalIgnoreCase))
        {
            state.PendingConditionalAutoDraw = false;
            state.PendingConditionalAutoDrawDepth = -1;
            state.FlushPendingPbSlots(ops, LoweredDrawPhase.Normal);
            state.RecordTextureScope(ctx.ScopePrefix, "drawindexed:auto");
            if (ctx.LineDrawRemap is not null && ctx.LineDrawRemap.TryGetValue(draw.LineNumber, out var autoMapped))
            {
                EmitDrawOrRfx(ctx, ops, autoMapped.Count, autoMapped.Start, autoMapped.Base);
            }
            else
            {
                EmitDrawOrRfx(ctx, ops, null);
            }
            return;
        }

        if (MalformedDrawIndexedRegex.IsMatch(argsRaw))
        {
            return;
        }

        if (draw.ParsedIndexedArgs is { } parsed
            && int.TryParse(parsed.Count, out var dCount)
            && int.TryParse(parsed.Start, out var dStart)
            && int.TryParse(parsed.Base ?? "0", out var dBase))
        {
            if (ctx.LineDrawRemap is null
                && ctx.DrawRemap is null
                && ctx.SingleIbIndexCount is { } maxIdx
                && dCount >= 0
                && dStart >= maxIdx)
            {
                ctx.Diagnostics?.Add(new Emit.V4DiagnosticEntry(
                    "V4_PRUNED_DEAD_DRAWINDEXED",
                    Emit.V4DiagnosticSeverity.Warning,
                    "DrawLoweringPass",
                    ctx.ScopePrefix ?? string.Empty,
                    $"已剪枝起点越界的死 drawindexed({dCount}, {dStart}, {dBase})（索引缓冲 {ctx.SingleIbResourceName} 长度仅 {maxIdx}）。"));
                return;
            }

            state.PendingConditionalAutoDraw = false;
            state.PendingConditionalAutoDrawDepth = -1;
            state.FlushPendingPbSlots(ops, LoweredDrawPhase.Normal);
            state.RecordTextureScope(ctx.ScopePrefix, $"drawindexed:{dCount},{dStart},{dBase}");

            if (ctx.LineDrawRemap is not null && ctx.LineDrawRemap.TryGetValue(draw.LineNumber, out var lineMapped))
            {
                EmitDrawOrRfx(ctx, ops, lineMapped.Count, lineMapped.Start, lineMapped.Base);
                return;
            }

            var key = (dCount, dStart, dBase);
            if (ctx.DrawRemap is not null && ctx.DrawRemap.TryGetValue(key, out var mapped))
            {
                EmitDrawOrRfx(ctx, ops, mapped.Count, mapped.Start, mapped.Base);
                return;
            }

            EmitDrawOrRfx(ctx, ops, dCount, dStart, dBase);
            return;
        }

        ops.Add(new RawPassthroughOp($"{FormatPhasePrefix(draw.Phase)}drawindexed = {argsRaw}"));
    }

    private static bool TryGetIbIndexCount(
        ModSourceVfs vfs,
        IReadOnlyDictionary<string, ResourceGraphNode> resources,
        string ibResName,
        out int indexCount)
    {
        indexCount = 0;
        if (!resources.TryGetValue(ibResName, out var ibNode)
            || string.IsNullOrEmpty(ibNode.ResolvedVfsPath)
            || !vfs.HasBytes(ibNode.ResolvedVfsPath))
        {
            return false;
        }

        var srcFmt = (ibNode.Properties.TryGetValue("format", out var fmt) ? fmt : "dxgi_format_r32_uint")
            .ToLowerInvariant()
            .Replace("dxgi_format_", string.Empty);
        var elemBytes = srcFmt.Contains("r16", StringComparison.Ordinal) ? 2 : 4;
        var bytes = vfs.ReadBytes(ibNode.ResolvedVfsPath);
        indexCount = bytes.Length / elemBytes;
        return true;
    }

    private static void LowerAssignment(
        IniAssignmentStmt assign,
        DrawLoweringContext ctx,
        LoweringState state,
        int depth,
        List<LoweredDrawOp> ops)
    {
        var lhs = assign.LeftTarget.Trim();
        var rhs = assign.RightRawValue.Trim();
        var phase = MapPhase(assign.Phase);
        var cleanRhs = (assign.CleanTargetExpr ?? rhs).Trim();
        var rawLine = $"{FormatPhasePrefix(assign.Phase)}{lhs} = {rhs}";

        // SiblingTexture & PureTexture modes have restricted rules (`this =`, `ps-tN =`, `ZZMI`).
        if (ctx.Mode == DrawLoweringMode.SiblingTexture)
        {
            if (SiblingDropKeyRegex.IsMatch(lhs)) return;
            if (lhs.Equals("this", StringComparison.OrdinalIgnoreCase))
            {
                EmitThisSlotBinding(cleanRhs, ctx, state, ops, isSiblingMode: true);
                return;
            }
            var sibPsMatch = PsSlotTargetRegex.Match(lhs);
            if (sibPsMatch.Success)
            {
                var slotNum = int.Parse(sibPsMatch.Groups[1].Value);
                EmitDirectPsSlotBinding(slotNum, cleanRhs, phase, ctx, state, ops, isPureOrSibling: true);
            }
            return;
        }

        if (ctx.Mode == DrawLoweringMode.PureTexture)
        {
            if (PureTexDropKeyRegex.IsMatch(lhs)) return;
            if (TryLowerRabbitFxAssignment(lhs, rhs, cleanRhs, ctx, ops)) return;
            if (ExternalLibraryAdapter.ShouldDropExternalStatementLine(rawLine, rawLine, preserveStandardRabbitFxPbrSlots: true)) return;

            if (lhs.Equals("this", StringComparison.OrdinalIgnoreCase))
            {
                EmitThisSlotBinding(cleanRhs, ctx, state, ops, isSiblingMode: false);
                return;
            }

            var ptZzmi = ZzmiSlotTargetRegex.Match(lhs);
            if (ptZzmi.Success)
            {
                EmitSemanticTextureBinding(ptZzmi.Groups[1].Value, cleanRhs, ctx, state, ops, pureTexNullAsPsSlot: true);
                return;
            }

            if (lhs.StartsWith(@"Resource\ZZMI\", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var ptPsMatch = PsSlotTargetRegex.Match(lhs);
            if (ptPsMatch.Success)
            {
                var slotNum = int.Parse(ptPsMatch.Groups[1].Value);
                EmitDirectPsSlotBinding(slotNum, cleanRhs, phase, ctx, state, ops, isPureOrSibling: true);
                return;
            }

            var neutRhs = ExternalLibraryAdapter.NeutralizeStrippedExternalVarsInExpression(rhs);
            AddResourceRefs(neutRhs, ctx.ReferencedResources);
            ops.Add(new AssignOp(phase, lhs, neutRhs));
            return;
        }

        // --- Draw3D / Helper3D / HelperUi ---

        // 1. TTL mask & cutout resources.
        if (lhs.Equals(@"Resource\TTL\TransparencyTex", StringComparison.OrdinalIgnoreCase))
        {
            state.BodyUsesTtl = ctx.UseSharedCoreFallbackResources;
            if (ctx.UseSharedCoreFallbackResources && !string.IsNullOrEmpty(rhs))
            {
                AddResourceRefs(rhs, ctx.ReferencedResources);
                var isNull = rhs.Equals("null", StringComparison.OrdinalIgnoreCase);
                var norm = isNull || rhs.StartsWith("ref ", StringComparison.OrdinalIgnoreCase) || rhs.StartsWith("copy", StringComparison.OrdinalIgnoreCase)
                    ? rhs
                    : $"ref {rhs}";
                state.ActiveTtlMaskKey = isNull ? null : norm;
                state.PersistentTtlMaskExpr = isNull ? null : norm;
                state.TtlMaskEmittedForCurrentDraw = !isNull;
                ops.Add(new TtlParamOp(Dx12ModService.SharedTtlMaskTexResourceName, norm));
                ops.Add(new TtlParamOp(Dx12ModService.SharedTtlHasMaskVarName, isNull ? "0" : "1"));
            }
            return;
        }

        if (lhs.Equals(@"Resource\TTL\CutoutTex", StringComparison.OrdinalIgnoreCase))
        {
            state.BodyUsesTtl = ctx.UseSharedCoreFallbackResources;
            if (ctx.UseSharedCoreFallbackResources && !string.IsNullOrEmpty(rhs))
            {
                AddResourceRefs(rhs, ctx.ReferencedResources);
                var isNull = rhs.Equals("null", StringComparison.OrdinalIgnoreCase);
                var norm = isNull || rhs.StartsWith("ref ", StringComparison.OrdinalIgnoreCase) || rhs.StartsWith("copy", StringComparison.OrdinalIgnoreCase)
                    ? rhs
                    : $"ref {rhs}";
                ops.Add(new TtlParamOp(Dx12ModService.SharedTtlCutoutTexResourceName, norm));
                ops.Add(new TtlParamOp(Dx12ModService.SharedTtlHasCutoutVarName, isNull ? "0" : "1"));
            }
            return;
        }

        // 2. TTL parameter variables (`mask_channel = -1` / `mask_invert = -1` MUST be suppressed!).
        var ttlAlphaMatch = TtlAlphaVarRegex.Match(lhs);
        if (ttlAlphaMatch.Success)
        {
            state.BodyUsesTtl = ctx.UseSharedCoreFallbackResources;
            if (ctx.UseSharedCoreFallbackResources && !string.IsNullOrEmpty(rhs))
            {
                var paramName = ttlAlphaMatch.Groups[1].Value.ToLowerInvariant();
                if (paramName == "mask_channel" && rhs != "-1")
                {
                    state.CurTtlChannelExpr = rhs;
                }
                else if (paramName == "mask_invert" && rhs != "-1")
                {
                    state.CurTtlInvertExpr = rhs;
                }

                var targetVar = paramName switch
                {
                    "enabled" => Dx12ModService.SharedTtlEnabledVarName,
                    "alpha" => Dx12ModService.SharedTtlAlphaVarName,
                    "mask_channel" => rhs == "-1" ? null : Dx12ModService.SharedTtlMaskChannelVarName,
                    "mask_invert" => rhs == "-1" ? null : Dx12ModService.SharedTtlMaskInvertVarName,
                    "split_sheer" => Dx12ModService.SharedTtlSplitSheerVarName,
                    "v" => Dx12ModService.SharedTtlVVarName,
                    "mask_discard_threshold" => Dx12ModService.SharedTtlThresholdVarName,
                    _ => null
                };
                if (targetVar is not null)
                {
                    ops.Add(new TtlParamOp(targetVar, rhs));
                }
            }
            return;
        }

        var ttlArgMatch = TtlArgVarRegex.Match(lhs);
        if (ttlArgMatch.Success && int.TryParse(rhs, out var ttlVal))
        {
            state.BodyUsesTtl = ctx.UseSharedCoreFallbackResources;
            switch (ttlArgMatch.Groups[1].Value.ToLowerInvariant())
            {
                case "_1": state.TtlArg1 = ttlVal; break;
                case "_2": state.TtlArg2 = ttlVal; break;
                case "_3": state.TtlArg3 = ttlVal; break;
                case "use_auto_draw": state.TtlUseAutoDraw = ttlVal != 0; break;
            }
            return;
        }

        if (lhs.StartsWith(@"$\TTL\", StringComparison.OrdinalIgnoreCase)
            || lhs.StartsWith(@"Resource\TTL\", StringComparison.OrdinalIgnoreCase))
        {
            state.BodyUsesTtl = ctx.UseSharedCoreFallbackResources;
            return;
        }

        // 2b. IA slot (`ib` / `vb1`) save/restore brackets (`ResourceSave = ref ib|vb1` ... `ib|vb1 = ref ResourceSave` ... `ResourceSave = null`).
        // In DX12 runtime, `ResourceSave = ref ib|vb1` executes `DX12CopyCustomCompute(Index|Vertex)Buffer(..., boundAllocation=nullptr)`,
        // which fails `DX12ResolveBufferResourceByGpuVa` on mod-owned upload buffers and leaves the backup null.
        // Replace with mod-side alias tracking (`Resource_V4_CurIb` / `Resource_V4_CurVb1`) updated at depth 0.
        if (Is3dMode(ctx.Mode)
            && lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
            && !lhs.StartsWith(@"Resource\", StringComparison.OrdinalIgnoreCase))
        {
            if (assign.Modifier == IniBindModifier.Ref && cleanRhs.Equals("ib", StringComparison.OrdinalIgnoreCase))
            {
                state.SavedIbAliasStack.Push(lhs);
                state.EliminatedIaBackupResources.Add(lhs);
                return;
            }
            if (assign.Modifier == IniBindModifier.Ref && cleanRhs.Equals("vb1", StringComparison.OrdinalIgnoreCase))
            {
                state.SavedVb1AliasStack.Push(lhs);
                state.EliminatedIaBackupResources.Add(lhs);
                return;
            }
            if (cleanRhs.Equals("null", StringComparison.OrdinalIgnoreCase)
                && state.EliminatedIaBackupResources.Contains(lhs))
            {
                return;
            }
        }

        // 3. `ib` / `vb0` / `vb1` / `vb2` renaming (`vb0` mirrors `vb3` for TAA/MotionVector).
        if (lhs.Equals("ib", StringComparison.OrdinalIgnoreCase))
        {
            if (state.SavedIbAliasStack.Count > 0
                && cleanRhs.Equals(state.SavedIbAliasStack.Peek(), StringComparison.OrdinalIgnoreCase))
            {
                state.SavedIbAliasStack.Pop();
                ops.Add(new ResourceBindOp("ib", "ref Resource_V4_CurIb"));
                return;
            }
            if (ctx.IbRenameMap is not null && ctx.IbRenameMap.TryGetValue(cleanRhs, out var dstIb))
            {
                ops.Add(new ResourceBindOp("ib", dstIb, ctx.ConditionalIbPrependedOps, TrackAsCurrent: state.SavedIbAliasStack.Count == 0));
                if (ctx.AppendDrawAutoAfterConditionalIb)
                {
                    state.FlushPendingConditionalAutoDraw(ops);
                    state.PendingConditionalAutoDraw = true;
                    state.PendingConditionalAutoDrawDepth = depth;
                }
            }
            else if (ctx.IbRenameMap is null
                     && ctx.Mode == DrawLoweringMode.Helper3D
                     && (cleanRhs.Equals("null", StringComparison.OrdinalIgnoreCase)
                         || (ctx.KnownResourceNames is not null && ctx.KnownResourceNames.Contains(cleanRhs))))
            {
                ops.Add(new ResourceBindOp("ib", cleanRhs, TrackAsCurrent: state.SavedIbAliasStack.Count == 0));
                if (!cleanRhs.Equals("null", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.ReferencedResources.Add(cleanRhs);
                }
            }
            return;
        }

        if (lhs.Equals("vb0", StringComparison.OrdinalIgnoreCase))
        {
            if (ctx.Vb0RenameMap is not null && ctx.Vb0RenameMap.TryGetValue(cleanRhs, out var dstVb0))
            {
                ops.Add(new ResourceBindOp("vb0", dstVb0));
                ops.Add(new ResourceBindOp("vb3", dstVb0));
            }
            return;
        }

        if (lhs.Equals("vb1", StringComparison.OrdinalIgnoreCase))
        {
            if (state.SavedVb1AliasStack.Count > 0
                && cleanRhs.Equals(state.SavedVb1AliasStack.Peek(), StringComparison.OrdinalIgnoreCase))
            {
                state.SavedVb1AliasStack.Pop();
                ops.Add(new ResourceBindOp("vb1", "ref Resource_V4_CurVb1"));
                return;
            }
            if (ctx.Vb1RenameMap is not null && ctx.Vb1RenameMap.TryGetValue(cleanRhs, out var dstVb1))
            {
                ops.Add(new ResourceBindOp("vb1", dstVb1, TrackAsCurrent: state.SavedVb1AliasStack.Count == 0));
            }
            return;
        }

        if (lhs.Equals("vb2", StringComparison.OrdinalIgnoreCase))
        {
            if (ctx.Vb2RenameMap is not null && ctx.Vb2RenameMap.TryGetValue(cleanRhs, out var dstVb2))
            {
                ops.Add(new ResourceBindOp("vb2", dstVb2));
            }
            return;
        }

        // 4. Drop DX11 header / routing directives (and stray `this =` in Draw3D — only valid in texture overrides).
        if (HeaderDropKeyRegex.IsMatch(lhs)
            || (ctx.Mode == DrawLoweringMode.Draw3D && lhs.Equals("this", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        // 5. RabbitFX FXMap (ps-t18) / GlowMap (ps-t17) / params.
        // Skip routing literal ps-t17/ps-t18 when the RHS is a captured save/restore backup buffer
        // (e.g. ModSmith `Resource* = ref ps-t17/18` restore helpers).
        if (TryLowerRabbitFxAssignment(lhs, rhs, cleanRhs, ctx, ops))
        {
            return;
        }

        if (TryLowerKatMatcapFxAssignment(lhs, rhs, cleanRhs, ctx, ops))
        {
            return;
        }

        if (ExternalLibraryAdapter.ShouldDropExternalStatementLine(rawLine, rawLine, preserveStandardRabbitFxPbrSlots: true))
        {
            return;
        }

        var neutValue = ExternalLibraryAdapter.NeutralizeStrippedExternalVarsInExpression(rhs);
        var neutClean = assign.Modifier == IniBindModifier.Direct ? neutValue.Trim() : cleanRhs;

        // 6. Illegal copy-blocked resources (unless preserved for CBV-patch compute).
        if (assign.Modifier == IniBindModifier.Copy
            && lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
            && ctx.CopyBlockedResources is not null
            && ctx.CopyBlockedResources.Contains(lhs)
            && ctx.PreservedCbPatchResources?.Contains(lhs) != true)
        {
            return;
        }

        // 7. 3D draw `#Pool*` & `(vs|ps)-cbN` stripping (preserving `preservedCbPatchResources`).
        if (Is3dMode(ctx.Mode))
        {
            if (rhs.Contains("#Pool", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (CbRegisterRegex.IsMatch(lhs))
            {
                if (ctx.PreservedCbPatchResources is not null && ctx.PreservedCbPatchResources.Contains(cleanRhs))
                {
                    ctx.ReferencedResources.Add(cleanRhs);
                    var cbValue = neutValue.Contains("unless_null", StringComparison.OrdinalIgnoreCase)
                        ? neutValue
                        : $"{neutValue} unless_null";
                    ops.Add(new AssignOp(phase, lhs, cbValue));
                }
                return;
            }

            if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                && CbRegisterRegex.IsMatch(cleanRhs))
            {
                if (ctx.PreservedCbPatchResources is not null && ctx.PreservedCbPatchResources.Contains(lhs))
                {
                    ctx.ReferencedResources.Add(lhs);
                    ops.Add(new AssignOp(phase, lhs, neutValue));
                }
                return;
            }
        }

        // 8. 2D UI high-slot save/clear stripping.
        if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
            && assign.Modifier == IniBindModifier.Ref)
        {
            var uiSlotM = SavedUiSlotRefRegex.Match(cleanRhs);
            if (uiSlotM.Success
                && int.TryParse(uiSlotM.Groups[1].Value, out var savedSlot)
                && savedSlot >= 50
                && (!Is3dMode(ctx.Mode) || ctx.UiSavedSlotResources?.Contains(lhs) == true))
            {
                return;
            }
        }
        if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
            && cleanRhs.Equals("null", StringComparison.OrdinalIgnoreCase)
            && ctx.UiSavedSlotResources?.Contains(lhs) == true)
        {
            return;
        }

        // 9. Semantic `Resource\ZZMI\*` / `Resource\RabbitFX\(Diffuse|NormalMap|LightMap|MaterialMap)` slots.
        var zzmiMatch = ZzmiSlotTargetRegex.Match(lhs);
        if (zzmiMatch.Success)
        {
            EmitSemanticTextureBinding(zzmiMatch.Groups[1].Value, neutClean, ctx, state, ops, pureTexNullAsPsSlot: false);
            return;
        }

        if (lhs.StartsWith(@"Resource\ZZMI\", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // 10. XXMI v1.8.8 `ps-t[Filter*]` slots.
        var filterMatch = PsFilterTargetRegex.Match(lhs);
        if (filterMatch.Success)
        {
            if (Dx11IniSyntax.TryInferSemanticFromFilterName(filterMatch.Groups[1].Value.Trim(), out var semanticKind))
            {
                EmitSemanticTextureBinding(semanticKind, neutClean, ctx, state, ops, pureTexNullAsPsSlot: false);
            }
            return;
        }

        // 11. Direct `ps-tN = ...` slots.
        var psMatch = PsSlotTargetRegex.Match(lhs);
        if (psMatch.Success)
        {
            var slotNum = int.Parse(psMatch.Groups[1].Value);
            EmitDirectPsSlotBinding(slotNum, neutClean, phase, ctx, state, ops, isPureOrSibling: false);
            return;
        }

        // 12. Missing compute SRV `cs-tN = missing` -> `null`.
        if (CsSrvTargetRegex.IsMatch(lhs)
            && cleanRhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
            && ctx.KnownResourceNames is not null
            && !ctx.KnownResourceNames.Contains(cleanRhs))
        {
            ops.Add(new ResourceBindOp(lhs, "null"));
            return;
        }

        AddResourceRefs(neutValue, ctx.ReferencedResources);
        if (ctx.UseSharedCoreFallbackResources && neutValue.Contains(@"Resource\TTL\", StringComparison.OrdinalIgnoreCase))
        {
            neutValue = Regex.Replace(neutValue, @"Resource\\TTL\\TransparencyTex\b", Dx12ModService.SharedTtlMaskTexResourceName, RegexOptions.IgnoreCase);
            neutValue = Regex.Replace(neutValue, @"Resource\\TTL\\CutoutTex\b", Dx12ModService.SharedTtlCutoutTexResourceName, RegexOptions.IgnoreCase);
        }

        ops.Add(new AssignOp(phase, lhs, neutValue));
    }

    private static void LowerRawOrUnknown(string rawText, DrawLoweringContext ctx, List<LoweredDrawOp> ops)
    {
        var trimmed = rawText.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(';'))
        {
            return;
        }

        if (!trimmed.Contains('=') && DecorativeSeparatorRegex.IsMatch(trimmed))
        {
            return;
        }

        if (ctx.Mode == DrawLoweringMode.SiblingTexture)
        {
            return;
        }

        if (Dx11IniSyntax.TtlDirectiveRegex.IsMatch(trimmed))
        {
            return;
        }

        var neut = ExternalLibraryAdapter.NeutralizeStrippedExternalVarsInExpression(trimmed);
        AddResourceRefs(neut, ctx.ReferencedResources);
        ops.Add(new RawPassthroughOp(neut));
    }

    // --- Unified Texture Binding Helpers ---

    private static void EmitThisSlotBinding(
        string rawResName,
        DrawLoweringContext ctx,
        LoweringState state,
        List<LoweredDrawOp> ops,
        bool isSiblingMode)
    {
        var semanticKind = string.IsNullOrWhiteSpace(ctx.TargetSlotOverride)
            ? "Diffuse"
            : ctx.TargetSlotOverride!;
        var resName = MapZzmiBuiltinResource(rawResName, ctx.UseSharedCoreFallbackResources);
        var isNull = resName.Equals("null", StringComparison.OrdinalIgnoreCase);

        if (isNull)
        {
            // Parity: SiblingTexture emits `Resource\PB\* = null` under shared-core;
            // PureTexture emits `ps-tN = null` (verified by CharacterProfileSyncTests.cs:287).
            if (isSiblingMode && ctx.UseSharedCoreFallbackResources && TryMapSemanticToPbSlotResource(semanticKind, out var pbNull))
            {
                state.StagePbSlot(pbNull, null, ops);
            }
            else
            {
                var slot = Dx11IniSyntax.ResolveTextureSlot(semanticKind, ctx.SlotMap);
                var slotNum = ParsePsSlotNumber(slot);
                ops.Add(new LegacyTextureSlotOp(LoweredDrawPhase.Normal, slotNum, "null"));
            }
            return;
        }

        if (ctx.KnownResourceNames is not null
            && resName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
            && !IsPbBuiltinTextureResource(resName)
            && !ctx.KnownResourceNames.Contains(resName))
        {
            return;
        }

        ctx.ReferencedResources.Add(resName);
        if (ctx.UseSharedCoreFallbackResources && TryMapSemanticToPbSlotResource(semanticKind, out var pbSlot))
        {
            state.StagePbSlot(pbSlot, resName, ops);
        }
        else
        {
            var slot = Dx11IniSyntax.ResolveTextureSlot(semanticKind, ctx.SlotMap);
            var slotNum = ParsePsSlotNumber(slot);
            ops.Add(new LegacyTextureSlotOp(LoweredDrawPhase.Normal, slotNum, resName));
        }
    }

    private static void EmitSemanticTextureBinding(
        string semanticKind,
        string rawResName,
        DrawLoweringContext ctx,
        LoweringState state,
        List<LoweredDrawOp> ops,
        bool pureTexNullAsPsSlot)
    {
        if (ctx.SkipPbSlots is not null && ctx.SkipPbSlots.Contains(semanticKind))
        {
            return;
        }

        var resName = MapZzmiBuiltinResource(rawResName, ctx.UseSharedCoreFallbackResources);
        var isNull = resName.Equals("null", StringComparison.OrdinalIgnoreCase);

        if (!isNull
            && ctx.KnownResourceNames is not null
            && resName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
            && !IsPbBuiltinTextureResource(resName)
            && !ctx.KnownResourceNames.Contains(resName))
        {
            return;
        }

        if (!isNull)
        {
            ctx.ReferencedResources.Add(resName);
        }

        var slot = Dx11IniSyntax.ResolveTextureSlot(semanticKind, ctx.SlotMap);
        var slotNum = ParsePsSlotNumber(slot);

        if (isNull && pureTexNullAsPsSlot)
        {
            ops.Add(new LegacyTextureSlotOp(LoweredDrawPhase.Normal, slotNum, "null"));
            return;
        }

        if (ctx.UseSharedCoreFallbackResources && TryMapSemanticToPbSlotResource(semanticKind, out var pbSlot))
        {
            state.StagePbSlot(pbSlot, isNull ? null : resName, ops);
            return;
        }

        if (ctx.UseFaceOutlineRouting && slotNum == 3)
        {
            ops.Add(new IfChainOp(
            [
                new LoweredIfBranch(
                    "ps == 3",
                    new IniBinaryExpr("==", new IniIdentifierExpr("ps"), new IniNumberLiteralExpr(3, "3")),
                    [new LegacyTextureSlotOp(LoweredDrawPhase.Normal, 3, resName)]),
                new LoweredIfBranch(
                    "ps == 4",
                    new IniBinaryExpr("==", new IniIdentifierExpr("ps"), new IniNumberLiteralExpr(4, "4")),
                    [new LegacyTextureSlotOp(LoweredDrawPhase.Normal, 2, resName)])
            ]));
        }
        else if (Is3dMode(ctx.Mode))
        {
            ops.Add(new LegacyTextureSlotOp(LoweredDrawPhase.Normal, slotNum, resName, GuardNonOutline: true));
        }
        else
        {
            ops.Add(new LegacyTextureSlotOp(LoweredDrawPhase.Normal, slotNum, resName));
        }
    }

    private static void EmitDirectPsSlotBinding(
        int slotNum,
        string rawResName,
        LoweredDrawPhase phase,
        DrawLoweringContext ctx,
        LoweringState state,
        List<LoweredDrawOp> ops,
        bool isPureOrSibling)
    {
        if (!isPureOrSibling && Is3dMode(ctx.Mode) && slotNum is >= 16 and < 50)
        {
            return;
        }

        var resName = MapZzmiBuiltinResource(rawResName, ctx.UseSharedCoreFallbackResources);
        var isNull = resName.Equals("null", StringComparison.OrdinalIgnoreCase);

        if (!isPureOrSibling && slotNum >= 50 && ctx.UiSavedSlotResources is not null && ctx.UiSavedSlotResources.Contains(resName))
        {
            ops.Add(new LegacyTextureSlotOp(phase, slotNum, "null"));
            return;
        }

        if (isNull && isPureOrSibling)
        {
            if (ctx.Mode == DrawLoweringMode.SiblingTexture
                && ctx.UseSharedCoreFallbackResources
                && TryMapPsSlotNumToPbResource(slotNum, out var sibPbNull))
            {
                state.StagePbSlot(sibPbNull, null, ops);
            }
            else
            {
                ops.Add(new LegacyTextureSlotOp(phase, slotNum, "null"));
            }
            return;
        }

        if (resName.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
        {
            if (ctx.KnownResourceNames is not null
                && !IsPbBuiltinTextureResource(resName)
                && !ctx.KnownResourceNames.Contains(resName))
            {
                if (!isPureOrSibling && slotNum >= 50)
                {
                    ops.Add(new LegacyTextureSlotOp(phase, slotNum, "null"));
                }
                return;
            }
            ctx.ReferencedResources.Add(resName);
        }

        if (!isPureOrSibling
            && Is3dMode(ctx.Mode)
            && slotNum is 7 or 8
            && ctx.MatCapArrayResourceNames is not null
            && ctx.MatCapArrayResourceNames.Contains(resName))
        {
            ops.Add(new AssignOp(phase, $"ps-t{slotNum}", $"ref {resName}"));
            return;
        }

        if (!isPureOrSibling
            && Is3dMode(ctx.Mode)
            && ctx.SavedRawPsSlotResources is not null
            && ctx.SavedRawPsSlotResources.TryGetValue(resName, out var savedSlot)
            && savedSlot == slotNum)
        {
            ops.Add(new AssignOp(phase, $"ps-t{slotNum}", $"ref {resName}"));
            return;
        }

        if (ctx.UseSharedCoreFallbackResources
            && phase == LoweredDrawPhase.Normal
            && TryMapPsSlotNumToPbResource(slotNum, out var pbSlot)
            && (isPureOrSibling || Is3dMode(ctx.Mode)))
        {
            state.StagePbSlot(pbSlot, isNull ? null : resName, ops);
            return;
        }

        if (!isPureOrSibling && Is3dMode(ctx.Mode) && slotNum is >= 3 and <= 7)
        {
            ops.Add(new LegacyTextureSlotOp(phase, slotNum, resName, GuardNonOutline: true));
        }
        else if (!isPureOrSibling && Is3dMode(ctx.Mode) && slotNum is >= 8 and <= 15)
        {
            ops.Add(new LegacyTextureSlotOp(phase, slotNum, resName, GuardNonOutline: true, GuardWidthPositive: true));
        }
        else
        {
            ops.Add(new LegacyTextureSlotOp(phase, slotNum, resName));
        }
    }

    private static void EmitTtlDrawInvocation(
        DrawLoweringContext ctx,
        LoweringState state,
        List<LoweredDrawOp> ops)
    {
        state.BodyUsesTtl = ctx.UseSharedCoreFallbackResources;
        if (ctx.UseSharedCoreFallbackResources && state.PersistentTtlMaskExpr is not null)
        {
            if (!state.TtlMaskEmittedForCurrentDraw)
            {
                ops.Add(new TtlParamOp(Dx12ModService.SharedTtlMaskTexResourceName, state.PersistentTtlMaskExpr));
                ops.Add(new TtlParamOp(Dx12ModService.SharedTtlHasMaskVarName, "1"));
            }
            state.ActiveTtlMaskKey ??= state.PersistentTtlMaskExpr;
        }

        if (ctx.UseSharedCoreFallbackResources && state.ActiveTtlMaskKey is not null)
        {
            var sameMask = state.PrevTtlMaskKey is not null
                && string.Equals(state.ActiveTtlMaskKey, state.PrevTtlMaskKey, StringComparison.OrdinalIgnoreCase);
            if (state.CurTtlChannelExpr is null && sameMask && state.PrevTtlChannelExpr is not null)
            {
                ops.Add(new TtlParamOp(Dx12ModService.SharedTtlMaskChannelVarName, state.PrevTtlChannelExpr));
            }
            if (state.CurTtlInvertExpr is null && sameMask && state.PrevTtlInvertExpr is not null)
            {
                ops.Add(new TtlParamOp(Dx12ModService.SharedTtlMaskInvertVarName, state.PrevTtlInvertExpr));
            }
            state.PrevTtlMaskKey = state.ActiveTtlMaskKey;
            state.PrevTtlChannelExpr = state.CurTtlChannelExpr ?? (sameMask ? state.PrevTtlChannelExpr : "0");
            state.PrevTtlInvertExpr = state.CurTtlInvertExpr ?? (sameMask ? state.PrevTtlInvertExpr : "0");
        }
        else
        {
            state.PrevTtlMaskKey = null;
            state.PrevTtlChannelExpr = null;
            state.PrevTtlInvertExpr = null;
        }

        state.RecordTextureScope(ctx.ScopePrefix, "TTLDraw");

        if (state.TtlArg1 is > 0)
        {
            var key = (state.TtlArg1.Value, state.TtlArg2 ?? 0, state.TtlArg3 ?? 0);
            var (fc, fs, fb) = ctx.DrawRemap is not null && ctx.DrawRemap.TryGetValue(key, out var mapped)
                ? mapped
                : key;
            ops.Add(ctx.UseSharedCoreFallbackResources
                ? new TtlDrawOp(fc, fs, fb, IsAuto: false)
                : new DrawIndexedOp(fc, fs, fb));
        }
        else if (state.TtlUseAutoDraw)
        {
            ops.Add(ctx.UseSharedCoreFallbackResources
                ? new TtlDrawOp(null, null, null, IsAuto: true)
                : new DrawIndexedOp(null));
        }
        else if (state.TtlArg1 is null)
        {
            ops.Add(ctx.UseSharedCoreFallbackResources
                ? new TtlDrawOp(null, state.TtlArg2, state.TtlArg3, IsAuto: false)
                : new DrawIndexedOp(null));
        }

        state.ResetTtlPerDrawState();
    }

    private static void EmitDrawOrRfx(
        DrawLoweringContext ctx,
        List<LoweredDrawOp> ops,
        int? count,
        int start = 0,
        int baseVertex = 0)
    {
        if (ctx.UseSharedCoreFallbackResources && ctx.EnableRabbitFxRouting)
        {
            ops.Add(new RfxDrawOp(count, start, baseVertex));
        }
        else if (ctx.UseSharedCoreFallbackResources && ctx.EnableKatMatcapFxRouting)
        {
            ops.Add(new KmcDrawOp(count, start, baseVertex));
        }
        else
        {
            ops.Add(new DrawIndexedOp(count, start, baseVertex));
        }
    }

    // --- State Machine ---

    private sealed class LoweringState
    {
        private readonly DrawLoweringContext _ctx;
        private readonly Dictionary<string, string> _stagedPbSlots = new(StringComparer.OrdinalIgnoreCase);
        private int _scopeCounter;

        public LoweringState(DrawLoweringContext ctx)
        {
            _ctx = ctx;
            HasPendingPbSlots = ctx.InitialHasPendingPbSlots;
        }

        public bool HasPendingPbSlots { get; set; }
        public bool HasFlushedPbSlotsOnce { get; set; }
        public bool BodyUsesTtl { get; set; }
        public bool PendingConditionalAutoDraw { get; set; }
        public int PendingConditionalAutoDrawDepth { get; set; } = -1;

        public int? TtlArg1 { get; set; }
        public int? TtlArg2 { get; set; }
        public int? TtlArg3 { get; set; }
        public bool TtlUseAutoDraw { get; set; }
        public string? ActiveTtlMaskKey { get; set; }
        public string? PersistentTtlMaskExpr { get; set; }
        public bool TtlMaskEmittedForCurrentDraw { get; set; }
        public string? PrevTtlMaskKey { get; set; }
        public string? PrevTtlChannelExpr { get; set; }
        public string? PrevTtlInvertExpr { get; set; }
        public string? CurTtlChannelExpr { get; set; }
        public string? CurTtlInvertExpr { get; set; }
        public Stack<string> SavedIbAliasStack { get; } = new();
        public Stack<string> SavedVb1AliasStack { get; } = new();
        public HashSet<string> EliminatedIaBackupResources { get; } = new(StringComparer.OrdinalIgnoreCase);

        public readonly record struct BranchSnapshot(
            string? PersistentTtlMaskExpr,
            bool TtlMaskEmittedForCurrentDraw,
            bool HasPendingPbSlots,
            int SavedIbDepth,
            int SavedVb1Depth);

        public BranchSnapshot CaptureBranchSnapshot() =>
            new(PersistentTtlMaskExpr, TtlMaskEmittedForCurrentDraw, HasPendingPbSlots, SavedIbAliasStack.Count, SavedVb1AliasStack.Count);

        public void RestoreBranchSnapshot(BranchSnapshot snap)
        {
            PersistentTtlMaskExpr = snap.PersistentTtlMaskExpr;
            TtlMaskEmittedForCurrentDraw = snap.TtlMaskEmittedForCurrentDraw;
            HasPendingPbSlots = snap.HasPendingPbSlots;
            while (SavedIbAliasStack.Count > snap.SavedIbDepth) SavedIbAliasStack.Pop();
            while (SavedVb1AliasStack.Count > snap.SavedVb1Depth) SavedVb1AliasStack.Pop();
        }

        public void StagePbSlot(string pbSlotResource, string? targetRes, List<LoweredDrawOp> ops)
        {
            _stagedPbSlots[pbSlotResource] = targetRes ?? "null";
            ops.Add(new PbTextureSlotOp(pbSlotResource, targetRes));
            if (_ctx.PbBakeShadowBySlot is not null
                && _ctx.PbBakeShadowBySlot.TryGetValue(pbSlotResource, out var shadowRes))
            {
                ops.Add(new AssignOp(
                    LoweredDrawPhase.Normal,
                    shadowRes,
                    string.IsNullOrWhiteSpace(targetRes) ? "null" : $"ref {targetRes}"));
            }
            HasPendingPbSlots = true;
        }

        public void FlushPendingPbSlots(List<LoweredDrawOp> ops, LoweredDrawPhase phase)
        {
            if (_ctx.UseSharedCoreFallbackResources && HasPendingPbSlots)
            {
                RecordTextureScope(_ctx.ScopePrefix, "SetTextures");
                ops.Add(new SetTexturesFlushOp(phase, ToCensorHint(_ctx.HasCensorSlotOffset)));
                HasPendingPbSlots = false;
                if (PendingConditionalAutoDrawDepth < 0)
                {
                    HasFlushedPbSlotsOnce = true;
                }
            }
        }

        public void FlushPendingConditionalAutoDraw(List<LoweredDrawOp> ops)
        {
            if (!PendingConditionalAutoDraw) return;
            FlushPendingPbSlots(ops, LoweredDrawPhase.Normal);
            EmitDrawOrRfx(_ctx, ops, null);
            PendingConditionalAutoDraw = false;
            PendingConditionalAutoDrawDepth = -1;
        }

        public void RecordTextureScope(string? prefix, string reason)
        {
            if (_ctx.ScopeRecorder is null || _stagedPbSlots.Count == 0) return;
            _scopeCounter++;
            var bindings = _stagedPbSlots
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => (kv.Key, kv.Value))
                .ToList();
            _ctx.ScopeRecorder.Add(new TextureScopeBinding(
                $"{prefix ?? "sec"}#{_scopeCounter}:{reason}",
                bindings));
        }

        public void ResetTtlArgs()
        {
            TtlArg1 = null;
            TtlArg2 = null;
            TtlArg3 = null;
            TtlUseAutoDraw = false;
        }

        public void ResetTtlPerDrawState()
        {
            ResetTtlArgs();
            ActiveTtlMaskKey = null;
            TtlMaskEmittedForCurrentDraw = false;
            CurTtlChannelExpr = null;
            CurTtlInvertExpr = null;
        }
    }

    // --- Analysis & Utility Helpers ---

    private static bool Is3dMode(DrawLoweringMode mode) =>
        mode is DrawLoweringMode.Draw3D or DrawLoweringMode.Helper3D;

    private static LoweredDrawPhase MapPhase(IniStmtPhase phase) => phase switch
    {
        IniStmtPhase.Pre => LoweredDrawPhase.Pre,
        IniStmtPhase.Post => LoweredDrawPhase.Post,
        _ => LoweredDrawPhase.Normal
    };

    private static string FormatPhasePrefix(IniStmtPhase phase) => phase switch
    {
        IniStmtPhase.Pre => "pre ",
        IniStmtPhase.Post => "post ",
        _ => string.Empty
    };

    private static string GetDrawMatchKey(CharacterPartProfile part) =>
        !string.IsNullOrWhiteSpace(part.Dx12IbHash) ? part.Dx12IbHash : part.PartId;

    private static HashSet<string> BuildKnownResourceNames(V4CompiledPlan plan)
    {
        static bool IsMissingFileResource(ModExecutionGraph meg, string name) =>
            meg.Resources.TryGetValue(name, out var node)
            && node.Section.RawPayloadBody is null
            && node.Properties.ContainsKey("filename")
            && string.IsNullOrEmpty(node.ResolvedVfsPath);

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in plan.Graph.Resources.Keys)
        {
            if (!IsMissingFileResource(plan.Graph, name))
            {
                set.Add(name);
            }
        }
        foreach (var r in plan.LiveResourceNames)
        {
            if (!IsMissingFileResource(plan.Graph, r))
            {
                set.Add(r);
            }
        }
        foreach (var r in plan.Graph.RetainedExtraResourceNames) set.Add(r);
        return set;
    }

    private static HashSet<string> BuildCopyBlockedResources(ModExecutionGraph meg)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, node) in meg.Resources)
        {
            if (node.ResolvedVfsPath is not null) continue;
            if (meg.PreservedCbPatchAliases.Contains(name)) continue;
            var hasFormat = node.Properties.TryGetValue("format", out var fmt);
            var isRw = node.Properties.TryGetValue("type", out var typ)
                && typ.StartsWith("RW", StringComparison.OrdinalIgnoreCase);
            if (!hasFormat && !isRw && !node.Properties.ContainsKey("filename"))
            {
                set.Add(name);
            }
            else if (hasFormat && fmt!.Contains("R32", StringComparison.OrdinalIgnoreCase) && !isRw)
            {
                set.Add(name);
            }
        }
        return set;
    }

    private static HashSet<string> BuildCapturedAuxPsSlotResources(
        ModExecutionGraph meg,
        HashSet<string> copyBlockedResources)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                foreach (var st in EnumerateAllStmts(sec.Statements))
                {
                    if (st is not IniAssignmentStmt a) continue;
                    var rhs = a.RightRawValue.Trim();
                    if (Regex.IsMatch(rhs, @"^ref[ \t]+ps-t1[78]\b", RegexOptions.IgnoreCase))
                    {
                        var lhs = a.LeftTarget.Trim();
                        if (copyBlockedResources.Contains(lhs))
                        {
                            result.Add(lhs);
                        }
                    }
                }
            }
        }
        return result;
    }

    private static Dictionary<string, int> BuildSavedRawPsSlotResources(ModExecutionGraph meg)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                foreach (var st in EnumerateAllStmts(sec.Statements))
                {
                    if (st is not IniAssignmentStmt a) continue;
                    var lhs = a.LeftTarget.Trim();
                    if (!lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                        || lhs.Contains('\\'))
                    {
                        continue;
                    }

                    var rhs = a.RightRawValue.Trim();
                    var m = Regex.Match(rhs, @"^ref[ \t]+ps-t(\d+)\b", RegexOptions.IgnoreCase);
                    if (!m.Success || !int.TryParse(m.Groups[1].Value, out var slotNum) || slotNum is < 0 or > 15)
                    {
                        continue;
                    }

                    if (result.TryGetValue(lhs, out var existing))
                    {
                        if (existing != slotNum)
                        {
                            ambiguous.Add(lhs);
                        }
                    }
                    else
                    {
                        result[lhs] = slotNum;
                    }
                }
            }
        }
        foreach (var key in ambiguous)
        {
            result.Remove(key);
        }
        return result;
    }

    private static HashSet<string> BuildUiSavedSlotResources(
        ModExecutionGraph meg,
        HashSet<string> copyBlockedResources)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                foreach (var stmt in EnumerateAllStmts(sec.Statements))
                {
                    if (stmt is IniAssignmentStmt a
                        && a.Modifier == IniBindModifier.Ref
                        && a.LeftTarget.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                    {
                        var m = SavedUiSlotRefRegex.Match((a.CleanTargetExpr ?? a.RightRawValue).Trim());
                        if (m.Success
                            && int.TryParse(m.Groups[1].Value, out var slot)
                            && slot >= 50
                            && copyBlockedResources.Contains(a.LeftTarget.Trim()))
                        {
                            result.Add(a.LeftTarget.Trim());
                        }
                    }
                }
            }
        }
        return result;
    }

    private static Dictionary<string, IReadOnlyList<IniStmtNode>> BuildCallableStatementsMap(ModExecutionGraph meg)
    {
        var map = new Dictionary<string, IReadOnlyList<IniStmtNode>>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in meg.Documents)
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

    private static (
        HashSet<string> PbSlotSettingCmdLists,
        HashSet<string> DrawingCmdLists,
        HashSet<string> TtlDrawingHelpers,
        HashSet<string> TtlNeedsCallerMaskHelpers)
        AnalyzeHelperCommandLists(
            IReadOnlyDictionary<string, IReadOnlyList<IniStmtNode>> callables,
            IReadOnlySet<string> drawOnly3dCmdLists)
    {
        var pbSlotSetters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var drawers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ttlDrawers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ttlNeedsMask = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        bool HasTtlDrawTransitively(IReadOnlyList<IniStmtNode> stmts, HashSet<string>? visited = null)
        {
            visited ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in EnumerateAllStmts(stmts))
            {
                if (s is IniRunStmt r)
                {
                    var tgt = r.TargetSection.Trim();
                    if (TtlDrawRunTargetRegex.IsMatch(tgt)) return true;
                    if (visited.Add(tgt) && callables.TryGetValue(tgt, out var cb) && HasTtlDrawTransitively(cb, visited))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        bool StagesPbSlot(string name, IReadOnlyList<IniStmtNode> stmts) =>
            EnumerateAllStmts(stmts).OfType<IniAssignmentStmt>().Any(a =>
            {
                var lhs = a.LeftTarget.Trim();
                return ZzmiSlotTargetRegex.IsMatch(lhs)
                       || PsFilterTargetRegex.IsMatch(lhs)
                       || (drawOnly3dCmdLists.Contains(name)
                           && Regex.IsMatch(lhs, @"^ps-t[3-6]$", RegexOptions.IgnoreCase));
            });

        // Only an unconditional top-level SetTextures call guarantees every branch flushes staged PB slots
        // (e.g. `if CommandListSlotFix !== null ... run = CommandList\ZZMI\SetTextures else ps-t3 = ref ... endif`
        // leaves Resource\PB\* pending on the else branch when CommandListSlotFix is absent in DX12).
        bool FlushesSetTextures(IReadOnlyList<IniStmtNode> stmts) =>
            stmts.OfType<IniRunStmt>().Any(r =>
                ZzmiSetTexturesRunTargetRegex.IsMatch(r.TargetSection.Trim())
                || r.TargetSection.Trim().Equals(Dx12ModService.SharedSetTexturesCommandListName, StringComparison.OrdinalIgnoreCase));

        bool SetsTtlMask(IReadOnlyList<IniStmtNode> stmts) =>
            EnumerateAllStmts(stmts).OfType<IniAssignmentStmt>().Any(a =>
                a.LeftTarget.Trim().Equals(@"Resource\TTL\TransparencyTex", StringComparison.OrdinalIgnoreCase));

        foreach (var (name, stmts) in callables)
        {
            if (name.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)
                && StagesPbSlot(name, stmts)
                && !FlushesSetTextures(stmts))
            {
                pbSlotSetters.Add(name);
            }
            if (HasTransitiveDrawCallAst(stmts, callables))
            {
                drawers.Add(name);
            }
            if (HasTtlDrawTransitively(stmts))
            {
                ttlDrawers.Add(name);
                if (!SetsTtlMask(stmts))
                {
                    ttlNeedsMask.Add(name);
                }
            }
        }

        // Transitive propagation of pbSlotSetters.
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var (name, stmts) in callables)
            {
                if (!name.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase)
                    || pbSlotSetters.Contains(name)
                    || FlushesSetTextures(stmts))
                {
                    continue;
                }
                foreach (var r in EnumerateAllStmts(stmts).OfType<IniRunStmt>())
                {
                    if (pbSlotSetters.Contains(r.TargetSection.Trim()))
                    {
                        pbSlotSetters.Add(name);
                        changed = true;
                        break;
                    }
                }
            }
        }

        return (pbSlotSetters, drawers, ttlDrawers, ttlNeedsMask);
    }

    private static (HashSet<string> Face, HashSet<string> NonFace, HashSet<string> Rfx, HashSet<string> Kmc, HashSet<string> Ui)
        ClassifyHelperCallers(
            V4CompiledPlan plan,
            IReadOnlyDictionary<string, IReadOnlyList<IniStmtNode>> callables)
    {
        var face = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nonFace = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rfx = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var kmc = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ui = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Walk(IReadOnlyList<IniStmtNode> stmts, HashSet<string> dst, HashSet<string> visited)
        {
            foreach (var r in EnumerateAllStmts(stmts).OfType<IniRunStmt>())
            {
                var tgt = r.TargetSection.Trim();
                if (!dst.Add(tgt)) continue;
                if (visited.Add(tgt) && callables.TryGetValue(tgt, out var body))
                {
                    Walk(body, dst, visited);
                }
            }
        }

        foreach (var dp in plan.DrawPlans)
        {
            var effStmts = CrossPartBorrowPass.GetEffectiveStatements(dp);
            var isFace = dp.TargetPart.PartId.Equals("Face", StringComparison.OrdinalIgnoreCase);
            Walk(effStmts, isFace ? face : nonFace, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            if (BodyUsesRabbitFxTransitively(effStmts, callables))
            {
                Walk(effStmts, rfx, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            }
            if (BodyUsesKatMatcapFxTransitively(effStmts, callables))
            {
                Walk(effStmts, kmc, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            }
        }
        foreach (var sec in plan.PresentSections)
        {
            Walk(sec.Statements, ui, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }
        foreach (var sec in plan.KeySections)
        {
            Walk(sec.Statements, ui, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }

        return (face, nonFace, rfx, kmc, ui);
    }

    private static Dictionary<string, string> BuildIbRenameMap(
        CompiledDrawPlan dp,
        IbDrawInfo draw,
        HashSet<string> knownResources)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (dp.GeometryMerge?.DistinctIbResources is { Count: > 0 } distinct)
        {
            foreach (var ib in distinct)
            {
                if (knownResources.Contains(ib))
                {
                    map[ib] = ib;
                }
            }
        }
        if (!string.IsNullOrEmpty(draw.IndexResource) && knownResources.Contains(draw.IndexResource))
        {
            map.TryAdd(draw.IndexResource, draw.IndexResource);
        }
        return map;
    }

    private static Dictionary<string, string>? BuildVbRenameMap(
        IReadOnlyDictionary<string, string>? aliasToPreSkinKey)
    {
        if (aliasToPreSkinKey is null || aliasToPreSkinKey.Count == 0)
        {
            return null;
        }
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (alias, key) in aliasToPreSkinKey)
        {
            var safe = Regex.Replace(key, @"[^A-Za-z0-9_]", "_");
            map[alias] = $"Resource_{safe}_SkinnedOut";
        }
        return map;
    }

    private static Dictionary<string, string>? BuildVb1RenameMap(IReadOnlyList<AuxVb1Plan>? auxVb1)
    {
        if (auxVb1 is null || auxVb1.Count == 0) return null;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in auxVb1)
        {
            map[a.SourceResourceName] = a.OutputResourceName;
        }
        return map;
    }

    private static Dictionary<string, string>? BuildKnownBlendRenameMap(V4CompiledPlan plan)
    {
        Dictionary<string, string>? map = null;
        foreach (var dp in plan.DrawPlans)
        {
            var vg = dp.VbGroup;
            if (vg is null) continue;
            if (!string.IsNullOrWhiteSpace(vg.BlendResource))
            {
                map ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                map[vg.BlendResource] = vg.BlendResource;
            }
            foreach (var v in vg.Variants)
            {
                if (!string.IsNullOrWhiteSpace(v.BlendResource))
                {
                    map ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    map[v.BlendResource] = v.BlendResource;
                }
            }
        }
        return map;
    }

    private static DrawLoweringContext CreateSubContext(
        DrawLoweringMode mode,
        Dictionary<string, string>? slotMap,
        IReadOnlySet<string> knownResources,
        IReadOnlySet<string> strippedSections,
        IReadOnlySet<string> copyBlockedResources,
        IReadOnlySet<string> uiSavedSlotResources,
        IReadOnlySet<string> preservedCbPatch,
        bool useSharedCoreFallbackResources,
        string? targetSlotOverride,
        HashSet<string> referencedResources,
        HashSet<string> referencedCustomShaders,
        bool? hasCensorSlotOffset = null,
        bool enableRabbitFxRouting = false,
        IReadOnlySet<string>? definedCallables = null,
        HashSet<string>? droppedUndefinedCallables = null) => new(
            Mode: mode,
            SlotMap: slotMap,
            DrawRemap: null,
            LineDrawRemap: null,
            IbRenameMap: null,
            Vb0RenameMap: null,
            Vb1RenameMap: null,
            Vb2RenameMap: null,
            KnownResourceNames: knownResources,
            StrippedSections: strippedSections,
            CopyBlockedResources: copyBlockedResources,
            UiSavedSlotResources: uiSavedSlotResources,
            PreservedCbPatchResources: preservedCbPatch,
            PbSlotSettingCmdLists: null,
            DrawingCmdLists: null,
            TtlDrawingHelpers: null,
            TtlNeedsCallerMaskHelpers: null,
            ConditionalIbPrependedOps: null,
            AppendDrawAutoAfterConditionalIb: false,
            IbWrapperHasDrawAuto: false,
            UseFaceOutlineRouting: false,
            UseSharedCoreFallbackResources: useSharedCoreFallbackResources,
            EnableRabbitFxRouting: enableRabbitFxRouting,
            IsTopLevelDrawOverride: false,
            InitialHasPendingPbSlots: false,
            TargetSlotOverride: targetSlotOverride,
            ReferencedResources: referencedResources,
            ReferencedCustomShaders: referencedCustomShaders,
            HasCensorSlotOffset: hasCensorSlotOffset,
            DefinedCallables: definedCallables,
            DroppedUndefinedCallables: droppedUndefinedCallables);

    private static bool IsKnownCallableTarget(string target, IReadOnlySet<string> definedCallables)
    {
        if (definedCallables.Contains(target))
        {
            return true;
        }
        if (target.StartsWith(@"CommandList\PB\", StringComparison.OrdinalIgnoreCase)
            || target.Equals("CommandListSkinTexture", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith("BuiltInCommandList", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith("CommandList_V4_", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith("CustomShader_V4_", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (target.StartsWith(@"CommandList\", StringComparison.OrdinalIgnoreCase))
        {
            var slash = target.LastIndexOf('\\');
            if (slash >= 0 && slash + 1 < target.Length
                && definedCallables.Contains("CommandList" + target[(slash + 1)..]))
            {
                return true;
            }
        }
        return false;
    }

    private static int? ToCensorHint(bool? hasCensorSlotOffset) =>
        hasCensorSlotOffset is { } b ? (b ? 1 : 0) : null;

    private static IReadOnlyList<IniStmtNode> ParseSyntheticBody(string sectionName, string body, string sourceIni)
    {
        if (string.IsNullOrWhiteSpace(body)) return [];
        var doc = IniParser.Parse($"[{sectionName}]\n{body}\n", sourceIni);
        return doc.Sections.Count > 0 ? doc.Sections[0].Statements : [];
    }

    private static IReadOnlyList<(string SlotKind, string RawBody, string? Dx11TexHash)> ResolveAndNormalizeSiblingTextures(
        V4CompiledPlan plan,
        IbDrawInfo draw,
        CharacterPartProfile part,
        IReadOnlyList<(string SlotKind, string RawBody, string? Dx11TexHash)> siblings)
    {
        var list = siblings.ToList();
        var ddsConfirmed = new bool[list.Count];
        var changed = false;

        // Priority 1: Sample DDS coarse-block RGB distributions when a (LightMap, MaterialMap) pair exists.
        // Physical pixel evidence takes precedence over auto-learned KnownDx11TextureHashes, because
        // local learned-dx11.json can itself have recorded author-swapped legacy XXMI section names.
        var lmIndices = new List<int>();
        var mmIndices = new List<int>();
        for (var i = 0; i < list.Count; i++)
        {
            var resolvedSlot = Dx11IniSyntax.ResolveTextureSlot(list[i].SlotKind, part.TextureSlotMap);
            if (list[i].SlotKind.Equals("LightMap", StringComparison.OrdinalIgnoreCase)
                || resolvedSlot.Equals("ps-t5", StringComparison.OrdinalIgnoreCase))
            {
                lmIndices.Add(i);
            }
            else if (list[i].SlotKind.Equals("MaterialMap", StringComparison.OrdinalIgnoreCase)
                || resolvedSlot.Equals("ps-t6", StringComparison.OrdinalIgnoreCase))
            {
                mmIndices.Add(i);
            }
        }

        if (lmIndices.Count == 1 && mmIndices.Count == 1)
        {
            var lmIdx = lmIndices[0];
            var mmIdx = mmIndices[0];
            if (TryExtractSingleThisResourceName(list[lmIdx].RawBody, out var lmResName)
                && TryExtractSingleThisResourceName(list[mmIdx].RawBody, out var mmResName)
                && !lmResName.Equals(mmResName, StringComparison.OrdinalIgnoreCase)
                && TrySampleResourceDdsStats(plan.Graph, lmResName, out var lmStats)
                && TrySampleResourceDdsStats(plan.Graph, mmResName, out var mmStats))
            {
                if (DdsChannelSampler.LooksSwappedLightMapAndMaterialMap(lmStats, mmStats))
                {
                    list[lmIdx] = ("MaterialMap", list[lmIdx].RawBody, list[lmIdx].Dx11TexHash);
                    list[mmIdx] = ("LightMap", list[mmIdx].RawBody, list[mmIdx].Dx11TexHash);
                    ddsConfirmed[lmIdx] = true;
                    ddsConfirmed[mmIdx] = true;
                    changed = true;
                    plan.Graph.Diagnostics.AddInfo(
                        "V4_SWAPPED_LIGHTMAP_MATERIALMAP_AUTOFIXED",
                        "DrawLoweringPass",
                        draw.SectionName,
                        $"检测到旧版 XXMI 贴图段 [{draw.SectionName}] 的 LightMap({lmResName}) 与 MaterialMap({mmResName}) 命名互反，已按通道特征自动纠偏互换。");
                }
                else if (DdsChannelSampler.LooksSwappedLightMapAndMaterialMap(mmStats, lmStats))
                {
                    // Physically confirmed in canonical order; prevent poisoned auto-learn hashes from flipping it.
                    ddsConfirmed[lmIdx] = true;
                    ddsConfirmed[mmIdx] = true;
                }
            }
        }

        // Priority 2: Fallback to KnownDx11TextureHashes when DDS sampling was inconclusive or only one map is present.
        if (part.KnownDx11TextureHashes is { Count: > 0 })
        {
            part.KnownDx11TextureHashes.TryGetValue("ps-t5", out var lmHashes);
            part.KnownDx11TextureHashes.TryGetValue("ps-t6", out var mmHashes);
            for (var i = 0; i < list.Count; i++)
            {
                if (ddsConfirmed[i]) continue;
                var (kind, body, texHash) = list[i];
                if (string.IsNullOrWhiteSpace(texHash)) continue;
                if (!kind.Equals("LightMap", StringComparison.OrdinalIgnoreCase)
                    && !kind.Equals("MaterialMap", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var isKnownLm = lmHashes?.Any(h => h.Equals(texHash, StringComparison.OrdinalIgnoreCase)) == true;
                var isKnownMm = mmHashes?.Any(h => h.Equals(texHash, StringComparison.OrdinalIgnoreCase)) == true;
                if (isKnownLm && !isKnownMm && !kind.Equals("LightMap", StringComparison.OrdinalIgnoreCase))
                {
                    list[i] = ("LightMap", body, texHash);
                    changed = true;
                }
                else if (isKnownMm && !isKnownLm && !kind.Equals("MaterialMap", StringComparison.OrdinalIgnoreCase))
                {
                    list[i] = ("MaterialMap", body, texHash);
                    changed = true;
                }
            }
        }

        // Write normalized slot kinds back onto the draw IR so downstream auto-learn records corrected ps-t5/ps-t6 hashes.
        if (changed && draw.SiblingTextures is not null && draw.SiblingTextures.Count == list.Count)
        {
            for (var i = 0; i < list.Count; i++)
            {
                draw.SiblingTextures[i] = list[i];
            }
        }

        return list;
    }

    private static readonly Regex SiblingThisAssignRegex = new(
        @"^this[ \t]*=[ \t]*(?:ref[ \t]+)?([^\s;]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static bool TryExtractSingleThisResourceName(string rawBody, out string resourceName)
    {
        resourceName = string.Empty;
        string? found = null;
        foreach (var rawLine in rawBody.Split(['\r', '\n']))
        {
            var t = rawLine.Split(';')[0].Trim();
            if (string.IsNullOrEmpty(t)) continue;
            var m = SiblingThisAssignRegex.Match(t);
            if (!m.Success) continue;
            var candidate = m.Groups[1].Value.Trim();
            if (candidate.Equals("null", StringComparison.OrdinalIgnoreCase)) continue;
            if (found is not null && !found.Equals(candidate, StringComparison.OrdinalIgnoreCase))
            {
                return false; // multi-variant conditional texture: do not guess
            }
            found = candidate;
        }
        if (string.IsNullOrWhiteSpace(found)) return false;
        resourceName = found;
        return true;
    }

    private static bool TrySampleResourceDdsStats(
        ModExecutionGraph meg,
        string resourceName,
        out DdsRgbChannelStats stats)
    {
        stats = default;
        if (!meg.Resources.TryGetValue(resourceName, out var node)
            || string.IsNullOrWhiteSpace(node.ResolvedVfsPath)
            || !node.ResolvedVfsPath.EndsWith(".dds", StringComparison.OrdinalIgnoreCase)
            || !meg.Vfs.HasBytes(node.ResolvedVfsPath))
        {
            return false;
        }
        return DdsChannelSampler.TrySampleRgbStats(meg.Vfs.ReadBytes(node.ResolvedVfsPath), out stats);
    }

    private static HashSet<string> CollectPreFirstDrawBoundPsSlots(
        IReadOnlyList<IniStmtNode> stmts,
        Dictionary<string, string>? slotMap,
        IReadOnlyDictionary<string, IReadOnlyList<IniStmtNode>> callables)
    {
        var bound = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static void RecordSlot(IniAssignmentStmt a, Dictionary<string, string>? map, HashSet<string> target)
        {
            var lhs = a.LeftTarget.Trim();
            var zzmi = ZzmiSlotTargetRegex.Match(lhs);
            if (zzmi.Success)
            {
                target.Add(Dx11IniSyntax.ResolveTextureSlot(zzmi.Groups[1].Value, map));
                return;
            }
            var filt = PsFilterTargetRegex.Match(lhs);
            if (filt.Success && Dx11IniSyntax.TryInferSemanticFromFilterName(filt.Groups[1].Value.Trim(), out var sem))
            {
                target.Add(Dx11IniSyntax.ResolveTextureSlot(sem, map));
                return;
            }
            var ps = PsSlotTargetRegex.Match(lhs);
            if (ps.Success)
            {
                target.Add($"ps-t{ps.Groups[1].Value}");
            }
        }

        static bool IsNonZeroDraw(IniDrawStmt d)
        {
            if (d.IsAuto) return true;
            if (d.ParsedIndexedArgs is { } parsed && int.TryParse(parsed.Count.Trim(), out var count))
            {
                return count > 0;
            }
            var raw = d.ArgumentsRaw.Trim();
            if (raw.StartsWith("0,", StringComparison.Ordinal) || raw.Equals("0", StringComparison.Ordinal))
            {
                return false;
            }
            return true;
        }

        bool ScanBlock(IReadOnlyList<IniStmtNode> block, HashSet<string> outBound)
        {
            foreach (var stmt in block)
            {
                switch (stmt)
                {
                    case IniAssignmentStmt a:
                        RecordSlot(a, slotMap, outBound);
                        break;
                    case IniDrawStmt d:
                        if (IsNonZeroDraw(d))
                        {
                            return true;
                        }
                        break;
                    case IniRunStmt r:
                        var tgt = r.TargetSection.Trim();
                        if (TtlDrawRunTargetRegex.IsMatch(tgt)
                            || tgt.Equals(Dx12ModService.SharedTtlDrawCommandListName, StringComparison.OrdinalIgnoreCase)
                            || tgt.Equals(Dx12ModService.SharedRfxDrawCommandListName, StringComparison.OrdinalIgnoreCase)
                            || (callables.TryGetValue(tgt, out var cb) && HasTransitiveDrawCallAst(cb, callables)))
                        {
                            return true;
                        }
                        break;
                    case IniIfChainStmt ic:
                        var anyBranchDrew = false;
                        var hasElse = ic.Branches.Any(b => b.ConditionRaw is null);
                        HashSet<string>? definiteBranchSlots = null;
                        foreach (var br in ic.Branches)
                        {
                            var branchBound = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            if (ScanBlock(br.Body, branchBound))
                            {
                                anyBranchDrew = true;
                            }
                            if (hasElse)
                            {
                                if (definiteBranchSlots is null)
                                {
                                    definiteBranchSlots = branchBound;
                                }
                                else
                                {
                                    definiteBranchSlots.IntersectWith(branchBound);
                                }
                            }
                        }
                        if (definiteBranchSlots is { Count: > 0 })
                        {
                            outBound.UnionWith(definiteBranchSlots);
                        }
                        if (anyBranchDrew)
                        {
                            return true;
                        }
                        break;
                }
            }
            return false;
        }

        ScanBlock(stmts, bound);
        return bound;
    }

    private static bool TryLowerRabbitFxAssignment(
        string lhs,
        string rhs,
        string cleanRhs,
        DrawLoweringContext ctx,
        List<LoweredDrawOp> ops)
    {
        if (!ctx.EnableRabbitFxRouting || !ctx.UseSharedCoreFallbackResources)
        {
            return false;
        }

        var isCapturedAuxBackup = ctx.CapturedAuxPsSlotResources is not null
                                  && ctx.CapturedAuxPsSlotResources.Contains(cleanRhs);
        if (lhs.Equals(@"Resource\RabbitFX\FXMap", StringComparison.OrdinalIgnoreCase)
            || (lhs.Equals("ps-t18", StringComparison.OrdinalIgnoreCase) && !isCapturedAuxBackup))
        {
            if (cleanRhs.Equals("null", StringComparison.OrdinalIgnoreCase))
            {
                ops.Add(new RfxParamOp(Dx12ModService.SharedRfxPendingMaskResourceName, "null"));
                ops.Add(new RfxParamOp(Dx12ModService.SharedRfxPendingHasFxVarName, "0"));
            }
            else if (ctx.KnownResourceNames is null || ctx.KnownResourceNames.Contains(cleanRhs))
            {
                ctx.ReferencedResources.Add(cleanRhs);
                ops.Add(new RfxParamOp(Dx12ModService.SharedRfxPendingMaskResourceName, $"ref {cleanRhs}"));
                ops.Add(new RfxParamOp(Dx12ModService.SharedRfxPendingHasFxVarName, "1"));
            }
            return true;
        }

        if (lhs.Equals(@"Resource\RabbitFX\GlowMap", StringComparison.OrdinalIgnoreCase)
            || (lhs.Equals("ps-t17", StringComparison.OrdinalIgnoreCase) && !isCapturedAuxBackup))
        {
            if (cleanRhs.Equals("null", StringComparison.OrdinalIgnoreCase))
            {
                ops.Add(new RfxParamOp(Dx12ModService.SharedRfxPendingGlowResourceName, "null"));
                ops.Add(new RfxParamOp(Dx12ModService.SharedRfxPendingHasGlowVarName, "0"));
            }
            else if (ctx.KnownResourceNames is null || ctx.KnownResourceNames.Contains(cleanRhs))
            {
                ctx.ReferencedResources.Add(cleanRhs);
                ops.Add(new RfxParamOp(Dx12ModService.SharedRfxPendingGlowResourceName, $"ref {cleanRhs}"));
                ops.Add(new RfxParamOp(Dx12ModService.SharedRfxPendingHasGlowVarName, "1"));
            }
            return true;
        }

        var rfxPm = RfxParamVarRegex.Match(lhs);
        if (rfxPm.Success)
        {
            var paramVal = ExternalLibraryAdapter.NeutralizeStrippedExternalVarsInExpression(rhs);
            if (!string.IsNullOrEmpty(paramVal))
            {
                var dstVar = rfxPm.Groups[1].Value.ToLowerInvariant() switch
                {
                    "brightness" => Dx12ModService.SharedRfxPendingBrightnessVarName,
                    "interpolate" => Dx12ModService.SharedRfxPendingInterpolateVarName,
                    "h" => Dx12ModService.SharedRfxPendingHVarName,
                    "s" => Dx12ModService.SharedRfxPendingSVarName,
                    "v" => Dx12ModService.SharedRfxPendingVVarName,
                    _ => null
                };
                if (dstVar is not null)
                {
                    ops.Add(new RfxParamOp(dstVar, paramVal));
                }
            }
            return true;
        }

        return false;
    }

    private static bool TryLowerKatMatcapFxAssignment(
        string lhs,
        string rhs,
        string cleanRhs,
        DrawLoweringContext ctx,
        List<LoweredDrawOp> ops)
    {
        if (!ctx.EnableKatMatcapFxRouting || !ctx.UseSharedCoreFallbackResources)
        {
            return false;
        }

        var kmcTexTarget = lhs.ToLowerInvariant() switch
        {
            "ps-t125" => Dx12ModService.SharedKmcMc1ResourceName,
            "ps-t126" => Dx12ModService.SharedKmcMask1ResourceName,
            "ps-t124" => Dx12ModService.SharedKmcMc2ResourceName,
            "ps-t127" => Dx12ModService.SharedKmcMask2ResourceName,
            "ps-t122" => Dx12ModService.SharedKmcMc3ResourceName,
            "ps-t123" => Dx12ModService.SharedKmcMask3ResourceName,
            _ => null
        };
        if (kmcTexTarget is not null)
        {
            if (cleanRhs.Equals("null", StringComparison.OrdinalIgnoreCase))
            {
                ops.Add(new KmcParamOp(kmcTexTarget, "null"));
            }
            else if (ctx.KnownResourceNames is null || ctx.KnownResourceNames.Contains(cleanRhs))
            {
                ctx.ReferencedResources.Add(cleanRhs);
                ops.Add(new KmcParamOp(kmcTexTarget, $"ref {cleanRhs}"));
            }
            return true;
        }

        var kmcPm = KmcParamVarRegex.Match(lhs);
        if (kmcPm.Success)
        {
            var layer = kmcPm.Groups[1].Value;
            var prop = kmcPm.Groups[2].Value.ToLowerInvariant();
            var paramVal = ExternalLibraryAdapter.NeutralizeStrippedExternalVarsInExpression(rhs);
            if (!string.IsNullOrEmpty(paramVal))
            {
                var dstVar = (layer, prop) switch
                {
                    ("1", "blend") => Dx12ModService.SharedKmcBlend1VarName,
                    ("1", "opacity") => Dx12ModService.SharedKmcOp1VarName,
                    ("1", "strength") => Dx12ModService.SharedKmcStr1VarName,
                    ("1", "mask_opacity") => Dx12ModService.SharedKmcMaskOp1VarName,
                    ("2", "blend") => Dx12ModService.SharedKmcBlend2VarName,
                    ("2", "opacity") => Dx12ModService.SharedKmcOp2VarName,
                    ("2", "strength") => Dx12ModService.SharedKmcStr2VarName,
                    ("2", "mask_opacity") => Dx12ModService.SharedKmcMaskOp2VarName,
                    ("3", "blend") => Dx12ModService.SharedKmcBlend3VarName,
                    ("3", "opacity") => Dx12ModService.SharedKmcOp3VarName,
                    ("3", "strength") => Dx12ModService.SharedKmcStr3VarName,
                    ("3", "mask_opacity") => Dx12ModService.SharedKmcMaskOp3VarName,
                    _ => null
                };
                if (dstVar is not null)
                {
                    ops.Add(new KmcParamOp(dstVar, paramVal));
                }
            }
            return true;
        }

        return false;
    }

    private static bool BodyUsesKatMatcapFxTransitively(
        IReadOnlyList<IniStmtNode> stmts,
        IReadOnlyDictionary<string, IReadOnlyList<IniStmtNode>> callables,
        HashSet<string>? visited = null)
    {
        visited ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in EnumerateAllStmts(stmts))
        {
            if (s is IniRunStmt r)
            {
                var tgt = r.TargetSection.Trim();
                if (KmcSetParamsTargetRegex.IsMatch(tgt) || KmcClearTargetRegex.IsMatch(tgt))
                {
                    return true;
                }
                if (visited.Add(tgt) && callables.TryGetValue(tgt, out var cb) && BodyUsesKatMatcapFxTransitively(cb, callables, visited))
                {
                    return true;
                }
            }
            else if (s is IniAssignmentStmt a && KmcParamVarRegex.IsMatch(a.LeftTarget.Trim()))
            {
                return true;
            }
        }
        return false;
    }

    private static bool ContainsRfxOp(IReadOnlyList<LoweredDrawOp> ops)
    {
        foreach (var op in ops)
        {
            if (op is RfxParamOp or RfxRunOp or RfxDrawOp)
            {
                return true;
            }
            if (op is IfChainOp ic && ic.Branches.Any(b => ContainsRfxOp(b.Body)))
            {
                return true;
            }
        }
        return false;
    }

    private static HashSet<string> CollectBoundPsSlots(
        IReadOnlyList<IniStmtNode> stmts,
        Dictionary<string, string>? slotMap)
    {
        var bound = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in EnumerateAllStmts(stmts).OfType<IniAssignmentStmt>())
        {
            var lhs = a.LeftTarget.Trim();
            var zzmi = ZzmiSlotTargetRegex.Match(lhs);
            if (zzmi.Success)
            {
                bound.Add(Dx11IniSyntax.ResolveTextureSlot(zzmi.Groups[1].Value, slotMap));
                continue;
            }
            var filt = PsFilterTargetRegex.Match(lhs);
            if (filt.Success && Dx11IniSyntax.TryInferSemanticFromFilterName(filt.Groups[1].Value.Trim(), out var sem))
            {
                bound.Add(Dx11IniSyntax.ResolveTextureSlot(sem, slotMap));
                continue;
            }
            var ps = PsSlotTargetRegex.Match(lhs);
            if (ps.Success)
            {
                bound.Add($"ps-t{ps.Groups[1].Value}");
            }
        }
        return bound;
    }

    private static bool HasTransitivePsSlotBinding(
        IReadOnlyList<IniStmtNode> stmts,
        string targetSlot,
        IReadOnlyDictionary<string, IReadOnlyList<IniStmtNode>> callables,
        Dictionary<string, string>? slotMap,
        HashSet<string>? visited = null)
    {
        if (CollectBoundPsSlots(stmts, slotMap).Contains(targetSlot)) return true;
        visited ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in EnumerateAllStmts(stmts).OfType<IniRunStmt>())
        {
            var callee = r.TargetSection.Trim();
            if (visited.Add(callee) && callables.TryGetValue(callee, out var cb))
            {
                if (HasTransitivePsSlotBinding(cb, targetSlot, callables, slotMap, visited)) return true;
            }
        }
        return false;
    }

    private static bool BodyUsesRabbitFxTransitively(
        IReadOnlyList<IniStmtNode> stmts,
        IReadOnlyDictionary<string, IReadOnlyList<IniStmtNode>> callables,
        HashSet<string>? visited = null)
    {
        visited ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in EnumerateAllStmts(stmts))
        {
            if (s is IniRunStmt r)
            {
                var tgt = r.TargetSection.Trim();
                if (RfxRunTargetRegex.IsMatch(tgt)) return true;
                if (visited.Add(tgt) && callables.TryGetValue(tgt, out var cb) && BodyUsesRabbitFxTransitively(cb, callables, visited))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool HasTransitiveDrawCallAst(
        IReadOnlyList<IniStmtNode> stmts,
        IReadOnlyDictionary<string, IReadOnlyList<IniStmtNode>> callables,
        HashSet<string>? visited = null)
    {
        visited ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in EnumerateAllStmts(stmts))
        {
            switch (s)
            {
                case IniDrawStmt:
                    return true;
                case IniRunStmt r:
                    var tgt = r.TargetSection.Trim();
                    if (TtlDrawRunTargetRegex.IsMatch(tgt)
                        || tgt.Equals(Dx12ModService.SharedTtlDrawCommandListName, StringComparison.OrdinalIgnoreCase)
                        || tgt.Equals(Dx12ModService.SharedRfxDrawCommandListName, StringComparison.OrdinalIgnoreCase)
                        || tgt.Equals(Dx12ModService.SharedKmcDrawCommandListName, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                    if (visited.Add(tgt) && callables.TryGetValue(tgt, out var cb) && HasTransitiveDrawCallAst(cb, callables, visited))
                    {
                        return true;
                    }
                    break;
            }
        }
        return false;
    }

    private static bool HasTransitiveDrawCallInOps(
        IReadOnlyList<LoweredDrawOp> ops,
        IReadOnlyDictionary<string, IReadOnlyList<IniStmtNode>> callables)
    {
        foreach (var op in EnumerateAllOps(ops))
        {
            switch (op)
            {
                case DrawIndexedOp or TtlDrawOp or RfxDrawOp or KmcDrawOp:
                    return true;
                case RunOp r:
                    if (callables.TryGetValue(r.TargetSection, out var cb) && HasTransitiveDrawCallAst(cb, callables))
                    {
                        return true;
                    }
                    break;
            }
        }
        return false;
    }

    private static bool ContainsAnyDrawOrTtlOrPbSlot(
        IReadOnlyList<IniStmtNode> stmts,
        IReadOnlyDictionary<string, IReadOnlyList<IniStmtNode>> callables)
    {
        if (HasTransitiveDrawCallAst(stmts, callables)) return true;
        foreach (var s in EnumerateAllStmts(stmts))
        {
            if (s is IniAssignmentStmt a)
            {
                var lhs = a.LeftTarget.Trim();
                if (ZzmiSlotTargetRegex.IsMatch(lhs)
                    || PsFilterTargetRegex.IsMatch(lhs)
                    || lhs.StartsWith(@"Resource\TTL\", StringComparison.OrdinalIgnoreCase)
                    || lhs.StartsWith(@"$\TTL\", StringComparison.OrdinalIgnoreCase)
                    || lhs.StartsWith(@"Resource\RabbitFX\", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool BranchDrawsBeforePbSlotWrite(
        IReadOnlyList<IniStmtNode> stmts,
        IReadOnlySet<string>? drawingCmdLists)
    {
        foreach (var s in stmts)
        {
            switch (s)
            {
                case IniAssignmentStmt a:
                    var lhs = a.LeftTarget.Trim();
                    if (ZzmiSlotTargetRegex.IsMatch(lhs) || PsFilterTargetRegex.IsMatch(lhs))
                    {
                        return false;
                    }
                    if (lhs.Equals("ib", StringComparison.OrdinalIgnoreCase)
                        && !(a.CleanTargetExpr ?? a.RightRawValue).Trim().Equals("null", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                    break;
                case IniDrawStmt:
                    return true;
                case IniRunStmt r:
                    var tgt = r.TargetSection.Trim();
                    if (TtlDrawRunTargetRegex.IsMatch(tgt)
                        || RfxRunTargetRegex.IsMatch(tgt)
                        || (drawingCmdLists is not null && drawingCmdLists.Contains(tgt)))
                    {
                        return true;
                    }
                    break;
                case IniIfChainStmt ic:
                    if (ic.Branches.Any(b => BranchDrawsBeforePbSlotWrite(b.Body, drawingCmdLists)))
                    {
                        return true;
                    }
                    break;
            }
        }
        return false;
    }

    private static bool ContainsPbTextureSlotOp(IReadOnlyList<LoweredDrawOp> ops) =>
        EnumerateAllOps(ops).Any(o => o is PbTextureSlotOp);

    private static string? GetTopLevelSlotDedupKey(LoweredDrawOp op) => op switch
    {
        PbTextureSlotOp pb => $"pb:{pb.PbSlotResource}:{pb.TargetResourceRef ?? "null"}",
        LegacyTextureSlotOp leg => $"ps:{leg.PsSlotNumber}:{leg.TargetResourceRef}",
        _ => null
    };

    private static bool TryRewriteDrawTypeComparison(IniBinaryExpr b, out IniExprNode result)
    {
        result = b;
        if (b.Left is IniIdentifierExpr id
            && DrawTypeIdentRegex.IsMatch(id.Identifier)
            && b.Right is IniNumberLiteralExpr num)
        {
            var intVal = (int)Math.Round(num.Value);
            if (Math.Abs(num.Value - intVal) < 1e-9)
            {
                if (b.Operator == "==" && intVal is 2 or 4)
                {
                    result = new IniNumberLiteralExpr(1, "1");
                    return true;
                }
                if (b.Operator == "!=" && intVal == 1)
                {
                    result = new IniNumberLiteralExpr(1, "1");
                    return true;
                }
                if (b.Operator == "==" && intVal == 1)
                {
                    result = new IniNumberLiteralExpr(0, "0");
                    return true;
                }
            }
        }
        return false;
    }

    private static bool IsConstOne(IniExprNode expr) =>
        expr is IniNumberLiteralExpr n && Math.Abs(n.Value - 1.0) < 1e-9;

    private static bool IsConstZero(IniExprNode expr) =>
        expr is IniNumberLiteralExpr n && Math.Abs(n.Value) < 1e-9;

    private static string MapZzmiBuiltinResource(string resName, bool useSharedCore)
    {
        if (resName.Equals(@"Resource\ZZMI\FlatNormalMap", StringComparison.OrdinalIgnoreCase))
            return useSharedCore ? Dx12ModService.SharedFlatNormalResourceName : "Resource_PB_FlatNormalMap";
        if (resName.Equals(@"Resource\ZZMI\EmptyGlowMap", StringComparison.OrdinalIgnoreCase))
            return useSharedCore ? Dx12ModService.SharedEmptyGlowResourceName : "Resource_PB_EmptyGlowMap";
        return resName;
    }

    internal static bool TryMapSemanticToPbSlotResource(string semanticKind, out string pbResource)
    {
        if (semanticKind.Equals("Diffuse", StringComparison.OrdinalIgnoreCase)
            || semanticKind.Equals("ps-t3", StringComparison.OrdinalIgnoreCase))
        {
            pbResource = Dx12ModService.SharedDiffuseResourceName;
            return true;
        }
        if (semanticKind.Equals("NormalMap", StringComparison.OrdinalIgnoreCase)
            || semanticKind.Equals("Normal", StringComparison.OrdinalIgnoreCase)
            || semanticKind.Equals("ps-t4", StringComparison.OrdinalIgnoreCase))
        {
            pbResource = Dx12ModService.SharedNormalMapResourceName;
            return true;
        }
        if (semanticKind.Equals("LightMap", StringComparison.OrdinalIgnoreCase)
            || semanticKind.Equals("Light", StringComparison.OrdinalIgnoreCase)
            || semanticKind.Equals("ps-t5", StringComparison.OrdinalIgnoreCase))
        {
            pbResource = Dx12ModService.SharedLightMapResourceName;
            return true;
        }
        if (semanticKind.Equals("MaterialMap", StringComparison.OrdinalIgnoreCase)
            || semanticKind.Equals("Material", StringComparison.OrdinalIgnoreCase)
            || semanticKind.Equals("ps-t6", StringComparison.OrdinalIgnoreCase))
        {
            pbResource = Dx12ModService.SharedMaterialMapResourceName;
            return true;
        }
        if (semanticKind.Equals("GlowMap", StringComparison.OrdinalIgnoreCase)
            || semanticKind.Equals("Glow", StringComparison.OrdinalIgnoreCase)
            || semanticKind.Equals("GlowGradient", StringComparison.OrdinalIgnoreCase)
            || semanticKind.StartsWith("WengineFx", StringComparison.OrdinalIgnoreCase)
            || semanticKind.Equals("ps-t7", StringComparison.OrdinalIgnoreCase))
        {
            pbResource = Dx12ModService.SharedGlowMapResourceName;
            return true;
        }
        pbResource = string.Empty;
        return false;
    }

    internal static bool TryMapPsSlotNumToPbResource(int slotNum, out string pbResource)
    {
        switch (slotNum)
        {
            case 3: pbResource = Dx12ModService.SharedDiffuseResourceName; return true;
            case 4: pbResource = Dx12ModService.SharedNormalMapResourceName; return true;
            case 5: pbResource = Dx12ModService.SharedLightMapResourceName; return true;
            case 6: pbResource = Dx12ModService.SharedMaterialMapResourceName; return true;
            case 7: pbResource = Dx12ModService.SharedGlowMapResourceName; return true;
            default: pbResource = string.Empty; return false;
        }
    }

    private static bool IsPbBuiltinTextureResource(string resName) =>
        resName.Equals("Resource_PB_FlatNormalMap", StringComparison.OrdinalIgnoreCase)
        || resName.Equals("Resource_PB_EmptyGlowMap", StringComparison.OrdinalIgnoreCase)
        || resName.Equals(Dx12ModService.SharedFlatNormalResourceName, StringComparison.OrdinalIgnoreCase)
        || resName.Equals(Dx12ModService.SharedEmptyGlowResourceName, StringComparison.OrdinalIgnoreCase)
        || resName.Equals(Dx12ModService.SharedDiffuseResourceName, StringComparison.OrdinalIgnoreCase)
        || resName.Equals(Dx12ModService.SharedNormalMapResourceName, StringComparison.OrdinalIgnoreCase)
        || resName.Equals(Dx12ModService.SharedLightMapResourceName, StringComparison.OrdinalIgnoreCase)
        || resName.Equals(Dx12ModService.SharedMaterialMapResourceName, StringComparison.OrdinalIgnoreCase)
        || resName.Equals(Dx12ModService.SharedGlowMapResourceName, StringComparison.OrdinalIgnoreCase);

    private static int ParsePsSlotNumber(string slotName)
    {
        var m = PsSlotTargetRegex.Match(slotName.Trim());
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : 3;
    }

    private static void AddResourceRefs(string? text, HashSet<string> target)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        foreach (Match rm in ResourceTokenRegex.Matches(text))
        {
            target.Add(rm.Groups[1].Value);
        }
    }

    private static void CollectRunTargetsFromOps(IReadOnlyList<LoweredDrawOp> ops, Queue<string> queue)
    {
        foreach (var op in EnumerateAllOps(ops))
        {
            if (op is RunOp r)
            {
                queue.Enqueue(r.TargetSection.Trim());
            }
        }
    }

    private static void CollectRunTargetsFromStmts(IReadOnlyList<IniStmtNode> stmts, Queue<string> queue)
    {
        foreach (var s in EnumerateAllStmts(stmts))
        {
            if (s is IniRunStmt r)
            {
                queue.Enqueue(r.TargetSection.Trim());
            }
        }
    }

    internal static IEnumerable<IniStmtNode> EnumerateAllStmts(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var s in stmts)
        {
            yield return s;
            if (s is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    foreach (var child in EnumerateAllStmts(br.Body))
                    {
                        yield return child;
                    }
                }
            }
        }
    }

    private static bool HasTopLevelHandlingSkip(IReadOnlyList<IniStmtNode> stmts) =>
        stmts.Any(s =>
            s is IniAssignmentStmt a
            && a.LeftTarget.Trim().Equals("handling", StringComparison.OrdinalIgnoreCase)
            && (a.CleanTargetExpr ?? a.RightRawValue).Trim().Equals("skip", StringComparison.OrdinalIgnoreCase));

    internal static IEnumerable<LoweredDrawOp> EnumerateAllOps(IReadOnlyList<LoweredDrawOp> ops)
    {
        foreach (var op in ops)
        {
            yield return op;
            if (op is IfChainOp ic)
            {
                foreach (var br in ic.Branches)
                {
                    foreach (var child in EnumerateAllOps(br.Body))
                    {
                        yield return child;
                    }
                }
            }
            else if (op is BorrowedSo0ScopeOp bs)
            {
                foreach (var child in EnumerateAllOps(bs.Body))
                {
                    yield return child;
                }
            }
        }
    }
}
