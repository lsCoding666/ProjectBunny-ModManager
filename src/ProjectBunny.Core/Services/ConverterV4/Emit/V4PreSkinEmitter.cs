using System.Text;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Graph;

namespace ProjectBunny.Core.Services.ConverterV4.Emit;

/// <summary>
/// Phase 4 pure deterministic emitter for all PreSkin schedules, ShapeKey/LiveMorph CS,
/// V4 <c>PreSkinMorph</c> / <c>PostSkinMorph</c> / <c>BonePaletteRewrite</c> / <c>MultiPartSkeletonAssembly</c> /
/// <c>VbStreamPreSkin</c> chains, hoisted offscreen/compute bakes, CBV-patch CS, and standalone morph CS.
/// Zero regex semantic rewrites.
/// </summary>
internal static class V4PreSkinEmitter
{
    private static readonly Regex ZzmiSlotRefRegex = new(
        @"(?<![A-Za-z0-9_\\])Resource\\ZZMI\\(Diffuse|NormalMap|LightMap|MaterialMap|GlowMap)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static string NormalizeZzmiSlotRef(string text) =>
        text.Contains(@"Resource\ZZMI\", StringComparison.OrdinalIgnoreCase)
            ? ZzmiSlotRefRegex.Replace(text, @"Resource\PB\$1")
            : text;
    public static void Emit(V4CompiledPlan plan, V4AssetManifest assets, StringBuilder sb)
    {
        foreach (var psPlan in plan.PreSkinPlans)
        {
            var asm = psPlan.Assembly;
            if (asm is null) continue;
            EmitPartPreSkin(plan, psPlan, asm, assets, sb);
        }

        EmitMultiPartSkeletonChains(plan, sb);
        EmitZzmiMergedSkeletonPlan(plan, sb);
        EmitHoistedOffscreenBakes(plan, sb);
        EmitHoistedComputeBakes(plan, sb);
        EmitStandaloneShaderSections(plan.StandaloneCbvPatchSections, sb);
        EmitStandaloneShaderSections(plan.StandaloneMorphSections, sb);
    }

    private static void EmitPartPreSkin(
        V4CompiledPlan plan,
        CompiledPreSkinPlan psPlan,
        AssembledPreSkinPlan asm,
        V4AssetManifest assets,
        StringBuilder sb)
    {
        var part = psPlan.TargetPart;
        var hasPreSkinMorph = asm.PreSkinMorph is not null;
        var hasPostSkinMorph = asm.PostSkinMorph is not null;
        var hasBoneRewrite = asm.BoneRewrite is not null;
        var hasVbStream = asm.VbStream is not null;

        var isFullMeshBoneRewrite = hasBoneRewrite
            && asm.BoneRewrite!.Passes.Count == 1
            && asm.BoneRewrite.Passes[0].Pass.UsesRewrittenPalette
            && asm.BoneRewrite.Passes[0].Pass.StartVertex == 0;
        var activePaletteRes = isFullMeshBoneRewrite
            ? asm.BoneRewrite!.ModPaletteResName
            : (asm.PaletteResourceOverride ?? asm.LivePaletteResName);
        var unconditionalPostRawRes = hasPostSkinMorph && string.IsNullOrWhiteSpace(asm.PostSkinMorph!.Chain.GuardConditionExpr)
            ? asm.PostSkinMorph.SkinnedRawResName
            : null;
        var effectiveSkinOutRes = unconditionalPostRawRes ?? asm.SkinnedOutResName;

        // 1. Variant Position / Blend / LiveMorph / ShapeKey buffers & shaders.
        foreach (var v in asm.Variants)
        {
            if (assets.PreSkinPosPaths.TryGetValue(v.BasePosResName, out var posRel))
            {
                sb.AppendLine($"[{v.BasePosResName}]");
                sb.AppendLine("type = StructuredBuffer");
                sb.AppendLine($"stride = {v.PosStride}");
                sb.AppendLine($"filename = {posRel}");
                sb.AppendLine();
            }

            if (assets.PreSkinBlendPaths.TryGetValue(v.BlendResName, out var blendRel))
            {
                sb.AppendLine($"[{v.BlendResName}]");
                sb.AppendLine("type = StructuredBuffer");
                sb.AppendLine($"stride = {v.EffectiveBlendStride}");
                sb.AppendLine($"filename = {blendRel}");
                sb.AppendLine();
            }

            if (v.LiveMorph is { } lm)
            {
                EmitLiveMorph(v, lm, assets, sb);
            }
            else if (v.ShapeKey is { } sk)
            {
                EmitShapeKey(v, sk, assets, sb);
            }
        }

        // 2. Texcoord buffer(s).
        foreach (var tc in asm.TexcoordVariants)
        {
            if (!assets.PreSkinTexcoordPaths.TryGetValue(tc.OutputResName, out var tcRel)) continue;
            sb.AppendLine($"[{tc.OutputResName}]");
            sb.AppendLine("type = Buffer");
            sb.AppendLine($"stride = {tc.EffectiveStride}");
            sb.AppendLine($"filename = {tcRel}");
            sb.AppendLine();
        }

        // 3. SkinnedOut UAV buffer (keeping command_list pooling heuristic <= 4 MB when safe).
        sb.AppendLine($"[{asm.SkinnedOutResName}]");
        sb.AppendLine("type = RWStructuredBuffer");
        sb.AppendLine($"stride = {asm.SharedPosStride}");
        sb.AppendLine($"array = {asm.MaxVertexCount}");
        if (asm.UseCommandListScope)
        {
            sb.AppendLine("compute_scope = command_list");
            sb.AppendLine("compute_full_write = 1");
        }
        sb.AppendLine();

        // 4. Skinning CustomShader(s) — cleanly composed with PreSkinMorph, PostSkinMorph, VbStream, MultiPartSkeleton!
        if (hasVbStream)
        {
            EmitVbStreamSections(asm, asm.VbStream!, activePaletteRes, effectiveSkinOutRes, sb);
        }
        else if (hasPreSkinMorph)
        {
            var pm = asm.PreSkinMorph!;
            var primaryVar = asm.Variants[0];

            sb.AppendLine($"[{pm.RestSectionName}]");
            sb.AppendLine($"cs = shaders\\{primaryVar.RestShaderFile}");
            sb.AppendLine($"cs-t0 = {primaryVar.SkinInputPosResName}");
            sb.AppendLine($"cs-t1 = {primaryVar.BlendResName}");
            sb.AppendLine($"cs-t2 = {activePaletteRes}");
            sb.AppendLine($"cs-u0 = {effectiveSkinOutRes}");
            sb.AppendLine($"dispatch = {primaryVar.GroupsX}, 1, 1");
            sb.AppendLine();

            sb.AppendLine($"[{pm.MorphedSectionName}]");
            sb.AppendLine($"cs = shaders\\{pm.MorphedShaderFile}");
            sb.AppendLine($"cs-t0 = {pm.Chain.MorphedOutputResource}");
            sb.AppendLine($"cs-t1 = {primaryVar.BlendResName}");
            sb.AppendLine($"cs-t2 = {activePaletteRes}");
            sb.AppendLine($"cs-u0 = {effectiveSkinOutRes}");
            sb.AppendLine($"dispatch = {primaryVar.GroupsX}, 1, 1");
            sb.AppendLine();

            if (pm.Chain.EmittedMorphedBufferSection is not null)
            {
                sb.AppendLine(FormatSectionTrimmed(pm.Chain.EmittedMorphedBufferSection));
                sb.AppendLine();
            }
            foreach (var mSec in pm.Chain.EmittedMorphShaderSections)
            {
                sb.AppendLine(FormatSectionTrimmed(mSec));
                sb.AppendLine();
            }
        }
        else
        {
            foreach (var v in asm.Variants)
            {
                sb.AppendLine($"[{v.SkinShaderSectionName}]");
                sb.AppendLine($"cs = shaders\\{v.RestShaderFile}");
                sb.AppendLine($"cs-t0 = {v.SkinInputPosResName}");
                sb.AppendLine($"cs-t1 = {v.BlendResName}");
                sb.AppendLine($"cs-t2 = {activePaletteRes}");
                sb.AppendLine($"cs-u0 = {effectiveSkinOutRes}");
                sb.AppendLine($"dispatch = {v.GroupsX}, 1, 1");
                sb.AppendLine();
            }
        }

        // 5. Post-Skin Morph buffers, bridges, CS (and conditional `_Skin_Raw` twin).
        if (hasPostSkinMorph)
        {
            EmitPostSkinMorphSections(asm, asm.PostSkinMorph!, activePaletteRes, sb);
        }

        // 6. Bone-Palette Rewrite buffers, bridges, and ranged LBS shaders.
        if (hasBoneRewrite)
        {
            EmitBonePaletteRewriteSections(asm, asm.BoneRewrite!, sb);
        }

        // 7. `[CommandList_PreSkin_<Part>]` emitted ONCE in deterministic order.
        sb.AppendLine($"[{asm.CommandListSectionName}]");
        if (plan.PureTexSkinActiveGuarded)
        {
            sb.AppendLine("$pb_skin_seen = 1");
            sb.AppendLine("$pb_skin_active = 1");
        }
        if (plan.PbActiveSynthesized || plan.OffscreenBakePlans.Count > 0)
        {
            sb.AppendLine("$pb_active = 1");
        }

        var emittedActiveVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var flagLine in asm.ActiveFlagAssignments)
        {
            sb.AppendLine(flagLine);
            var eqIdx = flagLine.IndexOf('=');
            if (eqIdx > 0)
            {
                emittedActiveVars.Add(flagLine[..eqIdx].Trim());
            }
        }

        if (asm.IsPrimaryPart && !plan.DeferredComputeAttached && plan.DeferredPreSkinComputeStmts.Count > 0)
        {
            // Deferred [Present] compute bakes originally ran AFTER all 3D draws (when every sub-INI's
            // `$*_active` flag was already 1). When hoisted into PreSkin (BEFORE 3D draws), mirror all
            // active flags written by this character's draw plans so sub-INI bakes (e.g. WeaponColor)
            // don't see `$*_active == 0` and silently skip.
            foreach (var flag in plan.LegacyMatch.ActiveFlagsToInject)
            {
                if (emittedActiveVars.Add(flag))
                {
                    sb.AppendLine($"{flag} = 1");
                }
            }
            foreach (var dp in plan.DrawPlans)
            {
                if (dp.VbGroup is null) continue;
                foreach (var fl in dp.VbGroup.ActiveFlags)
                {
                    var eqIdx = fl.IndexOf('=');
                    if (eqIdx <= 0) continue;
                    var varName = fl[..eqIdx].Trim();
                    if (emittedActiveVars.Add(varName))
                    {
                        sb.AppendLine(fl);
                    }
                }
            }

            var deferredText = FormatStatements(plan.DeferredPreSkinComputeStmts);
            if (!string.IsNullOrWhiteSpace(deferredText))
            {
                sb.AppendLine(deferredText);
            }
            plan.DeferredComputeAttached = true;
        }

        if (asm.SkeletonCaptureInjections is { Count: > 0 })
        {
            foreach (var line in asm.SkeletonCaptureInjections)
            {
                sb.AppendLine(line);
            }
        }

        if (!asm.SuppressDirectSkinRun)
        {
            if (!string.IsNullOrWhiteSpace(asm.SkeletonSkinGuardExpr))
            {
                var inner = new StringBuilder();
                EmitPreSkinDriverSchedule(asm, inner);
                sb.AppendLine($"if {asm.SkeletonSkinGuardExpr}");
                foreach (var rawLine in inner.ToString().Replace("\r\n", "\n").Split('\n'))
                {
                    if (!string.IsNullOrEmpty(rawLine))
                    {
                        sb.AppendLine($"    {rawLine}");
                    }
                }
                sb.AppendLine("endif");
            }
            else
            {
                EmitPreSkinDriverSchedule(asm, sb);
            }
        }

        if (hasPostSkinMorph && unconditionalPostRawRes is not null)
        {
            foreach (var step in asm.PostSkinMorph!.PostStepRunLines)
            {
                sb.AppendLine(step);
            }
        }

        if (asm.ExtraPreSkinRunLines is { Count: > 0 })
        {
            foreach (var line in asm.ExtraPreSkinRunLines)
            {
                sb.AppendLine(line);
            }
        }
        sb.AppendLine();

        // 8. `[TextureOverride_PreSkin_<Part>]`.
        var effectiveCsHash = GlobalShaderCatalogService.Default.ResolveLatestSkinningCsHash(part.PreSkin!.CsHash);
        sb.AppendLine($"[{asm.TextureOverrideSectionName}]");
        sb.AppendLine($"hash = {part.PreSkin.T0PositionHash}");
        sb.AppendLine($"cs_hash = {effectiveCsHash}");
        sb.AppendLine($"match_cs_t0_hash = {part.PreSkin.T0PositionHash}");
        if (!string.IsNullOrWhiteSpace(part.PreSkin.T1BlendHash))
        {
            sb.AppendLine($"match_cs_t1_hash = {part.PreSkin.T1BlendHash}");
        }
        if (part.PreSkin.BoneCount is > 0)
        {
            sb.AppendLine($"match_cs_bone_count = {part.PreSkin.BoneCount.Value}");
        }
        sb.AppendLine($"cs_palette_srv_slot = {part.PreSkin.PaletteSrvSlot}");
        sb.AppendLine($"cs_preskin_palette_resource = {asm.LivePaletteResName}");
        sb.AppendLine($"cs_preskin_output_resource = {asm.SkinnedOutResName}");
        sb.AppendLine($"cs_preskin_command_list = {asm.CommandListSectionName}");
        sb.AppendLine();
    }

    private static void EmitPreSkinDriverSchedule(AssembledPreSkinPlan asm, StringBuilder sb)
    {
        if (!string.IsNullOrWhiteSpace(asm.MergedSkeletonAssembleSectionName))
        {
            sb.AppendLine($"run = {asm.MergedSkeletonAssembleSectionName}");
        }

        if (asm.VbStream is { } vs)
        {
            foreach (var line in vs.ExpandedDriverLines)
            {
                sb.AppendLine(line);
            }
            return;
        }

        if (asm.BoneRewrite is { } br)
        {
            var isFullMeshRewrite = br.Passes.Count == 1
                && br.Passes[0].Pass.UsesRewrittenPalette
                && br.Passes[0].Pass.StartVertex == 0;
            if (isFullMeshRewrite)
            {
                var p0 = br.Passes[0];
                if (p0.Pass.EmittedRewriteShaderSection is not null)
                {
                    sb.AppendLine($"run = {br.ToDx11SectionName}");
                    if (p0.Pass.WrappedDriverStatements is { Count: > 0 })
                    {
                        var driverText = FormatStatements(p0.Pass.WrappedDriverStatements);
                        if (!string.IsNullOrWhiteSpace(driverText))
                        {
                            sb.AppendLine(driverText);
                        }
                    }
                    else
                    {
                        sb.AppendLine($"run = {p0.Pass.EmittedRewriteShaderSection.Name}");
                    }
                    sb.AppendLine($"run = {br.ToDx12SectionName}");
                }
                // Fall through to standard single/multi-variant skinning using `activePaletteRes = br.ModPaletteResName`!
            }
            else
            {
                foreach (var p in br.Passes)
                {
                    if (p.Pass.UsesRewrittenPalette && p.Pass.EmittedRewriteShaderSection is not null)
                    {
                        sb.AppendLine($"run = {br.ToDx11SectionName}");
                        if (p.Pass.WrappedDriverStatements is { Count: > 0 })
                        {
                            var driverText = FormatStatements(p.Pass.WrappedDriverStatements);
                            if (!string.IsNullOrWhiteSpace(driverText))
                            {
                                sb.AppendLine(driverText);
                            }
                        }
                        else
                        {
                            sb.AppendLine($"run = {p.Pass.EmittedRewriteShaderSection.Name}");
                        }
                        sb.AppendLine($"run = {br.ToDx12SectionName}");
                    }
                    sb.AppendLine($"x89 = {p.Pass.StartVertex}");
                    sb.AppendLine($"y89 = {p.Pass.VertexCount}");
                    sb.AppendLine($"run = {p.RangeShaderSectionName}");
                }
                sb.AppendLine("x89 = 0");
                sb.AppendLine("y89 = 0");
                return;
            }
        }

        if (asm.PreSkinMorph is { } pm)
        {
            var text = FormatStatements(pm.ResolvedDriverStatements);
            if (!string.IsNullOrWhiteSpace(text))
            {
                sb.AppendLine(text);
            }
            return;
        }

        if (asm.PostSkinMorph is { } post && post.ConditionalSkinRawSectionName is not null)
        {
            sb.AppendLine($"if {post.Chain.GuardConditionExpr}");
            sb.AppendLine($"    run = {post.ConditionalSkinRawSectionName}");
            foreach (var step in post.PostStepRunLines)
            {
                sb.AppendLine($"    {step}");
            }
            sb.AppendLine("else");
            sb.AppendLine($"    run = {asm.Variants[0].SkinShaderSectionName}");
            sb.AppendLine("endif");
            return;
        }

        if (asm.Variants.Count == 1)
        {
            var v = asm.Variants[0];
            var morphLines = BuildVariantMorphLines(v);
            if (!string.IsNullOrWhiteSpace(v.Pair.Condition))
            {
                sb.AppendLine($"if {v.Pair.Condition}");
                foreach (var ml in morphLines) sb.AppendLine($"    {ml}");
                sb.AppendLine($"    run = {v.SkinShaderSectionName}");
                sb.AppendLine("endif");
            }
            else
            {
                foreach (var ml in morphLines) sb.AppendLine(ml);
                sb.AppendLine($"run = {v.SkinShaderSectionName}");
            }
        }
        else
        {
            for (var vi = 0; vi < asm.Variants.Count; vi++)
            {
                var v = asm.Variants[vi];
                var kw = vi == 0 ? "if" : "elif";
                var cond = string.IsNullOrWhiteSpace(v.Pair.Condition) ? "1 == 1" : v.Pair.Condition;
                sb.AppendLine($"{kw} {cond}");
                foreach (var ml in BuildVariantMorphLines(v)) sb.AppendLine($"    {ml}");
                sb.AppendLine($"    run = {v.SkinShaderSectionName}");
            }
            sb.AppendLine("endif");
        }
    }

    private static List<string> BuildVariantMorphLines(AssembledPreSkinVariant v)
    {
        var lines = new List<string>();
        if (v.LiveMorph is { } lm)
        {
            lines.Add($"run = {lm.RecoverCsSection}");
            lines.Add($"run = {lm.ApplyCsSection}");
        }
        else if (v.ShapeKey is { } sk && sk.Steps.Count > 0)
        {
            lines.Add($"if {string.Join(" || ", sk.DirtyClauses)}");
            lines.Add($"    run = {sk.InitShaderName}");
            foreach (var sp in sk.Steps)
            {
                if (!string.IsNullOrWhiteSpace(sp.Step.Condition))
                {
                    lines.Add($"    if {sp.Step.Condition}");
                    lines.Add($"        run = {sp.ShaderSectionName}");
                    lines.Add("    endif");
                }
                else if (sp.Step.IsAnim)
                {
                    lines.Add($"    run = {sp.ShaderSectionName}");
                }
                else
                {
                    lines.Add($"    if {sp.Step.ParamExpr} != 0");
                    lines.Add($"        run = {sp.ShaderSectionName}");
                    lines.Add("    endif");
                }
            }
            foreach (var upd in sk.UpdatePrevLines) lines.Add(upd);
            lines.Add("endif");
        }
        return lines;
    }

    private static void EmitLiveMorph(
        AssembledPreSkinVariant v,
        AssembledLiveMorphSpec lm,
        V4AssetManifest assets,
        StringBuilder sb)
    {
        foreach (var s in lm.RecoverExtraSrvs)
        {
            if (!assets.LiveMorphResPaths.TryGetValue(s.OutResName, out var rel)) continue;
            sb.AppendLine($"[{s.OutResName}]");
            sb.AppendLine("type = StructuredBuffer");
            sb.AppendLine($"stride = {s.Stride}");
            sb.AppendLine($"filename = {rel}");
            sb.AppendLine();
        }
        foreach (var s in lm.ApplyExtraSrvs)
        {
            if (!assets.LiveMorphResPaths.TryGetValue(s.OutResName, out var rel)) continue;
            sb.AppendLine($"[{s.OutResName}]");
            sb.AppendLine("type = StructuredBuffer");
            sb.AppendLine($"stride = {s.Stride}");
            sb.AppendLine($"filename = {rel}");
            sb.AppendLine();
        }

        sb.AppendLine($"[{lm.WeightsOutResName}]");
        sb.AppendLine("type = RWStructuredBuffer");
        sb.AppendLine($"stride = {lm.WeightsStride}");
        sb.AppendLine($"array = {lm.WeightsCount}");
        sb.AppendLine("compute_scope = command_list");
        sb.AppendLine("compute_full_write = 1");
        sb.AppendLine();

        sb.AppendLine($"[{lm.MorphedOutResName}]");
        sb.AppendLine("type = RWStructuredBuffer");
        sb.AppendLine($"stride = {v.PosStride}");
        sb.AppendLine($"array = {v.VertexCount}");
        sb.AppendLine("compute_scope = command_list");
        sb.AppendLine("compute_full_write = 1");
        sb.AppendLine();

        sb.AppendLine($"[{lm.RecoverCsSection}]");
        sb.AppendLine($@"cs = shaders\{lm.RecoverHlslFile}");
        sb.AppendLine("compute_native_inputs = cs-t0");
        foreach (var s in lm.RecoverExtraSrvs)
        {
            sb.AppendLine($"cs-t{s.Slot} = {s.OutResName}");
        }
        sb.AppendLine($"cs-u{lm.Pipeline.RecoverWeightsUavSlot} = {lm.WeightsOutResName}");
        sb.AppendLine($"dispatch = {lm.Pipeline.RecoverDispatch.X}, {lm.Pipeline.RecoverDispatch.Y}, {lm.Pipeline.RecoverDispatch.Z}");
        sb.AppendLine();

        sb.AppendLine($"[{lm.ApplyCsSection}]");
        sb.AppendLine($@"cs = shaders\{lm.ApplyHlslFile}");
        sb.AppendLine($"cs-t{lm.Pipeline.ApplyBasisSlot} = {v.BasePosResName}");
        foreach (var s in lm.ApplyExtraSrvs)
        {
            sb.AppendLine($"cs-t{s.Slot} = {s.OutResName}");
        }
        sb.AppendLine($"cs-t{lm.Pipeline.ApplyWeightsSrvSlot} = {lm.WeightsOutResName}");
        sb.AppendLine($"cs-u{lm.Pipeline.ApplyResultUavSlot} = {lm.MorphedOutResName}");
        sb.AppendLine($"dispatch = {lm.Pipeline.ApplyDispatch.X}, {lm.Pipeline.ApplyDispatch.Y}, {lm.Pipeline.ApplyDispatch.Z}");
        sb.AppendLine();
    }

    private static void EmitShapeKey(
        AssembledPreSkinVariant v,
        AssembledShapeKeySpec sk,
        V4AssetManifest assets,
        StringBuilder sb)
    {
        // Persistent single GPU buffer (NEVER compute_scope = command_list).
        sb.AppendLine($"[{sk.MorphPosResName}]");
        sb.AppendLine("type = RWStructuredBuffer");
        sb.AppendLine($"stride = {v.PosStride}");
        sb.AppendLine($"array = {v.VertexCount}");
        sb.AppendLine();

        sb.AppendLine($"[{sk.InitShaderName}]");
        sb.AppendLine("cs = shaders\\generic_shapekey_init_dx12.cso");
        sb.AppendLine($"cs-t0 = {v.BasePosResName}");
        sb.AppendLine($"cs-u0 = {sk.MorphPosResName}");
        sb.AppendLine($"dispatch = {v.GroupsX}, 1, 1");
        sb.AppendLine();

        var emittedRes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sp in sk.Steps)
        {
            if (emittedRes.Add(sp.ShapeOutResName) && assets.ShapeKeyResPaths.TryGetValue(sp.ShapeOutResName, out var rel))
            {
                sb.AppendLine($"[{sp.ShapeOutResName}]");
                sb.AppendLine("type = StructuredBuffer");
                sb.AppendLine($"stride = {v.PosStride}");
                sb.AppendLine($"filename = {rel}");
                sb.AppendLine();
            }

            sb.AppendLine($"[{sp.ShaderSectionName}]");
            foreach (var preStmt in sp.Step.PreStatements)
            {
                sb.AppendLine(preStmt);
            }
            sb.AppendLine($"x88 = {sp.Step.ParamExpr}");
            sb.AppendLine($"cs = shaders\\{sp.ShaderFile}");
            sb.AppendLine($"cs-t0 = {v.BasePosResName}");
            sb.AppendLine($"cs-t1 = {sp.ShapeOutResName}");
            sb.AppendLine($"cs-u0 = {sk.MorphPosResName}");
            sb.AppendLine($"dispatch = {v.GroupsX}, 1, 1");
            sb.AppendLine();
        }
    }

    private static void EmitPostSkinMorphSections(
        AssembledPreSkinPlan asm,
        AssembledPostSkinMorphSpec post,
        string activePaletteRes,
        StringBuilder sb)
    {
        sb.AppendLine($"[{post.SkinnedRawResName}]");
        sb.AppendLine("type = RWStructuredBuffer");
        sb.AppendLine("stride = 40");
        sb.AppendLine($"array = {asm.MaxVertexCount}");
        sb.AppendLine("compute_scope = command_list");
        sb.AppendLine("compute_full_write = 1");
        sb.AppendLine();

        if (post.SkinnedU32ResName is not null && post.Vb40ToU32SectionName is not null)
        {
            sb.AppendLine($"[{post.SkinnedU32ResName}]");
            sb.AppendLine("type = RWBuffer");
            sb.AppendLine($"format = {post.InputBridgeFormat}");
            sb.AppendLine($"array = {asm.MaxVertexCount * 10}");
            sb.AppendLine("compute_scope = command_list");
            sb.AppendLine("compute_full_write = 1");
            sb.AppendLine();

            sb.AppendLine($"[{post.Vb40ToU32SectionName}]");
            sb.AppendLine($@"cs = shaders\{post.InputBridgeShaderFile}");
            sb.AppendLine($"cs-t0 = {post.SkinnedRawResName}");
            sb.AppendLine($"cs-u0 = {post.SkinnedU32ResName}");
            sb.AppendLine($"dispatch = {post.Dispatch64}, 1, 1");
            sb.AppendLine();
        }

        if (post.PostMorphU32ResName is not null && post.U32ToVb40SectionName is not null)
        {
            sb.AppendLine($"[{post.PostMorphU32ResName}]");
            sb.AppendLine("type = RWBuffer");
            sb.AppendLine($"format = {post.OutputBridgeFormat}");
            sb.AppendLine($"array = {asm.MaxVertexCount * 10}");
            sb.AppendLine("compute_scope = command_list");
            sb.AppendLine("compute_full_write = 1");
            sb.AppendLine();

            sb.AppendLine($"[{post.U32ToVb40SectionName}]");
            sb.AppendLine($@"cs = shaders\{post.OutputBridgeShaderFile}");
            sb.AppendLine($"cs-t0 = {post.PostMorphU32ResName}");
            sb.AppendLine($"cs-u0 = {asm.SkinnedOutResName}");
            sb.AppendLine($"dispatch = {post.Dispatch64}, 1, 1");
            sb.AppendLine();
        }

        sb.AppendLine(post.ResolvedMorphShaderSectionText);
        sb.AppendLine();

        if (post.ConditionalSkinRawSectionName is not null)
        {
            var primaryVar = asm.Variants[0];
            sb.AppendLine($"[{post.ConditionalSkinRawSectionName}]");
            sb.AppendLine($"cs = shaders\\{primaryVar.RestShaderFile}");
            sb.AppendLine($"cs-t0 = {primaryVar.SkinInputPosResName}");
            sb.AppendLine($"cs-t1 = {primaryVar.BlendResName}");
            sb.AppendLine($"cs-t2 = {activePaletteRes}");
            sb.AppendLine($"cs-u0 = {post.SkinnedRawResName}");
            sb.AppendLine($"dispatch = {primaryVar.GroupsX}, 1, 1");
            sb.AppendLine();
        }
    }

    private static void EmitBonePaletteRewriteSections(
        AssembledPreSkinPlan asm,
        AssembledBoneRewriteSpec br,
        StringBuilder sb)
    {
        var primaryVar = asm.Variants[0];
        var isBones48 = br.Chain.UsesStructuredBones48;

        sb.AppendLine($"[{br.Dx11OrigResName}]");
        if (isBones48)
        {
            sb.AppendLine("type = RWStructuredBuffer");
            sb.AppendLine("stride = 48");
            sb.AppendLine($"array = {br.MaxBoneSlots}");
        }
        else
        {
            sb.AppendLine("type = RWBuffer");
            sb.AppendLine("format = DXGI_FORMAT_R32G32B32A32_FLOAT");
            sb.AppendLine($"array = {br.Float4Count}");
        }
        sb.AppendLine("compute_scope = command_list");
        sb.AppendLine("compute_full_write = 1");
        sb.AppendLine();

        sb.AppendLine($"[{br.Dx11OutResName}]");
        if (isBones48)
        {
            sb.AppendLine("type = RWStructuredBuffer");
            sb.AppendLine("stride = 48");
            sb.AppendLine($"array = {br.MaxBoneSlots}");
        }
        else
        {
            sb.AppendLine("type = RWBuffer");
            sb.AppendLine("format = DXGI_FORMAT_R32G32B32A32_FLOAT");
            sb.AppendLine($"array = {br.Float4Count}");
        }
        sb.AppendLine("compute_scope = command_list");
        sb.AppendLine("compute_full_write = 1");
        sb.AppendLine();

        sb.AppendLine($"[{br.ModPaletteResName}]");
        sb.AppendLine("type = RWStructuredBuffer");
        sb.AppendLine("stride = 64");
        sb.AppendLine($"array = {br.MaxBoneSlots}");
        sb.AppendLine("compute_scope = command_list");
        sb.AppendLine("compute_full_write = 1");
        sb.AppendLine();

        sb.AppendLine($"[{br.ToDx11SectionName}]");
        sb.AppendLine(isBones48
            ? "cs = shaders\\generic_dx12_palette_to_dx11_bones48.cso"
            : "cs = shaders\\generic_dx12_palette_to_dx11_bones.cso");
        sb.AppendLine($"cs-t0 = {asm.LivePaletteResName}");
        sb.AppendLine($"cs-u0 = {br.Dx11OrigResName}");
        sb.AppendLine($"cs-u1 = {br.Dx11OutResName}");
        sb.AppendLine($"dispatch = {br.BoneDispatch}, 1, 1");
        sb.AppendLine();

        sb.AppendLine($"[{br.ToDx12SectionName}]");
        sb.AppendLine(isBones48
            ? "cs = shaders\\generic_dx11_bones48_to_dx12_palette.cso"
            : "cs = shaders\\generic_dx11_bones_to_dx12_palette.cso");
        sb.AppendLine($"cs-t0 = {br.Dx11OutResName}");
        sb.AppendLine($"cs-u0 = {br.ModPaletteResName}");
        sb.AppendLine($"dispatch = {br.BoneDispatch}, 1, 1");
        sb.AppendLine();

        var isFullMeshRewrite = br.Passes.Count == 1
            && br.Passes[0].Pass.UsesRewrittenPalette
            && br.Passes[0].Pass.StartVertex == 0;

        foreach (var p in br.Passes)
        {
            if (p.ResolvedRewriteShaderText is not null)
            {
                sb.AppendLine(p.ResolvedRewriteShaderText);
                sb.AppendLine();
            }

            if (!isFullMeshRewrite)
            {
                sb.AppendLine($"[{p.RangeShaderSectionName}]");
                sb.AppendLine("cs = shaders\\generic_lbs_skin_range_dx12.cso");
                sb.AppendLine($"cs-t0 = {primaryVar.SkinInputPosResName}");
                sb.AppendLine($"cs-t1 = {primaryVar.BlendResName}");
                sb.AppendLine($"cs-t2 = {p.ActivePaletteResName}");
                sb.AppendLine($"cs-u0 = {asm.SkinnedOutResName}");
                sb.AppendLine($"dispatch = {p.RangeDispatch}, 1, 1");
                sb.AppendLine();
            }
        }
    }

    private static void EmitVbStreamSections(
        AssembledPreSkinPlan asm,
        AssembledVbStreamSpec vs,
        string activePaletteRes,
        string effectiveSkinOutRes,
        StringBuilder sb)
    {
        var primaryVar = asm.Variants[0];
        var vb0BaseFmt = vs.Chain.UsesFloat32WorkBuffer ? "R32_FLOAT" : "R32_UINT";

        sb.AppendLine($"[{vs.Chain.Vb0U32BaseResourceName}]");
        sb.AppendLine("type = Buffer");
        sb.AppendLine($"format = {vb0BaseFmt}");
        sb.AppendLine($"filename = PortMeshes\\{vs.PosOutFileName}");
        sb.AppendLine();

        sb.AppendLine($"[{vs.Chain.Vb2U32BaseResourceName}]");
        sb.AppendLine("type = Buffer");
        sb.AppendLine("format = R32_UINT");
        sb.AppendLine($"filename = PortMeshes\\{vs.BlendOutFileName}");
        sb.AppendLine();

        sb.AppendLine($"[{vs.Chain.Vb0CurAliasName}]");
        sb.AppendLine();
        sb.AppendLine($"[{vs.Chain.Vb2CurAliasName}]");
        sb.AppendLine();

        if (vs.BlendStructResName is not null && vs.U32ToBlendCsName is not null)
        {
            sb.AppendLine($"[{vs.BlendStructResName}]");
            sb.AppendLine("type = RWStructuredBuffer");
            sb.AppendLine("stride = 32");
            sb.AppendLine($"array = {vs.Chain.VertexCount}");
            sb.AppendLine("compute_scope = command_list");
            sb.AppendLine("compute_full_write = 1");
            sb.AppendLine();

            sb.AppendLine($"[{vs.U32ToBlendCsName}]");
            sb.AppendLine(@"cs = shaders\generic_u32_to_blend32_dx12.cso");
            sb.AppendLine($"cs-t0 = {vs.Chain.Vb2CurAliasName}");
            sb.AppendLine($"cs-u0 = {vs.BlendStructResName}");
            sb.AppendLine($"dispatch = {vs.Dispatch64}, 1, 1");
            sb.AppendLine("cs-u0 = null");
            sb.AppendLine("cs-t0 = null");
            sb.AppendLine();
        }

        foreach (var wSec in vs.Chain.EmittedWorkBufferSections)
        {
            sb.AppendLine(FormatSectionTrimmed(wSec));
            sb.AppendLine();
        }
        foreach (var csSec in vs.Chain.EmittedShaderSections)
        {
            sb.AppendLine(FormatSectionTrimmed(csSec));
            sb.AppendLine();
        }
        foreach (var hSec in vs.Chain.EmittedHelperCommandLists)
        {
            sb.AppendLine(FormatSectionTrimmed(hSec));
            sb.AppendLine();
        }

        sb.AppendLine($"[{vs.StreamSkinSectionName}]");
        sb.AppendLine($"cs = shaders\\{vs.StreamShaderFile}");
        sb.AppendLine($"cs-t0 = {vs.Chain.Vb0CurAliasName}");
        if (!vs.Chain.IsAlreadyCustomSkinned)
        {
            sb.AppendLine($"cs-t1 = {vs.StreamBlendInputResName}");
            sb.AppendLine($"cs-t2 = {activePaletteRes}");
        }
        sb.AppendLine($"cs-u0 = {effectiveSkinOutRes}");
        sb.AppendLine($"dispatch = {primaryVar.GroupsX}, 1, 1");
        sb.AppendLine();
    }

    private static void EmitMultiPartSkeletonChains(V4CompiledPlan plan, StringBuilder sb)
    {
        foreach (var sk in plan.MultiPartSkeletonPlans)
        {
            var cid = sk.Chain.ChainId;
            foreach (var src in sk.Sources)
            {
                sb.AppendLine($"[{src.Dx11BonesResName}]");
                sb.AppendLine("type = RWBuffer");
                sb.AppendLine("format = DXGI_FORMAT_R32G32B32A32_FLOAT");
                sb.AppendLine($"array = {src.Float4Count}");
                sb.AppendLine("compute_full_write = 1");
                sb.AppendLine();

                sb.AppendLine($"[{src.ScratchResName}]");
                sb.AppendLine("type = RWBuffer");
                sb.AppendLine("format = DXGI_FORMAT_R32G32B32A32_FLOAT");
                sb.AppendLine($"array = {src.Float4Count}");
                sb.AppendLine("compute_scope = command_list");
                sb.AppendLine("compute_full_write = 1");
                sb.AppendLine();

                sb.AppendLine($"[{src.Dx12ToDx11SectionName}]");
                sb.AppendLine("cs = shaders\\generic_dx12_palette_to_dx11_bones.cso");
                sb.AppendLine($"cs-t0 = {src.PaletteResName}");
                sb.AppendLine($"cs-u0 = {src.Dx11BonesResName}");
                sb.AppendLine($"cs-u1 = {src.ScratchResName}");
                sb.AppendLine($"dispatch = {src.Dx12ToDx11Dispatch}, 1, 1");
                sb.AppendLine();
            }

            sb.AppendLine($"[{sk.MergedDx11ResName}]");
            sb.AppendLine("type = RWBuffer");
            sb.AppendLine("format = DXGI_FORMAT_R32G32B32A32_FLOAT");
            sb.AppendLine($"array = {sk.MergedFloat4Count}");
            sb.AppendLine("compute_scope = command_list");
            sb.AppendLine("compute_full_write = 1");
            sb.AppendLine();

            sb.AppendLine($"[{sk.AssembleSectionName}]");
            sb.AppendLine($"cs = {sk.Chain.CompiledAssembleCsRelPath}");
            foreach (var src in sk.Sources)
            {
                sb.AppendLine($"cs-t{src.Source.AssembleInputSlot} = {src.Dx11BonesResName}");
            }
            sb.AppendLine($"cs-u0 = {sk.MergedDx11ResName}");
            sb.AppendLine($"dispatch = {sk.AssembleDispatchX}, 1, 1");
            sb.AppendLine();

            sb.AppendLine($"[{sk.MergedDx12ResName}]");
            sb.AppendLine("type = RWStructuredBuffer");
            sb.AppendLine("stride = 64");
            sb.AppendLine($"array = {sk.TotalMergedBones}");
            sb.AppendLine("compute_scope = command_list");
            sb.AppendLine("compute_full_write = 1");
            sb.AppendLine();

            sb.AppendLine($"[{sk.ToDx12SectionName}]");
            sb.AppendLine("cs = shaders\\generic_dx11_bones_to_dx12_palette.cso");
            sb.AppendLine($"cs-t0 = {sk.MergedDx11ResName}");
            sb.AppendLine($"cs-u0 = {sk.MergedDx12ResName}");
            sb.AppendLine($"dispatch = {sk.ToDx12DispatchX}, 1, 1");
            sb.AppendLine();

            var allCapCond = string.Join(" && ", sk.Sources.Select(s => $"$v4_{cid}_cap_{s.Index} == 1"));
            sb.AppendLine($"[{sk.BarrierCommandListName}]");
            sb.AppendLine($"if {allCapCond}");
            sb.AppendLine($"    $v4_{cid}_ever_ready = 1");
            sb.AppendLine($"    run = {sk.AssembleSectionName}");
            sb.AppendLine($"    run = {sk.ToDx12SectionName}");
            sb.AppendLine("endif");
            sb.AppendLine();
        }
    }

    private static void EmitZzmiMergedSkeletonPlan(V4CompiledPlan plan, StringBuilder sb)
    {
        if (plan.ZzmiMergedSkeletonPlan is not { } msPlan || msPlan.Donors.Count == 0)
        {
            return;
        }

        var masterCount = msPlan.Donors[0].Donor.Count;
        foreach (var d in msPlan.Donors)
        {
            var isMaster = d.Index == 0;
            var masterSrvRes = isMaster
                ? msPlan.PrevResourceName
                : msPlan.Donors[0].DonorRingResourceName;

            sb.AppendLine($"[{d.DonorRingResourceName}]");
            sb.AppendLine("type = RWStructuredBuffer");
            sb.AppendLine("stride = 48");
            sb.AppendLine($"array = {d.DonorRingArraySize}");
            sb.AppendLine();

            sb.AppendLine($"[{d.GatherSectionName}]");
            sb.AppendLine("compute_ini_params = local");
            sb.AppendLine($"y88 = {d.Donor.Count}");
            sb.AppendLine($"z88 = {(isMaster ? 1 : 0)}");
            sb.AppendLine($"w88 = {masterCount}");
            sb.AppendLine(@"cs = shaders\generic_dx12_palette_to_merged_skeleton_dx12.cso");
            sb.AppendLine($"cs-t0 = {d.LivePaletteResName}");
            sb.AppendLine($"cs-t1 = {masterSrvRes}");
            sb.AppendLine($"cs-u0 = {d.DonorRingResourceName}");
            sb.AppendLine($"dispatch = {d.GatherDispatchX}, 1, 1");
            sb.AppendLine("cs-u0 = null");
            sb.AppendLine("cs-t1 = null");
            sb.AppendLine("cs-t0 = null");
            sb.AppendLine();

            if (d.IsDonorOnlyWithoutMeshReplace
                && d.DonorOnlyStubSkinnedOutName is not null
                && d.DonorOnlyCommandListName is not null
                && d.DonorOnlyTextureOverrideName is not null)
            {
                var preSkin = d.TargetPart.PreSkin!;
                var effectiveCsHash = GlobalShaderCatalogService.Default.ResolveLatestSkinningCsHash(preSkin.CsHash);

                sb.AppendLine($"[{d.DonorOnlyStubSkinnedOutName}]");
                sb.AppendLine("type = RWStructuredBuffer");
                sb.AppendLine("stride = 40");
                sb.AppendLine("array = 1");
                sb.AppendLine();

                sb.AppendLine($"[{d.DonorOnlyCommandListName}]");
                sb.AppendLine($"run = {d.GatherSectionName}");
                sb.AppendLine($"{d.LatchVarName} = 1");
                sb.AppendLine();

                sb.AppendLine($"[{d.DonorOnlyTextureOverrideName}]");
                sb.AppendLine($"hash = {preSkin.T0PositionHash}");
                sb.AppendLine($"cs_hash = {effectiveCsHash}");
                sb.AppendLine($"match_cs_t0_hash = {preSkin.T0PositionHash}");
                if (!string.IsNullOrWhiteSpace(preSkin.T1BlendHash))
                {
                    sb.AppendLine($"match_cs_t1_hash = {preSkin.T1BlendHash}");
                }
                if (preSkin.BoneCount is > 0)
                {
                    sb.AppendLine($"match_cs_bone_count = {preSkin.BoneCount.Value}");
                }
                sb.AppendLine($"cs_palette_srv_slot = {preSkin.PaletteSrvSlot}");
                sb.AppendLine($"cs_preskin_palette_resource = {d.LivePaletteResName}");
                sb.AppendLine($"cs_preskin_output_resource = {d.DonorOnlyStubSkinnedOutName}");
                sb.AppendLine($"cs_preskin_command_list = {d.DonorOnlyCommandListName}");
                sb.AppendLine();
            }
        }

        sb.AppendLine($"[{msPlan.PrevResourceName}]");
        sb.AppendLine("type = RWStructuredBuffer");
        sb.AppendLine("stride = 48");
        sb.AppendLine($"array = {msPlan.PrevArraySize}");
        sb.AppendLine();

        var cappedDonors = Math.Min(8, msPlan.Donors.Count);
        if (msPlan.EmitMergedStoreAssemble)
        {
            sb.AppendLine($"[{msPlan.AssembleSectionName}]");
            sb.AppendLine("compute_ini_params = local");
            sb.AppendLine($"x87 = {cappedDonors}");
            sb.AppendLine($"y87 = {msPlan.TotalSlots}");
            for (var k = 0; k < cappedDonors; k++)
            {
                sb.AppendLine($"x{88 + k} = {msPlan.Donors[k].Donor.Offset}");
                sb.AppendLine($"y{88 + k} = {msPlan.Donors[k].Donor.Count}");
            }
            sb.AppendLine(@"cs = shaders\generic_merged_skeleton_assemble_dx12.cso");
            for (var k = 0; k < 8; k++)
            {
                var ringName = k < cappedDonors
                    ? msPlan.Donors[k].DonorRingResourceName
                    : msPlan.Donors[0].DonorRingResourceName;
                sb.AppendLine($"cs-t{k} = {ringName}");
            }
            sb.AppendLine($"cs-u0 = {msPlan.StoreResourceName}");
            sb.AppendLine($"cs-u1 = {msPlan.PrevResourceName}");
            sb.AppendLine("dispatch = 1, 1, 1");
            sb.AppendLine("cs-u1 = null");
            sb.AppendLine("cs-u0 = null");
            for (var k = 7; k >= 0; k--)
            {
                sb.AppendLine($"cs-t{k} = null");
            }
            sb.AppendLine();
        }

        if (msPlan.ZzmsTargets is { Count: > 0 })
        {
            foreach (var zt in msPlan.ZzmsTargets)
            {
                sb.AppendLine($"[{zt.OutPaletteResourceName}]");
                sb.AppendLine("type = RWStructuredBuffer");
                sb.AppendLine("stride = 64");
                sb.AppendLine($"array = {zt.TotalSlots}");
                sb.AppendLine("compute_scope = command_list");
                sb.AppendLine("compute_full_write = 1");
                sb.AppendLine();

                sb.AppendLine($"[{zt.AssembleSectionName}]");
                sb.AppendLine("compute_ini_params = local");
                sb.AppendLine($"x87 = {cappedDonors}");
                sb.AppendLine($"y87 = {zt.TotalSlots}");
                sb.AppendLine($"z87 = {zt.TargetTableIndex}");
                sb.AppendLine($"w87 = {zt.ComponentCount}");
                for (var k = 0; k < cappedDonors; k++)
                {
                    sb.AppendLine($"x{88 + k} = {msPlan.Donors[k].Donor.Offset}");
                    sb.AppendLine($"y{88 + k} = {msPlan.Donors[k].Donor.Count}");
                }
                sb.AppendLine(@"cs = shaders\generic_zzms_palette_assemble_dx12.cso");
                for (var k = 0; k < 8; k++)
                {
                    var ringName = k < cappedDonors
                        ? msPlan.Donors[k].DonorRingResourceName
                        : msPlan.Donors[0].DonorRingResourceName;
                    sb.AppendLine($"cs-t{k} = {ringName}");
                }
                sb.AppendLine($"cs-t8 = {zt.ComponentsResourceName}");
                sb.AppendLine($"cs-u0 = {zt.OutPaletteResourceName}");
                sb.AppendLine("dispatch = 1, 1, 1");
                sb.AppendLine("cs-u0 = null");
                sb.AppendLine("cs-t8 = null");
                for (var k = 7; k >= 0; k--)
                {
                    sb.AppendLine($"cs-t{k} = null");
                }
                sb.AppendLine();
            }
        }
    }

    private static void EmitHoistedOffscreenBakes(V4CompiledPlan plan, StringBuilder sb)
    {
        foreach (var bake in plan.OffscreenBakePlans)
        {
            foreach (var bSec in bake.Source.EmittedBakeShaderSections)
            {
                sb.AppendLine(FormatSectionTrimmed(bSec));
                sb.AppendLine();
            }

            var wrapperSec = new IniSectionNode(
                bake.Source.TriggerCommandListName,
                IniSectionKind.CommandList,
                0,
                0,
                bake.Source.SanitizedCommandListStatements);
            sb.AppendLine(FormatSectionTrimmed(wrapperSec));
            sb.AppendLine();
        }
    }

    private static void EmitHoistedComputeBakes(V4CompiledPlan plan, StringBuilder sb)
    {
        var emittedShadows = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var emittedShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var bake in plan.ComputeBakePlans)
        {
            if (!string.IsNullOrWhiteSpace(bake.Source.ShadowResourceName)
                && emittedShadows.Add(bake.Source.ShadowResourceName))
            {
                sb.AppendLine($"[{bake.Source.ShadowResourceName}]");
                sb.AppendLine();
            }

            if (!string.IsNullOrWhiteSpace(bake.Source.CapturedSourceAliasResource))
            {
                sb.AppendLine($"[{bake.Source.CapturedSourceAliasResource}]");
                sb.AppendLine();
            }

            foreach (var bSec in bake.Source.EmittedBakeShaderSections)
            {
                if (emittedShaders.Add(bSec.Name))
                {
                    sb.AppendLine(FormatSectionTrimmed(bSec));
                    sb.AppendLine();
                }
            }

            var hoistedSec = new IniSectionNode(
                bake.Source.HoistedCommandListName,
                IniSectionKind.CommandList,
                0,
                0,
                bake.Source.HoistedCommandListStatements);
            sb.AppendLine(FormatSectionTrimmed(hoistedSec));
            sb.AppendLine();
        }
    }

    private static void EmitStandaloneShaderSections(IReadOnlyList<IniSectionNode> sections, StringBuilder sb)
    {
        foreach (var sec in sections)
        {
            sb.AppendLine(FormatSectionTrimmed(sec));
            sb.AppendLine();
        }
    }

    private static string FormatSectionTrimmed(IniSectionNode section) =>
        NormalizeZzmiSlotRef(IniParser.FormatSection(section).TrimEnd());

    private static string FormatStatements(IReadOnlyList<IniStmtNode> stmts)
    {
        var doc = new IniDocumentNode("tmp.ini", string.Empty, null, [],
            [new IniSectionNode("Tmp", IniSectionKind.CommandList, 0, 0, stmts)], []);
        var lines = IniParser.FormatDocument(doc)
            .Replace("\r\n", "\n")
            .Split('\n')
            .Skip(1)
            .ToList();
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1]))
        {
            lines.RemoveAt(lines.Count - 1);
        }
        return NormalizeZzmiSlotRef(string.Join(Environment.NewLine, lines));
    }
}
