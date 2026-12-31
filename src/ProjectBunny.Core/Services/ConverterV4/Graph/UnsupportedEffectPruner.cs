using System.Text.RegularExpressions;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Contracts;
using ProjectBunny.Core.Services.ConverterV4.Reflection;

namespace ProjectBunny.Core.Services.ConverterV4.Graph;

/// <summary>
/// Graph Pass 1 &amp; 2:
/// 1) Lowers <see cref="ShaderRegexIntentMatcher"/> intents (TTL alpha cutout, native <c>ps-t7</c> MatCap <c>Texture2DArray</c>,
///    primary MRT bake routing) and <see cref="ZzzShaderContractCatalog"/> predicates (<c>$\SlotFix\is_*</c>).
/// 2) Prunes DX11-only / non-portable <c>CustomShader</c> pipelines (<c>GeometryStageEffect</c>, <c>GameCbCoupledEffect</c>,
///    <c>CompileFailed</c>, post-skin <c>copy vb0</c> physics, and GS-coupled <c>DynamicIbOrTopologyCompute</c> dissolve IBs).
/// 3) Folds dead dynamic-IB / stripped-CBV branches cleanly to their static mesh draw paths and clamps pruned transition timers.
/// </summary>
internal static class UnsupportedEffectPruner
{
    private static readonly Regex HighPsSrvSlotRegex = new(
        @"^ps-t(?<slot>\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GsRegisterSlotRegex = new(
        @"^gs-(?:t|cb|u)\d+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VsPsCbSlotRegex = new(
        @"^(?:vs|ps)-cb\d+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RtSlotRegex = new(
        @"^o(?:[0-7]|D)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PsUavSlotRegex = new(
        @"^ps-u\d+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static void Apply(ModExecutionGraph meg)
    {
        if (!meg.HasActiveInis || meg.AnyDx12)
        {
            return;
        }

        // --- Phase A: Analyze ShaderRegex intents & collect shadow filter literals / MatCap / Cutout rules ---
        var prunedShadowFilterLiterals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matCapHighSlotToNative = new Dictionary<int, int>();
        var cutoutMaskInfoBySlot = new Dictionary<int, ShaderRegexMaskSlotInfo>();
        var splitParamAlphaCompByBufferSlot = new Dictionary<int, int>();

        foreach (var intent in meg.ShaderRegexIntents)
        {
            switch (intent.Kind)
            {
                case ShaderRegexIntentKind.NativeDrawChainArm:
                    meg.Diagnostics.RecordRegexDecision(intent.BaseSectionName, intent.Kind, "PreservedNative", intent.Summary);
                    break;

                case ShaderRegexIntentKind.MatCapArrayOverride:
                    meg.RequiresCharColorFilterIndex1 = true;
                    // pb_core.ini guards 2D GlowMap replacements with `->array == 1 && width >= 64 && width == height`,
                    // so EmptyGlowMap never clobbers a Texture2DArray MatCap on ps-t7 and must stay enabled to clear combat W-Engine/Glow slots (ps-t7..t14).
                    if (intent.MatCapHighSlot is int highSlot && intent.TargetNativeMatCapSlot is int nativeSlot)
                    {
                        matCapHighSlotToNative[highSlot] = nativeSlot;
                    }
                    meg.Diagnostics.RecordRegexDecision(intent.BaseSectionName, intent.Kind, "LoweredToNativePsT7", intent.Summary);
                    meg.Diagnostics.AddInfo(
                        "V4_REGEX_MATCAP_LOWERED",
                        nameof(UnsupportedEffectPruner),
                        intent.BaseSectionName,
                        $"已将 DX11 ShaderRegex MatCap 数组贴图段 [{intent.BaseSectionName}] 自动降维映射为 DX12 原生 ps-t7 Direct-Draw 贴图槽位。");
                    break;

                case ShaderRegexIntentKind.AlphaCutoutDiscard:
                    meg.RequiresCharColorFilterIndex1 = true;
                    if (!string.IsNullOrWhiteSpace(intent.FilterIndexLiteral))
                    {
                        prunedShadowFilterLiterals.Add(intent.FilterIndexLiteral);
                    }
                    foreach (var ms in intent.CutoutMaskSlots)
                    {
                        if (cutoutMaskInfoBySlot.TryGetValue(ms.SlotNumber, out var prevMs))
                        {
                            cutoutMaskInfoBySlot[ms.SlotNumber] = prevMs with
                            {
                                SampleChannel = prevMs.IsSplitSheerMask ? prevMs.SampleChannel : ms.SampleChannel,
                                OpacityInvert = prevMs.IsSplitSheerMask ? prevMs.OpacityInvert : ms.OpacityInvert,
                                IsSplitSheerMask = prevMs.IsSplitSheerMask || ms.IsSplitSheerMask,
                                ThresholdLiteral = prevMs.ThresholdLiteral ?? ms.ThresholdLiteral
                            };
                        }
                        else
                        {
                            cutoutMaskInfoBySlot[ms.SlotNumber] = ms;
                        }
                    }
                    if (intent.SplitParamBufferSlot is int paramBufSlot)
                    {
                        splitParamAlphaCompByBufferSlot[paramBufSlot] = intent.SplitParamAlphaComponent;
                    }
                    meg.Diagnostics.RecordRegexDecision(intent.BaseSectionName, intent.Kind, "LoweredToTtlDraw", intent.Summary);
                    meg.Diagnostics.AddInfo(
                        "V4_REGEX_CUTOUT_TO_TTL",
                        nameof(UnsupportedEffectPruner),
                        intent.BaseSectionName,
                        $"已将 DX11 ShaderRegex 镂空透明丢弃段 [{intent.BaseSectionName}] 自动转译为 DX12 原生 CommandList\\PB\\TTLDraw 半透明管线。");
                    break;

                case ShaderRegexIntentKind.BakedMrtSurfaceOverlay:
                    meg.Diagnostics.RecordRegexDecision(intent.BaseSectionName, intent.Kind, "PrimaryMrtRoutedHighMipStripped", intent.Summary);
                    meg.Diagnostics.AddInfo(
                        "V4_REGEX_MRT_PRIMARY_ROUTED",
                        nameof(UnsupportedEffectPruner),
                        intent.BaseSectionName,
                        $"已移除 DX11 SM5.0 多级 Mip 注入段 [{intent.BaseSectionName}]，其 4096x4096 主 PBR 烘焙贴图由 DX12 原生 ps-t3..6 承载。");
                    break;

                case ShaderRegexIntentKind.AlbedoSurfaceBakeInjection when meg.LiftedInlineRegexNames.Contains(intent.BaseSectionName):
                case ShaderRegexIntentKind.RimLightInlineInjection when meg.LiftedInlineRegexNames.Contains(intent.BaseSectionName):
                case ShaderRegexIntentKind.MrtO2WInlineInjection when meg.LiftedInlineRegexNames.Contains(intent.BaseSectionName):
                case ShaderRegexIntentKind.OutlineInlineInjection when meg.LiftedInlineRegexNames.Contains(intent.BaseSectionName):
                    meg.Diagnostics.RecordRegexDecision(intent.BaseSectionName, intent.Kind, "LiftedToInlineDxilPsEpilogue", intent.Summary);
                    break;

                case ShaderRegexIntentKind.AlbedoSurfaceBakeInjection when meg.LiftedAlbedoRegexNames.Contains(intent.BaseSectionName):
                    meg.Diagnostics.RecordRegexDecision(intent.BaseSectionName, intent.Kind, "LiftedToSm6ComputeAlbedoBake", intent.Summary);
                    break;

                default:
                    if (!string.IsNullOrWhiteSpace(intent.FilterIndexLiteral))
                    {
                        prunedShadowFilterLiterals.Add(intent.FilterIndexLiteral);
                    }
                    meg.Diagnostics.RecordRegexDecision(intent.BaseSectionName, intent.Kind, "PrunedDxbcAsmPatch", intent.Summary);
                    meg.Diagnostics.AddWarning(
                        "V4_REGEX_UNSUPPORTED_PRUNED",
                        nameof(UnsupportedEffectPruner),
                        intent.BaseSectionName,
                        $"[V4 ShaderRegex 降级] 已安全剥离仅适用于 DX11 SM5.0 DXBC 汇编的 [{intent.BaseSectionName}] 注入补丁，保留主模型与材质管线。");
                    break;
            }
        }

        // Remove all non-native [ShaderRegex*] sections from AST.
        var nativeArmRegexNames = meg.ShaderRegexIntents
            .Where(i => i.Kind == ShaderRegexIntentKind.NativeDrawChainArm)
            .Select(i => i.BaseSectionName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        meg.RemoveSectionsWhere(sec =>
            sec.Kind is IniSectionKind.ShaderRegex
                or IniSectionKind.ShaderRegexPattern
                or IniSectionKind.ShaderRegexInsertDeclarations
                or IniSectionKind.ShaderRegexReplace
            && !nativeArmRegexNames.Contains(sec.Name));

        // --- Phase B: Classify & prune unsupported CustomShaders + coupled runtime-vb0 / dynamic-IB compute ---
        var preSkinStreamEligibleWorkResources = CollectEligiblePreSkinVbStreamWorkResources(meg);
        var runtimeCopiedVbResources = CollectRuntimeCopiedVbResources(meg.Documents, preSkinStreamEligibleWorkResources);
        foreach (var rv in runtimeCopiedVbResources)
        {
            meg.PrunedRuntimeVbResources.Add(rv);
        }

        // Identify CustomShaders that are directly non-portable.
        var prunedShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deferredGameCbPrunedShaders = new List<(string SectionName, ClassifiedCustomShaderInfo Info)>();
        foreach (var (secName, info) in meg.ClassifiedShaders)
        {
            switch (info.Category)
            {
                case HlslSemanticCategory.CompileFailed:
                    prunedShaders.Add(secName);
                    meg.Diagnostics.RecordShaderDecision(secName, info.Category, "PrunedMissingOrInvalidHlsl", false, info.Reason);
                    meg.Diagnostics.AddWarning(
                        "V4_SHADER_COMPILE_FAILED_PRUNED",
                        nameof(UnsupportedEffectPruner),
                        secName,
                        $"[V4 着色器剥离] 已跳过源文件缺失或无法编译的着色器段 [{secName}]。");
                    break;

                case HlslSemanticCategory.GeometryStageEffect:
                    prunedShaders.Add(secName);
                    meg.Diagnostics.RecordShaderDecision(secName, info.Category, "PrunedGeometryStage", false, info.Reason);
                    meg.Diagnostics.AddWarning(
                        "V4_SHADER_GS_PRUNED",
                        nameof(UnsupportedEffectPruner),
                        secName,
                        $"[V4 几何着色器降级] 已安全跳过 DX11 几何着色器特效段 [{secName}]，保留静态网格与交互菜单。");
                    break;

                case HlslSemanticCategory.GameCbCoupledEffect:
                    prunedShaders.Add(secName);
                    deferredGameCbPrunedShaders.Add((secName, info));
                    break;

                case HlslSemanticCategory.DynamicIbOrTopologyCompute:
                    // Dynamic dissolve / topology IB generators coupled to DX11 transitions cannot run inside DX12 3D RenderPasses;
                    // prune them and fold conditional dynamic-IB branches to their static base IB.
                    // Only UAVs actually bound to `ib =` belong in PrunedDynamicIbResources; non-IB UAVs (e.g. vb0/vb3/debug
                    // buffers written by pruned compute shaders) belong in PrunedRuntimeVbResources so individual bindings
                    // are stripped cleanly without dropping enclosing outer `if` guards that also bind static IBs and draws.
                    prunedShaders.Add(secName);
                    foreach (var uavRes in CollectWrittenUavResources(meg, secName))
                    {
                        if (meg.FlowContext.IbConsumedResources.Contains(uavRes))
                        {
                            meg.PrunedDynamicIbResources.Add(uavRes);
                        }
                        else
                        {
                            meg.PrunedRuntimeVbResources.Add(uavRes);
                        }
                    }
                    meg.Diagnostics.RecordShaderDecision(secName, info.Category, "PrunedDynamicIbTransition", info.Sm6SignedDxil, info.Reason);
                    meg.Diagnostics.AddInfo(
                        "V4_SHADER_DYNAMIC_IB_STATIC_FOLDED",
                        nameof(UnsupportedEffectPruner),
                        secName,
                        $"已将动态过渡索引缓冲计算段 [{secName}] 折叠为静态无闪烁网格切换。");
                    break;

                case HlslSemanticCategory.VertexMorphCompute:
                {
                    var uavs = CollectWrittenUavResources(meg, secName);
                    var touchesRuntimeVbCopy = uavs.Any(meg.PrunedRuntimeVbResources.Contains);
                    var coInvokedWithGameCb = !HasOnlyStaticFileBackedSrvInputs(meg, secName)
                        && IsCoInvokedWithPrunedShader(meg, secName, prunedShaders);
                    if (touchesRuntimeVbCopy || coInvokedWithGameCb)
                    {
                        prunedShaders.Add(secName);
                        foreach (var u in uavs) meg.PrunedRuntimeVbResources.Add(u);
                        meg.Diagnostics.RecordShaderDecision(secName, info.Category, "PrunedPostSkinPhysicsCompute", info.Sm6SignedDxil,
                            "Coupled to post-skin copy vb0 / GameCb physics");
                        meg.Diagnostics.AddWarning(
                            "V4_SHADER_POSTSKIN_PHYSICS_PRUNED",
                            nameof(UnsupportedEffectPruner),
                            secName,
                            $"[V4 后置物理降级] 已安全跳过后置蒙皮顶点物理着色器 [{secName}]，保持原生 PreSkin 蒙皮顶点流稳定。");
                    }
                    else if (!info.Sm6CompileSucceeded)
                    {
                        prunedShaders.Add(secName);
                        meg.Diagnostics.RecordShaderDecision(secName, info.Category, "PrunedSm6CompileFailed", false, info.Sm6CompileError ?? "SM6 compile failed");
                    }
                    break;
                }

                default:
                    if (ClassifiedCustomShaderInfo.IsPortableSelfContainedCategory(info.Category) && !info.Sm6CompileSucceeded)
                    {
                        prunedShaders.Add(secName);
                        meg.Diagnostics.RecordShaderDecision(secName, info.Category, "PrunedSm6CompileFailed", false, info.Sm6CompileError ?? "SM6 compile failed");
                    }
                    break;
            }
        }

        // Second pass check for VertexMorphCompute co-invoked with GameCbCoupledEffect (regardless of dictionary iteration order).
        foreach (var (secName, info) in meg.ClassifiedShaders)
        {
            if (prunedShaders.Contains(secName) || info.Category != HlslSemanticCategory.VertexMorphCompute)
            {
                continue;
            }
            if (!HasOnlyStaticFileBackedSrvInputs(meg, secName)
                && IsCoInvokedWithPrunedShader(meg, secName, prunedShaders))
            {
                prunedShaders.Add(secName);
                foreach (var u in CollectWrittenUavResources(meg, secName))
                {
                    meg.PrunedRuntimeVbResources.Add(u);
                }
                meg.Diagnostics.RecordShaderDecision(secName, info.Category, "PrunedPostSkinPhysicsCompute", info.Sm6SignedDxil,
                    "Co-invoked with pruned GameCbCoupledEffect");
            }
        }

        // Fixed-point dead consumer cascade pruning:
        // Any surviving Compute/Auxiliary shader that reads a non-seed UAV/RT resource originally written by
        // a pruned producer (e.g. GeometryStageEffect or GameCbCoupledEffect) and now lacking any surviving writer
        // is transitively pruned until convergence. Self-feedback UAVs untouched by pruned producers are preserved.
        var externalSeedResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (resName, resNode) in meg.Resources)
        {
            if (resNode.ResolvedVfsPath is not null
                || resNode.Properties.ContainsKey("filename")
                || resNode.Properties.ContainsKey("data"))
            {
                externalSeedResources.Add(resName);
            }
        }
        if (meg.FlowContext.VsT0CapturedResources is not null)
        {
            externalSeedResources.UnionWith(meg.FlowContext.VsT0CapturedResources);
        }
        if (meg.FlowContext.CbCapturedResources is not null)
        {
            externalSeedResources.UnionWith(meg.FlowContext.CbCapturedResources);
        }
        externalSeedResources.UnionWith(meg.ExternalSeedResourceNames);

        var prunedWrittenResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prunedName in prunedShaders)
        {
            foreach (var uav in CollectAllWrittenOutputResources(meg, prunedName))
            {
                prunedWrittenResources.Add(uav);
            }
        }

        var liveWritersByResource = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (secName, _) in meg.ClassifiedShaders)
        {
            if (prunedShaders.Contains(secName)) continue;
            foreach (var uav in CollectAllWrittenOutputResources(meg, secName))
            {
                if (!liveWritersByResource.TryGetValue(uav, out var writers))
                {
                    writers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    liveWritersByResource[uav] = writers;
                }
                writers.Add(secName);
            }
        }

        var cascadeChanged = true;
        var cascadePrunedCount = 0;
        while (cascadeChanged)
        {
            cascadeChanged = false;
            foreach (var (secName, info) in meg.ClassifiedShaders)
            {
                if (prunedShaders.Contains(secName)) continue;
                if (info.Category is HlslSemanticCategory.UiOverlay2D
                    or HlslSemanticCategory.BonePaletteRewriteCompute
                    or HlslSemanticCategory.BonePaletteAssembleCompute
                    or HlslSemanticCategory.MergedSkeletonLbsCompute
                    or HlslSemanticCategory.CbvPatchCompute)
                {
                    continue;
                }

                string? deadProducerResource = null;
                foreach (var res in CollectAllReadInputResources(meg, secName))
                {
                    if (externalSeedResources.Contains(res)) continue;
                    if (!prunedWrittenResources.Contains(res)) continue;
                    if (!liveWritersByResource.TryGetValue(res, out var writers) || writers.Count == 0)
                    {
                        deadProducerResource = res;
                        break;
                    }
                }

                if (deadProducerResource is not null)
                {
                    prunedShaders.Add(secName);
                    cascadePrunedCount++;
                    foreach (var uav in CollectAllWrittenOutputResources(meg, secName))
                    {
                        prunedWrittenResources.Add(uav);
                        if (liveWritersByResource.TryGetValue(uav, out var writers))
                        {
                            writers.Remove(secName);
                        }
                    }
                    meg.Diagnostics.RecordShaderDecision(
                        secName,
                        info.Category,
                        "PrunedDeadConsumerOfPrunedProducer",
                        info.Sm6SignedDxil,
                        $"Reads dead UAV/RT resource '{deadProducerResource}' whose producer was pruned");
                    cascadeChanged = true;
                }
            }
        }

        if (cascadePrunedCount > 0)
        {
            meg.Diagnostics.AddInfo(
                "V4_SHADER_DEAD_CONSUMER_CASCADE_PRUNED",
                nameof(UnsupportedEffectPruner),
                "DeadConsumerCascade",
                $"已级联剥离 {cascadePrunedCount} 个仅依赖已裁剪 GS/不兼容着色器输出的下游死消费者计算着色器。");
        }

        foreach (var p in prunedShaders)
        {
            meg.PrunedSectionNames.Add(p);
        }

        // Any non-file-backed RW*Buffer consumed on `ib = ResourceDynIb` without a surviving compute producer can never
        // hold valid runtime indices in DX12; mark it pruned so `if ResourceDynIb->Size > 0` folds cleanly to static `else`.
        var survivingWrittenUavs = meg.ClassifiedShaders.Keys
            .Where(s => !meg.PrunedSectionNames.Contains(s))
            .SelectMany(s => CollectWrittenUavResources(meg, s))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var ibRes in meg.FlowContext.IbConsumedResources)
        {
            if (meg.Resources.TryGetValue(ibRes, out var ibNode)
                && ibNode.ResolvedVfsPath is null
                && !ibNode.Properties.ContainsKey("filename")
                && ibNode.Properties.TryGetValue("type", out var ibType)
                && ibType.StartsWith("RW", StringComparison.OrdinalIgnoreCase)
                && !survivingWrittenUavs.Contains(ibRes))
            {
                meg.PrunedDynamicIbResources.Add(ibRes);
            }
        }

        // Collect UI-reachable sections (from [Present]/2D helpers) and dedicated offscreen-bake wrappers so high-slot
        // `ps-t100 = ResourceAtlas` inside 2D UI CommandLists is NEVER stripped, while 3D character draw CommandLists
        // that lazily trigger an offscreen baker in DX11 (e.g. `TextureOverride021 -> CommandList031 -> CommandList089 -> CommandList088`)
        // are NEVER falsely classified as UI/bake context!
        var uiShaders = meg.ClassifiedShaders.Values
            .Where(s => !meg.PrunedSectionNames.Contains(s.SectionName)
                        && s.Category == HlslSemanticCategory.UiOverlay2D)
            .Select(s => s.SectionName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var bakeShaders = meg.ClassifiedShaders.Values
            .Where(s => !meg.PrunedSectionNames.Contains(s.SectionName)
                        && s.Category == HlslSemanticCategory.SelfContainedOffscreenBake)
            .Select(s => s.SectionName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var uiOrBakeHelperCmdLists = CollectUiAndDedicatedBakeHelperCmdLists(meg, uiShaders, bakeShaders);

        // --- Phase C: Lower Intent A Cutout Blend CustomShaders -> CommandList\PB\TTLDraw ---
        if (cutoutMaskInfoBySlot.Count > 0)
        {
            LowerCutoutDiscardCommandListsToTtl(meg, cutoutMaskInfoBySlot, splitParamAlphaCompByBufferSlot);
        }

        // --- Phase C2: Salvage portable static-file ps-tN texture overrides & SV_Target0 DXIL epilogues from pruned GameCbCoupledEffect CustomShaders ---
        SalvagePrunedGameCbShaderTextureOverrides(meg, prunedShaders, out var epilogueSalvagedShaders);

        foreach (var (secName, info) in deferredGameCbPrunedShaders)
        {
            if (epilogueSalvagedShaders.Contains(secName))
            {
                meg.Diagnostics.RecordShaderDecision(secName, info.Category, "SalvagedDxilPsOutputEpilogue", true, info.Reason);
                meg.Diagnostics.AddInfo(
                    "V4_SHADER_GAMECB_EPILOGUE_SALVAGED",
                    nameof(UnsupportedEffectPruner),
                    secName,
                    $"已从 DX11 引擎耦合像素着色器 [{secName}] 中自动切片提取 SV_Target0 后处理染色尾声并编译为通用 DXIL 补丁。");
            }
            else
            {
                meg.Diagnostics.RecordShaderDecision(secName, info.Category, "PrunedGameCbCoupled", false, info.Reason);
                meg.Diagnostics.AddWarning(
                    "V4_SHADER_GAMECB_PRUNED",
                    nameof(UnsupportedEffectPruner),
                    secName,
                    $"[V4 引擎寄存器耦合降级] 已安全剥离耦合 DX11 引擎常量缓冲/寄存器的特效段 [{secName}]（{info.Reason}）。");
            }
        }

        // Remove pruned CustomShader sections from AST.
        meg.RemoveSectionsWhere(sec =>
            sec.Kind == IniSectionKind.CustomShader && meg.PrunedSectionNames.Contains(sec.Name));

        // Prune dedicated DX11 G-Buffer / render-target wrapper CommandLists (e.g. `CommandListMSSkinGlossDraw`)
        // whose only dispatch/draw is a pruned GameCbCoupledEffect/GeometryStageEffect shader and which manipulate
        // `o0..o7`/`oD`, so zero stray `@o3` / `o3->width` / `o3 = null` probes or save/restore noise survive.
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind != IniSectionKind.CommandList
                    || meg.PrunedSectionNames.Contains(sec.Name)
                    || uiOrBakeHelperCmdLists.Contains(sec.Name))
                {
                    continue;
                }

                if (ContainsAnyDrawStmt(sec.Statements)) continue;

                var runTargets = EnumerateAllRuns(sec.Statements).Select(r => r.TargetSection).ToList();
                var invokesPrunedShader = runTargets.Any(t => prunedShaders.Contains(t));
                var invokesSurvivingTarget = runTargets.Any(t => !meg.PrunedSectionNames.Contains(t));
                var manipulatesRtSlot = EnumerateAllAssignments(sec.Statements).Any(a =>
                    RtSlotRegex.IsMatch(a.LeftTarget.Trim())
                    || RtSlotRegex.IsMatch((a.CleanTargetExpr ?? a.RightRawValue).Trim()));
                var guardsOnEngineCbSize = EnumerateIfChainsRecursive(sec.Statements).Any(ic =>
                    ic.Branches.Any(b => b.ConditionRaw is not null
                                         && Regex.IsMatch(b.ConditionRaw, @"\b(?:vs|ps)-cb\d+->Size\b", RegexOptions.IgnoreCase)));

                if (invokesPrunedShader && (!invokesSurvivingTarget && manipulatesRtSlot || guardsOnEngineCbSize && runTargets.All(t => prunedShaders.Contains(t) || !t.StartsWith("CustomShader", StringComparison.OrdinalIgnoreCase))))
                {
                    meg.PrunedSectionNames.Add(sec.Name);
                }
            }
        }

        // --- Phase D: Rewrite & fold AST statements across CommandLists, TextureOverrides, and Present ---
        var preservedVsCb1RelocationAliases = CollectCrossPartVsCb1RelocationAliases(meg.Documents);
        var preservedCbPatchAliases = CollectPreservedCbPatchAliases(meg);
        foreach (var alias in preservedCbPatchAliases)
        {
            meg.RetainedExtraResourceNames.Add(alias);
            meg.PreservedCbPatchAliases.Add(alias);
        }
        var allPreservedCbAliases = new HashSet<string>(preservedVsCb1RelocationAliases, StringComparer.OrdinalIgnoreCase);
        allPreservedCbAliases.UnionWith(preservedCbPatchAliases);
        var capturedCbAliases = CollectCapturedCbResourceAliases(meg.Documents, allPreservedCbAliases);
        var capturedRtAliases = CollectCapturedRtResourceAliases(meg.Documents, uiOrBakeHelperCmdLists);
        var highSlotBackupAliases = CollectHighSlotBackupResourceAliases(
            meg.Documents,
            uiOrBakeHelperCmdLists,
            matCapHighSlotToNative,
            meg.RetainedInlineAuxPsSlots,
            out var matCapBackupAliases);

        var changed = true;
        var guard = 0;
        while (changed && guard++ < 8)
        {
            changed = false;
            var newDocs = new List<IniDocumentNode>(meg.Documents.Count);

            foreach (var doc in meg.Documents)
            {
                var newSecs = new List<IniSectionNode>(doc.Sections.Count);
                foreach (var sec in doc.Sections)
                {
                    if (sec.RawPayloadBody is not null
                        || sec.Kind is IniSectionKind.Resource or IniSectionKind.Constants or IniSectionKind.Key)
                    {
                        newSecs.Add(sec);
                        continue;
                    }

                    if (sec.Kind == IniSectionKind.CommandList && meg.PrunedSectionNames.Contains(sec.Name))
                    {
                        changed = true;
                        continue;
                    }

                    var is3dContext = sec.Kind == IniSectionKind.TextureOverride
                        || (sec.Kind == IniSectionKind.CommandList && !uiOrBakeHelperCmdLists.Contains(sec.Name));

                    var rewritten = RewriteBlockStatements(
                        sec.Statements,
                        meg,
                        is3dContext,
                        isUiOrBakeContext: uiOrBakeHelperCmdLists.Contains(sec.Name)
                                           || sec.Kind is IniSectionKind.CustomShader or IniSectionKind.Present,
                        prunedShadowFilterLiterals,
                        matCapHighSlotToNative,
                        capturedCbAliases,
                        capturedRtAliases,
                        preservedVsCb1RelocationAliases,
                        preservedCbPatchAliases,
                        highSlotBackupAliases,
                        matCapBackupAliases);

                    if (sec.Kind == IniSectionKind.CommandList && rewritten.Count == 0)
                    {
                        meg.PrunedSectionNames.Add(sec.Name);
                        changed = true;
                        continue;
                    }

                    newSecs.Add(sec with { Statements = rewritten });
                }

                newDocs.Add(doc with { Sections = newSecs });
            }

            meg.UpdateDocuments(newDocs);
        }

        // Clamp transition state-machine interpolators when DynamicIbOrTopologyCompute / GS transitions were pruned.
        if (meg.PrunedDynamicIbResources.Count > 0)
        {
            ClampPrunedTransitionInterpolators(meg);
        }
    }

    private readonly record struct CutoutLoweringState(
        (string ResourceName, int Channel)? SplitMask,
        (string ResourceName, int Channel, int OpacityInvert)? CutoutMask,
        double? ParamAlpha)
    {
        public bool HasAnyMask => SplitMask is not null || CutoutMask is not null;
    }

    private static bool IsValidMaskTextureResource(ResourceGraphNode resNode) =>
        resNode.ResolvedVfsPath is not null
        || (resNode.Properties.TryGetValue("bind_flags", out var bf)
            && bf.Contains("render_target", StringComparison.OrdinalIgnoreCase));

    private static double? TryReadBufferFloatComponent(
        ModExecutionGraph meg,
        string resourceName,
        int componentIndex)
    {
        if (componentIndex < 0
            || !meg.Resources.TryGetValue(resourceName, out var resNode)
            || !resNode.Properties.TryGetValue("data", out var rawData)
            || string.IsNullOrWhiteSpace(rawData))
        {
            return null;
        }

        var parts = rawData.Split([' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries);
        if (componentIndex >= parts.Length)
        {
            return null;
        }

        if (double.TryParse(
                parts[componentIndex],
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var val)
            && val > 0.0
            && val <= 1.0)
        {
            return val;
        }

        return null;
    }

    private static CutoutLoweringState ApplySlotAssignmentToCutoutState(
        CutoutLoweringState state,
        IniAssignmentStmt assign,
        ModExecutionGraph meg,
        Dictionary<int, ShaderRegexMaskSlotInfo> cutoutMaskInfoBySlot,
        Dictionary<int, int> splitParamAlphaCompByBufferSlot)
    {
        var slotM = HighPsSrvSlotRegex.Match(assign.LeftTarget.Trim());
        if (!slotM.Success || !int.TryParse(slotM.Groups["slot"].Value, out var slot))
        {
            return state;
        }

        var rhs = (assign.CleanTargetExpr ?? assign.RightRawValue).Trim();
        if (cutoutMaskInfoBySlot.TryGetValue(slot, out var maskInfo))
        {
            if (rhs.Equals("null", StringComparison.OrdinalIgnoreCase))
            {
                return maskInfo.IsSplitSheerMask
                    ? state with { SplitMask = null }
                    : state with { CutoutMask = null };
            }

            if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                && meg.Resources.TryGetValue(rhs, out var texNode)
                && IsValidMaskTextureResource(texNode))
            {
                return maskInfo.IsSplitSheerMask
                    ? state with { SplitMask = (rhs, maskInfo.SampleChannel) }
                    : state with { CutoutMask = (rhs, maskInfo.SampleChannel, maskInfo.OpacityInvert) };
            }
        }

        if (splitParamAlphaCompByBufferSlot.TryGetValue(slot, out var alphaComp))
        {
            if (rhs.Equals("null", StringComparison.OrdinalIgnoreCase))
            {
                return state with { ParamAlpha = null };
            }

            if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                && TryReadBufferFloatComponent(meg, rhs, alphaComp) is double parsedAlpha)
            {
                return state with { ParamAlpha = parsedAlpha };
            }
        }

        return state;
    }

    private static void LowerCutoutDiscardCommandListsToTtl(
        ModExecutionGraph meg,
        Dictionary<int, ShaderRegexMaskSlotInfo> cutoutMaskInfoBySlot,
        Dictionary<int, int> splitParamAlphaCompByBufferSlot)
    {
        // 1. Index non-HLSL blend-merge cutout CustomShaders (`blend[0] = ADD SRC_ALPHA INV_SRC_ALPHA`, `drawindexed = count, start, base`).
        var blendCutoutDraws = new Dictionary<string, (string Count, string Start, string Base)>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind != IniSectionKind.CustomShader || meg.ClassifiedShaders.ContainsKey(sec.Name))
                {
                    continue;
                }

                var hasSrcAlpha = sec.Statements.OfType<IniAssignmentStmt>().Any(a =>
                    (a.LeftTarget.StartsWith("blend", StringComparison.OrdinalIgnoreCase)
                     || a.LeftTarget.StartsWith("alpha", StringComparison.OrdinalIgnoreCase))
                    && a.RightRawValue.Contains("SRC_ALPHA", StringComparison.OrdinalIgnoreCase));
                var drawStmt = sec.Statements.OfType<IniDrawStmt>()
                    .FirstOrDefault(d => d.ParsedIndexedArgs is not null);
                if (hasSrcAlpha && drawStmt?.ParsedIndexedArgs is { } args)
                {
                    blendCutoutDraws[sec.Name] = (args.Count, args.Start, args.Base ?? "0");
                }
            }
        }

        // 2. Discover setup-only CommandLists that bind mask/param high SRV slots without drawing themselves
        //    (e.g. `CommandList084`: `ps-t46 = ref Resource088`, `ps-t44 = ref Resource039`, `ps-t45 = ref Resource042`).
        var stateByHelperCmd = new Dictionary<string, CutoutLoweringState>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections.Where(s => s.Kind == IniSectionKind.CommandList))
            {
                if (sec.Statements.OfType<IniDrawStmt>().Any())
                {
                    continue;
                }
                var helperState = default(CutoutLoweringState);
                foreach (var a in sec.Statements.OfType<IniAssignmentStmt>())
                {
                    helperState = ApplySlotAssignmentToCutoutState(
                        helperState,
                        a,
                        meg,
                        cutoutMaskInfoBySlot,
                        splitParamAlphaCompByBufferSlot);
                }
                if (helperState.HasAnyMask)
                {
                    stateByHelperCmd[sec.Name] = helperState;
                }
            }
        }

        // 3. Rewrite CommandLists (and inline TextureOverrides) that invoke either:
        //    (a) two-pass opaque + blendCutoutDraws CustomShader (`CommandList071` -> `CustomShader031`), or
        //    (b) single-pass direct ShaderRegex discard (`ps-t44 = ref ResourceLaceMask` -> `drawindexed = N, S, B`) when `blendCutoutDraws.Count == 0`.
        var hasTwoPassBlendShaders = blendCutoutDraws.Count > 0;
        var consumedBlendShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in meg.Documents.ToList())
        {
            foreach (var sec in doc.Sections.Where(s => s.Kind is IniSectionKind.CommandList or IniSectionKind.TextureOverride).ToList())
            {
                var loweredAny = false;
                List<IniStmtNode> RewriteCutoutStmts(IReadOnlyList<IniStmtNode> stmts, CutoutLoweringState inheritedState)
                {
                    var currentState = inheritedState;
                    var outList = new List<IniStmtNode>(stmts.Count);
                    for (var i = 0; i < stmts.Count; i++)
                    {
                        var st = stmts[i];

                        if (st is IniRunStmt runHelper && stateByHelperCmd.TryGetValue(runHelper.TargetSection, out var helperBound))
                        {
                            currentState = new CutoutLoweringState(
                                helperBound.SplitMask ?? currentState.SplitMask,
                                helperBound.CutoutMask ?? currentState.CutoutMask,
                                helperBound.ParamAlpha ?? currentState.ParamAlpha);
                            outList.Add(st);
                            continue;
                        }

                        if (st is IniAssignmentStmt inlineAssign)
                        {
                            currentState = ApplySlotAssignmentToCutoutState(
                                currentState,
                                inlineAssign,
                                meg,
                                cutoutMaskInfoBySlot,
                                splitParamAlphaCompByBufferSlot);
                        }

                        if (st is IniIfChainStmt ic)
                        {
                            // Skip branches referencing pruned dynamic IBs (`ib = ref Resource085`); unwrap static else branch!
                            var survivingBranches = ic.Branches
                                .Where(b => !BranchReferencesAnyResource(b.Body, meg.PrunedDynamicIbResources))
                                .ToList();
                            if (survivingBranches.Count == 1 && survivingBranches[0].ConditionRaw is null)
                            {
                                outList.AddRange(RewriteCutoutStmts(survivingBranches[0].Body, currentState));
                                continue;
                            }
                            outList.Add(ic with
                            {
                                Branches = survivingBranches
                                    .Select(b => b with { Body = RewriteCutoutStmts(b.Body, currentState) })
                                    .ToList()
                            });
                            continue;
                        }

                        // Match opaque `drawindexed = N, S, B` either paired with `run = CustomShaderBlend` (two-pass)
                        // or directly under an active cutout mask slot binding (single-pass ShaderRegex discard).
                        if (currentState.HasAnyMask && st is IniDrawStmt ds && ds.ParsedIndexedArgs is { } dArgs)
                        {
                            string? matchedBlendShader = null;
                            var effectiveState = currentState;
                            var nextIdx = i + 1;
                            if (hasTwoPassBlendShaders)
                            {
                                while (nextIdx < stmts.Count
                                       && stmts[nextIdx] is IniAssignmentStmt nextA
                                       && HighPsSrvSlotRegex.IsMatch(nextA.LeftTarget.Trim()))
                                {
                                    effectiveState = ApplySlotAssignmentToCutoutState(
                                        effectiveState,
                                        nextA,
                                        meg,
                                        cutoutMaskInfoBySlot,
                                        splitParamAlphaCompByBufferSlot);
                                    nextIdx++;
                                }

                                if (nextIdx < stmts.Count)
                                {
                                    if (stmts[nextIdx] is IniRunStmt rs && blendCutoutDraws.ContainsKey(rs.TargetSection))
                                    {
                                        matchedBlendShader = rs.TargetSection;
                                    }
                                    else if (stmts[nextIdx] is IniIfChainStmt nextIf && nextIf.Branches.Count == 1)
                                    {
                                        var innerRun = nextIf.Branches[0].Body.OfType<IniRunStmt>()
                                            .FirstOrDefault(r => blendCutoutDraws.ContainsKey(r.TargetSection));
                                        if (innerRun is not null)
                                        {
                                            foreach (var innerAssign in nextIf.Branches[0].Body.OfType<IniAssignmentStmt>())
                                            {
                                                effectiveState = ApplySlotAssignmentToCutoutState(
                                                    effectiveState,
                                                    innerAssign,
                                                    meg,
                                                    cutoutMaskInfoBySlot,
                                                    splitParamAlphaCompByBufferSlot);
                                            }
                                            matchedBlendShader = innerRun.TargetSection;
                                        }
                                    }
                                }
                            }

                            if (matchedBlendShader is not null || !hasTwoPassBlendShaders)
                            {
                                if (matchedBlendShader is not null)
                                {
                                    consumedBlendShaders.Add(matchedBlendShader);
                                }
                                loweredAny = true;

                                var ttlBody = new List<IniStmtNode>();
                                if (effectiveState.SplitMask is { } splitMask && matchedBlendShader is not null)
                                {
                                    meg.RetainedExtraResourceNames.Add(splitMask.ResourceName);
                                    if (effectiveState.CutoutMask is { } cutoutMask
                                        && !cutoutMask.ResourceName.Equals(splitMask.ResourceName, StringComparison.OrdinalIgnoreCase))
                                    {
                                        meg.RetainedExtraResourceNames.Add(cutoutMask.ResourceName);
                                        ttlBody.Add(new IniAssignmentStmt(
                                            ds.LineNumber,
                                            IniStmtPhase.Normal,
                                            @"Resource\TTL\CutoutTex",
                                            $"ref {cutoutMask.ResourceName}",
                                            IniBindModifier.Ref,
                                            CleanTargetExpr: cutoutMask.ResourceName));
                                    }

                                    var sheerAlphaStr = (effectiveState.ParamAlpha ?? 0.6).ToString(
                                        "0.###",
                                        System.Globalization.CultureInfo.InvariantCulture);

                                    ttlBody.Add(new IniAssignmentStmt(ds.LineNumber, IniStmtPhase.Normal, @"Resource\TTL\TransparencyTex", $"ref {splitMask.ResourceName}", IniBindModifier.Ref, CleanTargetExpr: splitMask.ResourceName));
                                    ttlBody.Add(new IniAssignmentStmt(ds.LineNumber, IniStmtPhase.Normal, @"$\TTL\mask_channel", splitMask.Channel.ToString(), CleanTargetExpr: splitMask.Channel.ToString()));
                                    ttlBody.Add(new IniAssignmentStmt(ds.LineNumber, IniStmtPhase.Normal, @"$\TTL\mask_invert", "1", CleanTargetExpr: "1"));
                                    ttlBody.Add(new IniAssignmentStmt(ds.LineNumber, IniStmtPhase.Normal, @"$\TTL\split_sheer", "1", CleanTargetExpr: "1"));
                                    ttlBody.Add(new IniAssignmentStmt(ds.LineNumber, IniStmtPhase.Normal, @"$\TTL\alpha", sheerAlphaStr, CleanTargetExpr: sheerAlphaStr));
                                }
                                else
                                {
                                    var primary = effectiveState.CutoutMask
                                        ?? (effectiveState.SplitMask!.Value.ResourceName, effectiveState.SplitMask!.Value.Channel, 1);
                                    meg.RetainedExtraResourceNames.Add(primary.ResourceName);
                                    ttlBody.Add(new IniAssignmentStmt(ds.LineNumber, IniStmtPhase.Normal, @"Resource\TTL\TransparencyTex", $"ref {primary.ResourceName}", IniBindModifier.Ref, CleanTargetExpr: primary.ResourceName));
                                    ttlBody.Add(new IniAssignmentStmt(ds.LineNumber, IniStmtPhase.Normal, @"$\TTL\mask_channel", primary.Channel.ToString(), CleanTargetExpr: primary.Channel.ToString()));
                                    ttlBody.Add(new IniAssignmentStmt(ds.LineNumber, IniStmtPhase.Normal, @"$\TTL\mask_invert", primary.OpacityInvert.ToString(), CleanTargetExpr: primary.OpacityInvert.ToString()));
                                    ttlBody.Add(new IniAssignmentStmt(ds.LineNumber, IniStmtPhase.Normal, @"$\TTL\split_sheer", "0", CleanTargetExpr: "0"));
                                    ttlBody.Add(new IniAssignmentStmt(ds.LineNumber, IniStmtPhase.Normal, @"$\TTL\alpha", "1.0", CleanTargetExpr: "1.0"));
                                }

                                ttlBody.Add(new IniAssignmentStmt(ds.LineNumber, IniStmtPhase.Normal, @"$\TTL\_1", dArgs.Count, CleanTargetExpr: dArgs.Count));
                                ttlBody.Add(new IniAssignmentStmt(ds.LineNumber, IniStmtPhase.Normal, @"$\TTL\_2", dArgs.Start, CleanTargetExpr: dArgs.Start));
                                ttlBody.Add(new IniAssignmentStmt(ds.LineNumber, IniStmtPhase.Normal, @"$\TTL\_3", dArgs.Base ?? "0", CleanTargetExpr: dArgs.Base ?? "0"));
                                ttlBody.Add(new IniRunStmt(ds.LineNumber, IniStmtPhase.Normal, @"CommandList\TTL\Draw"));
                                outList.AddRange(ttlBody);
                                if (matchedBlendShader is not null)
                                {
                                    i = nextIdx;
                                }
                                continue;
                            }
                        }

                        outList.Add(st);
                    }
                    return outList;
                }

                var updatedStmts = RewriteCutoutStmts(sec.Statements, inheritedState: default);
                if (loweredAny)
                {
                    meg.ReplaceSectionStatements(sec, updatedStmts);
                }
            }
        }

        foreach (var bs in consumedBlendShaders)
        {
            meg.PrunedSectionNames.Add(bs);
        }
    }

    private static List<IniStmtNode> RewriteBlockStatements(
        IReadOnlyList<IniStmtNode> stmts,
        ModExecutionGraph meg,
        bool is3dContext,
        bool isUiOrBakeContext,
        HashSet<string> prunedShadowFilterLiterals,
        Dictionary<int, int> matCapHighSlotToNative,
        HashSet<string> capturedCbAliases,
        HashSet<string> capturedRtAliases,
        HashSet<string> preservedVsCb1RelocationAliases,
        HashSet<string> preservedCbPatchAliases,
        HashSet<string> highSlotBackupAliases,
        Dictionary<string, int> matCapBackupAliases)
    {
        var list = new List<IniStmtNode>(stmts.Count);

        var emittedEmptyGlowInBlock = false;
        foreach (var stmt in stmts)
        {
            switch (stmt)
            {
                case IniRunStmt r:
                {
                    var tgt = r.TargetSection.Trim();
                    if (meg.PrunedSectionNames.Contains(tgt))
                    {
                        continue;
                    }
                    if (tgt.EndsWith("SetTextures", StringComparison.OrdinalIgnoreCase))
                    {
                        emittedEmptyGlowInBlock = false;
                    }
                    list.Add(r);
                    break;
                }

                case IniAssignmentStmt a:
                {
                    var lhs = a.LeftTarget.Trim();
                    var rhsClean = (a.CleanTargetExpr ?? a.RightRawValue).Trim();

                    if (ZzzShaderContractCatalog.ContainsSlotFixShaderPredicate(a.RightRawValue))
                    {
                        meg.RequiresCharColorFilterIndex1 = true;
                    }

                    // Deduplicate multi-slot ZZMI EmptyGlowMap clears (GlowGradient / GlowMap[2..3] / WengineFx[2..3])
                    // into a single Resource\ZZMI\GlowMap = ref Resource\ZZMI\EmptyGlowMap per SetTextures batch,
                    // since pb_core.ini's CommandListSetTextures independently clears all matching 2D glow slots (ps-t7..t14).
                    if ((lhs.StartsWith(@"Resource\ZZMI\GlowMap", StringComparison.OrdinalIgnoreCase)
                            || lhs.Equals(@"Resource\ZZMI\GlowGradient", StringComparison.OrdinalIgnoreCase)
                            || lhs.StartsWith(@"Resource\ZZMI\WengineFx", StringComparison.OrdinalIgnoreCase))
                        && rhsClean.Equals(@"Resource\ZZMI\EmptyGlowMap", StringComparison.OrdinalIgnoreCase))
                    {
                        if (emittedEmptyGlowInBlock)
                        {
                            continue;
                        }
                        emittedEmptyGlowInBlock = true;
                        list.Add(a with
                        {
                            LeftTarget = @"Resource\ZZMI\GlowMap",
                        });
                        break;
                    }

                    // Strip GS slot bindings, CBV captures/restores (except cross-part vs-cb1 SkinnedMeshRenderer relocation pairs
                    // and surviving CbvPatchCompute palette-patch pipelines), and pruned runtime-copied VB swaps.
                    var isPreservedVsCb1Relocation =
                        (lhs.Equals("vs-cb1", StringComparison.OrdinalIgnoreCase) && preservedVsCb1RelocationAliases.Contains(rhsClean))
                        || (rhsClean.Equals("vs-cb1", StringComparison.OrdinalIgnoreCase) && preservedVsCb1RelocationAliases.Contains(lhs));
                    var isPreservedCbPatch =
                        (VsPsCbSlotRegex.IsMatch(lhs) && preservedCbPatchAliases.Contains(rhsClean))
                        || (VsPsCbSlotRegex.IsMatch(rhsClean) && preservedCbPatchAliases.Contains(lhs));
                    if (!isPreservedVsCb1Relocation
                        && !isPreservedCbPatch
                        && ((!isUiOrBakeContext && (GsRegisterSlotRegex.IsMatch(lhs) || GsRegisterSlotRegex.IsMatch(rhsClean)))
                            || VsPsCbSlotRegex.IsMatch(lhs)
                            || VsPsCbSlotRegex.IsMatch(rhsClean)
                            || capturedCbAliases.Contains(lhs)
                            || capturedCbAliases.Contains(rhsClean)))
                    {
                        continue;
                    }

                    if (meg.PrunedRuntimeVbResources.Contains(lhs)
                        || ((lhs.Equals("dump", StringComparison.OrdinalIgnoreCase)
                             || (lhs.Length >= 3 && lhs.StartsWith("vb", StringComparison.OrdinalIgnoreCase) && char.IsDigit(lhs[2])))
                            && meg.PrunedRuntimeVbResources.Contains(rhsClean)))
                    {
                        continue;
                    }

                    // Intent B (Save): `Resource228S = ref ps-t38` -> dynamically save active native MatCap slot (`ps-t8` or `ps-t7`)
                    // so the subsequent restore prevents the custom MatCap array from leaking into later sub-draws (e.g. shoes/armor).
                    if (matCapBackupAliases.ContainsKey(lhs))
                    {
                        var rhsHighM = HighPsSrvSlotRegex.Match(rhsClean);
                        if (rhsHighM.Success
                            && int.TryParse(rhsHighM.Groups["slot"].Value, out var rhsSlot)
                            && matCapHighSlotToNative.TryGetValue(rhsSlot, out var saveNativeSlot))
                        {
                            meg.RetainedExtraResourceNames.Add(lhs);
                            meg.MatCapArrayResourceNames.Add(lhs);
                            if (saveNativeSlot == 7)
                            {
                                var saveT8 = new IniAssignmentStmt(
                                    a.LineNumber,
                                    IniStmtPhase.Normal,
                                    lhs,
                                    "ref ps-t8",
                                    IniBindModifier.Ref,
                                    CleanTargetExpr: "ps-t8");
                                var saveT7 = new IniAssignmentStmt(
                                    a.LineNumber,
                                    IniStmtPhase.Normal,
                                    lhs,
                                    "ref ps-t7",
                                    IniBindModifier.Ref,
                                    CleanTargetExpr: "ps-t7");
                                var saveChain = new IniIfChainStmt(a.LineNumber,
                                [
                                    new IniIfBranch(a.LineNumber, "ps-t8->array > 1", IniExprParser.TryParse("ps-t8->array > 1", out _), [saveT8]),
                                    new IniIfBranch(a.LineNumber, "ps-t7->array > 1", IniExprParser.TryParse("ps-t7->array > 1", out _), [saveT7]),
                                ]);
                                list.Add(new IniIfChainStmt(a.LineNumber,
                                [
                                    new IniIfBranch(a.LineNumber, "ps != 2 && ps != 4", IniExprParser.TryParse("ps != 2 && ps != 4", out _), [saveChain])
                                ]));
                            }
                            else
                            {
                                var saveStmt = new IniAssignmentStmt(
                                    a.LineNumber,
                                    IniStmtPhase.Normal,
                                    lhs,
                                    $"ref ps-t{saveNativeSlot}",
                                    IniBindModifier.Ref,
                                    CleanTargetExpr: $"ps-t{saveNativeSlot}");
                                var arrayGuard = new IniIfChainStmt(a.LineNumber,
                                [
                                    new IniIfBranch(a.LineNumber, $"ps-t{saveNativeSlot}->array > 1", IniExprParser.TryParse($"ps-t{saveNativeSlot}->array > 1", out _), [saveStmt])
                                ]);
                                list.Add(new IniIfChainStmt(a.LineNumber,
                                [
                                    new IniIfBranch(a.LineNumber, "ps != 2 && ps != 4", IniExprParser.TryParse("ps != 2 && ps != 4", out _), [arrayGuard])
                                ]));
                            }
                            continue;
                        }
                    }

                    // Intent B (Bind / Restore): `ps-t38 = ref Resource026` or `ps-t38 = ref Resource228S` -> route dynamically
                    // to `ps-t8` (8-slot censor layout) or `ps-t7` (7-slot layout) so a Texture2DArray MatCap override never clobbers
                    // `ps-t7` MaterialMap in Combat/Overworld scenes and is cleanly restored after its draw.
                    var highPsM = HighPsSrvSlotRegex.Match(lhs);
                    if (highPsM.Success && int.TryParse(highPsM.Groups["slot"].Value, out var psSlot))
                    {
                        if (matCapHighSlotToNative.TryGetValue(psSlot, out var nativeSlot)
                            && rhsClean.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                            && !highSlotBackupAliases.Contains(rhsClean))
                        {
                            meg.RetainedExtraResourceNames.Add(rhsClean);
                            meg.MatCapArrayResourceNames.Add(rhsClean);
                            if (nativeSlot == 7)
                            {
                                var bindT8 = new IniAssignmentStmt(
                                    a.LineNumber,
                                    IniStmtPhase.Normal,
                                    "ps-t8",
                                    $"ref {rhsClean}",
                                    IniBindModifier.Ref,
                                    CleanTargetExpr: rhsClean);
                                var bindT7 = new IniAssignmentStmt(
                                    a.LineNumber,
                                    IniStmtPhase.Normal,
                                    "ps-t7",
                                    $"ref {rhsClean}",
                                    IniBindModifier.Ref,
                                    CleanTargetExpr: rhsClean);
                                var routeChain = new IniIfChainStmt(a.LineNumber,
                                [
                                    new IniIfBranch(a.LineNumber, "ps-t8->array > 1", IniExprParser.TryParse("ps-t8->array > 1", out _), [bindT8]),
                                    new IniIfBranch(a.LineNumber, "ps-t7->array > 1", IniExprParser.TryParse("ps-t7->array > 1", out _), [bindT7]),
                                ]);
                                // Guard against outline passes (`ps == 2 || ps == 4`) rather than whitelisting `ps == 1`,
                                // because Overworld/Cutscene color passes use different PS hashes (`ps == 0`) while still
                                // binding a Texture2DArray MatCap (`array > 1`) at `ps-t8` (8-slot) or `ps-t7` (7-slot).
                                list.Add(new IniIfChainStmt(a.LineNumber,
                                [
                                    new IniIfBranch(a.LineNumber, "ps != 2 && ps != 4", IniExprParser.TryParse("ps != 2 && ps != 4", out _), [routeChain])
                                ]));
                            }
                            else
                            {
                                var bindStmt = new IniAssignmentStmt(
                                    a.LineNumber,
                                    IniStmtPhase.Normal,
                                    $"ps-t{nativeSlot}",
                                    $"ref {rhsClean}",
                                    IniBindModifier.Ref,
                                    CleanTargetExpr: rhsClean);
                                var arrayGuard = new IniIfChainStmt(a.LineNumber,
                                [
                                    new IniIfBranch(a.LineNumber, $"ps-t{nativeSlot}->array > 1", IniExprParser.TryParse($"ps-t{nativeSlot}->array > 1", out _), [bindStmt])
                                ]);
                                list.Add(new IniIfChainStmt(a.LineNumber,
                                [
                                    new IniIfBranch(a.LineNumber, "ps != 2 && ps != 4", IniExprParser.TryParse("ps != 2 && ps != 4", out _), [arrayGuard])
                                ]));
                            }
                            continue;
                        }

                        var keepKmcSlot = psSlot is >= 122 and <= 127;
                        if (!isUiOrBakeContext && psSlot >= 35 && !keepKmcSlot && !meg.RetainedInlineAuxPsSlots.Contains(psSlot))
                        {
                            continue;
                        }
                    }

                    if (!isUiOrBakeContext
                        && (RtSlotRegex.IsMatch(lhs)
                            || RtSlotRegex.IsMatch(rhsClean)
                            || PsUavSlotRegex.IsMatch(lhs)
                            || PsUavSlotRegex.IsMatch(rhsClean)
                            || capturedRtAliases.Contains(lhs)
                            || capturedRtAliases.Contains(rhsClean)))
                    {
                        continue;
                    }

                    if (!isUiOrBakeContext && highSlotBackupAliases.Contains(lhs))
                    {
                        continue;
                    }

                    // Rewrite RHS predicate expressions (`$\SlotFix\is_color_shader`, GBuffer pass probes in 3D sections).
                    if (a.Modifier == IniBindModifier.Direct
                        && (a.RightRawValue.Contains(@"\SlotFix\", StringComparison.OrdinalIgnoreCase)
                            || (is3dContext && (a.RightRawValue.Contains("o3 ", StringComparison.OrdinalIgnoreCase)
                                                || a.RightRawValue.Contains("oD ", StringComparison.OrdinalIgnoreCase)
                                                || a.RightRawValue.Contains("->Array", StringComparison.OrdinalIgnoreCase)))))
                    {
                        var newRhs = ZzzShaderContractCatalog.RewritePredicateExpression(
                            a.RightRawValue,
                            prunedShadowFilterLiterals,
                            neutralize3dGbufferPassProbes: is3dContext);
                        list.Add(a with { RightRawValue = newRhs, CleanTargetExpr = newRhs });
                        continue;
                    }

                    list.Add(a);
                    break;
                }

                case IniIfChainStmt ic:
                {
                    // Fold `if Resource225M3->Size == ...` (pruned captured CBV size dispatch) directly to its `else` fallback!
                    if (ic.Branches.Any(b => b.ConditionRaw is not null && ReferencesCapturedCbProperty(b.ConditionRaw, capturedCbAliases)))
                    {
                        var elseBranch = ic.Branches.FirstOrDefault(b => b.ConditionRaw is null);
                        if (elseBranch is not null)
                        {
                            list.AddRange(RewriteBlockStatements(
                                elseBranch.Body, meg, is3dContext, isUiOrBakeContext,
                                prunedShadowFilterLiterals, matCapHighSlotToNative, capturedCbAliases, capturedRtAliases, preservedVsCb1RelocationAliases, preservedCbPatchAliases, highSlotBackupAliases, matCapBackupAliases));
                        }
                        continue;
                    }

                    // For surviving CbvPatchCompute size dispatch chains (`if Resource->Size == N`), DX12 aligns CBV sizes
                    // to 256-byte boundaries (`(N + 255) & ~255`). Compute the largest N per `(resource, alignedSize)` bucket
                    // so the aligned size routes to the branch covering the full row count without truncation.
                    var maxUnalignedByCbBucket = preservedCbPatchAliases.Count > 0
                        ? CollectMaxUnalignedCbSizesByBucket(ic, preservedCbPatchAliases)
                        : null;

                    var rebuiltBranches = new List<IniIfBranch>(ic.Branches.Count);
                    var hitUnconditionalTrue = false;

                    var hasMultipleDrawTypeBranches = ic.Branches.Count(b =>
                        b.ConditionRaw?.Contains("DRAW_TYPE", StringComparison.OrdinalIgnoreCase) == true) > 1;
                    var allowFoldDrawType = is3dContext && !hasMultipleDrawTypeBranches
                        && !ic.Branches.Any(b => b.ConditionRaw is not null
                                                 && Regex.IsMatch(b.ConditionRaw, @"\bDRAW_TYPE\s*==\s*1\b", RegexOptions.IgnoreCase));

                    foreach (var br in ic.Branches)
                    {
                        // Drop branch if it binds a pruned Dynamic IB resource (`ib = ref Resource085` / `Resource229S`).
                        if (meg.PrunedDynamicIbResources.Count > 0
                            && BranchReferencesAnyResource(br.Body, meg.PrunedDynamicIbResources))
                        {
                            continue;
                        }

                        string? newCond = null;
                        if (br.ConditionRaw is not null)
                        {
                            if (ZzzShaderContractCatalog.ContainsSlotFixShaderPredicate(br.ConditionRaw))
                            {
                                meg.RequiresCharColorFilterIndex1 = true;
                            }
                            newCond = ZzzShaderContractCatalog.RewritePredicateExpression(
                                br.ConditionRaw,
                                prunedShadowFilterLiterals,
                                neutralize3dGbufferPassProbes: is3dContext,
                                foldSkinnedDrawTypeToTrue: allowFoldDrawType);
                            if (maxUnalignedByCbBucket is { Count: > 0 } && newCond is not null)
                            {
                                newCond = ExpandPreservedCbSizeAlignment(newCond, preservedCbPatchAliases, maxUnalignedByCbBucket);
                            }
                        }

                        if (newCond == "0")
                        {
                            continue;
                        }

                        var newBody = RewriteBlockStatements(
                            br.Body, meg, is3dContext, isUiOrBakeContext,
                            prunedShadowFilterLiterals, matCapHighSlotToNative, capturedCbAliases, capturedRtAliases, preservedVsCb1RelocationAliases, preservedCbPatchAliases, highSlotBackupAliases, matCapBackupAliases);

                        if (newCond is null || newCond == "1")
                        {
                            if (rebuiltBranches.Count == 0)
                            {
                                // Leading branch is unconditionally true (or only surviving `else` after dynamic-IB prune): unwrap!
                                list.AddRange(newBody);
                                hitUnconditionalTrue = true;
                                break;
                            }

                            rebuiltBranches.Add(new IniIfBranch(br.LineNumber, null, null, newBody));
                            break;
                        }

                        rebuiltBranches.Add(new IniIfBranch(
                            br.LineNumber,
                            newCond,
                            IniExprParser.TryParse(newCond, out _),
                            newBody));
                    }

                    if (hitUnconditionalTrue || rebuiltBranches.Count == 0)
                    {
                        continue;
                    }

                    if (rebuiltBranches.All(b => b.Body.Count == 0))
                    {
                        continue;
                    }

                    list.Add(ic with { Branches = rebuiltBranches });
                    break;
                }

                default:
                    list.Add(stmt);
                    break;
            }
        }

        return list;
    }

    /// <summary>
    /// When GS dissolve / Dynamic-IB transition shaders are pruned, any transition state-machine CommandList
    /// that interpolates <c>$curr</c> toward <c>$target</c> over <c>dt</c> and sets <c>$inTransition = $curr != $target</c>
    /// would otherwise leave a 0.35s delay window. Clamping <c>if $init == 0 { instant snap } else { timer lerp }</c>
    /// to always execute the instant-snap branch eliminates transition lag cleanly without guessing variable names!
    /// </summary>
    private static void ClampPrunedTransitionInterpolators(ModExecutionGraph meg)
    {
        foreach (var doc in meg.Documents.ToList())
        {
            foreach (var sec in doc.Sections.Where(s => s.Kind == IniSectionKind.CommandList).ToList())
            {
                var modified = false;
                var newStmts = new List<IniStmtNode>(sec.Statements.Count);

                foreach (var st in sec.Statements)
                {
                    if (st is IniIfChainStmt ic
                        && ic.Branches.Count == 2
                        && ic.Branches[0].ConditionRaw is { } c0
                        && ic.Branches[1].ConditionRaw is null
                        && Regex.IsMatch(c0.Trim(), @"^(?:!\s*\$[A-Za-z0-9_]+|\$[A-Za-z0-9_]+\s*==\s*0)(?:\s*\|\|\s*\$[A-Za-z0-9_]+\s*!=\s*0)?$")
                        && BranchContainsInequalityFlagAssign(ic.Branches[1].Body))
                    {
                        // Unwrap the instant-initialization branch so state toggles snap immediately on every frame!
                        newStmts.AddRange(ic.Branches[0].Body);
                        modified = true;
                        continue;
                    }
                    newStmts.Add(st);
                }

                if (modified)
                {
                    meg.ReplaceSectionStatements(sec, newStmts);
                }
            }
        }
    }

    private static bool BranchContainsInequalityFlagAssign(IReadOnlyList<IniStmtNode> body)
    {
        foreach (var s in body)
        {
            if (s is IniAssignmentStmt a
                && a.LeftTarget.StartsWith('$')
                && Regex.IsMatch(a.RightRawValue, @"^\$[A-Za-z0-9_]+\s*!=\s*\$[A-Za-z0-9_]+$"))
            {
                return true;
            }
        }
        return false;
    }

    private static readonly Regex ResourceCbSizeEqRegex = new(
        @"(?<res>Resource[A-Za-z0-9_\\]+)\s*->\s*(?:size|byte_size)\s*==\s*(?<num>\d+)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static HashSet<string> CollectPreservedCbPatchAliases(ModExecutionGraph meg)
    {
        var preserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (secName, info) in meg.ClassifiedShaders)
        {
            if (info.Category != HlslSemanticCategory.CbvPatchCompute
                || meg.PrunedSectionNames.Contains(secName))
            {
                continue;
            }

            var found = meg.FindSection(secName);
            if (found is null) continue;

            foreach (var a in EnumerateAllAssignments(found.Value.Section.Statements))
            {
                var lhs = a.LeftTarget.Trim();
                var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                {
                    preserved.Add(lhs);
                }
                if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                {
                    preserved.Add(rhs);
                }
            }
        }
        return preserved;
    }

    private static Dictionary<(string Resource, int AlignedSize), int> CollectMaxUnalignedCbSizesByBucket(
        IniIfChainStmt ic,
        HashSet<string> preservedCbPatchAliases)
    {
        var maxByBucket = new Dictionary<(string Resource, int AlignedSize), int>();
        foreach (var br in ic.Branches)
        {
            if (br.ConditionRaw is null) continue;
            foreach (Match m in ResourceCbSizeEqRegex.Matches(br.ConditionRaw))
            {
                var res = m.Groups["res"].Value;
                if (!preservedCbPatchAliases.Contains(res)) continue;
                if (!int.TryParse(m.Groups["num"].Value, out var size) || size <= 0 || (size % 256) == 0) continue;

                var aligned = ((size + 255) / 256) * 256;
                var key = (res.ToLowerInvariant(), aligned);
                if (!maxByBucket.TryGetValue(key, out var prev) || size > prev)
                {
                    maxByBucket[key] = size;
                }
            }
        }
        return maxByBucket;
    }

    private static string ExpandPreservedCbSizeAlignment(
        string cond,
        HashSet<string> preservedCbPatchAliases,
        Dictionary<(string Resource, int AlignedSize), int> maxUnalignedByCbBucket)
    {
        var existingPairs = new HashSet<(string Resource, int Size)>();
        foreach (Match em in ResourceCbSizeEqRegex.Matches(cond))
        {
            if (int.TryParse(em.Groups["num"].Value, out var existingSize) && existingSize > 0)
            {
                existingPairs.Add((em.Groups["res"].Value.ToLowerInvariant(), existingSize));
            }
        }

        return ResourceCbSizeEqRegex.Replace(cond, m =>
        {
            var res = m.Groups["res"].Value;
            if (!preservedCbPatchAliases.Contains(res))
            {
                return m.Value;
            }

            if (!int.TryParse(m.Groups["num"].Value, out var size) || size <= 0)
            {
                return m.Value;
            }

            if ((size % 256) == 0)
            {
                return $"{res}->size == {size}";
            }

            var aligned = ((size + 255) / 256) * 256;
            var key = (res.ToLowerInvariant(), aligned);
            if (maxUnalignedByCbBucket.TryGetValue(key, out var maxSize)
                && maxSize == size
                && !existingPairs.Contains(key))
            {
                existingPairs.Add(key);
                return $"({res}->size == {size} || {res}->size == {aligned})";
            }

            return $"{res}->size == {size}";
        });
    }

    private static bool ReferencesCapturedCbProperty(string cond, HashSet<string> capturedCbAliases)
    {
        foreach (var alias in capturedCbAliases)
        {
            if (cond.Contains(alias + "->", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool BranchReferencesAnyResource(IReadOnlyList<IniStmtNode> stmts, HashSet<string> targetResources)
    {
        var bindsValidStaticIb = false;
        foreach (var s in stmts)
        {
            if (s is IniAssignmentStmt a && a.LeftTarget.Trim().Equals("ib", StringComparison.OrdinalIgnoreCase))
            {
                var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                if (targetResources.Contains(rhs))
                {
                    return true;
                }
                if (!string.IsNullOrEmpty(rhs) && !rhs.Equals("null", StringComparison.OrdinalIgnoreCase))
                {
                    bindsValidStaticIb = true;
                }
            }
        }

        if (bindsValidStaticIb)
        {
            return false;
        }

        foreach (var s in stmts)
        {
            if (s is IniIfChainStmt ic
                && ic.Branches.Count > 0
                && ic.Branches.All(b => BranchReferencesAnyResource(b.Body, targetResources)))
            {
                return true;
            }
        }
        return false;
    }

    private static HashSet<string> CollectEligiblePreSkinVbStreamWorkResources(ModExecutionGraph meg)
    {
        var eligibleCmdLists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ibCallerCmdLists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var vbSections = new List<IniSectionNode>();

        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections.Where(s => s.Kind == IniSectionKind.TextureOverride))
            {
                var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var st in sec.Statements.OfType<IniAssignmentStmt>())
                {
                    if (st.Phase == IniStmtPhase.Normal && !props.ContainsKey(st.LeftTarget.Trim()))
                    {
                        props[st.LeftTarget.Trim()] = (st.CleanTargetExpr ?? st.RightRawValue).Trim();
                    }
                }
                if (!props.ContainsKey("hash")) continue;

                var isIbDraw = props.ContainsKey("ib") || props.ContainsKey("match_first_index") || props.ContainsKey("match_index_count");
                if (isIbDraw)
                {
                    CollectTransitiveCalledCommandLists(meg, sec.Statements, ibCallerCmdLists);
                }
                else
                {
                    vbSections.Add(sec);
                }
            }
        }

        // Collect CommandLists AND inline DRAW_TYPE == 1 branches of VB sections.
        var candidateWorkRes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var vbSec in vbSections)
        {
            var dt1Cmds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ic in EnumerateIfChainsRecursive(vbSec.Statements))
            {
                foreach (var br in ic.Branches)
                {
                    if (br.ConditionRaw is not null && Regex.IsMatch(br.ConditionRaw, @"\bDRAW_TYPE\s*==\s*1\b", RegexOptions.IgnoreCase))
                    {
                        CollectTransitiveCalledCommandLists(meg, br.Body, dt1Cmds);
                        foreach (var a in EnumerateAllAssignments(br.Body))
                        {
                            var lhs = a.LeftTarget.Trim();
                            var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                            if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                                && (a.Modifier == IniBindModifier.Copy || a.Modifier == IniBindModifier.Ref)
                                && (rhs.Equals("vb0", StringComparison.OrdinalIgnoreCase) || rhs.Equals("vb2", StringComparison.OrdinalIgnoreCase)))
                            {
                                candidateWorkRes.Add(lhs);
                            }
                        }
                    }
                }
            }
            if (dt1Cmds.Count == 0) continue;

            // Also include pre-branch top-level `CommandList`s on the same VB section that assign a static `vb2` and copy `vb2`.
            foreach (var st in vbSec.Statements)
            {
                if (st is IniRunStmt r)
                {
                    var found = meg.FindSection(r.TargetSection);
                    if (found is { Section.Kind: IniSectionKind.CommandList } f && AssignsVbStreamCopy(f.Section.Statements, "vb2"))
                    {
                        CollectTransitiveCalledCommandLists(meg, [r], dt1Cmds);
                    }
                }
            }

            foreach (var cmdName in dt1Cmds)
            {
                if (!ibCallerCmdLists.Contains(cmdName))
                {
                    eligibleCmdLists.Add(cmdName);
                }
            }
        }

        if (eligibleCmdLists.Count == 0 && candidateWorkRes.Count == 0)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        // Collect all `ResourceX = copy vb0/vb2` targets inside eligible CommandLists.
        var writersByRes = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var cmdName in eligibleCmdLists)
        {
            var found = meg.FindSection(cmdName);
            if (found is null) continue;
            foreach (var a in EnumerateAllAssignments(found.Value.Section.Statements))
            {
                var lhs = a.LeftTarget.Trim();
                var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                    && (a.Modifier == IniBindModifier.Copy || a.Modifier == IniBindModifier.Ref)
                    && (rhs.Equals("vb0", StringComparison.OrdinalIgnoreCase) || rhs.Equals("vb2", StringComparison.OrdinalIgnoreCase)))
                {
                    candidateWorkRes.Add(lhs);
                }
            }
        }

        // Index all CustomShader writers per resource.
        foreach (var (csName, _) in meg.ClassifiedShaders)
        {
            foreach (var u in CollectWrittenUavResources(meg, csName))
            {
                if (!writersByRes.TryGetValue(u, out var set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    writersByRes[u] = set;
                }
                set.Add(csName);
            }
        }

        var eligibleWork = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var res in candidateWorkRes)
        {
            if (!writersByRes.TryGetValue(res, out var writers) || writers.Count == 0)
            {
                continue;
            }
            var allPortable = writers.All(w =>
                meg.ClassifiedShaders.TryGetValue(w, out var info)
                && info.Category == HlslSemanticCategory.VertexMorphCompute
                && info.Sm6CompileSucceeded
                && HasOnlyPortablePreSkinSrvInputs(meg, w, writersByRes, new HashSet<string>(StringComparer.OrdinalIgnoreCase)));
            if (allPortable)
            {
                eligibleWork.Add(res);
            }
        }
        return eligibleWork;
    }

    private static bool HasOnlyPortablePreSkinSrvInputs(
        ModExecutionGraph meg,
        string shaderName,
        Dictionary<string, HashSet<string>> writersByRes,
        HashSet<string> visitingShaders)
    {
        if (!visitingShaders.Add(shaderName)) return true;
        if (HasOnlyStaticFileBackedSrvInputs(meg, shaderName)) return true;

        var found = meg.FindSection(shaderName);
        if (found is null) return false;

        foreach (var st in found.Value.Section.Statements)
        {
            if (st is IniDrawStmt ds && ds.DrawCommand.Trim().StartsWith("dispatch", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            if (st is not IniAssignmentStmt a) continue;
            var lhs = a.LeftTarget.Trim();
            if (!lhs.StartsWith("cs-t", StringComparison.OrdinalIgnoreCase)) continue;
            var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
            if (rhs.Equals("null", StringComparison.OrdinalIgnoreCase)) continue;
            if (meg.ExternalSeedResourceNames.Contains(rhs)) continue;
            if (meg.Resources.TryGetValue(rhs, out var rNode) && rNode.ResolvedVfsPath is not null) continue;

            if (writersByRes.TryGetValue(rhs, out var upstreamWriters) && upstreamWriters.Count > 0)
            {
                var upstreamOk = upstreamWriters.All(uw =>
                    meg.ClassifiedShaders.TryGetValue(uw, out var uInfo)
                    && uInfo.Category == HlslSemanticCategory.VertexMorphCompute
                    && uInfo.Sm6CompileSucceeded
                    && HasOnlyPortablePreSkinSrvInputs(meg, uw, writersByRes, visitingShaders));
                if (upstreamOk) continue;
            }

            return false;
        }

        return true;
    }

    private static bool AssignsVbStreamCopy(IReadOnlyList<IniStmtNode> stmts, string vbReg)
    {
        return EnumerateAllAssignments(stmts).Any(a =>
            a.LeftTarget.Trim().StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
            && a.Modifier == IniBindModifier.Copy
            && (a.CleanTargetExpr ?? a.RightRawValue).Trim().Equals(vbReg, StringComparison.OrdinalIgnoreCase));
    }

    private static void CollectTransitiveCalledCommandLists(
        ModExecutionGraph meg,
        IReadOnlyList<IniStmtNode> stmts,
        HashSet<string> visited)
    {
        foreach (var r in EnumerateAllRuns(stmts))
        {
            var tgt = r.TargetSection.Trim();
            if (!tgt.StartsWith("CommandList", StringComparison.OrdinalIgnoreCase) || !visited.Add(tgt))
            {
                continue;
            }
            var found = meg.FindSection(tgt);
            if (found is { Section.Kind: IniSectionKind.CommandList } f)
            {
                CollectTransitiveCalledCommandLists(meg, f.Section.Statements, visited);
            }
        }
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

    private static HashSet<string> CollectRuntimeCopiedVbResources(
        IEnumerable<IniDocumentNode> docs,
        HashSet<string> eligiblePreSkinWorkResources)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in docs)
        {
            foreach (var sec in doc.Sections)
            {
                foreach (var a in EnumerateAllAssignments(sec.Statements))
                {
                    var lhs = a.LeftTarget.Trim();
                    var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                        && (a.Modifier == IniBindModifier.Copy || a.Modifier == IniBindModifier.Ref)
                        && (rhs.Equals("vb0", StringComparison.OrdinalIgnoreCase)
                            || rhs.Equals("vb2", StringComparison.OrdinalIgnoreCase)))
                    {
                        // Note: only treat as post-skin runtime copy when inside a CommandList
                        // and NOT part of an eligible static-file-backed DRAW_TYPE==1 PreSkin stream pipeline.
                        if (sec.Kind == IniSectionKind.CommandList
                            && !eligiblePreSkinWorkResources.Contains(lhs))
                        {
                            set.Add(lhs);
                        }
                    }
                }
            }
        }
        return set;
    }

    /// <summary>
    /// Preserves cross-part <c>vs-cb1</c> SkinnedMeshRenderer root-matrix swap aliases inside <c>[TextureOverride*]</c>
    /// (e.g. <c>ResourceEllenLegsCB1 = copy vs-cb1 unless_null</c> in <c>HairA</c> paired with <c>vs-cb1 = ResourceEllenLegsCB1</c>
    /// and <c>ResourceEllenBodyCB1 = ref vs-cb1</c> in <c>BodyA</c>) so <c>V3ScheduleEmitter.RelocateCrossPartVsCb1BorrowedDraws</c>
    /// relocates the borrowed sub-draws into the producer part's native <c>vs-cb1</c> draw pass instead of merging them under the wrong root matrix.
    /// </summary>
    private static HashSet<string> CollectCrossPartVsCb1RelocationAliases(IEnumerable<IniDocumentNode> docs)
    {
        var docList = docs.ToList();
        var copiedInTextureOverride = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var savedOrCopiedFromVsCb1 = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var assignedToVsCb1 = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var propertyOrSrvCoupled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var doc in docList)
        {
            foreach (var sec in doc.Sections)
            {
                foreach (var a in EnumerateAllAssignments(sec.Statements))
                {
                    var lhs = a.LeftTarget.Trim();
                    var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();

                    if (sec.Kind == IniSectionKind.TextureOverride
                        && lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                        && rhs.Equals("vs-cb1", StringComparison.OrdinalIgnoreCase))
                    {
                        savedOrCopiedFromVsCb1.Add(lhs);
                        if (a.Modifier == IniBindModifier.Copy)
                        {
                            copiedInTextureOverride.Add(lhs);
                        }
                    }

                    if (sec.Kind == IniSectionKind.TextureOverride
                        && lhs.Equals("vs-cb1", StringComparison.OrdinalIgnoreCase)
                        && rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                    {
                        assignedToVsCb1.Add(rhs);
                    }

                    if (Regex.IsMatch(lhs, @"^(?:cs|vs|ps|gs|hs|ds)-t\d+$", RegexOptions.IgnoreCase)
                        && rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase))
                    {
                        propertyOrSrvCoupled.Add(rhs);
                    }

                    foreach (Match pm in Regex.Matches(a.RightRawValue, @"\b(Resource[\p{L}\p{Nd}_.\-]+)->", RegexOptions.IgnoreCase))
                    {
                        propertyOrSrvCoupled.Add(pm.Groups[1].Value);
                    }
                }

                foreach (var cond in EnumerateAllConditions(sec.Statements))
                {
                    foreach (Match pm in Regex.Matches(cond, @"\b(Resource[\p{L}\p{Nd}_.\-]+)->", RegexOptions.IgnoreCase))
                    {
                        propertyOrSrvCoupled.Add(pm.Groups[1].Value);
                    }
                }
            }
        }

        var hasActiveCrossPartSwap = copiedInTextureOverride.Any(alias =>
            assignedToVsCb1.Contains(alias) && !propertyOrSrvCoupled.Contains(alias));
        if (!hasActiveCrossPartSwap)
        {
            return [];
        }

        var preserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var alias in savedOrCopiedFromVsCb1)
        {
            if (assignedToVsCb1.Contains(alias) && !propertyOrSrvCoupled.Contains(alias))
            {
                preserved.Add(alias);
            }
        }
        return preserved;
    }

    private static IEnumerable<string> EnumerateAllConditions(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var s in stmts)
        {
            if (s is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    if (!string.IsNullOrEmpty(br.ConditionRaw))
                    {
                        yield return br.ConditionRaw;
                    }
                    foreach (var child in EnumerateAllConditions(br.Body))
                    {
                        yield return child;
                    }
                }
            }
        }
    }

    private static HashSet<string> CollectCapturedCbResourceAliases(
        IEnumerable<IniDocumentNode> docs,
        HashSet<string> preservedVsCb1RelocationAliases)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in docs)
        {
            foreach (var sec in doc.Sections)
            {
                foreach (var a in EnumerateAllAssignments(sec.Statements))
                {
                    var lhs = a.LeftTarget.Trim();
                    var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                        && VsPsCbSlotRegex.IsMatch(rhs)
                        && !preservedVsCb1RelocationAliases.Contains(lhs))
                    {
                        set.Add(lhs);
                    }
                }
            }
        }
        return set;
    }

    private static HashSet<string> CollectHighSlotBackupResourceAliases(
        IEnumerable<IniDocumentNode> docs,
        HashSet<string> uiOrBakeHelperCmdLists,
        Dictionary<int, int> matCapHighSlotToNative,
        HashSet<int> retainedInlineAuxPsSlots,
        out Dictionary<string, int> matCapBackupAliases)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        matCapBackupAliases = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in docs)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind is IniSectionKind.CustomShader or IniSectionKind.Present
                    || uiOrBakeHelperCmdLists.Contains(sec.Name))
                {
                    continue;
                }
                foreach (var a in EnumerateAllAssignments(sec.Statements))
                {
                    var lhs = a.LeftTarget.Trim();
                    var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    var m = HighPsSrvSlotRegex.Match(rhs);
                    if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                        && m.Success
                        && int.TryParse(m.Groups["slot"].Value, out var slot)
                        && slot >= 35
                        && !retainedInlineAuxPsSlots.Contains(slot))
                    {
                        if (matCapHighSlotToNative.ContainsKey(slot))
                        {
                            matCapBackupAliases[lhs] = slot;
                        }
                        else
                        {
                            set.Add(lhs);
                        }
                    }
                }
            }
        }
        foreach (var mcAlias in matCapBackupAliases.Keys)
        {
            set.Remove(mcAlias);
        }
        return set;
    }

    private static List<string> CollectWrittenUavResources(ModExecutionGraph meg, string shaderSectionName)
    {
        var list = new List<string>();
        var found = meg.FindSection(shaderSectionName);
        if (found is null) return list;

        foreach (var a in EnumerateAllAssignments(found.Value.Section.Statements))
        {
            if (a.Phase == IniStmtPhase.Post) continue;
            var lhs = a.LeftTarget.Trim();
            if (lhs.StartsWith("cs-u", StringComparison.OrdinalIgnoreCase)
                || lhs.StartsWith("ps-u", StringComparison.OrdinalIgnoreCase))
            {
                var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase) && !list.Contains(rhs, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(rhs);
                }
            }
        }
        return list;
    }

    private static bool IsOutputSlotName(string lhs)
    {
        if (lhs.StartsWith("cs-u", StringComparison.OrdinalIgnoreCase)
            || lhs.StartsWith("ps-u", StringComparison.OrdinalIgnoreCase)
            || lhs.StartsWith("gs-u", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (lhs.Length >= 2 && (lhs[0] is 'u' or 'U') && char.IsAsciiDigit(lhs[1]))
        {
            return true;
        }
        if (lhs.Length == 2 && (lhs[0] is 'o' or 'O') && char.IsAsciiDigit(lhs[1]))
        {
            return true;
        }
        return false;
    }

    private static bool IsInputSlotName(string lhs)
    {
        if (lhs.Equals("cs-t120", StringComparison.OrdinalIgnoreCase)
            || lhs.Equals("vs-t120", StringComparison.OrdinalIgnoreCase)
            || lhs.Equals("ps-t120", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return lhs.StartsWith("cs-t", StringComparison.OrdinalIgnoreCase)
            || lhs.StartsWith("cs-cb", StringComparison.OrdinalIgnoreCase)
            || lhs.StartsWith("ps-t", StringComparison.OrdinalIgnoreCase)
            || lhs.StartsWith("vs-t", StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> CollectAllWrittenOutputResources(ModExecutionGraph meg, string shaderSectionName)
    {
        var list = new List<string>();
        var found = meg.FindSection(shaderSectionName);
        if (found is not null)
        {
            foreach (var a in EnumerateAllAssignments(found.Value.Section.Statements))
            {
                if (a.Phase == IniStmtPhase.Post) continue;
                var lhs = a.LeftTarget.Trim();
                if (!IsOutputSlotName(lhs)) continue;
                var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase) && !list.Contains(rhs, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(rhs);
                }
            }
        }

        if (meg.FlowContext.CallerBoundSlotsByShader is not null
            && meg.FlowContext.CallerBoundSlotsByShader.TryGetValue(shaderSectionName, out var callerSlots))
        {
            foreach (var (slot, vals) in callerSlots)
            {
                if (!IsOutputSlotName(slot)) continue;
                foreach (var rhs in vals)
                {
                    if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase) && !list.Contains(rhs, StringComparer.OrdinalIgnoreCase))
                    {
                        list.Add(rhs);
                    }
                }
            }
        }

        return list;
    }

    private static List<string> CollectAllReadInputResources(ModExecutionGraph meg, string shaderSectionName)
    {
        var list = new List<string>();
        var found = meg.FindSection(shaderSectionName);
        if (found is not null)
        {
            foreach (var a in EnumerateAllAssignments(found.Value.Section.Statements))
            {
                if (a.Phase == IniStmtPhase.Post) continue;
                var lhs = a.LeftTarget.Trim();
                if (!IsInputSlotName(lhs)) continue;
                var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase) && !list.Contains(rhs, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(rhs);
                }
            }
        }

        if (meg.FlowContext.CallerBoundSlotsByShader is not null
            && meg.FlowContext.CallerBoundSlotsByShader.TryGetValue(shaderSectionName, out var callerSlots))
        {
            foreach (var (slot, vals) in callerSlots)
            {
                if (!IsInputSlotName(slot)) continue;
                foreach (var rhs in vals)
                {
                    if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase) && !list.Contains(rhs, StringComparer.OrdinalIgnoreCase))
                    {
                        list.Add(rhs);
                    }
                }
            }
        }

        return list;
    }

    private static bool HasOnlyStaticFileBackedSrvInputs(ModExecutionGraph meg, string shaderName)
    {
        var found = meg.FindSection(shaderName);
        if (found is null) return false;
        var seenAnySrv = false;
        foreach (var st in found.Value.Section.Statements)
        {
            if (st is IniDrawStmt ds && ds.DrawCommand.Trim().StartsWith("dispatch", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            if (st is not IniAssignmentStmt a) continue;
            var lhs = a.LeftTarget.Trim();
            if (!lhs.StartsWith("cs-t", StringComparison.OrdinalIgnoreCase)) continue;
            var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
            if (rhs.Equals("null", StringComparison.OrdinalIgnoreCase)) continue;
            seenAnySrv = true;
            if (!meg.Resources.TryGetValue(rhs, out var rNode) || rNode.ResolvedVfsPath is null)
            {
                return false;
            }
        }
        return seenAnySrv;
    }

    private static bool IsCoInvokedWithPrunedShader(
        ModExecutionGraph meg,
        string candidateShaderName,
        HashSet<string> prunedShaders)
    {
        foreach (var (_, callees) in meg.CallGraph)
        {
            if (callees.Contains(candidateShaderName) && callees.Any(prunedShaders.Contains))
            {
                return true;
            }
        }
        return false;
    }

    private static HashSet<string> CollectUiAndDedicatedBakeHelperCmdLists(
        ModExecutionGraph meg,
        HashSet<string> uiShaders,
        HashSet<string> bakeShaders)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (uiShaders.Count == 0 && bakeShaders.Count == 0)
        {
            return result;
        }

        var cmdKinds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cmdWithDraws = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var textureOverrideReachable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var threeDQueue = new Queue<string>();

        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (meg.PrunedSectionNames.Contains(sec.Name))
                {
                    continue;
                }

                if (sec.Kind == IniSectionKind.CommandList)
                {
                    cmdKinds.Add(sec.Name);
                    if (ContainsAnyDrawStmt(sec.Statements))
                    {
                        cmdWithDraws.Add(sec.Name);
                    }
                }
                else if (sec.Kind == IniSectionKind.TextureOverride && textureOverrideReachable.Add(sec.Name))
                {
                    threeDQueue.Enqueue(sec.Name);
                }
            }
        }

        while (threeDQueue.Count > 0)
        {
            var cur = threeDQueue.Dequeue();
            if (!meg.CallGraph.TryGetValue(cur, out var callees)) continue;
            foreach (var callee in callees)
            {
                if (!meg.PrunedSectionNames.Contains(callee) && textureOverrideReachable.Add(callee))
                {
                    threeDQueue.Enqueue(callee);
                }
            }
        }

        // 1) 2D UI Overlay closure (restricted to sections NOT reachable from 3D [TextureOverride*] draws):
        //    preserves `ps-t100 = ref ResourceAtlas` inside 2D UI helper CommandLists (`[Present] -> CommandList007 -> CommandList102`).
        if (uiShaders.Count > 0)
        {
            var uiCallers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var changed = true;
            while (changed)
            {
                changed = false;
                foreach (var (caller, callees) in meg.CallGraph)
                {
                    if (textureOverrideReachable.Contains(caller) || uiCallers.Contains(caller))
                    {
                        continue;
                    }
                    if (callees.Any(c => uiShaders.Contains(c) || uiCallers.Contains(c)))
                    {
                        uiCallers.Add(caller);
                        changed = true;
                    }
                }
            }

            var downQueue = new Queue<string>();
            foreach (var s in uiCallers.Where(cmdKinds.Contains))
            {
                if (result.Add(s))
                {
                    downQueue.Enqueue(s);
                }
            }
            foreach (var ui in uiShaders)
            {
                downQueue.Enqueue(ui);
            }

            while (downQueue.Count > 0)
            {
                var cur = downQueue.Dequeue();
                if (!meg.CallGraph.TryGetValue(cur, out var callees)) continue;
                foreach (var callee in callees)
                {
                    if (cmdKinds.Contains(callee)
                        && !textureOverrideReachable.Contains(callee)
                        && result.Add(callee))
                    {
                        downQueue.Enqueue(callee);
                    }
                }
            }
        }

        // 2) Offscreen Bake helpers:
        //    (a) any helper CommandList called downward BY a SelfContainedOffscreenBake CustomShader, and
        //    (b) dedicated baker-only wrapper CommandLists (zero 3D draw statements, and every callee is either
        //        a bakeShader or another dedicated baker-only wrapper, e.g. `CommandList088 -> CustomShader028/029`),
        //        WITHOUT walking upward into 3D character draw callers (`CommandList089 -> CommandList031 -> CommandList017`).
        if (bakeShaders.Count > 0)
        {
            var bakeDownQueue = new Queue<string>(bakeShaders);
            while (bakeDownQueue.Count > 0)
            {
                var cur = bakeDownQueue.Dequeue();
                if (!meg.CallGraph.TryGetValue(cur, out var callees)) continue;
                foreach (var callee in callees)
                {
                    if (cmdKinds.Contains(callee) && result.Add(callee))
                    {
                        bakeDownQueue.Enqueue(callee);
                    }
                }
            }

            var addedWrapper = true;
            while (addedWrapper)
            {
                addedWrapper = false;
                foreach (var cmd in cmdKinds)
                {
                    if (result.Contains(cmd) || cmdWithDraws.Contains(cmd))
                    {
                        continue;
                    }
                    if (!meg.CallGraph.TryGetValue(cmd, out var callees) || callees.Count == 0)
                    {
                        continue;
                    }
                    var activeCallees = callees.Where(c => !meg.PrunedSectionNames.Contains(c)).ToList();
                    if (activeCallees.Count > 0
                        && activeCallees.Any(c => bakeShaders.Contains(c) || result.Contains(c))
                        && activeCallees.All(c => bakeShaders.Contains(c) || result.Contains(c)))
                    {
                        result.Add(cmd);
                        addedWrapper = true;
                    }
                }
            }
        }

        return result;
    }

    private static bool ContainsAnyDrawStmt(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var s in stmts)
        {
            if (s is IniDrawStmt) return true;
            if (s is IniIfChainStmt ic && ic.Branches.Any(b => ContainsAnyDrawStmt(b.Body)))
            {
                return true;
            }
        }
        return false;
    }

    private static IEnumerable<IniRunStmt> EnumerateAllRuns(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var s in stmts)
        {
            if (s is IniRunStmt r) yield return r;
            else if (s is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    foreach (var child in EnumerateAllRuns(br.Body)) yield return child;
                }
            }
        }
    }

    private static HashSet<string> CollectCapturedRtResourceAliases(
        IEnumerable<IniDocumentNode> docs,
        HashSet<string> uiOrBakeHelperCmdLists)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var aliasEdges = new List<(string Lhs, string Rhs)>();
        foreach (var doc in docs)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind is IniSectionKind.CustomShader or IniSectionKind.Present
                    || uiOrBakeHelperCmdLists.Contains(sec.Name))
                {
                    continue;
                }
                foreach (var a in EnumerateAllAssignments(sec.Statements))
                {
                    var lhs = a.LeftTarget.Trim();
                    var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase) && RtSlotRegex.IsMatch(rhs))
                    {
                        set.Add(lhs);
                    }
                    else if (lhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                             && rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                             && a.Modifier is IniBindModifier.Copy or IniBindModifier.Ref)
                    {
                        aliasEdges.Add((lhs, rhs));
                    }
                }
            }
        }

        var propagated = true;
        while (propagated)
        {
            propagated = false;
            foreach (var (lhs, rhs) in aliasEdges)
            {
                if (set.Contains(rhs) && set.Add(lhs))
                {
                    propagated = true;
                }
            }
        }
        return set;
    }

    private static readonly Regex VarRefInExprRegex = new(
        @"\$(?:\\[^\\\s]+\\)?[A-Za-z0-9_]+",
        RegexOptions.Compiled);

    private static readonly Regex HashHex8Regex = new(
        @"^[0-9a-fA-F]{8}$",
        RegexOptions.Compiled);

    private static readonly Regex IniParamKeyRegex = new(
        @"^(?<comp>[xyzw])(?<slot>\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private sealed record SalvagedGameCbShaderCandidate(
        string ShaderName,
        List<IniStmtNode> StaticTexStmts,
        ExtractedPsOutputEpilogue? Epilogue,
        List<(string Key, string ValueExpr)> TopPreDrawIniParams,
        List<(string Key, string ValueExpr)> PostDrawResetIniParams);

    private sealed record SalvagedOverrideInvocation(
        string ShaderName,
        SalvagedGameCbShaderCandidate Candidate,
        string ProbeFlagVar,
        string? RemainingGuardExpr,
        Dictionary<string, List<IniAssignmentStmt>> PreludeAssignsByVar);

    /// <summary>
    /// Salvages portable static-file <c>ps-t0..15 = Resource*</c> texture overrides and pure <c>SV_Target0</c>
    /// DXIL post-tint epilogues (<c>.dxilp</c>) out of pruned <see cref="HlslSemanticCategory.GameCbCoupledEffect"/>
    /// <c>CustomShader</c> sections (with <c>draw = from_caller</c>) when invoked via the classic DX11 pattern:
    /// <c>[TextureOverride(ibHash)] $flag = 1</c> -&gt; <c>[ShaderOverride] checktextureoverride = ib; if $flag ... run = CustomShader</c>.
    /// </summary>
    private static void SalvagePrunedGameCbShaderTextureOverrides(
        ModExecutionGraph meg,
        HashSet<string> prunedShaders,
        out HashSet<string> epilogueSalvagedShaders)
    {
        epilogueSalvagedShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (prunedShaders.Count == 0)
        {
            return;
        }

        // 1. Extract salvageable static texture binding trees & DXIL output epilogues from pruned GameCbCoupledEffect CustomShaders.
        var salvagedByShader = new Dictionary<string, SalvagedGameCbShaderCandidate>(StringComparer.OrdinalIgnoreCase);
        var epilogueCacheByVfsPath = new Dictionary<string, ExtractedPsOutputEpilogue?>(StringComparer.OrdinalIgnoreCase);

        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind != IniSectionKind.CustomShader
                    || !prunedShaders.Contains(sec.Name)
                    || !meg.ClassifiedShaders.TryGetValue(sec.Name, out var info)
                    || info.Category != HlslSemanticCategory.GameCbCoupledEffect)
                {
                    continue;
                }

                if (!TrySplitAroundFromCallerDraw(sec.Statements, out var preDrawStmts, out var postDrawStmts))
                {
                    continue;
                }

                ExtractedPsOutputEpilogue? epilogue = null;
                var psAssign = sec.Statements
                    .OfType<IniAssignmentStmt>()
                    .FirstOrDefault(a => a.LeftTarget.Trim().Equals("ps", StringComparison.OrdinalIgnoreCase));
                if (psAssign is not null)
                {
                    var rawPsPath = (psAssign.CleanTargetExpr ?? psAssign.RightRawValue).Trim();
                    var resolvedPsPath = meg.Vfs.ResolvePath(doc.BaseDirPosix, rawPsPath);
                    if (!string.IsNullOrEmpty(resolvedPsPath) && meg.Vfs.HasBytes(resolvedPsPath))
                    {
                        if (!epilogueCacheByVfsPath.TryGetValue(resolvedPsPath, out epilogue))
                        {
                            var hlslText = D3dxIniParser.DecodeUtf8(meg.Vfs.ReadBytes(resolvedPsPath));
                            epilogue = PsOutputEpilogueExtractor.TryExtract(hlslText, resolvedPsPath);
                            epilogueCacheByVfsPath[resolvedPsPath] = epilogue;
                        }
                    }
                }

                var extractedTexStmts = ExtractPortableStaticPsTextureStmts(
                    preDrawStmts,
                    meg,
                    epilogue?.ReferencedIniParamKeys);

                var topPreIniParams = new List<(string Key, string ValueExpr)>();
                var postResetIniParams = new List<(string Key, string ValueExpr)>();
                if (epilogue is not null)
                {
                    foreach (var st in preDrawStmts)
                    {
                        if (st is IniAssignmentStmt a)
                        {
                            var key = a.LeftTarget.Trim().ToLowerInvariant();
                            if (IniParamKeyRegex.IsMatch(key) && epilogue.ReferencedIniParamKeys.Contains(key))
                            {
                                topPreIniParams.Add((key, a.RightRawValue.Trim()));
                            }
                        }
                    }

                    foreach (var a in EnumerateAllAssignments(postDrawStmts))
                    {
                        var key = a.LeftTarget.Trim().ToLowerInvariant();
                        if (IniParamKeyRegex.IsMatch(key) && epilogue.ReferencedIniParamKeys.Contains(key))
                        {
                            postResetIniParams.Add((key, a.RightRawValue.Trim()));
                        }
                    }
                }

                if (extractedTexStmts.Count > 0 || epilogue is not null)
                {
                    salvagedByShader[sec.Name] = new SalvagedGameCbShaderCandidate(
                        sec.Name,
                        extractedTexStmts,
                        epilogue,
                        topPreIniParams,
                        postResetIniParams);
                }
            }
        }

        if (salvagedByShader.Count == 0)
        {
            return;
        }

        // 2. Index flag-probe TextureOverrides (`hash = <8-hex>`, only `$flag = <num>` assignments).
        var probeOverridesByFlagVar = new Dictionary<string, List<IniSectionNode>>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind != IniSectionKind.TextureOverride)
                {
                    continue;
                }

                string? ibHash = null;
                var flagVars = new List<string>();
                var isPureFlagProbe = true;
                foreach (var st in sec.Statements)
                {
                    if (st is not IniAssignmentStmt a)
                    {
                        isPureFlagProbe = false;
                        break;
                    }

                    var lhs = a.LeftTarget.Trim();
                    var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                    if (lhs.Equals("hash", StringComparison.OrdinalIgnoreCase))
                    {
                        if (HashHex8Regex.IsMatch(rhs))
                        {
                            ibHash = rhs;
                        }
                        continue;
                    }
                    if (lhs.Equals("match_first_index", StringComparison.OrdinalIgnoreCase)
                        || lhs.Equals("match_index_count", StringComparison.OrdinalIgnoreCase)
                        || lhs.Equals("match_priority", StringComparison.OrdinalIgnoreCase)
                        || lhs.Equals("allow_duplicate_hash", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (lhs.StartsWith('$') && double.TryParse(rhs, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var numVal) && numVal != 0.0)
                    {
                        flagVars.Add(lhs);
                        continue;
                    }

                    isPureFlagProbe = false;
                    break;
                }

                if (!isPureFlagProbe || ibHash is null || flagVars.Count == 0)
                {
                    continue;
                }

                foreach (var fv in flagVars)
                {
                    if (!probeOverridesByFlagVar.TryGetValue(fv, out var list))
                    {
                        list = [];
                        probeOverridesByFlagVar[fv] = list;
                    }
                    list.Add(sec);
                }
            }
        }

        if (probeOverridesByFlagVar.Count == 0)
        {
            return;
        }

        // 3. Trace ShaderOverrides (`checktextureoverride = ib` + `if $flag ... run = CustomShader`) back to probe TextureOverrides.
        var invocationsByOverrideName = new Dictionary<string, List<SalvagedOverrideInvocation>>(StringComparer.OrdinalIgnoreCase);

        foreach (var doc in meg.Documents)
        {
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind != IniSectionKind.ShaderOverride)
                {
                    continue;
                }

                var hasCheckIb = EnumerateAllAssignments(sec.Statements).Any(a =>
                    a.LeftTarget.Trim().Equals("checktextureoverride", StringComparison.OrdinalIgnoreCase)
                    && (a.CleanTargetExpr ?? a.RightRawValue).Contains("ib", StringComparison.OrdinalIgnoreCase));
                if (!hasCheckIb)
                {
                    continue;
                }

                // Collect top-level variable assignments before conditional dispatch (e.g. `$fd_on = $other_active`).
                var preludeAssignsByVar = new Dictionary<string, List<IniAssignmentStmt>>(StringComparer.OrdinalIgnoreCase);
                foreach (var st in sec.Statements)
                {
                    if (st is IniAssignmentStmt a && a.LeftTarget.Trim().StartsWith('$'))
                    {
                        var v = a.LeftTarget.Trim();
                        if (!preludeAssignsByVar.TryGetValue(v, out var list))
                        {
                            list = [];
                            preludeAssignsByVar[v] = list;
                        }
                        list.Add(a);
                    }
                    else if (st is IniIfChainStmt ic)
                    {
                        foreach (var br in ic.Branches)
                        {
                            if (string.IsNullOrWhiteSpace(br.ConditionRaw))
                            {
                                continue;
                            }

                            var invokedSalvaged = EnumerateAllRuns(br.Body)
                                .Select(r => r.TargetSection)
                                .Where(salvagedByShader.ContainsKey)
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .ToList();
                            if (invokedSalvaged.Count == 0)
                            {
                                continue;
                            }

                            var condVars = VarRefInExprRegex.Matches(br.ConditionRaw)
                                .Select(m => m.Value)
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .ToList();

                            foreach (var cv in condVars)
                            {
                                if (!probeOverridesByFlagVar.TryGetValue(cv, out var targetOverrides))
                                {
                                    continue;
                                }

                                var remainingGuard = StripProbeFlagFromCondition(br.ConditionRaw, cv);
                                var preludeCopy = preludeAssignsByVar.ToDictionary(
                                    kv => kv.Key,
                                    kv => kv.Value.ToList(),
                                    StringComparer.OrdinalIgnoreCase);

                                foreach (var shaderName in invokedSalvaged)
                                {
                                    var candidate = salvagedByShader[shaderName];
                                    foreach (var targetOv in targetOverrides)
                                    {
                                        if (!invocationsByOverrideName.TryGetValue(targetOv.Name, out var invList))
                                        {
                                            invList = [];
                                            invocationsByOverrideName[targetOv.Name] = invList;
                                        }
                                        invList.Add(new SalvagedOverrideInvocation(
                                            shaderName,
                                            candidate,
                                            cv,
                                            remainingGuard,
                                            preludeCopy));
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        if (invocationsByOverrideName.Count == 0)
        {
            return;
        }

        // 4. Merge static texture bindings and superset DXIL PS epilogue plans per target TextureOverride.
        var appendedStmtsByOverrideName = new Dictionary<string, List<IniStmtNode>>(StringComparer.OrdinalIgnoreCase);
        var salvagedTexShaderNamesByOverride = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var (overrideName, invList) in invocationsByOverrideName)
        {
            // 4a. Static texture binding tree (prefer the first invocation carrying static texture bindings).
            var texInv = invList.FirstOrDefault(x => x.Candidate.StaticTexStmts.Count > 0);
            if (texInv is not null)
            {
                var neededVars = CollectReferencedVars(texInv.Candidate.StaticTexStmts);
                var toAppend = new List<IniStmtNode>();
                foreach (var nv in neededVars)
                {
                    if (texInv.PreludeAssignsByVar.TryGetValue(nv, out var assigns))
                    {
                        foreach (var pa in assigns)
                        {
                            if (!pa.LeftTarget.Trim().Equals(texInv.ProbeFlagVar, StringComparison.OrdinalIgnoreCase))
                            {
                                toAppend.Add(pa);
                            }
                        }
                    }
                }
                toAppend.AddRange(texInv.Candidate.StaticTexStmts);
                appendedStmtsByOverrideName[overrideName] = toAppend;
                salvagedTexShaderNamesByOverride[overrideName] = invList
                    .Where(x => x.Candidate.StaticTexStmts.Count > 0)
                    .Select(x => x.ShaderName)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            // 4b. DXIL SV_Target0 output epilogue plan (select superset epilogue across sibling passes sharing this IB).
            var epInvocations = invList.Where(x => x.Candidate.Epilogue is not null).ToList();
            if (epInvocations.Count > 0)
            {
                foreach (var epInv in epInvocations)
                {
                    epilogueSalvagedShaders.Add(epInv.ShaderName);
                }

                var bestEpInv = epInvocations
                    .OrderByDescending(x => x.Candidate.Epilogue!.GuardedUntintedBranchCount)
                    .ThenByDescending(x => x.Candidate.Epilogue!.ReferencedIniParamKeys.Count)
                    .ThenByDescending(x => x.Candidate.StaticTexStmts.Count)
                    .First();
                var bestEpilogue = bestEpInv.Candidate.Epilogue!;

                meg.RegisterPrecompiledArtifact(
                    bestEpilogue.RelativePackagePath,
                    bestEpilogue.DxilpUtf8Bytes,
                    signed: false);

                // Resolve common pre-draw IniParams lines, preferring dynamic `$var` expressions over constant literals
                // across sibling passes (e.g. `x55 = $f_on` over `x55 = 1`), or guarding constant literals with the
                // ShaderOverride's non-probe condition when no dynamic expression exists.
                var dynamicExprByKey = new Dictionary<string, (string Expr, SalvagedOverrideInvocation SourceInv)>(StringComparer.OrdinalIgnoreCase);
                foreach (var epInv in epInvocations)
                {
                    foreach (var (k, vExpr) in epInv.Candidate.TopPreDrawIniParams)
                    {
                        if (bestEpilogue.ReferencedIniParamKeys.Contains(k)
                            && vExpr.Contains('$')
                            && !dynamicExprByKey.ContainsKey(k))
                        {
                            dynamicExprByKey[k] = (vExpr, epInv);
                        }
                    }
                }

                var preLines = new List<string>();
                var guardedConstLines = new List<string>();
                var resetKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var preReferencedVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var (k, rawExpr) in bestEpInv.Candidate.TopPreDrawIniParams)
                {
                    if (!bestEpilogue.ReferencedIniParamKeys.Contains(k))
                    {
                        continue;
                    }

                    if (dynamicExprByKey.TryGetValue(k, out var dyn))
                    {
                        foreach (Match vm in VarRefInExprRegex.Matches(dyn.Expr))
                        {
                            preReferencedVars.Add(vm.Value);
                        }
                        preLines.Add($"{k} = {dyn.Expr}");
                    }
                    else if (!rawExpr.Contains('$')
                             && !string.IsNullOrWhiteSpace(bestEpInv.RemainingGuardExpr)
                             && double.TryParse(rawExpr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var constNum)
                             && constNum != 0.0)
                    {
                        foreach (Match vm in VarRefInExprRegex.Matches(bestEpInv.RemainingGuardExpr))
                        {
                            preReferencedVars.Add(vm.Value);
                        }
                        preLines.Add($"{k} = 0");
                        guardedConstLines.Add($"    {k} = {rawExpr}");
                        resetKeys.Add(k);
                    }
                    else
                    {
                        foreach (Match vm in VarRefInExprRegex.Matches(rawExpr))
                        {
                            preReferencedVars.Add(vm.Value);
                        }
                        preLines.Add($"{k} = {rawExpr}");
                    }
                }

                if (guardedConstLines.Count > 0 && !string.IsNullOrWhiteSpace(bestEpInv.RemainingGuardExpr))
                {
                    preLines.Add($"if {bestEpInv.RemainingGuardExpr}");
                    preLines.AddRange(guardedConstLines);
                    preLines.Add("endif");
                }

                var preludeLines = new List<string>();
                foreach (var pv in preReferencedVars)
                {
                    if (bestEpInv.PreludeAssignsByVar.TryGetValue(pv, out var pAssigns))
                    {
                        foreach (var pa in pAssigns)
                        {
                            if (!pa.LeftTarget.Trim().Equals(bestEpInv.ProbeFlagVar, StringComparison.OrdinalIgnoreCase))
                            {
                                preludeLines.Add($"{pa.LeftTarget.Trim()} = {pa.RightRawValue.Trim()}");
                            }
                        }
                    }
                }
                if (preludeLines.Count > 0)
                {
                    preludeLines.AddRange(preLines);
                    preLines = preludeLines;
                }

                var postResetLines = new List<string>();
                var emittedResetKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var epInv in epInvocations)
                {
                    foreach (var (rk, rv) in epInv.Candidate.PostDrawResetIniParams)
                    {
                        if (bestEpilogue.ReferencedIniParamKeys.Contains(rk) && emittedResetKeys.Add(rk))
                        {
                            postResetLines.Add($"{rk} = {rv}");
                        }
                    }
                }
                foreach (var rk in resetKeys)
                {
                    if (emittedResetKeys.Add(rk))
                    {
                        postResetLines.Add($"{rk} = 0");
                    }
                }

                meg.SalvagedPsEpilogueByOverrideSection[overrideName] = new V4SalvagedPsEpiloguePlan(
                    bestEpilogue.RelativePackagePath,
                    preLines,
                    postResetLines,
                    bestEpilogue.ReferencedIniParamSlots);
            }
        }

        if (appendedStmtsByOverrideName.Count == 0 && meg.SalvagedPsEpilogueByOverrideSection.Count == 0)
        {
            return;
        }

        // 5. Commit salvaged statements onto target TextureOverride sections.
        var updatedDocs = new List<IniDocumentNode>(meg.Documents.Count);
        foreach (var doc in meg.Documents)
        {
            var updatedSecs = new List<IniSectionNode>(doc.Sections.Count);
            foreach (var sec in doc.Sections)
            {
                if (sec.Kind == IniSectionKind.TextureOverride)
                {
                    if (appendedStmtsByOverrideName.TryGetValue(sec.Name, out var extra))
                    {
                        var merged = new List<IniStmtNode>(sec.Statements.Count + extra.Count);
                        merged.AddRange(sec.Statements);
                        merged.AddRange(extra);
                        updatedSecs.Add(sec with { Statements = merged });

                        var srcNames = string.Join(", ", salvagedTexShaderNamesByOverride[sec.Name]);
                        meg.Diagnostics.AddInfo(
                            "V4_GAMECB_TEX_SALVAGED",
                            nameof(UnsupportedEffectPruner),
                            sec.Name,
                            $"已从被剥离的 DX11 自定义着色器 [{srcNames}] 中自动抢救可移植静态贴图替换逻辑，并挂载到目标部件 [{sec.Name}]。");
                        continue;
                    }
                }
                updatedSecs.Add(sec);
            }
            updatedDocs.Add(doc with { Sections = updatedSecs });
        }
        meg.UpdateDocuments(updatedDocs);
    }

    private static bool TrySplitAroundFromCallerDraw(
        IReadOnlyList<IniStmtNode> stmts,
        out List<IniStmtNode> preDrawStmts,
        out List<IniStmtNode> postDrawStmts)
    {
        preDrawStmts = [];
        postDrawStmts = [];
        var seenDraw = false;
        foreach (var st in stmts)
        {
            var isFromCaller =
                (st is IniDrawStmt d && d.ArgumentsRaw.Trim().Equals("from_caller", StringComparison.OrdinalIgnoreCase))
                || (st is IniAssignmentStmt a
                    && a.LeftTarget.Trim().Equals("draw", StringComparison.OrdinalIgnoreCase)
                    && (a.CleanTargetExpr ?? a.RightRawValue).Trim().Equals("from_caller", StringComparison.OrdinalIgnoreCase));
            if (!seenDraw && isFromCaller)
            {
                seenDraw = true;
                continue;
            }

            if (!seenDraw)
            {
                preDrawStmts.Add(st);
            }
            else
            {
                postDrawStmts.Add(st);
            }
        }

        if (seenDraw)
        {
            return true;
        }

        // Fallback when `draw = from_caller` is nested inside an `if` block.
        var hasNested = EnumerateAllStmtsRecursive(stmts).Any(s =>
            (s is IniDrawStmt d && d.ArgumentsRaw.Trim().Equals("from_caller", StringComparison.OrdinalIgnoreCase))
            || (s is IniAssignmentStmt a
                && a.LeftTarget.Trim().Equals("draw", StringComparison.OrdinalIgnoreCase)
                && (a.CleanTargetExpr ?? a.RightRawValue).Trim().Equals("from_caller", StringComparison.OrdinalIgnoreCase)));
        if (!hasNested)
        {
            return false;
        }

        preDrawStmts = stmts.ToList();
        postDrawStmts = [];
        return true;
    }

    private static string? StripProbeFlagFromCondition(string conditionRaw, string probeFlagVar)
    {
        var esc = Regex.Escape(probeFlagVar);
        var stripped = Regex.Replace(
            conditionRaw.Trim(),
            $@"(?:^|&&)\s*(?:\(\s*)?(?:{esc}\s*(?:==\s*1|!=\s*0|>\s*0)|1\s*==\s*{esc})(?:\s*\))?\s*(?:&&|$)",
            m => m.Value.TrimStart().StartsWith("&&", StringComparison.Ordinal)
                 && m.Value.TrimEnd().EndsWith("&&", StringComparison.Ordinal)
                ? " && "
                : string.Empty,
            RegexOptions.IgnoreCase).Trim();

        if (string.IsNullOrWhiteSpace(stripped)
            || stripped.Equals(probeFlagVar, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (stripped.StartsWith('(') && stripped.EndsWith(')'))
        {
            var depth = 0;
            var balancedOuter = true;
            for (var i = 0; i < stripped.Length; i++)
            {
                if (stripped[i] == '(') depth++;
                else if (stripped[i] == ')') depth--;
                if (depth == 0 && i < stripped.Length - 1)
                {
                    balancedOuter = false;
                    break;
                }
            }
            if (balancedOuter)
            {
                stripped = stripped[1..^1].Trim();
            }
        }

        return string.IsNullOrWhiteSpace(stripped) ? null : stripped;
    }

    private static bool ContainsPortableStaticPsTextureBinding(
        IReadOnlyList<IniStmtNode> stmts,
        ModExecutionGraph meg)
    {
        foreach (var a in EnumerateAllAssignments(stmts))
        {
            var slotM = HighPsSrvSlotRegex.Match(a.LeftTarget.Trim());
            if (!slotM.Success || !int.TryParse(slotM.Groups["slot"].Value, out var slot) || slot > 15)
            {
                continue;
            }
            var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
            if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                && meg.Resources.TryGetValue(rhs, out var resNode)
                && (resNode.ResolvedVfsPath is not null || resNode.Properties.ContainsKey("filename")))
            {
                return true;
            }
        }
        return false;
    }

    private static List<IniStmtNode> ExtractPortableStaticPsTextureStmts(
        IReadOnlyList<IniStmtNode> stmts,
        ModExecutionGraph meg,
        IReadOnlySet<string>? allowedEpilogueIniParamKeys = null,
        bool insideTextureBranch = false)
    {
        var result = new List<IniStmtNode>();
        foreach (var st in stmts)
        {
            if (st is IniAssignmentStmt a)
            {
                var lhs = a.LeftTarget.Trim();
                if (insideTextureBranch
                    && allowedEpilogueIniParamKeys is not null
                    && IniParamKeyRegex.IsMatch(lhs)
                    && allowedEpilogueIniParamKeys.Contains(lhs))
                {
                    result.Add(a);
                    continue;
                }

                var slotM = HighPsSrvSlotRegex.Match(lhs);
                if (!slotM.Success || !int.TryParse(slotM.Groups["slot"].Value, out var slot) || slot > 15)
                {
                    continue;
                }

                var rhs = (a.CleanTargetExpr ?? a.RightRawValue).Trim();
                if (rhs.StartsWith("Resource", StringComparison.OrdinalIgnoreCase)
                    && meg.Resources.TryGetValue(rhs, out var resNode)
                    && (resNode.ResolvedVfsPath is not null || resNode.Properties.ContainsKey("filename")))
                {
                    result.Add(a);
                }
            }
            else if (st is IniIfChainStmt ic)
            {
                var survivingBranches = new List<IniIfBranch>();
                foreach (var br in ic.Branches)
                {
                    var branchHasTex = ContainsPortableStaticPsTextureBinding(br.Body, meg);
                    if (!branchHasTex)
                    {
                        continue;
                    }
                    var inner = ExtractPortableStaticPsTextureStmts(
                        br.Body,
                        meg,
                        allowedEpilogueIniParamKeys,
                        insideTextureBranch: true);
                    if (inner.Count > 0)
                    {
                        survivingBranches.Add(br with { Body = inner });
                    }
                }
                if (survivingBranches.Count == 1 && survivingBranches[0].ConditionRaw is null)
                {
                    result.AddRange(survivingBranches[0].Body);
                }
                else if (survivingBranches.Count > 0)
                {
                    result.Add(ic with { Branches = survivingBranches });
                }
            }
        }
        return result;
    }

    private static HashSet<string> CollectReferencedVars(IReadOnlyList<IniStmtNode> stmts)
    {
        var vars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Walk(IReadOnlyList<IniStmtNode> list)
        {
            foreach (var s in list)
            {
                if (s is IniIfChainStmt ic)
                {
                    foreach (var br in ic.Branches)
                    {
                        if (!string.IsNullOrWhiteSpace(br.ConditionRaw))
                        {
                            foreach (Match m in VarRefInExprRegex.Matches(br.ConditionRaw))
                            {
                                vars.Add(m.Value);
                            }
                        }
                        Walk(br.Body);
                    }
                }
                else if (s is IniAssignmentStmt a)
                {
                    foreach (Match m in VarRefInExprRegex.Matches(a.RightRawValue))
                    {
                        vars.Add(m.Value);
                    }
                }
            }
        }
        Walk(stmts);
        return vars;
    }

    private static IEnumerable<IniStmtNode> EnumerateAllStmtsRecursive(IReadOnlyList<IniStmtNode> stmts)
    {
        foreach (var s in stmts)
        {
            yield return s;
            if (s is IniIfChainStmt ic)
            {
                foreach (var br in ic.Branches)
                {
                    foreach (var child in EnumerateAllStmtsRecursive(br.Body)) yield return child;
                }
            }
        }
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
