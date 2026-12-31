using System.Text.RegularExpressions;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Emit;

namespace ProjectBunny.Core.Services.ConverterV4.Graph;

/// <summary>
/// Phase 4 read-only pre-emission invariant gate.
/// Verifies all 5 mandatory compiler-internal invariants on <see cref="V4CompiledPlan"/>
/// before any output files are materialized to disk:
/// <list type="number">
///   <item>Zero dangling resource / section references (<c>IR_DANGLING_RESOURCE</c>, <c>IR_DANGLING_CALLABLE</c>).</item>
///   <item>Zero lost cross-part texture scopes (<c>IR_MISSING_TEX_SCOPE</c>, <c>IR_LEAKED_TEX_SCOPE</c>).</item>
///   <item>Zero duplicate-section silent overwrites (<c>IR_DUPLICATE_SECTION</c>).</item>
///   <item>Zero leftover DX11-only syntax (<c>IR_LEFTOVER_DX11_SYNTAX</c>).</item>
///   <item>Vertex / index bounds consistency (<c>IR_INDEX_OUT_OF_BOUNDS</c>, <c>IR_DRAWINDEXED_OUT_OF_BOUNDS</c>).</item>
/// </list>
/// </summary>
internal static class IrVerificationPass
{
    private static readonly Regex UnresolvedPlaceholderRegex = new(
        @"__PB_(?:PRESKIN|POSTMORPH|DX11)_[A-Z0-9_]+__",
        RegexOptions.Compiled);

    private static readonly Regex LeftoverZzmiSlotRegex = new(
        @"(?<![A-Za-z0-9_\\])Resource\\ZZMI\\(?:Diffuse|NormalMap|LightMap|MaterialMap|GlowMap)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ResourceTokenRegex = new(
        @"(?<![A-Za-z0-9_\\])(Resource[^\s;=(),]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> BuiltinResources = new(StringComparer.OrdinalIgnoreCase)
    {
        "Resource_OriginalT7",
        "Resource_V4_CurIb",
        "Resource_V4_CurVb1",
        "Resource_PB_FlatNormalMap",
        "Resource_PB_EmptyGlowMap",
        Dx12ModService.SharedFlatNormalResourceName,
        Dx12ModService.SharedEmptyGlowResourceName,
        Dx12ModService.SharedDiffuseResourceName,
        Dx12ModService.SharedNormalMapResourceName,
        Dx12ModService.SharedLightMapResourceName,
        Dx12ModService.SharedMaterialMapResourceName,
        Dx12ModService.SharedGlowMapResourceName,
        Dx12ModService.SharedTtlMaskTexResourceName,
        Dx12ModService.SharedTtlCutoutTexResourceName
    };

    public static bool Verify(V4CompiledPlan plan)
    {
        plan.VerificationDiagnostics.RemoveAll(d => string.Equals(d.Pass, "IrVerificationPass", StringComparison.Ordinal));

        var knownCallables = BuildKnownCallables(plan);
        var knownResources = BuildKnownResources(plan);

        CheckDanglingReferences(plan, knownCallables, knownResources);
        CheckCrossPartTextureScopes(plan);
        CheckDuplicateSections(plan);
        CheckLeftoverDx11Syntax(plan);
        CheckVertexAndIndexBounds(plan);

        return !plan.VerificationDiagnostics.Any(d => d.Severity == V4DiagnosticSeverity.Error);
    }

    private static HashSet<string> BuildKnownCallables(V4CompiledPlan plan)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CommandListSkinTexture",
            Dx12ModService.SharedSetTexturesCommandListName,
            Dx12ModService.SharedTtlDrawCommandListName,
            Dx12ModService.SharedRfxRunCommandListName,
            Dx12ModService.SharedRfxDrawCommandListName,
            Dx12ModService.SharedRfxResetCommandListName,
            Dx12ModService.SharedKmcClearCommandListName,
            Dx12ModService.SharedKmcSetParamsCommandListName,
            Dx12ModService.SharedKmcApplyCommandListName,
            Dx12ModService.SharedKmcDrawCommandListName,
            Dx12ModService.SharedKmcResetCommandListName
        };

        foreach (var ps in plan.PreSkinPlans)
        {
            var asm = ps.Assembly;
            if (asm is null) continue;
            set.Add(asm.CommandListSectionName);
            set.Add(asm.TextureOverrideSectionName);
            foreach (var v in asm.Variants)
            {
                set.Add(v.SkinShaderSectionName);
                if (v.LiveMorph is not null)
                {
                    set.Add(v.LiveMorph.RecoverCsSection);
                    set.Add(v.LiveMorph.ApplyCsSection);
                }
                if (v.ShapeKey is not null)
                {
                    set.Add(v.ShapeKey.InitShaderName);
                    foreach (var s in v.ShapeKey.Steps) set.Add(s.ShaderSectionName);
                }
            }
            if (asm.PreSkinMorph is not null)
            {
                set.Add(asm.PreSkinMorph.RestSectionName);
                set.Add(asm.PreSkinMorph.MorphedSectionName);
                foreach (var ms in asm.PreSkinMorph.Chain.EmittedMorphShaderSections) set.Add(ms.Name);
            }
            if (asm.PostSkinMorph is not null)
            {
                if (asm.PostSkinMorph.Vb40ToU32SectionName is not null) set.Add(asm.PostSkinMorph.Vb40ToU32SectionName);
                if (asm.PostSkinMorph.U32ToVb40SectionName is not null) set.Add(asm.PostSkinMorph.U32ToVb40SectionName);
                if (asm.PostSkinMorph.ConditionalSkinRawSectionName is not null) set.Add(asm.PostSkinMorph.ConditionalSkinRawSectionName);
                set.Add(asm.PostSkinMorph.Chain.MorphCustomShaderName);
            }
            if (asm.BoneRewrite is not null)
            {
                set.Add(asm.BoneRewrite.ToDx11SectionName);
                set.Add(asm.BoneRewrite.ToDx12SectionName);
                foreach (var p in asm.BoneRewrite.Passes)
                {
                    set.Add(p.RangeShaderSectionName);
                    if (p.Pass.EmittedRewriteShaderSection is not null) set.Add(p.Pass.EmittedRewriteShaderSection.Name);
                }
            }
            if (asm.VbStream is not null)
            {
                set.Add(asm.VbStream.StreamSkinSectionName);
                if (asm.VbStream.U32ToBlendCsName is not null) set.Add(asm.VbStream.U32ToBlendCsName);
                foreach (var cs in asm.VbStream.Chain.EmittedShaderSections) set.Add(cs.Name);
                foreach (var h in asm.VbStream.Chain.EmittedHelperCommandLists) set.Add(h.Name);
            }
        }

        foreach (var sk in plan.MultiPartSkeletonPlans)
        {
            set.Add(sk.AssembleSectionName);
            set.Add(sk.ToDx12SectionName);
            set.Add(sk.BarrierCommandListName);
            foreach (var s in sk.Sources) set.Add(s.Dx12ToDx11SectionName);
        }
        if (plan.ZzmiMergedSkeletonPlan is { } msPlan)
        {
            set.Add(msPlan.AssembleSectionName);
            foreach (var d in msPlan.Donors)
            {
                set.Add(d.GatherSectionName);
                if (d.DonorOnlyCommandListName is not null) set.Add(d.DonorOnlyCommandListName);
                if (d.DonorOnlyTextureOverrideName is not null) set.Add(d.DonorOnlyTextureOverrideName);
            }
        }
        foreach (var ob in plan.OffscreenBakePlans)
        {
            set.Add(ob.Source.TriggerCommandListName);
            foreach (var s in ob.Source.EmittedBakeShaderSections) set.Add(s.Name);
        }
        foreach (var cb in plan.ComputeBakePlans)
        {
            set.Add(cb.Source.HoistedCommandListName);
            foreach (var s in cb.Source.EmittedBakeShaderSections) set.Add(s.Name);
        }
        foreach (var s in plan.StandaloneCbvPatchSections) set.Add(s.Name);
        foreach (var s in plan.StandaloneMorphSections) set.Add(s.Name);
        foreach (var s in plan.Graph.EmittedInlinePsShaderSections) set.Add(s.Name);
        foreach (var s in plan.ReachableHelperSections) set.Add(s.Name);
        foreach (var name in plan.LoweredHelperCommandLists.Keys) set.Add(name);
        foreach (var s in plan.UiOverlayShaderSections) set.Add(s.Name);
        foreach (var cs in plan.TextureComputeShaders) set.Add(cs.Name);
        foreach (var name in plan.ReferencedBlendCustomShaders) set.Add(name);
        foreach (var name in plan.BlendCustomShaderSections.Keys) set.Add(name);

        return set;
    }

    private static HashSet<string> BuildKnownResources(V4CompiledPlan plan)
    {
        var set = new HashSet<string>(BuiltinResources, StringComparer.OrdinalIgnoreCase);
        foreach (var r in plan.LiveResourceNames) set.Add(r);
        foreach (var r in plan.Graph.Resources.Keys) set.Add(r);
        foreach (var r in plan.Graph.RetainedExtraResourceNames) set.Add(r);
        foreach (var r in plan.SharedAuxVb1Plans.Keys) set.Add(r);
        foreach (var r in plan.SharedAuxVb1Plans.Values.Select(v => v.OutputResourceName)) set.Add(r);

        foreach (var ps in plan.PreSkinPlans)
        {
            var asm = ps.Assembly;
            if (asm is null) continue;
            set.Add(asm.SkinnedOutResName);
            set.Add(asm.LivePaletteResName);
            foreach (var tc in asm.TexcoordVariants) set.Add(tc.OutputResName);
            foreach (var v in asm.Variants)
            {
                set.Add(v.BasePosResName);
                set.Add(v.SkinInputPosResName);
                set.Add(v.BlendResName);
                if (v.LiveMorph is not null)
                {
                    set.Add(v.LiveMorph.WeightsOutResName);
                    set.Add(v.LiveMorph.MorphedOutResName);
                    foreach (var s in v.LiveMorph.RecoverExtraSrvs) set.Add(s.OutResName);
                    foreach (var s in v.LiveMorph.ApplyExtraSrvs) set.Add(s.OutResName);
                }
                if (v.ShapeKey is not null)
                {
                    set.Add(v.ShapeKey.MorphPosResName);
                    foreach (var s in v.ShapeKey.Steps) set.Add(s.ShapeOutResName);
                }
            }
            if (asm.PreSkinMorph?.Chain.EmittedMorphedBufferSection is { } mb) set.Add(mb.Name);
            if (asm.PostSkinMorph is not null)
            {
                set.Add(asm.PostSkinMorph.SkinnedRawResName);
                if (asm.PostSkinMorph.SkinnedU32ResName is not null) set.Add(asm.PostSkinMorph.SkinnedU32ResName);
                if (asm.PostSkinMorph.PostMorphU32ResName is not null) set.Add(asm.PostSkinMorph.PostMorphU32ResName);
            }
            if (asm.BoneRewrite is not null)
            {
                set.Add(asm.BoneRewrite.Dx11OrigResName);
                set.Add(asm.BoneRewrite.Dx11OutResName);
                set.Add(asm.BoneRewrite.ModPaletteResName);
            }
            if (asm.VbStream is not null)
            {
                set.Add(asm.VbStream.Chain.Vb0U32BaseResourceName);
                set.Add(asm.VbStream.Chain.Vb2U32BaseResourceName);
                set.Add(asm.VbStream.Chain.Vb0CurAliasName);
                set.Add(asm.VbStream.Chain.Vb2CurAliasName);
                if (asm.VbStream.BlendStructResName is not null) set.Add(asm.VbStream.BlendStructResName);
                foreach (var wb in asm.VbStream.Chain.EmittedWorkBufferSections) set.Add(wb.Name);
            }
        }

        foreach (var sk in plan.MultiPartSkeletonPlans)
        {
            set.Add(sk.MergedDx11ResName);
            set.Add(sk.MergedDx12ResName);
            foreach (var s in sk.Sources)
            {
                set.Add(s.Dx11BonesResName);
                set.Add(s.ScratchResName);
            }
        }
        if (plan.ZzmiMergedSkeletonPlan is { } msPlanRes)
        {
            set.Add(msPlanRes.StoreResourceName);
            set.Add(msPlanRes.PrevResourceName);
            foreach (var d in msPlanRes.Donors)
            {
                set.Add(d.LivePaletteResName);
                set.Add(d.DonorRingResourceName);
                if (d.DonorOnlyStubSkinnedOutName is not null) set.Add(d.DonorOnlyStubSkinnedOutName);
            }
        }
        foreach (var cb in plan.ComputeBakePlans)
        {
            if (!string.IsNullOrWhiteSpace(cb.Source.ShadowResourceName))
            {
                set.Add(cb.Source.ShadowResourceName);
            }
            if (!string.IsNullOrWhiteSpace(cb.Source.CapturedSourceAliasResource))
            {
                set.Add(cb.Source.CapturedSourceAliasResource);
            }
        }

        return set;
    }

    private static void CheckDanglingReferences(
        V4CompiledPlan plan,
        HashSet<string> knownCallables,
        HashSet<string> knownResources)
    {
        bool IsBuiltinRuntimeCallable(string target) =>
            target.StartsWith(@"CommandList\PB\", StringComparison.OrdinalIgnoreCase)
            || target.Equals("CommandListSkinTexture", StringComparison.OrdinalIgnoreCase);

        bool IsAllowedResource(string res) =>
            res.StartsWith(@"Resource\PB\", StringComparison.OrdinalIgnoreCase)
            || res.StartsWith(@"Resource\RabbitFX\", StringComparison.OrdinalIgnoreCase)
            || res.StartsWith(@"Resource\TTL\", StringComparison.OrdinalIgnoreCase)
            || res.StartsWith(@"Resource\ZZMI\", StringComparison.OrdinalIgnoreCase)
            || plan.UiSavedSlotResources.Contains(res)
            || knownResources.Contains(res);

        void CheckRun(string target, string sectionName, V4DiagnosticSeverity severity = V4DiagnosticSeverity.Error)
        {
            var t = target.Trim();
            if (string.IsNullOrEmpty(t) || IsBuiltinRuntimeCallable(t) || knownCallables.Contains(t))
            {
                return;
            }
            // Cross-namespace alias fallback (`CommandList\Ns\Foo` -> `CommandListFoo`).
            if (t.StartsWith(@"CommandList\", StringComparison.OrdinalIgnoreCase))
            {
                var slash = t.LastIndexOf('\\');
                if (slash >= 0 && slash + 1 < t.Length && knownCallables.Contains("CommandList" + t[(slash + 1)..]))
                {
                    return;
                }
            }
            plan.VerificationDiagnostics.Add(new V4DiagnosticEntry(
                "IR_DANGLING_CALLABLE",
                severity,
                "IrVerificationPass",
                sectionName,
                $"引用了未定义的可调用段：{t}"));
        }

        void CheckResourceTokens(string? text, string sectionName, V4DiagnosticSeverity severity)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            foreach (Match m in ResourceTokenRegex.Matches(text))
            {
                var r = m.Groups[1].Value.TrimEnd('.', ',', ';', ')');
                if (r.Contains("->", StringComparison.Ordinal)) r = r[..r.IndexOf("->", StringComparison.Ordinal)];
                if (string.IsNullOrEmpty(r) || r.Equals("Resource", StringComparison.OrdinalIgnoreCase)) continue;
                if (!IsAllowedResource(r))
                {
                    plan.VerificationDiagnostics.Add(new V4DiagnosticEntry(
                        "IR_DANGLING_RESOURCE",
                        severity,
                        "IrVerificationPass",
                        sectionName,
                        $"引用了未定义的资源段：{r}"));
                }
            }
        }

        foreach (var dp in plan.DrawPlans)
        {
            var secName = $"TextureOverride_{dp.TargetPart.PartId}_{dp.TargetRange.SubpartName}";
            foreach (var op in DrawLoweringPass.EnumerateAllOps(dp.Operations))
            {
                switch (op)
                {
                    case RunOp r:
                        CheckRun(r.TargetSection, secName);
                        break;
                    case PbTextureSlotOp pb when pb.TargetResourceRef is not null:
                        CheckResourceTokens(pb.TargetResourceRef, secName, V4DiagnosticSeverity.Error);
                        break;
                    case LegacyTextureSlotOp leg:
                        CheckResourceTokens(leg.TargetResourceRef, secName, V4DiagnosticSeverity.Error);
                        break;
                    case ResourceBindOp bind:
                        // Note: DrawLoweringPass emits placeholder `Resource_<hash>_SkinnedOut` for dynamic vb0 borrows
                        // prior to V4DrawEmitter binding final PartId names; accept those if hash matches a PreSkin key.
                        if (!IsDynamicPreSkinPlaceholder(bind.ResourceRef, plan))
                        {
                            CheckResourceTokens(bind.ResourceRef, secName, V4DiagnosticSeverity.Error);
                        }
                        break;
                    case AssignOp a:
                        CheckResourceTokens(a.ValueExpr, secName, V4DiagnosticSeverity.Warning);
                        break;
                }
            }
        }

        foreach (var ps in plan.PreSkinPlans)
        {
            var asm = ps.Assembly;
            if (asm is null) continue;
            if (asm.PreSkinMorph is not null)
            {
                foreach (var st in DrawLoweringPass.EnumerateAllStmts(asm.PreSkinMorph.ResolvedDriverStatements))
                {
                    if (st is IniRunStmt r) CheckRun(r.TargetSection, asm.CommandListSectionName);
                }
            }
            if (asm.PostSkinMorph is not null)
            {
                foreach (var line in asm.PostSkinMorph.PostStepRunLines)
                {
                    var m = Regex.Match(line.Trim(), @"^run[ \t]*=[ \t]*(\S+)", RegexOptions.IgnoreCase);
                    if (m.Success) CheckRun(m.Groups[1].Value, asm.CommandListSectionName);
                }
            }
        }

        foreach (var sec in plan.PresentSections)
        {
            foreach (var st in DrawLoweringPass.EnumerateAllStmts(sec.Statements))
            {
                if (st is IniRunStmt r) CheckRun(r.TargetSection, sec.Name);
            }
        }

        foreach (var sec in plan.KeySections)
        {
            // V4DrawEmitter intentionally drops [Key*] sections with undefined run targets (matching V3 parity);
            // report as Info rather than blocking the entire package conversion.
            foreach (var st in DrawLoweringPass.EnumerateAllStmts(sec.Statements))
            {
                if (st is IniRunStmt r) CheckRun(r.TargetSection, sec.Name, V4DiagnosticSeverity.Info);
            }
        }
    }

    private static bool IsDynamicPreSkinPlaceholder(string resRef, V4CompiledPlan plan)
    {
        if (!resRef.StartsWith("Resource_", StringComparison.OrdinalIgnoreCase)
            || !resRef.EndsWith("_SkinnedOut", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var mid = resRef["Resource_".Length..^"_SkinnedOut".Length];
        return plan.PreSkinKeyToSkinnedOutRes.Keys.Any(k =>
            Regex.Replace(k, @"[^A-Za-z0-9_]", "_").Equals(mid, StringComparison.OrdinalIgnoreCase));
    }

    private static void CheckCrossPartTextureScopes(V4CompiledPlan plan)
    {
        foreach (var dp in plan.DrawPlans)
        {
            if (dp.RelocatedBlocks.Count == 0)
            {
                continue;
            }

            var secName = $"TextureOverride_{dp.TargetPart.PartId}_{dp.TargetRange.SubpartName}";
            var hasAnyDraw = false;
            var hasAnyTexOrFlush = false;
            var sawFlushAfterScope = false;

            foreach (var op in DrawLoweringPass.EnumerateAllOps(dp.Operations))
            {
                if (op is PbTextureSlotOp or LegacyTextureSlotOp)
                {
                    hasAnyTexOrFlush = true;
                }
                else if (op is SetTexturesFlushOp)
                {
                    hasAnyTexOrFlush = true;
                    sawFlushAfterScope = true;
                }
                else if (op is DrawIndexedOp or TtlDrawOp or RfxDrawOp or KmcDrawOp)
                {
                    hasAnyDraw = true;
                }
            }

            foreach (var block in dp.RelocatedBlocks)
            {
                if (block.ConsumerTextureScope is { Bindings.Count: > 0 } scope)
                {
                    if (hasAnyDraw && !hasAnyTexOrFlush)
                    {
                        plan.VerificationDiagnostics.Add(new V4DiagnosticEntry(
                            "IR_MISSING_TEX_SCOPE",
                            V4DiagnosticSeverity.Error,
                            "IrVerificationPass",
                            secName,
                            $"跨部件借用块（来自 {block.ConsumerPartId} → {block.ProducerPartId}）缺少贴图作用域绑定或冲刷。"));
                    }
                    else if (scope.RestoreAfterBlock && !sawFlushAfterScope)
                    {
                        plan.VerificationDiagnostics.Add(new V4DiagnosticEntry(
                            "IR_LEAKED_TEX_SCOPE",
                            V4DiagnosticSeverity.Warning,
                            "IrVerificationPass",
                            secName,
                            $"跨部件借用块（来自 {block.ConsumerPartId} → {block.ProducerPartId}）标记了 RestoreAfterBlock 但未检测到宿主贴图恢复冲刷。"));
                    }
                }
            }
        }
    }

    private static void CheckDuplicateSections(V4CompiledPlan plan)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void CheckUnique(string sectionName, string kind)
        {
            if (!seen.Add(sectionName))
            {
                plan.VerificationDiagnostics.Add(new V4DiagnosticEntry(
                    "IR_DUPLICATE_SECTION",
                    V4DiagnosticSeverity.Error,
                    "IrVerificationPass",
                    sectionName,
                    $"检测到重复的非合并 {kind} 段名：[{sectionName}]"));
            }
        }

        foreach (var ps in plan.PreSkinPlans)
        {
            if (ps.Assembly is null) continue;
            CheckUnique(ps.Assembly.CommandListSectionName, "PreSkin CommandList");
            CheckUnique(ps.Assembly.TextureOverrideSectionName, "PreSkin TextureOverride");
        }
        foreach (var sk in plan.MultiPartSkeletonPlans)
        {
            CheckUnique(sk.AssembleSectionName, "MultiPartSkeleton Assemble CS");
            CheckUnique(sk.ToDx12SectionName, "MultiPartSkeleton ToDx12 CS");
            CheckUnique(sk.BarrierCommandListName, "MultiPartSkeleton Barrier");
        }
        if (plan.ZzmiMergedSkeletonPlan is { } msPlanDup)
        {
            CheckUnique(msPlanDup.AssembleSectionName, "ZzmiMergedSkeleton Assemble CS");
            foreach (var d in msPlanDup.Donors)
            {
                CheckUnique(d.GatherSectionName, "ZzmiMergedSkeleton Gather CS");
                if (d.DonorOnlyCommandListName is not null) CheckUnique(d.DonorOnlyCommandListName, "ZzmiMergedSkeleton Donor PreSkin CommandList");
                if (d.DonorOnlyTextureOverrideName is not null) CheckUnique(d.DonorOnlyTextureOverrideName, "ZzmiMergedSkeleton Donor PreSkin TextureOverride");
            }
        }
        foreach (var ob in plan.OffscreenBakePlans)
        {
            CheckUnique(ob.Source.TriggerCommandListName, "OffscreenBake CommandList");
        }
        foreach (var cb in plan.ComputeBakePlans)
        {
            CheckUnique(cb.Source.HoistedCommandListName, "ComputeBake CommandList");
        }
        foreach (var h in plan.ReachableHelperSections)
        {
            CheckUnique(h.Name, "Helper CommandList");
        }
        foreach (var s in plan.StandaloneCbvPatchSections) CheckUnique(s.Name, "CBV Patch CS");
        foreach (var s in plan.StandaloneMorphSections) CheckUnique(s.Name, "Standalone Morph CS");
        foreach (var s in plan.Graph.EmittedInlinePsShaderSections) CheckUnique(s.Name, "Inline PS Epilogue CS");
    }

    private static void CheckLeftoverDx11Syntax(V4CompiledPlan plan)
    {
        void CheckOpList(IReadOnlyList<LoweredDrawOp> ops, string sectionName)
        {
            foreach (var op in DrawLoweringPass.EnumerateAllOps(ops))
            {
                switch (op)
                {
                    case AssignOp a:
                        if (a.Target.Equals("this", StringComparison.OrdinalIgnoreCase))
                        {
                            plan.VerificationDiagnostics.Add(new V4DiagnosticEntry(
                                "IR_LEFTOVER_DX11_SYNTAX",
                                V4DiagnosticSeverity.Error,
                                "IrVerificationPass",
                                sectionName,
                                $"残留未降级的 DX11 `this = {a.ValueExpr}` 绑定。"));
                        }
                        if (a.Target.Equals("vs-cb1", StringComparison.OrdinalIgnoreCase)
                            && Regex.IsMatch(a.ValueExpr, @"^\s*(?:copy|ref)\b", RegexOptions.IgnoreCase))
                        {
                            plan.VerificationDiagnostics.Add(new V4DiagnosticEntry(
                                "IR_LEFTOVER_DX11_SYNTAX",
                                V4DiagnosticSeverity.Error,
                                "IrVerificationPass",
                                sectionName,
                                $"残留未降级的 DX11 `vs-cb1 = {a.ValueExpr}` 交换。"));
                        }
                        if (UnresolvedPlaceholderRegex.IsMatch(a.Target) || UnresolvedPlaceholderRegex.IsMatch(a.ValueExpr))
                        {
                            plan.VerificationDiagnostics.Add(new V4DiagnosticEntry(
                                "IR_LEFTOVER_DX11_SYNTAX",
                                V4DiagnosticSeverity.Error,
                                "IrVerificationPass",
                                sectionName,
                                $"残留未解析的内部占位符：{a.Target} = {a.ValueExpr}"));
                        }
                        break;

                    case RawPassthroughOp raw:
                        if (UnresolvedPlaceholderRegex.IsMatch(raw.Text))
                        {
                            plan.VerificationDiagnostics.Add(new V4DiagnosticEntry(
                                "IR_LEFTOVER_DX11_SYNTAX",
                                V4DiagnosticSeverity.Error,
                                "IrVerificationPass",
                                sectionName,
                                $"残留未解析的内部占位符：{raw.Text}"));
                        }
                        break;

                    case RunOp r when UnresolvedPlaceholderRegex.IsMatch(r.TargetSection):
                        plan.VerificationDiagnostics.Add(new V4DiagnosticEntry(
                            "IR_LEFTOVER_DX11_SYNTAX",
                            V4DiagnosticSeverity.Error,
                            "IrVerificationPass",
                            sectionName,
                            $"残留未解析的 run 占位符：{r.TargetSection}"));
                        break;

                    case IfChainOp ic:
                        foreach (var br in ic.Branches)
                        {
                            var condText = br.ConditionAst is not null ? IniExprPrinter.Print(br.ConditionAst) : br.ConditionRaw;
                            if (string.IsNullOrEmpty(condText)) continue;
                            if (Regex.IsMatch(condText, @"@ps-t\d+\b|\bDRAW_TYPE\b", RegexOptions.IgnoreCase))
                            {
                                plan.VerificationDiagnostics.Add(new V4DiagnosticEntry(
                                    "IR_LEFTOVER_DX11_SYNTAX",
                                    V4DiagnosticSeverity.Error,
                                    "IrVerificationPass",
                                    sectionName,
                                    $"残留未重写的 DX11 条件谓词：{condText}"));
                            }
                            if (LeftoverZzmiSlotRegex.IsMatch(condText))
                            {
                                plan.VerificationDiagnostics.Add(new V4DiagnosticEntry(
                                    "IR_LEFTOVER_DX11_SYNTAX",
                                    V4DiagnosticSeverity.Warning,
                                    "IrVerificationPass",
                                    sectionName,
                                    $"条件中仍保留旧版 Resource\\ZZMI 槽位名：{condText}"));
                            }
                        }
                        break;
                }
            }
        }

        foreach (var dp in plan.DrawPlans)
        {
            CheckOpList(dp.Operations, $"TextureOverride_{dp.TargetPart.PartId}_{dp.TargetRange.SubpartName}");
        }
        foreach (var pt in plan.PureTexPlans)
        {
            if (pt.Operations is not null)
            {
                CheckOpList(pt.Operations, $"PureTex_{pt.TargetPart.PartId}_{pt.Override.SectionName}");
            }
        }

        foreach (var ps in plan.PreSkinPlans)
        {
            var asm = ps.Assembly;
            if (asm is null) continue;
            if (asm.PostSkinMorph is not null && UnresolvedPlaceholderRegex.IsMatch(asm.PostSkinMorph.ResolvedMorphShaderSectionText))
            {
                plan.VerificationDiagnostics.Add(new V4DiagnosticEntry(
                    "IR_LEFTOVER_DX11_SYNTAX",
                    V4DiagnosticSeverity.Error,
                    "IrVerificationPass",
                    asm.CommandListSectionName,
                    "PostSkinMorph 着色器文本中残留未解析占位符。"));
            }
            if (asm.BoneRewrite is not null)
            {
                foreach (var p in asm.BoneRewrite.Passes)
                {
                    if (p.ResolvedRewriteShaderText is not null && UnresolvedPlaceholderRegex.IsMatch(p.ResolvedRewriteShaderText))
                    {
                        plan.VerificationDiagnostics.Add(new V4DiagnosticEntry(
                            "IR_LEFTOVER_DX11_SYNTAX",
                            V4DiagnosticSeverity.Error,
                            "IrVerificationPass",
                            p.RangeShaderSectionName,
                            "BonePaletteRewrite 着色器文本中残留未解析占位符。"));
                    }
                }
            }
        }
    }

    private static void CheckVertexAndIndexBounds(V4CompiledPlan plan)
    {
        var vfs = plan.Graph.Vfs;
        var preSkinByKey = plan.PreSkinPlans
            .Where(p => p.Assembly is not null)
            .GroupBy(p => p.Assembly!.PreSkinKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Assembly!, StringComparer.OrdinalIgnoreCase);

        foreach (var dp in plan.DrawPlans)
        {
            var gm = dp.GeometryMerge;
            if (gm is null
                || gm.DrawKind is CompiledDrawKind.NullIbSkip
                    or CompiledDrawKind.SkipOnlyPreSkinProducer
                    or CompiledDrawKind.SkipOnlyRangeDraw
                    or CompiledDrawKind.ReplacedPreSkinEmptySubpartSkip
                    or CompiledDrawKind.PureTextureRangeDraw)
            {
                continue;
            }

            var secName = $"TextureOverride_{dp.TargetPart.PartId}_{dp.TargetRange.SubpartName}";

            // Sequential multi-IB static plan bound verification.
            if (gm.MultiIbStaticPlan is { } multi)
            {
                foreach (var (_, (count, start, _)) in multi.LineDrawRemap)
                {
                    if (start < 0 || count < 0 || start + count > multi.TotalIndexCount)
                    {
                        plan.VerificationDiagnostics.Add(new V4DiagnosticEntry(
                            "IR_DRAWINDEXED_OUT_OF_BOUNDS",
                            V4DiagnosticSeverity.Error,
                            "IrVerificationPass",
                            secName,
                            $"多 IB 合并后的 drawindexed({count}, {start}) 超出总索引数 {multi.TotalIndexCount}。"));
                    }
                }
                continue;
            }

            // Single-IB concrete bounds check against replacement PreSkin vertex buffer.
            if (gm.So0StaticPlan is not null
                || gm.DistinctIbResources is not { Count: 1 } ibList
                || gm.HasCrossPartDynamicVb0Borrow)
            {
                continue;
            }

            var ibRes = ibList[0];
            if (!plan.Graph.Resources.TryGetValue(ibRes, out var ibNode)
                || string.IsNullOrEmpty(ibNode.ResolvedVfsPath)
                || !vfs.HasBytes(ibNode.ResolvedVfsPath))
            {
                continue;
            }

            var srcFmt = (ibNode.Properties.TryGetValue("format", out var fmt) ? fmt : "dxgi_format_r32_uint")
                .ToLowerInvariant()
                .Replace("dxgi_format_", string.Empty);
            var indices = Dx11AssetUpgrader.ReadIndices(vfs.ReadBytes(ibNode.ResolvedVfsPath), srcFmt);

            foreach (var op in EnumeratePrimaryOps(dp.Operations))
            {
                if (op is DrawIndexedOp { Count: { } count } di)
                {
                    if (di.Start < 0 || count < 0 || (long)di.Start + count > indices.Length)
                    {
                        var severity = (di.Start < 0 || count < 0 || di.Start >= indices.Length)
                            ? V4DiagnosticSeverity.Error
                            : V4DiagnosticSeverity.Warning;
                        plan.VerificationDiagnostics.Add(new V4DiagnosticEntry(
                            "IR_DRAWINDEXED_OUT_OF_BOUNDS",
                            severity,
                            "IrVerificationPass",
                            secName,
                            $"drawindexed({count}, {di.Start}, {di.BaseVertex}) 超出索引缓冲 {ibRes} 长度 {indices.Length}。"));
                    }
                }
            }

            if (dp.TargetPart.PreSkin is { } psInfo
                && preSkinByKey.TryGetValue(psInfo.T0PositionHash.ToLowerInvariant(), out var asm)
                && asm.MaxVertexCount > 0)
            {
                // Verify non-empty explicit drawindexed index references fit inside replacement SkinnedOut vertex buffer.
                // Report author off-by-few tail indices as Warning so existing DX12-compatible mods keep converting.
                foreach (var op in EnumeratePrimaryOps(dp.Operations))
                {
                    if (op is not DrawIndexedOp { Count: > 0 } di) continue;
                    var end = Math.Min(indices.Length, di.Start + di.Count.Value);
                    for (var i = Math.Max(0, di.Start); i < end; i++)
                    {
                        var vIdx = (long)indices[i] + di.BaseVertex;
                        if (vIdx < 0 || vIdx >= asm.MaxVertexCount)
                        {
                            plan.VerificationDiagnostics.Add(new V4DiagnosticEntry(
                                "IR_INDEX_OUT_OF_BOUNDS",
                                V4DiagnosticSeverity.Warning,
                                "IrVerificationPass",
                                secName,
                                $"索引缓冲 {ibRes} 中顶点下标 {vIdx} 超出 PreSkin 输出顶点数 {asm.MaxVertexCount}。"));
                            break;
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// Enumerates operations belonging to the consumer draw's primary IB/VB scope, skipping
    /// <see cref="BorrowedSo0ScopeOp"/> subtrees whose drawindexed calls target the producer's IB/VB.
    /// </summary>
    private static IEnumerable<LoweredDrawOp> EnumeratePrimaryOps(IEnumerable<LoweredDrawOp> ops)
    {
        foreach (var op in ops)
        {
            if (op is BorrowedSo0ScopeOp)
            {
                continue;
            }
            yield return op;
            if (op is IfChainOp chain)
            {
                foreach (var br in chain.Branches)
                {
                    foreach (var inner in EnumeratePrimaryOps(br.Body)) yield return inner;
                }
            }
        }
    }
}
