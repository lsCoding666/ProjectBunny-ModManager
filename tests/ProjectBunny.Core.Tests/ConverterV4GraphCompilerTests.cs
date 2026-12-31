using System.IO.Compression;
using System.Text;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Contracts;
using ProjectBunny.Core.Services.ConverterV4.Graph;
using ProjectBunny.Core.Services.ConverterV4.Reflection;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class ConverterV4GraphCompilerTests
{
    [Fact]
    public void ZzzShaderContractCatalog_RewritesSlotFixAndShadowPredicates_Deterministically()
    {
        var shadowSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "9988.0" };
        const string expr = @"!$\SlotFix\is_outline_shader && $\SlotFix\is_color_shader && (DRAW_TYPE == 2 || DRAW_TYPE == 4) && ps != 9988.0 && o3 !== null && ps-t8->Array > 1 && ps-t7->Array == 1";

        var rewritten = ZzzShaderContractCatalog.RewritePredicateExpression(
            expr,
            prunedShadowFilterLiterals: shadowSet,
            neutralize3dGbufferPassProbes: true,
            foldSkinnedDrawTypeToTrue: true);

        Assert.Contains("(ps != 2 && ps != 4)", rewritten);
        Assert.Contains("(ps == 1 || ps == 3)", rewritten);
        Assert.Contains("ps-t8->array > 1", rewritten);
        Assert.Contains("ps-t7->array == 1", rewritten);
        Assert.DoesNotContain("DRAW_TYPE", rewritten);
        Assert.DoesNotContain("9988.0", rewritten);
        Assert.DoesNotContain("o3", rewritten);
        Assert.DoesNotContain("->Array", rewritten);
    }

    [Fact]
    public void ShaderRegexIntentMatcher_ClassifiesAllFiveIntents_WithSurfaceOverlayPriority()
    {
        const string iniText = """
            [ShaderRegexArm]
            shader_model = ps_5_0
            filter_index = 1001
            checktextureoverride = ib

            [ShaderRegexMatCap]
            shader_model = ps_5_0

            [ShaderRegexMatCap.Pattern]
            sample_indexable(texture2darray)(float,float,float,float) r1.xyzw, r0.xyzx, t7.xyzw, s1

            [ShaderRegexMatCap.InsertDeclarations]
            dcl_resource_texture2darray (float,float,float,float) t38

            [ShaderRegexMatCap.Replace]
            sample_indexable(texture2darray)(float,float,float,float) r1.xyzw, r0.xyzx, t38.xyzw, s1

            [ShaderRegexSurfaceOverlay]
            shader_model = ps_5_0

            [ShaderRegexSurfaceOverlay.Pattern]
            dcl_output o0.xyzw

            [ShaderRegexSurfaceOverlay.InsertDeclarations]
            dcl_resource_texture2d (float,float,float,float) t41
            dcl_resource_texture2d (float,float,float,float) t42
            dcl_resource_texture2d (float,float,float,float) t43
            dcl_resource_texture2d (float,float,float,float) t48

            [ShaderRegexSurfaceOverlay.Replace]
            deriv_rtx_coarse r0.xy, v1.xyxx
            sample_d_indexable(texture2d)(float,float,float,float) r1.xyzw, v1.xyxx, t41.xyzw, s0, r0.xyxx, r0.xyxx
            discard_nz r1.w

            [ShaderRegexCutout]
            shader_model = ps_5_0

            [ShaderRegexCutout.Pattern]
            dcl_output o0.xyzw

            [ShaderRegexCutout.InsertDeclarations]
            dcl_resource_texture2d (float,float,float,float) t44

            [ShaderRegexCutout.Replace]
            sample_indexable(texture2d)(float,float,float,float) r2.x, v1.xyxx, t44.wxyz, s0
            lt r2.y, r2.x, l(0.5)
            discard_nz r2.y

            [ShaderRegexProcedural]
            shader_model = ps_5_0

            [ShaderRegexProcedural.Pattern]
            dcl_output o0.xyzw

            [ShaderRegexProcedural.InsertDeclarations]
            dcl_resource_texture2d (float,float,float,float) t50

            [ShaderRegexProcedural.Replace]
            sample_indexable(texture2d)(float,float,float,float) r3.xyzw, v1.xyxx, t50.xyzw, s0
            """;

        var doc = IniParser.Parse(iniText, "Mod/regex.ini");
        var intents = ShaderRegexIntentMatcher.AnalyzeDocuments([doc]);

        Assert.Equal(5, intents.Count);
        Assert.Equal(ShaderRegexIntentKind.NativeDrawChainArm, intents.Single(i => i.BaseSectionName == "ShaderRegexArm").Kind);

        var matCap = intents.Single(i => i.BaseSectionName == "ShaderRegexMatCap");
        Assert.Equal(ShaderRegexIntentKind.MatCapArrayOverride, matCap.Kind);
        Assert.Equal(38, matCap.MatCapHighSlot);
        Assert.Equal(7, matCap.TargetNativeMatCapSlot);

        var overlay = intents.Single(i => i.BaseSectionName == "ShaderRegexSurfaceOverlay");
        Assert.Equal(ShaderRegexIntentKind.BakedMrtSurfaceOverlay, overlay.Kind);

        var cutout = intents.Single(i => i.BaseSectionName == "ShaderRegexCutout");
        Assert.Equal(ShaderRegexIntentKind.AlphaCutoutDiscard, cutout.Kind);
        var maskSlot = Assert.Single(cutout.CutoutMaskSlots);
        Assert.Equal(44, maskSlot.SlotNumber);
        Assert.Equal(3, maskSlot.SampleChannel);

        var proc = intents.Single(i => i.BaseSectionName == "ShaderRegexProcedural");
        Assert.Equal(ShaderRegexIntentKind.CustomProceduralInjection, proc.Kind);
    }

    [Fact]
    public void NamespaceResolver_HandlesSpacesInIniPaths_ArrowPropertySyntax_AndExternalManagerGuards()
    {
        var docMain = IniParser.Parse("""
            namespace = mods\night vine eldreda full ver 4.0\a.ini

            [Constants]
            global persist $v001 = 0
            global $active = 0

            [Present]
            if $\modmanageragl\agl\managed_slot_id == $\modmanageragl\mods\nightvine\assigned_slot_id
                $active = 1
            endif

            [CommandListRosterSawSmall]
            $v001 = 1

            [CommandListCheckProp]
            if Resource225M3->Size > 0
                run = CommandListRosterSawSmall
            endif

            [Resource225M3]
            type = Buffer
            """, "Night Vine/a.ini");

        var docRoster = IniParser.Parse("""
            [Constants]
            global $active = 0

            [TextureOverrideIcon]
            hash = 12345678
            run = CommandList\mods\night vine eldreda full ver 4.0\a.ini\RosterSawSmall
            $active = 1
            """, "Night Vine/b.ini");

        var res = NamespaceResolver.ResolveAndFlatten(
            [docMain, docRoster],
            unwrapExternalManagerGuards: true,
            isolateMultiIniCollisions: true);

        Assert.True(res.UnwrappedExternalManagerGuards);

        var flatA = IniParser.FormatDocument(res.FlattenedDocuments[0]);
        var flatB = IniParser.FormatDocument(res.FlattenedDocuments[1]);

        // 1. Self `.ini` namespace leaves `$v001` clean and unprefixed when non-colliding.
        Assert.Contains("global persist $v001 = 0", flatA);

        // 2. `Resource225M3->Size` preserves `->` intact (regression guard against `-` consumption).
        Assert.Contains("Resource225M3->Size > 0", flatA);

        // 3. External mod-manager slot wrapper unwrapped cleanly.
        Assert.DoesNotContain("managed_slot_id", flatA);

        // 4. Cross-INI path target with spaces resolved to `CommandListRosterSawSmall`.
        Assert.Contains("run = CommandListRosterSawSmall", flatB);

        // 5. Colliding un-namespaced user variables (`$swapState`) across two un-namespaced `.ini` files are isolated automatically.
        var unnsA = IniParser.Parse("[Constants]\nglobal $swapState = 0\n[Present]\n$swapState = 1\n", "PartA/mod1.ini");
        var unnsB = IniParser.Parse("[Constants]\nglobal $swapState = 0\n[TextureOverrideIcon]\nhash = 12345678\n$swapState = 1\n", "PartB/mod2.ini");
        var unnsRes = NamespaceResolver.ResolveAndFlatten([unnsA, unnsB], isolateMultiIniCollisions: true);
        Assert.NotEqual(
            ExtractFirstAssignLhs(unnsRes.FlattenedDocuments[0], "Present"),
            ExtractLastAssignLhs(unnsRes.FlattenedDocuments[1], "TextureOverrideIcon"));
    }

    [Fact]
    public void TemporalLatchPass_DetectsSingleFramePulseLatches_InPresent()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pbmm_v4_latch_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "mod.ini"), """
                [Constants]
                global $pulse = 0
                global $latch = 0

                [Present]
                $latch = $pulse
                post $pulse = 0
                """, Encoding.UTF8);

            using var vfs = ModSourceVfs.Open(tempDir, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tempDir);
            TemporalLatchPass.Apply(meg);

            Assert.Equal(1, meg.DebouncedLatchCount);
            Assert.Contains(meg.Diagnostics.Entries, d => d.Code == "V4_TEMPORAL_LATCH_DEBOUNCED");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void V4ConverterService_EndToEnd_CompilesMorphMrtMatCapCutoutMod_PrunesDeadMip_AndPassesStrictValidator()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "pbmm_v4_e2e_" + Guid.NewGuid().ToString("N"));
        var modDir = Path.Combine(tempRoot, "Synthetic_Eldreda_V4_Mod");
        var outZip = Path.Combine(tempRoot, "synthetic-eldreda-dx12.zip");
        var extractDir = Path.Combine(tempRoot, "extracted");
        Directory.CreateDirectory(Path.Combine(modDir, "res"));
        Directory.CreateDirectory(extractDir);

        try
        {
            // 64 vertices: Position = 40B/v, Blend = 32B/v, Texcoord = 20B/v, Index = 12 indices (48B)
            const int vertexCount = 64;
            File.WriteAllBytes(Path.Combine(modDir, "res", "pos.buf"), new byte[vertexCount * 40]);
            File.WriteAllBytes(Path.Combine(modDir, "res", "morph_delta.buf"), new byte[vertexCount * 40]);
            File.WriteAllBytes(Path.Combine(modDir, "res", "blend.buf"), CreateValidBlendBuffer(vertexCount));
            File.WriteAllBytes(Path.Combine(modDir, "res", "tex.buf"), new byte[vertexCount * 20]);
            File.WriteAllBytes(Path.Combine(modDir, "res", "body.ib"), new byte[12 * 4]);
            File.WriteAllBytes(Path.Combine(modDir, "res", "base_diff.dds"), CreateMinimalDdsBytes());
            File.WriteAllBytes(Path.Combine(modDir, "res", "matcap_arr.dds"), CreateMinimalDdsBytes());
            File.WriteAllBytes(Path.Combine(modDir, "res", "lace_mask.dds"), CreateMinimalDdsBytes());

            // 1) Raw 40B R32_UINT vertex morph CS (`cs_5_0`)
            File.WriteAllText(Path.Combine(modDir, "res", "morph.hlsl"), """
                Texture1D<float4> IniParams : register(t120);
                Buffer<uint> BasePos : register(t0);
                Buffer<uint> DeltaPos : register(t1);
                RWBuffer<uint> OutPos : register(u0);

                [numthreads(64, 1, 1)]
                void main(uint3 dtid : SV_DispatchThreadID)
                {
                    uint v = dtid.x;
                    if (v >= 64) return;
                    uint baseOff = v * 10;
                    float w = IniParams.Load(int2(91, 0)).x;
                    [unroll]
                    for (uint k = 0; k < 3; ++k)
                    {
                        float p = asfloat(BasePos[baseOff + k]) + w * asfloat(DeltaPos[baseOff + k]);
                        OutPos[baseOff + k] = asuint(p);
                    }
                    [unroll]
                    for (uint j = 3; j < 10; ++j)
                    {
                        OutPos[baseOff + j] = BasePos[baseOff + j];
                    }
                }
                """, Encoding.UTF8);

            // 2) Self-contained 2-MRT Graphics offscreen baker (`vs_5_0` + `ps_5_0`)
            File.WriteAllText(Path.Combine(modDir, "res", "bake_vs.hlsl"), """
                struct VSOut
                {
                    float4 pos : SV_Position;
                    float2 uv  : TEXCOORD0;
                };
                VSOut main(uint vid : SV_VertexID)
                {
                    VSOut o;
                    float2 uv = float2((vid << 1) & 2, vid & 2);
                    o.pos = float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
                    o.uv = uv;
                    return o;
                }
                """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(modDir, "res", "bake_ps.hlsl"), """
                Texture1D<float4> IniParams : register(t120);
                Texture2D<float4> SrcTex : register(t10);
                struct PSIn
                {
                    float4 pos : SV_Position;
                    float2 uv  : TEXCOORD0;
                };
                struct PSOut
                {
                    float4 rt0 : SV_Target0;
                    float4 rt1 : SV_Target1;
                };
                PSOut main(PSIn i)
                {
                    PSOut o;
                    float tint = IniParams.Load(int2(182, 0)).x;
                    int3 coord = int3((int2)(i.uv * 4.0), 0);
                    float4 c = SrcTex.Load(coord);
                    o.rt0 = float4(c.rgb * (0.5 + 0.5 * tint), 1.0);
                    o.rt1 = float4(0.5, 0.5, 1.0, 1.0);
                    return o;
                }
                """, Encoding.UTF8);

            // 3) Synthetic multi-pass INI referencing Eldreda Default Body hashes (`31c1e79c`, VLR `72328ad0`, Pos `2cab3bb8`, Tex `03f36789`)
            File.WriteAllText(Path.Combine(modDir, "mod.ini"), """
                [Constants]
                global persist $morphWeight = 0.5
                global persist $tintState = 1
                global $bakedTint = -1
                global $prevMorph = -1

                [KeyToggleMorph]
                key = VK_DOWN
                type = cycle
                $morphWeight = 0, 0.5, 1.0

                [TextureOverrideBodyVertexLimitRaise]
                hash = 03f36789
                override_vertex_count = 64
                override_byte_stride = 40

                [TextureOverrideBodyPosition]
                hash = 72328ad0
                vb2 = ResourceBlend
                run = CommandListMorphAndBind

                [CommandListMorphAndBind]
                vb2 = ResourceBlend
                if $morphWeight == 0
                    vb0 = ResourcePos
                else
                    if $morphWeight != $prevMorph
                        run = CustomShaderMorph
                        $prevMorph = $morphWeight
                    endif
                    vb0 = ResourceMorphedPos
                endif
                handling = skip

                [TextureOverrideBodyTexcoord]
                hash = 2cab3bb8
                vb1 = ResourceTex

                [TextureOverrideBodyIB]
                hash = 31c1e79c
                match_first_index = 0
                handling = skip
                run = CommandListBakeWrapper
                ib = ResourceBodyIb
                ps-t3 = ref ResourceBakedDiff
                ps-t4 = ref ResourceBakedNorm
                run = CommandListApplyMatCap
                drawindexed = 6, 0, 0
                run = CommandListDrawLaceCutout

                [CommandListApplyMatCap]
                if !$\SlotFix\is_outline_shader
                    if ResourceDynTransIb->Size > 0
                        ib = ResourceDynTransIb
                        ps-t38 = ref ResourceMatCap
                        drawindexed = 6, 0, 0
                    else
                        ps-t38 = ref ResourceMatCap
                    endif
                endif

                [CommandListDrawLaceCutout]
                ps-t44 = ref ResourceLaceMask
                drawindexed = 6, 6, 0
                ps-t44 = null

                [CommandListBakeWrapper]
                if $tintState != $bakedTint
                    x182 = $tintState
                    run = CustomShaderLiveBake
                    run = CustomShaderDeadMip
                    $bakedTint = $tintState
                endif

                [CustomShaderMorph]
                cs = res\morph.hlsl
                x91 = $morphWeight
                cs-t0 = ResourcePos
                cs-t1 = ResourceMorphDelta
                cs-u0 = ResourceMorphedPos
                dispatch = 1, 1, 1
                cs-u0 = null

                [CustomShaderLiveBake]
                vs = res\bake_vs.hlsl
                ps = res\bake_ps.hlsl
                blend = ADD ONE ZERO
                cull = none
                depth_enable = false
                topology = triangle_list
                o0 = set_viewport no_view_cache ResourceBakedDiff
                o1 = ref ResourceBakedNorm
                ps-t10 = ref ResourceBaseDiff
                draw = 3, 0
                o0 = null
                o1 = null
                ps-t10 = null

                [CustomShaderDeadMip]
                vs = res\bake_vs.hlsl
                ps = res\bake_ps.hlsl
                cull = none
                depth_enable = false
                topology = triangle_list
                o0 = set_viewport no_view_cache ResourceDeadMip0
                o1 = ref ResourceDeadMip1
                ps-t10 = ref ResourceBakedDiff
                draw = 3, 0
                o0 = null
                o1 = null
                ps-t10 = null

                [ShaderRegexMatCap]
                shader_model = ps_5_0

                [ShaderRegexMatCap.Pattern]
                sample_indexable(texture2darray)(float,float,float,float) r1.xyzw, r0.xyzx, t7.xyzw, s1

                [ShaderRegexMatCap.InsertDeclarations]
                dcl_resource_texture2darray (float,float,float,float) t38

                [ShaderRegexMatCap.Replace]
                sample_indexable(texture2darray)(float,float,float,float) r1.xyzw, r0.xyzx, t38.xyzw, s1

                [ShaderRegexCutout]
                shader_model = ps_5_0

                [ShaderRegexCutout.Pattern]
                dcl_output o0.xyzw

                [ShaderRegexCutout.InsertDeclarations]
                dcl_resource_texture2d (float,float,float,float) t44

                [ShaderRegexCutout.Replace]
                sample_indexable(texture2d)(float,float,float,float) r2.x, v1.xyxx, t44.wxyz, s0
                lt r2.y, r2.x, l(0.5)
                discard_nz r2.y

                [ResourcePos]
                type = Buffer
                format = R32_UINT
                stride = 40
                filename = res\pos.buf

                [ResourceMorphDelta]
                type = Buffer
                format = R32_UINT
                stride = 40
                filename = res\morph_delta.buf

                [ResourceMorphedPos]
                type = RWBuffer
                format = R32_UINT
                stride = 40
                array = 640

                [ResourceBlend]
                type = Buffer
                stride = 32
                filename = res\blend.buf

                [ResourceTex]
                type = Buffer
                stride = 20
                filename = res\tex.buf

                [ResourceBodyIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = res\body.ib

                [ResourceDynTransIb]
                type = RWBuffer
                format = R32_UINT
                array = 12

                [ResourceBaseDiff]
                filename = res\base_diff.dds

                [ResourceMatCap]
                filename = res\matcap_arr.dds

                [ResourceLaceMask]
                filename = res\lace_mask.dds

                [ResourceBakedDiff]
                type = Texture2D
                format = R8G8B8A8_UNORM
                width = 64
                height = 64
                mips = 1

                [ResourceBakedNorm]
                type = Texture2D
                format = R8G8B8A8_UNORM
                width = 64
                height = 64
                mips = 1

                [ResourceDeadMip0]
                type = Texture2D
                format = R8G8B8A8_UNORM
                width = 32
                height = 32
                mips = 1

                [ResourceDeadMip1]
                type = Texture2D
                format = R8G8B8A8_UNORM
                width = 32
                height = 32
                mips = 1
                """, Encoding.UTF8);

            var profilesDir = FindRepoProfilesDirectory();
            var shadersDir = FindRepoBundledShadersDirectory();
            var profileSvc = new CharacterProfileService([profilesDir]);

            // V3 blocks on custom HLSL shaders:
            var v3 = new Dx11AutoConverterService(profileSvc, shadersDir);
            var v3Preflight = v3.AnalyzePreflight(modDir);
            Assert.Equal(AutoConvertReadiness.NeedsManualOrAi, v3Preflight.Readiness);
            Assert.True(v3Preflight.HasCustomHlslShader);

            // Launcher engine-mode routing (V4 / Auto escalation / V3 classic / Staging inspection):
            Assert.Equal(AppSettings.EngineModeV4, AppSettings.NormalizeConverterEngineMode(null));
            Assert.Equal(AppSettings.EngineModeAuto, AppSettings.NormalizeConverterEngineMode("auto"));
            Assert.Equal(AppSettings.EngineModeV3, AppSettings.NormalizeConverterEngineMode("v3"));
            Assert.EndsWith("-DX12-v4.zip", Dx11AutoConverterService.BuildOutputZipFileName("Night Vine 4.2", ConverterEngineVersion.V4), StringComparison.Ordinal);

            var modeV3 = v3.AnalyzePreflightWithMode(modDir, AppSettings.EngineModeV3);
            Assert.Equal(ConverterEngineVersion.V3, modeV3.SelectedEngine);
            Assert.Equal(AutoConvertReadiness.NeedsManualOrAi, modeV3.Report.Readiness);

            var modeAuto = v3.AnalyzePreflightWithMode(modDir, AppSettings.EngineModeAuto);
            Assert.Equal(ConverterEngineVersion.V4, modeAuto.SelectedEngine);
            Assert.True(modeAuto.EscalatedFromV3);
            Assert.True(modeAuto.Report.Readiness is AutoConvertReadiness.Ready or AutoConvertReadiness.ReadyWithWarnings);

            var modeV4 = v3.AnalyzePreflightWithMode(modDir, AppSettings.EngineModeV4);
            Assert.Equal(ConverterEngineVersion.V4, modeV4.SelectedEngine);
            Assert.False(modeV4.EscalatedFromV3);
            Assert.True(modeV4.Report.Readiness is AutoConvertReadiness.Ready or AutoConvertReadiness.ReadyWithWarnings);

            var stagedV4 = v3.InspectPackageForStaging(modDir, AppSettings.EngineModeV4);
            Assert.Equal(ConverterEngineVersion.V4, stagedV4.SuggestedEngine);
            Assert.True(stagedV4.Preflight.Readiness is AutoConvertReadiness.Ready or AutoConvertReadiness.ReadyWithWarnings);

            // V4 lowers the full graph and emits a zero-error DX12 package:
            var v4 = new V4ConverterService(profileSvc, shadersDir);
            var v4Result = v4.ConvertToDx12Zip(
                modDir,
                outZip,
                new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));

            Assert.True(v4Result.Success, v4Result.Message);
            Assert.NotNull(v4Result.Diagnostics);
            Assert.Equal(0, v4Result.Diagnostics!.ErrorCount);

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            Assert.True(File.Exists(portIniPath));
            Assert.True(File.Exists(Path.Combine(extractDir, ".conversion-report.json")));

            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8);
            var strictValidation = PortIniValidator.Validate(portIni, strictVariables: true);
            Assert.DoesNotContain(strictValidation, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));

            // Verify raw40 morph chain, native ps-t8/ps-t7 MatCap (all non-outline color passes, not restricted to ps == 1),
            // native TTLib cutout, hoisted [Present] bake, and dead-MRT pruning:
            Assert.Contains("generic_lbs_skin_raw40_dx12.cso", portIni);
            Assert.Contains(@"CommandList\PB\TTLDraw", portIni);
            Assert.Contains("if ps != 2 && ps != 4", portIni);
            Assert.Contains("if ps-t8->array > 1", portIni);
            Assert.Contains("ps-t8 = ref ResourceMatCap", portIni);
            Assert.Contains("elif ps-t7->array > 1", portIni);
            Assert.Contains("ps-t7 = ref ResourceMatCap", portIni);
            Assert.DoesNotContain("if ps == 1", portIni);
            Assert.DoesNotContain("ResourceDynTransIb->Size", portIni);
            Assert.DoesNotContain("[CustomShaderDeadMip]", portIni);
            Assert.DoesNotContain("[ResourceDeadMip0]", portIni);
            Assert.DoesNotContain("[ResourceDeadMip1]", portIni);

            // Verify all emitted v4_*.cso shaders are valid retail-signed DXIL containers:
            var v4Csos = Directory.GetFiles(Path.Combine(extractDir, "shaders"), "v4_*.cso");
            Assert.Equal(3, v4Csos.Length); // morph CS + live bake VS + live bake PS (DeadMip pruned!)
            foreach (var cso in v4Csos)
            {
                var bytes = File.ReadAllBytes(cso);
                Assert.True(DxcCompilerInterop.IsDxilContainer(bytes, out var signed), $"Expected DXIL container: {cso}");
                Assert.True(signed, $"Expected retail DXIL signature: {cso}");
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void HlslSemanticClassifier_NegativeControl_FlagsBrokenHlslSyntaxAsCompileFailed()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pbmm_v4_neg_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "broken.hlsl"), "THIS IS NOT VALID HLSL @@@;", Encoding.UTF8);
            File.WriteAllText(Path.Combine(tempDir, "mod.ini"), """
                [CustomShaderBroken]
                cs = broken.hlsl
                dispatch = 1, 1, 1
                """, Encoding.UTF8);

            using var vfs = ModSourceVfs.Open(tempDir, iniOnly: false);
            var doc = IniParser.Parse(File.ReadAllText(Path.Combine(tempDir, "mod.ini")), "mod.ini");
            var cache = new Dictionary<(string, HlslStageKind), HlslStageReflection>();
            var classified = HlslSemanticClassifier.TryClassifySection(vfs, doc, doc.Sections[0], cache)!;

            Assert.Equal(HlslSemanticCategory.CompileFailed, classified.Category);
            Assert.False(classified.Sm6CompileSucceeded);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static string ExtractFirstAssignLhs(IniDocumentNode doc, string secName) =>
        doc.Sections.Single(s => s.Name == secName).Statements.OfType<IniAssignmentStmt>().First().LeftTarget;

    private static string ExtractLastAssignLhs(IniDocumentNode doc, string secName) =>
        doc.Sections.Single(s => s.Name == secName).Statements.OfType<IniAssignmentStmt>().Last().LeftTarget;

    private static byte[] CreateValidBlendBuffer(int vertexCount)
    {
        var buf = new byte[vertexCount * 32];
        for (var v = 0; v < vertexCount; v++)
        {
            // w0 = 1.0f at byte offset 0..3, bone index 0 = 0
            Buffer.BlockCopy(BitConverter.GetBytes(1.0f), 0, buf, v * 32, 4);
        }
        return buf;
    }

    private static byte[] CreateMinimalDdsBytes()
    {
        var dds = new byte[148];
        dds[0] = (byte)'D';
        dds[1] = (byte)'D';
        dds[2] = (byte)'S';
        dds[3] = (byte)' ';
        BitConverter.GetBytes(124).CopyTo(dds, 4);
        BitConverter.GetBytes(4).CopyTo(dds, 12); // height
        BitConverter.GetBytes(4).CopyTo(dds, 16); // width
        return dds;
    }

    [Fact]
    public void IniParser_And_PassiveProbeNormalizer_PreserveCommentedOutSections_And_EmptySubpartRanges()
    {
        // 1. Regression guard for `//[DisabledSection]`: body inside `//[TextureOverrideDisabled]` must NOT leak into preceding section.
        const string commentedSecIni = """
            [TextureOverrideActive]
            hash = 11112222
            ib = ResourceActiveIb

            //[TextureOverrideDisabled]
            hash = 99998888
            ib = ResourceMissingDisabledIb
            drawindexed = auto

            [ResourceActiveIb]
            filename = active.ib
            """;

        var parsed = IniParser.Parse(commentedSecIni, "commented.ini");
        Assert.Equal(2, parsed.Sections.Count);
        var activeSec = parsed.Sections[0];
        Assert.Equal("TextureOverrideActive", activeSec.Name);
        Assert.Equal(2, activeSec.Statements.Count);
        Assert.DoesNotContain(
            activeSec.Statements.OfType<IniAssignmentStmt>(),
            a => a.RightRawValue.Contains("ResourceMissingDisabledIb", StringComparison.OrdinalIgnoreCase));

        // 2. Regression guard for empty ZZMI subpart slots (`[TextureOverrideLyndverneBodyB]` with only `hash` + `match_first_index` on active mesh hash):
        var tempDir = Path.Combine(Path.GetTempPath(), "pbmm_v4_subpart_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "subpart.ini"), """
                [TextureOverrideBodyIB]
                hash = c0975bbf
                handling = skip

                [TextureOverrideBodyA]
                hash = c0975bbf
                match_first_index = 0
                ib = ResourceBodyAIb
                drawindexed = auto

                [TextureOverrideBodyB]
                hash = c0975bbf
                match_first_index = 64986

                [TextureOverrideCrossCharProbe]
                hash = deadbeef
                match_first_index = 0
                $teammateSeen = 1
                """, Encoding.UTF8);

            using var vfs = ModSourceVfs.Open(tempDir, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tempDir);
            V4SemanticAnalyzer.NormalizePassiveFlagProbes(meg);
            using var overlay = ProjectBunny.Core.Services.ConverterV4.Emit.V4IniCodeGenerator.BuildNormalizedOverlayVfs(meg);
            var normalizedText = Encoding.UTF8.GetString(overlay.ReadBytes("subpart.ini"));

            // `BodyB` shares active hash `c0975bbf` -> `match_first_index = 64986` preserved!
            Assert.Contains("match_first_index = 64986", normalizedText);
            // `CrossCharProbe` on external hash `deadbeef` sets `$teammateSeen = 1` with zero render effects -> `match_first_index = 0` stripped!
            var probeIdx = normalizedText.IndexOf("[TextureOverrideCrossCharProbe]", StringComparison.Ordinal);
            Assert.True(probeIdx >= 0);
            Assert.DoesNotContain("match_first_index", normalizedText[probeIdx..]);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void V4Compiler_PreservesVanillaBangsSubpart_Strips3dHighPsSlots_And_PrunesDeadMipAtlasBaker()
    {
        var profilesDir = FindRepoProfilesDirectory();
        var shadersDir = FindRepoBundledShadersDirectory();
        var tempRoot = Path.Combine(Path.GetTempPath(), "pbmm_v4_bangs_mrt_" + Guid.NewGuid().ToString("N"));
        var srcDir = Path.Combine(tempRoot, "src");
        var outDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(Path.Combine(srcDir, "hlsl"));
        Directory.CreateDirectory(outDir);

        try
        {
            // Minimal valid SM5/SM6 VS + PS baker shaders (primary 1-MRT vs dead mip-atlas 1-MRT)
            File.WriteAllText(Path.Combine(srcDir, "hlsl", "bake_vs.hlsl"), """
                float4 main(uint vid : SV_VertexID) : SV_Position
                {
                    float2 uv = float2((vid << 1) & 2, vid & 2);
                    return float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
                }
                """, Encoding.UTF8);
            File.WriteAllText(Path.Combine(srcDir, "hlsl", "bake_ps.hlsl"), """
                Texture2D<float4> t10 : register(t10);
                Buffer<uint> t30 : register(t30);
                float4 main(float4 pos : SV_Position) : SV_Target0
                {
                    uint w = t30.Load(0);
                    return t10.Load(int3(0, 0, 0)) + float4(w * 0.001, 0, 0, 1);
                }
                """, Encoding.UTF8);

            // Synthetic Eldreda mod reproducing:
            // 1) Append-only Hair (`e12e13f8` -> `baf88643`) with NO IB-wide `handling = skip`, custom IB starting at vertex 10000,
            //    leaving `first_index = 33363` (`LegsB` = Front Bangs) uncovered to render vanilla bangs natively.
            // 2) Body (`31c1e79c` -> `484dc6ff`) WITH an IB-wide `[TextureOverrideBodyIB] handling = skip` (negative control)
            //    and lazy mid-3D-draw call `CommandList088` -> `CustomShader028` (live) + `CustomShader029` (multi-draw dead mip-atlas only referenced on `ps-t48` in 3D `CommandList017`).
            var posBytes = new byte[10003 * 40];
            var blendBytes = CreateValidBlendBuffer(10003);
            var tcBytes = new byte[10003 * 20];
            File.WriteAllBytes(Path.Combine(srcDir, "hair_pos.buf"), posBytes);
            File.WriteAllBytes(Path.Combine(srcDir, "hair_blend.buf"), blendBytes);
            File.WriteAllBytes(Path.Combine(srcDir, "hair_tc.buf"), tcBytes);

            var appendIb = new byte[3 * 4];
            BitConverter.GetBytes(10000u).CopyTo(appendIb, 0);
            BitConverter.GetBytes(10001u).CopyTo(appendIb, 4);
            BitConverter.GetBytes(10002u).CopyTo(appendIb, 8);
            File.WriteAllBytes(Path.Combine(srcDir, "hair_append.ib"), appendIb);

            var zeroIb = new byte[3 * 4];
            BitConverter.GetBytes(0u).CopyTo(zeroIb, 0);
            BitConverter.GetBytes(1u).CopyTo(zeroIb, 4);
            BitConverter.GetBytes(2u).CopyTo(zeroIb, 8);
            File.WriteAllBytes(Path.Combine(srcDir, "body_zero.ib"), zeroIb);
            File.WriteAllBytes(Path.Combine(srcDir, "lut.buf"), BitConverter.GetBytes(42u));
            File.WriteAllBytes(Path.Combine(srcDir, "base.dds"), CreateMinimalDdsBytes());

            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), """
                [Constants]
                global $bakeDirty = 1

                [ShaderRegexMipOverlay]
                shader_model = ps_5_0
                [ShaderRegexMipOverlay.Pattern]
                ret
                [ShaderRegexMipOverlay.InsertDeclarations]
                Texture2D<float4> t48 : register(t48);
                Buffer<uint> t36 : register(t36);
                [ShaderRegexMipOverlay.Pattern.Replace]
                ret

                [TextureOverrideBodyPos]
                hash = 2cab3bb8
                vb0 = ref ResourceHairPos
                vb2 = ref ResourceHairBlend
                handling = skip
                draw = 10003, 0

                [TextureOverrideBodyTc]
                hash = 03f36789
                vb1 = ref ResourceHairTc

                [TextureOverrideBodyIB]
                hash = 31c1e79c
                handling = skip

                [TextureOverrideBodyA]
                hash = 31c1e79c
                match_first_index = 0
                ib = ref ResourceBodyIb
                run = CommandListBodyMat
                drawindexed = 3, 0, 0

                [CommandListBodyMat]
                run = CommandListLazyBake
                Resource\ZZMI\Diffuse = ref ResourceLiveRt
                run = CommandList\ZZMI\SetTextures
                run = CommandListRegexHighSlots

                [CommandListRegexHighSlots]
                ps-t36 = ref ResourceLutBuf
                ps-t48 = ref ResourceDeadMipRt

                [CommandListLazyBake]
                if $bakeDirty == 1
                    run = CustomShaderLiveBake
                    run = CustomShaderDeadMultiDrawMipBake
                    $bakeDirty = 0
                endif

                [CustomShaderLiveBake]
                vs = hlsl/bake_vs.hlsl
                ps = hlsl/bake_ps.hlsl
                o0 = set_viewport no_view_cache ResourceLiveRt
                ps-t10 = ref ResourceBaseTex
                ps-t30 = ref ResourceLutBuf
                draw = 3, 0

                [CustomShaderDeadMultiDrawMipBake]
                vs = hlsl/bake_vs.hlsl
                ps = hlsl/bake_ps.hlsl
                o0 = set_viewport no_view_cache ResourceDeadMipRt
                ps-t10 = ref ResourceBaseTex
                ps-t30 = ref ResourceLutBuf
                draw = 3, 0
                ps-t10 = ref ResourceLiveRt
                draw = 3, 0

                [TextureOverrideHairPos]
                hash = d26c106c
                vb0 = ref ResourceHairPos
                vb2 = ref ResourceHairBlend
                handling = skip
                draw = 10003, 0

                [TextureOverrideHairTc]
                hash = ef3b8813
                vb1 = ref ResourceHairTc

                [TextureOverrideHairMain]
                hash = e12e13f8
                match_first_index = 0
                handling = skip
                ib = ref ResourceHairAppendIb
                Resource\ZZMI\Diffuse = ref ResourceBaseTex
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0

                [ResourceHairPos]
                type = Buffer
                stride = 40
                filename = hair_pos.buf

                [ResourceHairBlend]
                type = Buffer
                stride = 32
                filename = hair_blend.buf

                [ResourceHairTc]
                type = Buffer
                stride = 20
                filename = hair_tc.buf

                [ResourceHairAppendIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = hair_append.ib

                [ResourceBodyIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body_zero.ib

                [ResourceLutBuf]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = lut.buf

                [ResourceBaseTex]
                filename = base.dds

                [ResourceLiveRt]
                type = Texture2D
                format = R8G8B8A8_UNORM
                width = 64
                height = 64

                [ResourceDeadMipRt]
                type = Texture2D
                format = R8G8B8A8_UNORM
                width = 64
                height = 64
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([profilesDir]);
            var v4 = new V4ConverterService(profileSvc, shadersDir);
            var outZip = Path.Combine(tempRoot, "eldreda_v4_out.zip");
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(
                    UseSharedCoreFallbackResources: true,
                    EngineVersion: ConverterEngineVersion.V4,
                    EnableProfileAutoLearn: false));

            Assert.True(res.Success, res.Message);
            ZipFile.ExtractToDirectory(outZip, outDir);
            var portIniPath = Path.Combine(outDir, "port_v2.ini");
            Assert.True(File.Exists(portIniPath));
            var iniText = File.ReadAllText(portIniPath, Encoding.UTF8);

            // 1) Uncovered `LegsB` (`first_index = 33363`, Front Bangs) on append-only Hair IB without IB-wide `handling = skip`
            //    must emit `_VanillaSubpart` binding `vb1` + `vb2` WITHOUT `handling = skip`!
            Assert.Contains("[TextureOverride_Legs_LegsB_VanillaSubpart]", iniText);
            Assert.DoesNotContain("[TextureOverride_Legs_LegsB_UncoveredSkip]", iniText);
            var vanillaSecStart = iniText.IndexOf("[TextureOverride_Legs_LegsB_VanillaSubpart]", StringComparison.Ordinal);
            var vanillaSecEnd = iniText.IndexOf("\n[", vanillaSecStart + 1, StringComparison.Ordinal);
            var vanillaSecText = vanillaSecEnd > vanillaSecStart ? iniText[vanillaSecStart..vanillaSecEnd] : iniText[vanillaSecStart..];
            Assert.DoesNotContain("handling = skip", vanillaSecText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("vb1 = Resource_Legs_Texcoord", vanillaSecText);
            Assert.Contains("vb2 = Resource_Legs_Blend", vanillaSecText);

            // 2) Dead high-slot bindings (`ps-t36 = ref ResourceLutBuf`, `ps-t48 = ref ResourceDeadMipRt`) in 3D draw helper
            //    CommandList must be stripped even though sibling `CommandListLazyBake` called an offscreen baker!
            Assert.DoesNotContain("ps-t36", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ps-t48", iniText, StringComparison.OrdinalIgnoreCase);

            // 3) Once `ps-t48` in 3D draw helper is stripped, `ResourceDeadMipRt` has zero external consumers so
            //    `CustomShaderDeadMultiDrawMipBake` is pruned while `CustomShaderLiveBake` is hoisted to `[Present]`!
            Assert.DoesNotContain("[CustomShaderDeadMultiDrawMipBake]", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("[ResourceDeadMipRt]", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[CustomShaderLiveBake]", iniText);
            Assert.Contains("post run = BuiltInCommandListUnbindAllRenderTargets", iniText);

            var val = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(val, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_LowersDualMaskSplitSheerAndCompilesAllSharedCoreTtlShadersToSignedSm6()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "pbmm_v4_splitsheer_" + Guid.NewGuid().ToString("N"));
        var srcDir = Path.Combine(tempRoot, "src");
        var outDir = Path.Combine(tempRoot, "out");
        var fakeGameDir = Path.Combine(tempRoot, "game");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(fakeGameDir);

        try
        {
            var profilesDir = FindRepoProfilesDirectory();
            var shadersDir = FindRepoBundledShadersDirectory();

            File.WriteAllBytes(Path.Combine(srcDir, "body_pos.buf"), new byte[4 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "body_blend.buf"), CreateValidBlendBuffer(4));
            File.WriteAllBytes(Path.Combine(srcDir, "body_tc.buf"), new byte[4 * 20]);

            var ibBytes = new byte[6 * 4];
            BitConverter.GetBytes(0u).CopyTo(ibBytes, 0);
            BitConverter.GetBytes(1u).CopyTo(ibBytes, 4);
            BitConverter.GetBytes(2u).CopyTo(ibBytes, 8);
            BitConverter.GetBytes(1u).CopyTo(ibBytes, 12);
            BitConverter.GetBytes(3u).CopyTo(ibBytes, 16);
            BitConverter.GetBytes(2u).CopyTo(ibBytes, 20);
            File.WriteAllBytes(Path.Combine(srcDir, "body.ib"), ibBytes);
            File.WriteAllBytes(Path.Combine(srcDir, "ribbon_diff.dds"), CreateMinimalDdsBytes());
            File.WriteAllBytes(Path.Combine(srcDir, "ribbon_split.dds"), CreateMinimalDdsBytes());

            // Put shadow ShaderRegex BEFORE color ShaderRegex to verify order-independent IsSplitSheerMask merging!
            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), """
                [Constants]
                global $showRibbon = 1

                [ShaderRegexRibbonShadow]
                shader_model = ps_5_0
                filter_index = 9257.0625
                [ShaderRegexRibbonShadow.Pattern]
                ret
                [ShaderRegexRibbonShadow.InsertDeclarations]
                dcl_resource_texture2d (float,float,float,float) t44
                dcl_resource_texture2d (float,float,float,float) t45
                dcl_resource_buffer (float,float,float,float) t46
                [ShaderRegexRibbonShadow.Pattern.Replace]
                sample_indexable(texture2d)(float,float,float,float) r0.x, v0.xyxx, t44.wwww, s0
                lt r0.x, r0.x, r1.y
                discard_nz r0.x
                sample_indexable(texture2d)(float,float,float,float) r0.x, v0.xyxx, t45.xxxx, s0
                lt r0.x, r0.x, l(0.18)
                discard_nz r0.x

                [ShaderRegexRibbonSplitColor]
                shader_model = ps_5_0
                [ShaderRegexRibbonSplitColor.Pattern]
                dcl_output o3.xyzw
                [ShaderRegexRibbonSplitColor.InsertDeclarations]
                dcl_resource_texture2d (float,float,float,float) t44
                dcl_resource_texture2d (float,float,float,float) t45
                dcl_resource_buffer (float,float,float,float) t46
                [ShaderRegexRibbonSplitColor.Pattern.Replace]
                ld_indexable(buffer)(float,float,float,float) ${vc}.xyzw, l(0,0,0,0), t46.xyzw
                sample_b_indexable(texture2d)(float,float,float,float) ${va}.x, r0.zwzz, t44.wwww, s0, cb0[199].x
                lt ${va}.y, ${va}.x, ${vc}.y
                discard_nz ${va}.y
                sample_b_indexable(texture2d)(float,float,float,float) ${va}.y, r0.zwzz, t45.xxxx, s0, cb0[199].x
                lt ${va}.y, ${va}.y, l(0.18)
                if_nz ${vc}.w
                    discard_z ${va}.y
                    mul_sat ${va}.x, ${va}.x, ${vc}.z
                else
                    discard_nz ${va}.y
                endif

                [TextureOverrideBodyPos]
                hash = 2cab3bb8
                vb0 = ref ResourceBodyPos
                vb2 = ref ResourceBodyBlend
                handling = skip
                draw = 4, 0

                [TextureOverrideBodyTc]
                hash = 03f36789
                vb1 = ref ResourceBodyTc

                [TextureOverrideBodyIB]
                hash = 31c1e79c
                handling = skip

                [TextureOverrideBodyA]
                hash = 31c1e79c
                match_first_index = 0
                ib = ref ResourceBodyIb
                Resource\ZZMI\Diffuse = ref ResourceRibbonDiffuse
                Resource\ZZMI\MaterialMap = ref ResourceRibbonSplitMask
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0
                if $showRibbon == 1 && !$\SlotFix\is_outline_shader
                    if $\SlotFix\is_color_shader
                        run = CommandListRibbonDraw
                    endif
                endif

                [CommandListRibbonSetup]
                ps-t46 = ref ResourceOpaqueParamBuf
                ps-t44 = ref ResourceRibbonDiffuse
                ps-t45 = ref ResourceRibbonSplitMask

                [CommandListRibbonDraw]
                run = CommandListRibbonSetup
                ib = ref ResourceBodyIb
                ps-t46 = ref ResourceOpaqueParamBuf
                drawindexed = 3, 3, 0
                if ps != 9257.0625
                    ps-t46 = ref ResourceSheerParamBuf
                    run = CustomShaderRibbonSheer
                endif

                [CustomShaderRibbonSheer]
                blend_state_merge = true
                blend[0] = ADD SRC_ALPHA INV_SRC_ALPHA
                mask[0] = 7
                mask[1] = 0
                depth_write_mask = ZERO
                depth_func = GREATER_EQUAL
                drawindexed = 3, 3, 0

                [ResourceBodyPos]
                type = Buffer
                stride = 40
                filename = body_pos.buf

                [ResourceBodyBlend]
                type = Buffer
                stride = 32
                filename = body_blend.buf

                [ResourceBodyTc]
                type = Buffer
                stride = 20
                filename = body_tc.buf

                [ResourceBodyIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body.ib

                [ResourceRibbonDiffuse]
                filename = ribbon_diff.dds

                [ResourceRibbonSplitMask]
                filename = ribbon_split.dds

                [ResourceOpaqueParamBuf]
                type = Buffer
                format = R32G32B32A32_FLOAT
                data = 1204.625 0.080 1.0 0.0

                [ResourceSheerParamBuf]
                type = Buffer
                format = R32G32B32A32_FLOAT
                data = 1204.625 0.080 0.57 1.0
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([profilesDir]);
            var v4 = new V4ConverterService(profileSvc, shadersDir);
            var outZip = Path.Combine(tempRoot, "splitsheer_out.zip");
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(
                    UseSharedCoreFallbackResources: true,
                    EngineVersion: ConverterEngineVersion.V4,
                    EnableProfileAutoLearn: false));

            Assert.True(res.Success, res.Message);
            ZipFile.ExtractToDirectory(outZip, outDir);
            var portIniPath = Path.Combine(outDir, "port_v2.ini");
            var iniText = File.ReadAllText(portIniPath, Encoding.UTF8);

            Assert.Contains(@"Resource\PB\TTLCutoutTex = ref ResourceRibbonDiffuse", iniText);
            Assert.Contains(@"$\PB\ttl_has_cutout = 1", iniText);
            Assert.Contains(@"Resource\PB\TTLMaskTex = ref ResourceRibbonSplitMask", iniText);
            Assert.Contains(@"$\PB\ttl_has_mask = 1", iniText);
            Assert.Contains(@"$\PB\ttl_mask_channel = 0", iniText);
            Assert.Contains(@"$\PB\ttl_mask_invert = 1", iniText);
            Assert.Contains(@"$\PB\ttl_split_sheer = 1", iniText);
            Assert.Contains(@"$\PB\ttl_alpha = 0.57", iniText);
            Assert.Contains(@"run = CommandList\PB\TTLDraw", iniText);
            Assert.DoesNotContain("[CustomShaderRibbonSheer]", iniText, StringComparison.OrdinalIgnoreCase);

            var portVal = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(portVal, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));

            // Materialize shared pb_core.ini + core\shaders\*.hlsl and verify strict INI validation + SM6 DXIL compilation!
            Dx12ModService.EnsureSharedCoreResources(fakeGameDir, mountInD3dxIni: false);
            var pbCorePath = Path.Combine(fakeGameDir, Dx12ModService.CoreIniRelativePath);
            Assert.True(File.Exists(pbCorePath));
            var coreVal = PortIniValidator.Validate(pbCorePath, strictVariables: true);
            Assert.DoesNotContain(coreVal, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));

            var coreShadersDir = Path.Combine(fakeGameDir, Dx12ModService.StoreFolder, Dx12ModService.CoreFolderName, "shaders");
            var hlslFiles = Directory.GetFiles(coreShadersDir, "*.hlsl");
            Assert.True(hlslFiles.Length >= 20, $"Expected >= 20 core HLSL shaders, found {hlslFiles.Length}");
            foreach (var hlsl in hlslFiles)
            {
                var fileName = Path.GetFileName(hlsl);
                var stage = fileName.EndsWith("_vs.hlsl", StringComparison.OrdinalIgnoreCase)
                    ? HlslStageKind.Vertex
                    : HlslStageKind.Pixel;
                var comp = DxcCompilerInterop.CompileToSm6(
                    File.ReadAllBytes(hlsl),
                    fileName,
                    stage,
                    entryPoint: "main",
                    includeResolver: null);
                Assert.True(comp.Succeeded, $"Core HLSL failed SM6 compilation ({fileName}): {comp.Diagnostics}");
                Assert.True(DxcCompilerInterop.IsDxilContainer(comp.DxilBytecode!, out var signed), $"Expected DXIL container: {fileName}");
                Assert.True(signed, $"Expected retail DXIL signature: {fileName}");
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_MergedMultiVariantCommandListVb_PreservesAllPositionAndBlendVariants()
    {
        var profilesDir = FindRepoProfilesDirectory();
        var shadersDir = FindRepoBundledShadersDirectory();
        var tempRoot = Path.Combine(Path.GetTempPath(), "pb-v4-multivar-" + Guid.NewGuid().ToString("N"));
        var srcDir = Path.Combine(tempRoot, "src");
        var outDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(outDir);

        try
        {
            // Variant 0: 4 vertices; Variant 1 (default $swapvar = 1): 3 vertices (distinct vertex count!)
            File.WriteAllBytes(Path.Combine(srcDir, "v0_pos.buf"), new byte[4 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "v0_blend.buf"), new byte[4 * 32]);
            File.WriteAllBytes(Path.Combine(srcDir, "v0_tc.buf"), new byte[4 * 24]);
            File.WriteAllBytes(Path.Combine(srcDir, "v0.ib"), new byte[6 * 4]);

            File.WriteAllBytes(Path.Combine(srcDir, "v1_pos.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "v1_blend.buf"), new byte[3 * 32]);
            File.WriteAllBytes(Path.Combine(srcDir, "v1_tc.buf"), new byte[3 * 24]);
            File.WriteAllBytes(Path.Combine(srcDir, "v1.ib"), new byte[3 * 4]);

            File.WriteAllText(Path.Combine(srcDir, "merged.ini"), """
                [Constants]
                global persist $swapvar = 1
                global $active

                [Present]
                post $active = 0

                [TextureOverrideZhuYuanBodyPosition]
                hash = f595d24d
                run = CommandListZhuYuanBodyPosition
                $active = 1

                [TextureOverrideZhuYuanBodyTexcoord]
                hash = cb885260
                run = CommandListZhuYuanBodyTexcoord

                [TextureOverrideZhuYuanBodyVertexLimitRaise]
                hash = 291f7f5a

                [TextureOverrideZhuYuanBodyIB]
                hash = 6619364f
                run = CommandListZhuYuanBodyIB

                [TextureOverrideZhuYuanBodyA]
                hash = 6619364f
                match_first_index = 0
                run = CommandListZhuYuanBodyA

                [CommandListZhuYuanBodyPosition]
                if $swapvar == 0
                    handling = skip
                    vb0 = ResourceZhuYuanBodyPosition.0
                    vb2 = ResourceZhuYuanBodyBlend.0
                    draw = 4, 0
                else if $swapvar == 1
                    handling = skip
                    vb0 = ResourceZhuYuanBodyPosition.1
                    vb2 = ResourceZhuYuanBodyBlend.1
                    draw = 3, 0
                endif

                [CommandListZhuYuanBodyTexcoord]
                if $swapvar == 0
                    vb1 = ResourceZhuYuanBodyTexcoord.0
                else if $swapvar == 1
                    vb1 = ResourceZhuYuanBodyTexcoord.1
                endif

                [CommandListZhuYuanBodyIB]
                if $swapvar == 0
                    handling = skip
                    drawindexed = auto
                else if $swapvar == 1
                    handling = skip
                    drawindexed = auto
                endif

                [CommandListZhuYuanBodyA]
                if $swapvar == 0
                    ib = ResourceZhuYuanBodyAIB.0
                else if $swapvar == 1
                    ib = ResourceZhuYuanBodyAIB.1
                endif

                [ResourceZhuYuanBodyPosition.0]
                type = Buffer
                stride = 40
                filename = v0_pos.buf

                [ResourceZhuYuanBodyBlend.0]
                type = Buffer
                stride = 32
                filename = v0_blend.buf

                [ResourceZhuYuanBodyTexcoord.0]
                type = Buffer
                stride = 24
                filename = v0_tc.buf

                [ResourceZhuYuanBodyAIB.0]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = v0.ib

                [ResourceZhuYuanBodyPosition.1]
                type = Buffer
                stride = 40
                filename = v1_pos.buf

                [ResourceZhuYuanBodyBlend.1]
                type = Buffer
                stride = 32
                filename = v1_blend.buf

                [ResourceZhuYuanBodyTexcoord.1]
                type = Buffer
                stride = 24
                filename = v1_tc.buf

                [ResourceZhuYuanBodyAIB.1]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = v1.ib
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([profilesDir]);
            var v4 = new V4ConverterService(profileSvc, shadersDir);
            var outZip = Path.Combine(tempRoot, "merged_multivar_out.zip");
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(
                    UseSharedCoreFallbackResources: true,
                    EngineVersion: ConverterEngineVersion.V4,
                    EnableProfileAutoLearn: false));

            Assert.True(res.Success, res.Message);
            ZipFile.ExtractToDirectory(outZip, outDir);
            var portIniPath = Path.Combine(outDir, "port_v2.ini");
            var iniText = File.ReadAllText(portIniPath, Encoding.UTF8);

            // Both Position/Blend variants and per-variant skinning dispatches MUST be emitted!
            Assert.Contains("[Resource_Body_v1_Position]", iniText);
            Assert.Contains("[Resource_Body_v2_Position]", iniText);
            Assert.Contains("[CustomShader_Body_Skin_v1]", iniText);
            Assert.Contains("[CustomShader_Body_Skin_v2]", iniText);
            Assert.Contains("run = CustomShader_Body_Skin_v1", iniText);
            Assert.Contains("run = CustomShader_Body_Skin_v2", iniText);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_SharedNamespaceIncludedDisabledHelperIni_ResolvesCrossFileIbResources_AndValidatorCatchesMissingReplacementIb()
    {
        var profilesDir = FindRepoProfilesDirectory();
        var shadersDir = FindRepoBundledShadersDirectory();
        var tempRoot = Path.Combine(Path.GetTempPath(), "pb-v4-sharedns-ib-" + Guid.NewGuid().ToString("N"));
        var srcDir = Path.Combine(tempRoot, "src");
        var outDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(outDir);

        try
        {
            // Reproduces `艾莲-嗨丝JK.7z`:
            // - `ellen.ini` declares `namespace = ellen_jk`, `[Include] include = DISABLEDellen_res0.ini`,
            //   VB overrides, and `[ResourceellenhairAIB]` / `[Resourceellenbody_upAIB]`;
            // - `DISABLEDellen_res0.ini` ALSO declares `namespace = ellen_jk`, `[TextureOverrideellenhairA]` / `[TextureOverrideellenbody_upA]`,
            //   and references `ib = ResourceellenhairAIB` / `ib = Resourceellenbody_upAIB` unqualified while declaring texture `[Resource*]` locally.
            File.WriteAllBytes(Path.Combine(srcDir, "ellenhairPosition.buf"), new byte[4 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "ellenhairBlend.buf"), CreateValidBlendBuffer(4));
            File.WriteAllBytes(Path.Combine(srcDir, "ellenhairTexcoord.buf"), new byte[4 * 24]);
            File.WriteAllBytes(Path.Combine(srcDir, "ellenhairA.ib"), new byte[6 * 4]);

            File.WriteAllBytes(Path.Combine(srcDir, "ellenbody_upPosition.buf"), new byte[4 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "ellenbody_upBlend.buf"), CreateValidBlendBuffer(4));
            File.WriteAllBytes(Path.Combine(srcDir, "ellenbody_upTexcoord.buf"), new byte[4 * 24]);
            File.WriteAllBytes(Path.Combine(srcDir, "ellenbody_upA.ib"), new byte[6 * 4]);

            File.WriteAllBytes(Path.Combine(srcDir, "hairD.dds"), CreateMinimalDdsBytes());
            File.WriteAllBytes(Path.Combine(srcDir, "clotheD.dds"), CreateMinimalDdsBytes());

            File.WriteAllText(Path.Combine(srcDir, "ellen.ini"), """
                namespace = ellen_jk
                [Include]
                include = DISABLEDellen_res0.ini

                [Constants]
                persist $outfit = 0

                [TextureOverrideellenhairBlend]
                hash = e91c93e0
                handling = skip
                vb2 = ResourceellenhairBlend
                if DRAW_TYPE == 1
                    vb0 = ResourceellenhairPosition
                    draw = 4, 0
                endif

                [TextureOverrideellenhairTexcoord]
                hash = a27a8e1a
                vb1 = ResourceellenhairTexcoord

                [TextureOverrideellenbody_upBlend]
                hash = ed9cb852
                handling = skip
                vb2 = Resourceellenbody_upBlend
                if DRAW_TYPE == 1
                    vb0 = Resourceellenbody_upPosition
                    draw = 4, 0
                endif

                [TextureOverrideellenbody_upTexcoord]
                hash = 5ac6d5ee
                vb1 = Resourceellenbody_upTexcoord

                [TextureOverrideellenhairIB]
                hash = d44a8015
                handling = skip

                [TextureOverrideellenbody_upIB]
                hash = e30fae03
                handling = skip

                [ResourceellenhairPosition]
                type = Buffer
                stride = 40
                filename = ellenhairPosition.buf

                [ResourceellenhairBlend]
                type = Buffer
                stride = 32
                filename = ellenhairBlend.buf

                [ResourceellenhairTexcoord]
                type = Buffer
                stride = 24
                filename = ellenhairTexcoord.buf

                [Resourceellenbody_upPosition]
                type = Buffer
                stride = 40
                filename = ellenbody_upPosition.buf

                [Resourceellenbody_upBlend]
                type = Buffer
                stride = 32
                filename = ellenbody_upBlend.buf

                [Resourceellenbody_upTexcoord]
                type = Buffer
                stride = 24
                filename = ellenbody_upTexcoord.buf

                [ResourceellenhairAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = ellenhairA.ib

                [Resourceellenbody_upAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = ellenbody_upA.ib
                """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(srcDir, "DISABLEDellen_res0.ini"), """
                namespace = ellen_jk

                [TextureOverrideellenhairA]
                hash = d44a8015
                match_first_index = 0
                ib = ResourceellenhairAIB
                local $outfit = 1
                if $outfit == 1
                    ps-t3 = ResourcehairD
                endif
                drawindexed = 6, 0, 0

                [TextureOverrideellenbody_upA]
                hash = e30fae03
                match_first_index = 0
                ib = Resourceellenbody_upAIB
                if $outfit == 0
                    ps-t3 = ResourceclotheD
                endif
                drawindexed = 6, 0, 0

                [ResourcehairD]
                filename = hairD.dds

                [ResourceclotheD]
                filename = clotheD.dds
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([profilesDir]);
            var v4 = new V4ConverterService(profileSvc, shadersDir);
            var outZip = Path.Combine(tempRoot, "ellen_shared_ns_out.zip");
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(
                    UseSharedCoreFallbackResources: true,
                    EngineVersion: ConverterEngineVersion.V4,
                    EnableProfileAutoLearn: false));

            Assert.True(res.Success, res.Message);
            ZipFile.ExtractToDirectory(outZip, outDir);
            var portIniPath = Path.Combine(outDir, "port_v2.ini");
            var iniText = File.ReadAllText(portIniPath, Encoding.UTF8);

            // Both cross-INI shared-namespace Index Buffers MUST be emitted and bound in their Draw sections!
            Assert.Contains("ib = Resource_Hair_HairA_1_Index", iniText);
            Assert.Contains("ib = Resource_Body_BodyA_2_Index", iniText);
            Assert.Contains("[Resource_Hair_HairA_1_Index]", iniText);
            Assert.Contains("[Resource_Body_BodyA_2_Index]", iniText);
            Assert.True(File.Exists(Path.Combine(outDir, "PortMeshes", "Hair_HairA_1.ib")));
            Assert.True(File.Exists(Path.Combine(outDir, "PortMeshes", "Body_BodyA_2.ib")));

            // Section-local `local $outfit = 1` in HairA stays `$outfit` while non-local `$outfit == 0` in BodyA resolves to `$ns_ellen_jk_outfit`!
            Assert.Contains("local $outfit = 1", iniText);
            Assert.Contains("$ns_ellen_jk_outfit == 0", iniText);

            var validFindings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(validFindings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));

            // Negative control: removing `ib = Resource_Body_BodyA_2_Index` must trigger `v3-missing-replacement-ib` error!
            var brokenIniPath = Path.Combine(tempRoot, "broken_no_ib.ini");
            File.WriteAllText(
                brokenIniPath,
                iniText.Replace("ib = Resource_Body_BodyA_2_Index", "; stripped ib", StringComparison.Ordinal),
                Encoding.UTF8);
            var brokenFindings = PortIniValidator.Validate(brokenIniPath, strictVariables: true);
            Assert.Contains(brokenFindings, f => f.Code == "v3-missing-replacement-ib" && f.Severity == "error");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_RelocatesCrossPartVsCb1BareLegs_Guards2dGlowMapAgainstMatCapArray_AndEmitsV4PackageIdentity()
    {
        var profilesDir = FindRepoProfilesDirectory();
        var shadersDir = FindRepoBundledShadersDirectory();
        var tempRoot = Path.Combine(Path.GetTempPath(), "pb-v4-ellencb1-" + Guid.NewGuid().ToString("N"));
        var srcDir = Path.Combine(tempRoot, "src");
        var outV3Dir = Path.Combine(tempRoot, "out-v3");
        var outV4Dir = Path.Combine(tempRoot, "out-v4");
        var gameDir = Path.Combine(tempRoot, "game");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(outV3Dir);
        Directory.CreateDirectory(outV4Dir);
        Directory.CreateDirectory(gameDir);

        try
        {
            File.WriteAllBytes(Path.Combine(srcDir, "EllenBodyPosition.buf"), new byte[4 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "EllenBodyBlend.buf"), CreateValidBlendBuffer(4));
            File.WriteAllBytes(Path.Combine(srcDir, "EllenBodyTexcoord.buf"), new byte[4 * 24]);
            var bodyIb = new byte[6 * 4];
            BitConverter.GetBytes(0u).CopyTo(bodyIb, 0);
            BitConverter.GetBytes(1u).CopyTo(bodyIb, 4);
            BitConverter.GetBytes(2u).CopyTo(bodyIb, 8);
            File.WriteAllBytes(Path.Combine(srcDir, "EllenBodyA.ib"), bodyIb);

            File.WriteAllBytes(Path.Combine(srcDir, "EllenHairPosition.buf"), new byte[8 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "EllenHairBlend.buf"), CreateValidBlendBuffer(8));
            File.WriteAllBytes(Path.Combine(srcDir, "EllenHairTexcoord.buf"), new byte[8 * 24]);
            var hairIb = new byte[12 * 4];
            BitConverter.GetBytes(0u).CopyTo(hairIb, 0);
            BitConverter.GetBytes(1u).CopyTo(hairIb, 4);
            BitConverter.GetBytes(2u).CopyTo(hairIb, 8);
            BitConverter.GetBytes(4u).CopyTo(hairIb, 24);
            BitConverter.GetBytes(5u).CopyTo(hairIb, 28);
            BitConverter.GetBytes(6u).CopyTo(hairIb, 32);
            File.WriteAllBytes(Path.Combine(srcDir, "EllenHairA.ib"), hairIb);

            File.WriteAllBytes(Path.Combine(srcDir, "EllenBodyADiffuse.dds"), CreateMinimalDdsBytes());
            File.WriteAllBytes(Path.Combine(srcDir, "EllenHairADiffuse.dds"), CreateMinimalDdsBytes());

            File.WriteAllText(Path.Combine(srcDir, "Ellen.ini"), """
                [Constants]
                global persist $legs = 1

                [TextureOverrideEllenBodyBlend]
                hash = ed9cb852
                handling = skip
                vb2 = ResourceEllenBodyBlend
                if DRAW_TYPE == 1
                    vb0 = ResourceEllenBodyPosition
                    draw = 4, 0
                endif

                [TextureOverrideEllenBodyTexcoord]
                hash = 5ac6d5ee
                vb1 = ResourceEllenBodyTexcoord

                [TextureOverrideEllenHairBlend]
                hash = e91c93e0
                handling = skip
                vb2 = ResourceEllenHairBlend
                if DRAW_TYPE == 1
                    vb0 = ResourceEllenHairPosition
                    draw = 8, 0
                endif

                [TextureOverrideEllenHairTexcoord]
                hash = a27a8e1a
                vb1 = ResourceEllenHairTexcoord

                [TextureOverrideEllenBodyIB]
                hash = e30fae03
                handling = skip

                [TextureOverrideEllenBodyA]
                hash = e30fae03
                match_first_index = 0
                ib = ResourceEllenBodyAIB
                Resource\ZZMI\Diffuse = ref ResourceEllenBodyADiffuse
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0

                ib = ResourceEllenHairAIB
                vb0 = ResourceEllenLegsVB
                vb1 = ResourceEllenHairTexcoord
                vb2 = ResourceEllenHairBlend
                vb3 = ResourceEllenLegsVB
                ResourceEllenBodyCB1 = ref vs-cb1
                vs-cb1 = ResourceEllenLegsCB1
                Resource\ZZMI\Diffuse = ref ResourceEllenHairADiffuse
                run = CommandList\ZZMI\SetTextures
                if $legs == 1
                    drawindexed = 3, 6, 0
                endif
                vs-cb1 = ResourceEllenBodyCB1

                [ResourceEllenBodyCB1]
                [TextureOverrideEllenHairIB]
                hash = d44a8015
                handling = skip

                [TextureOverrideEllenHairA]
                hash = d44a8015
                match_first_index = 0
                ResourceEllenLegsVB = copy vb0
                ResourceEllenLegsCB1 = copy vs-cb1 unless_null
                ib = ResourceEllenHairAIB
                Resource\ZZMI\Diffuse = ref ResourceEllenHairADiffuse
                Resource\ZZMI\GlowMap = ref Resource\ZZMI\EmptyGlowMap
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0
                if $legs == 3
                    drawindexed = 3, 3, 0
                endif

                [ResourceEllenLegsVB]
                [ResourceEllenLegsCB1]

                [ResourceEllenBodyPosition]
                type = Buffer
                stride = 40
                filename = EllenBodyPosition.buf

                [ResourceEllenBodyBlend]
                type = Buffer
                stride = 32
                filename = EllenBodyBlend.buf

                [ResourceEllenBodyTexcoord]
                type = Buffer
                stride = 24
                filename = EllenBodyTexcoord.buf

                [ResourceEllenBodyAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = EllenBodyA.ib

                [ResourceEllenHairPosition]
                type = Buffer
                stride = 40
                filename = EllenHairPosition.buf

                [ResourceEllenHairBlend]
                type = Buffer
                stride = 32
                filename = EllenHairBlend.buf

                [ResourceEllenHairTexcoord]
                type = Buffer
                stride = 24
                filename = EllenHairTexcoord.buf

                [ResourceEllenHairAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = EllenHairA.ib

                [ResourceEllenBodyADiffuse]
                filename = EllenBodyADiffuse.dds

                [ResourceEllenHairADiffuse]
                filename = EllenHairADiffuse.dds
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([profilesDir]);
            var autoConv = new Dx11AutoConverterService(profileSvc, shadersDir);
            var v3Zip = Path.Combine(tempRoot, "ellen-singer-v3.zip");
            var v4Zip = Path.Combine(tempRoot, "ellen-singer-v4.zip");

            var v3Res = autoConv.ConvertToDx12Zip(
                srcDir,
                v3Zip,
                new AutoConvertOptions(ModName: "BassistEllen", EngineVersion: ConverterEngineVersion.V3, EnableProfileAutoLearn: false));
            var v4Res = autoConv.ConvertToDx12Zip(
                srcDir,
                v4Zip,
                new AutoConvertOptions(ModName: "BassistEllen", EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));

            Assert.True(v3Res.Success, v3Res.Message);
            Assert.True(v4Res.Success, v4Res.Message);

            ZipFile.ExtractToDirectory(v3Zip, outV3Dir);
            ZipFile.ExtractToDirectory(v4Zip, outV4Dir);

            // 1. Verify V3 vs V4 package identity (`-v3` / `(DX12 v3)` vs `-v4` / `(DX12 v4)`):
            var v3Manifest = File.ReadAllText(Path.Combine(outV3Dir, "dx12-mod.json"), Encoding.UTF8);
            var v4Manifest = File.ReadAllText(Path.Combine(outV4Dir, "dx12-mod.json"), Encoding.UTF8);
            Assert.Contains("-v3\"", v3Manifest);
            Assert.Contains("(DX12 v3)", v3Manifest);
            Assert.Contains("-v4\"", v4Manifest);
            Assert.Contains("(DX12 v4)", v4Manifest);

            // 2. Verify cross-part `vs-cb1` bare-leg draws were relocated into HairA (no `generic_concat_gather_vb40_dx12.cso` merge under Body's wrong vs-cb1!):
            var v4Ini = File.ReadAllText(Path.Combine(outV4Dir, "port_v2.ini"), Encoding.UTF8);
            Assert.DoesNotContain("generic_concat_gather_vb40_dx12.cso", v4Ini, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("MergedOut", v4Ini, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("vs-cb1", v4Ini, StringComparison.OrdinalIgnoreCase);

            var hairDrawIdx = v4Ini.IndexOf("[TextureOverride_Hair_HairA_", StringComparison.Ordinal);
            Assert.True(hairDrawIdx > 0);
            var hairDrawText = v4Ini[hairDrawIdx..];
            Assert.Contains("$legs == 1", hairDrawText);
            Assert.Contains("drawindexed = 3, 6, 0", hairDrawText);

            // 3. Verify `pb_core.ini` guards 2D `Resource\PB\GlowMap` (`EmptyGlowMap`) with `ps-t7->width > 0` + `ps-t8` fallback:
            File.WriteAllText(Path.Combine(gameDir, GameLauncherService.GameExeName), "stub");
            File.WriteAllText(Path.Combine(gameDir, "d3d12.dll"), "stub");
            File.WriteAllText(Path.Combine(gameDir, "d3dx.ini"), "[System]\nreserve_direct_draw_slots = 1\n[DX12Gates]\ndescriptor_native_palette_views = 1\n[Include]\n");

            var modSvc = new Dx12ModService(characterCatalogPath: Path.Combine(tempRoot, "no-cat.json"), profileService: profileSvc);
            var instV3 = modSvc.InstallZip(gameDir, v3Zip, enableAfterInstall: true, overwriteExisting: true);
            Assert.True(instV3.Success, instV3.Message);
            Assert.EndsWith("-v3", instV3.InstalledModId, StringComparison.Ordinal);

            var v3InstalledDir = Path.Combine(gameDir, Dx12ModService.StoreFolder, "mods", instV3.InstalledModId!);
            File.WriteAllText(Path.Combine(v3InstalledDir, ".wardrobe.json"), "{\"legs\":3}", Encoding.UTF8);

            // Installing `-v4` with `overwriteExisting: true` upgrades `-v3` -> `-v4` seamlessly, preserving `.wardrobe.json` and enabled state!
            var instV4 = modSvc.InstallZip(gameDir, v4Zip, enableAfterInstall: true, overwriteExisting: true);
            Assert.True(instV4.Success, instV4.Message);
            Assert.EndsWith("-v4", instV4.InstalledModId, StringComparison.Ordinal);
            Assert.False(Directory.Exists(v3InstalledDir));

            var v4InstalledDir = Path.Combine(gameDir, Dx12ModService.StoreFolder, "mods", instV4.InstalledModId!);
            Assert.True(File.Exists(Path.Combine(v4InstalledDir, ".wardrobe.json")));
            var d3dxAfter = File.ReadAllText(Path.Combine(gameDir, "d3dx.ini"), Encoding.UTF8);
            Assert.DoesNotContain(instV3.InstalledModId!, d3dxAfter, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(instV4.InstalledModId!, d3dxAfter, StringComparison.OrdinalIgnoreCase);

            static string DimGuard(int s) =>
                $"((ps-t{s}->width >= 64 && ps-t{s}->height >= 64) || (Resource\\PB\\CurrentDiffuse->width > 0 && ps-t{s}->width >= 4 && ps-t{s}->height >= 4)) && (ps-t{s}->width == ps-t{s}->height || ps-t{s}->width == ps-t{s}->height * 2 || ps-t{s}->height == ps-t{s}->width * 2)";

            var pbCoreText = File.ReadAllText(Path.Combine(gameDir, Dx12ModService.CoreIniRelativePath), Encoding.UTF8);
            Assert.Contains("if Resource\\PB\\GlowMap->width <= 4", pbCoreText);
            Assert.Contains($"if {DimGuard(7)} && ps-t7->array == 1 && (ps-t7->format == 99 || ps-t7->format == 72 || ps-t7->format == 71)", pbCoreText);
            Assert.Contains($"if {DimGuard(11)} && ps-t11->array == 1 && (ps-t11->format == 99 || ps-t11->format == 72 || ps-t11->format == 71)", pbCoreText);
            Assert.Contains($"if {DimGuard(14)} && ps-t14->array == 1 && (ps-t14->format == 99 || ps-t14->format == 72 || ps-t14->format == 71)", pbCoreText);
            Assert.Contains($"if {DimGuard(15)} && ps-t15->array == 1 && (ps-t15->format == 99 || ps-t15->format == 72 || ps-t15->format == 71)", pbCoreText);
            Assert.Contains("elif Resource\\PB\\GlowMap->format == 72 || Resource\\PB\\GlowMap->format == 71", pbCoreText);
            Assert.Contains($"elif {DimGuard(9)} && ps-t9->array == 1 && (ps-t9->format == 72 || ps-t9->format == 71)", pbCoreText);
            Assert.Contains($"elif {DimGuard(9)} && ps-t9->array == 1 && ps-t9->format == Resource\\PB\\GlowMap->format && (ps-t9->format == 99 || ps-t9->format == 72 || ps-t9->format == 71)", pbCoreText);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void SaveRestoreEliminationPass_StripsEpilogueRegisterBackups_WhilePreservingMidSectionRestores()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "pb-v4-saverestore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            File.WriteAllBytes(Path.Combine(tempRoot, "pos.buf"), new byte[4 * 40]);
            File.WriteAllBytes(Path.Combine(tempRoot, "latex.dds"), CreateMinimalDdsBytes());
            File.WriteAllText(Path.Combine(tempRoot, "mod.ini"), """
                [ResourceBakVb0]
                [ResourceOrigT7]

                [ResourceRealPos]
                type = Buffer
                stride = 40
                filename = pos.buf

                [ResourceLatex]
                filename = latex.dds

                [TextureOverrideVb]
                hash = be1fa540
                ResourceBakVb0 = ref vb0
                handling = skip
                if DRAW_TYPE == 1
                    vb0 = ResourceRealPos
                    draw = 4, 0
                endif
                vb0 = ref ResourceBakVb0

                [TextureOverrideDraw]
                hash = 08b64871
                match_first_index = 0
                ResourceOrigT7 = ref ps-t7
                ps-t7 = ResourceLatex
                drawindexed = 6, 0, 0
                ps-t7 = ref ResourceOrigT7
                drawindexed = 6, 6, 0
                """, Encoding.UTF8);

            using var vfs = ModSourceVfs.Open(tempRoot, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tempRoot);
            SaveRestoreEliminationPass.Apply(meg);

            var formatted = IniParser.FormatDocument(meg.Documents.Single());

            // Epilogue `vb0` backup/restore and its empty placeholder section MUST be eliminated.
            Assert.DoesNotContain("ResourceBakVb0", formatted, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("vb0 = ResourceRealPos", formatted, StringComparison.OrdinalIgnoreCase);

            // Mid-section `ps-t7` restore followed by another `drawindexed` MUST be preserved!
            Assert.Contains("[ResourceOrigT7]", formatted, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ps-t7 = ref ResourceOrigT7", formatted, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(meg.Diagnostics.Entries, d => d.Code == "V4_SAVE_RESTORE_ELIMINATED");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_HoistsPostSkinMorphCompute_IntoPreSkinChain_WithTypedBridgesAndZeroErrors()
    {
        var profilesDir = FindRepoProfilesDirectory();
        var shadersDir = FindRepoBundledShadersDirectory();
        var tempRoot = Path.Combine(Path.GetTempPath(), "pb-v4-postskin-" + Guid.NewGuid().ToString("N"));
        var srcDir = Path.Combine(tempRoot, "src");
        var outDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(outDir);

        try
        {
            // Minimal Drekiina (晴夜闲游) Legs (hash efb73505 / f77bfd08) with obfuscated save/restore + post-skin morph CS.
            File.WriteAllBytes(Path.Combine(srcDir, "legs_pos.buf"), new byte[4 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "legs_blend.buf"), CreateValidBlendBuffer(4));
            File.WriteAllBytes(Path.Combine(srcDir, "legs_tc.buf"), new byte[4 * 20]);
            File.WriteAllBytes(Path.Combine(srcDir, "legs_lut.buf"), new byte[4 * 16]);
            File.WriteAllBytes(Path.Combine(srcDir, "legs_idx.buf"), new byte[4 * 4]);
            var ibBytes = new byte[6 * 4];
            BitConverter.GetBytes(0u).CopyTo(ibBytes, 0);
            BitConverter.GetBytes(1u).CopyTo(ibBytes, 4);
            BitConverter.GetBytes(2u).CopyTo(ibBytes, 8);
            BitConverter.GetBytes(1u).CopyTo(ibBytes, 12);
            BitConverter.GetBytes(2u).CopyTo(ibBytes, 16);
            BitConverter.GetBytes(3u).CopyTo(ibBytes, 20);
            File.WriteAllBytes(Path.Combine(srcDir, "legs.ib"), ibBytes);
            File.WriteAllBytes(Path.Combine(srcDir, "diff.dds"), CreateMinimalDdsBytes());

            File.WriteAllText(Path.Combine(srcDir, "post_morph.hlsl"), """
                Buffer<uint> InVerts : register(t0);
                Buffer<float4> DeltaLut : register(t1);
                Buffer<uint> IndexLut : register(t2);
                RWBuffer<uint> OutVerts : register(u0);

                [numthreads(64, 1, 1)]
                void main(uint3 tid : SV_DispatchThreadID)
                {
                    uint v = tid.x;
                    if (v >= 4u) return;
                    uint b = v * 10u;
                    [unroll] for (uint i = 0; i < 10u; ++i) OutVerts[b + i] = InVerts[b + i];
                    uint idx = IndexLut[v];
                    if (idx == 0xFFFFFFFFu) return;
                    float3 p = asfloat(uint3(InVerts[b], InVerts[b + 1], InVerts[b + 2])) + DeltaLut[idx].xyz;
                    OutVerts[b + 0] = asuint(p.x);
                    OutVerts[b + 1] = asuint(p.y);
                    OutVerts[b + 2] = asuint(p.z);
                }
                """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(srcDir, "obf_mod.ini"), """
                [Constants]
                global $legs_ready = 0
                global $morph_done = 0

                [Present]
                post $legs_ready = 0
                post $morph_done = 0

                [ResourceBakVb0]
                [ResourceBakVb1]
                [ResourceBakVb2]
                [ResourceBakSo0]
                [ResourceBakCsT0]
                [ResourceBakCsU0]

                [ResourceLegsPos]
                type = Buffer
                stride = 40
                filename = legs_pos.buf

                [ResourceLegsBlend]
                type = Buffer
                stride = 32
                filename = legs_blend.buf

                [ResourceLegsTc]
                type = Buffer
                stride = 20
                filename = legs_tc.buf

                [ResourceLegsSo]
                type = Buffer
                stride = 40
                array = 4
                bind_flags = vertex_buffer stream_output

                [ResourceMorphInSrv]
                type = Buffer
                format = R32_UINT
                stride = 4
                array = 40
                bind_flags = shader_resource

                [ResourceMorphOutUav]
                type = RWBuffer
                format = R32_UINT
                stride = 4
                array = 40
                bind_flags = unordered_access

                [ResourceMorphPostVb]
                type = Buffer
                stride = 40
                byte_width = 160
                bind_flags = vertex_buffer

                [ResourceDeltaLut]
                type = Buffer
                format = DXGI_FORMAT_R32G32B32A32_FLOAT
                stride = 16
                filename = legs_lut.buf

                [ResourceIndexLut]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                stride = 4
                filename = legs_idx.buf

                [ResourceLegsIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = legs.ib

                [ResourceDiff]
                filename = diff.dds

                [TextureOverrideLegsVb]
                hash = efb73505
                ResourceBakVb0 = ref vb0
                ResourceBakVb1 = ref vb1
                ResourceBakVb2 = ref vb2
                ResourceBakSo0 = ref so0
                handling = skip
                so0 = ref ResourceLegsSo
                vb1 = ResourceLegsTc
                vb2 = ResourceLegsBlend
                if DRAW_TYPE == 1
                    vb0 = ResourceLegsPos
                    draw = 4, 0
                    $legs_ready = 1
                    $morph_done = 0
                endif
                vb0 = ref ResourceBakVb0
                vb1 = ref ResourceBakVb1
                vb2 = ref ResourceBakVb2
                so0 = ref ResourceBakSo0

                [TextureOverrideLegsIbSkip]
                hash = f77bfd08
                handling = skip

                [TextureOverrideLegsDraw]
                hash = f77bfd08
                match_first_index = 0
                vb0 = ref ResourceLegsSo
                vb1 = ResourceLegsTc
                ib = ResourceLegsIb
                Resource\ZZMI\Diffuse = ref ResourceDiff
                run = CommandList\ZZMI\SetTextures
                if $legs_ready == 1
                    if $morph_done == 0
                        ResourceMorphInSrv = copy ResourceLegsSo
                        run = CustomShaderPostMorph
                        $morph_done = 1
                        ResourceMorphPostVb = copy ResourceMorphOutUav
                    endif
                    vb0 = ref ResourceMorphPostVb
                endif
                drawindexed = 6, 0, 0
                vb0 = ref ResourceLegsSo

                [CustomShaderPostMorph]
                cs = post_morph.hlsl
                ResourceBakCsT0 = ref cs-t0
                ResourceBakCsU0 = ref cs-u0
                cs-t0 = ResourceMorphInSrv
                cs-t1 = ResourceDeltaLut
                cs-t2 = ResourceIndexLut
                cs-u0 = ResourceMorphOutUav
                dispatch = 1, 1, 1
                cs-t0 = ref ResourceBakCsT0
                cs-u0 = ref ResourceBakCsU0
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([profilesDir]);
            var v4 = new V4ConverterService(profileSvc, shadersDir);
            var outZip = Path.Combine(tempRoot, "postskin_out.zip");
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(
                    UseSharedCoreFallbackResources: true,
                    EngineVersion: ConverterEngineVersion.V4,
                    EnableProfileAutoLearn: false));

            Assert.True(res.Success, res.Message);
            Assert.NotNull(res.Diagnostics);
            Assert.Equal(0, res.Diagnostics!.ErrorCount);

            ZipFile.ExtractToDirectory(outZip, outDir);
            var portIniPath = Path.Combine(outDir, "port_v2.ini");
            var iniText = File.ReadAllText(portIniPath, Encoding.UTF8);

            // Real VB resources extracted (not backup placeholders)
            Assert.Contains("filename = PortMeshes\\legs_pos.buf", iniText);
            Assert.Contains("filename = PortMeshes\\legs_blend.buf", iniText);
            Assert.Contains("filename = PortMeshes\\legs_tc.buf", iniText);
            Assert.DoesNotContain("ResourceBakVb0", iniText, StringComparison.OrdinalIgnoreCase);

            // Hoisted post-skin compute pipeline inside CommandList_PreSkin_Legs with typed bridges & pooled buffers
            Assert.Contains("cs-u0 = Resource_Legs_SkinnedRaw", iniText);
            Assert.Contains("run = CustomShader_Legs_Vb40ToU32", iniText);
            Assert.Contains("run = CustomShaderPostMorph", iniText);
            Assert.Contains("run = CustomShader_Legs_U32ToVb40", iniText);
            Assert.Contains("[Resource_Legs_SkinnedRaw]", iniText);
            Assert.Contains("[Resource_Legs_SkinnedU32]", iniText);
            Assert.Contains("[Resource_Legs_PostMorphU32]", iniText);
            Assert.Contains("cs = shaders\\v4_cs_CustomShaderPostMorph.cso", iniText);
            Assert.Contains("cs-t1 = ResourceDeltaLut", iniText);
            Assert.Contains("cs-t2 = ResourceIndexLut", iniText);
            Assert.True(File.Exists(Path.Combine(outDir, "shaders", "v4_cs_CustomShaderPostMorph.cso")));
            Assert.True(File.Exists(Path.Combine(outDir, "shaders", "generic_vb40_to_u32_dx12.cso")));
            Assert.True(File.Exists(Path.Combine(outDir, "shaders", "generic_u32_to_vb40_dx12.cso")));
            Assert.True(File.Exists(Path.Combine(outDir, "PortMeshes", "legs_lut.buf")));
            Assert.True(File.Exists(Path.Combine(outDir, "PortMeshes", "legs_idx.buf")));

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_HoistsCopyVb0CallerBoundPostSkinFloatCs_IntoPooledPreSkin()
    {
        var profilesDir = FindRepoProfilesDirectory();
        var shadersDir = FindRepoBundledShadersDirectory();
        var tempRoot = Path.Combine(Path.GetTempPath(), "pb-v4-copyvb0-postskin-" + Guid.NewGuid().ToString("N"));
        var srcDir = Path.Combine(tempRoot, "src");
        var outDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(outDir);

        try
        {
            // Minimal valid 4-vertex Ellen Hair mesh with caller-bound `copy vb0` -> `RWBuffer<float>` post-skin CS
            // and selective `vb0 = ResourceTetherVB` / `vb0 = ref ResourceTetherOriginal` dual-VB draw swapping.
            File.WriteAllBytes(Path.Combine(srcDir, "ellenhairPosition.buf"), new byte[4 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "ellenhairBlend.buf"), CreateValidBlendBuffer(4));
            File.WriteAllBytes(Path.Combine(srcDir, "ellenhairTexcoord.buf"), new byte[4 * 24]);
            File.WriteAllBytes(Path.Combine(srcDir, "ellenhairA.ib"), new byte[6 * 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "tension_mask.buf"), new byte[4 * 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "hairD.dds"), CreateMinimalDdsBytes());

            File.WriteAllText(Path.Combine(srcDir, "Tension.hlsl"), """
                struct Vertex { float3 p; float3 n; float4 t; };
                StructuredBuffer<Vertex> src : register(t0);
                Buffer<float> mask : register(t1);
                RWBuffer<float> dst : register(u0);

                [numthreads(64, 1, 1)]
                void main(uint id : SV_DispatchThreadID)
                {
                    if (id >= 4) return;
                    Vertex v = src[id];
                    float m = mask[id];
                    v.p.y += m * 0.01f;
                    uint j = id * 10;
                    dst[j + 0] = v.p.x; dst[j + 1] = v.p.y; dst[j + 2] = v.p.z;
                    dst[j + 3] = v.n.x; dst[j + 4] = v.n.y; dst[j + 5] = v.n.z;
                    dst[j + 6] = v.t.x; dst[j + 7] = v.t.y; dst[j + 8] = v.t.z;
                    dst[j + 9] = v.t.w;
                }
                """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), """
                [Constants]
                global $active = 0

                [TextureOverrideHairBlend]
                hash = e91c93e0
                handling = skip
                vb2 = ResourceHairBlend
                if DRAW_TYPE == 1
                    vb0 = ResourceHairPosition
                    draw = 4, 0
                    $active = 1
                endif

                [TextureOverrideHairTexcoord]
                hash = 3451092a
                vb1 = ResourceHairTexcoord

                [TextureOverrideHairVertexLimitRaise]
                hash = c8137cc2
                override_vertex_count = 4
                override_byte_stride = 40

                [TextureOverrideHairIB]
                hash = e3720944
                handling = skip

                [TextureOverrideHairA]
                hash = e3720944
                match_first_index = 0
                ib = ResourceHairAIB
                Resource\ZZMI\Diffuse = ref ResourceHairDiffuse
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0
                ResourceTetherOriginal = ref vb0
                ResourceTetherInput = copy vb0
                cs-t0 = ResourceTetherInput
                cs-t1 = ResourceTetherMask
                cs-u0 = ResourceTetherOutput
                run = CustomShaderTether
                ResourceTetherVB = copy ResourceTetherOutput
                vb0 = ResourceTetherVB
                drawindexed = 3, 3, 0
                vb0 = ref ResourceTetherOriginal
                drawindexed = 3, 0, 0

                [ResourceHairPosition]
                type = Buffer
                stride = 40
                filename = ellenhairPosition.buf

                [ResourceHairBlend]
                type = Buffer
                stride = 32
                filename = ellenhairBlend.buf

                [ResourceHairTexcoord]
                type = Buffer
                stride = 24
                filename = ellenhairTexcoord.buf

                [ResourceHairAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = ellenhairA.ib

                [ResourceHairDiffuse]
                filename = hairD.dds

                [ResourceTetherOriginal]

                [ResourceTetherInput]
                type = StructuredBuffer
                stride = 40

                [ResourceTetherMask]
                type = Buffer
                format = R32_FLOAT
                stride = 4
                filename = tension_mask.buf

                [ResourceTetherOutput]
                type = RWBuffer
                format = R32_FLOAT
                stride = 4
                array = 40
                filename = ellenhairPosition.buf

                [ResourceTetherVB]
                type = Buffer
                stride = 40
                array = 4
                filename = ellenhairPosition.buf

                [CustomShaderTether]
                cs = Tension.hlsl
                dispatch = 1, 1, 1
                post cs-u0 = null
                post cs-t0 = null
                post cs-t1 = null
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([profilesDir]);
            var v4 = new V4ConverterService(profileSvc, shadersDir);
            var outZip = Path.Combine(tempRoot, "copyvb0_postskin_out.zip");
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(
                    UseSharedCoreFallbackResources: true,
                    EngineVersion: ConverterEngineVersion.V4,
                    EnableProfileAutoLearn: false));

            Assert.True(res.Success, res.Message);
            Assert.NotNull(res.Diagnostics);
            Assert.Equal(0, res.Diagnostics!.ErrorCount);

            ZipFile.ExtractToDirectory(outZip, outDir);
            var portIniPath = Path.Combine(outDir, "port_v2.ini");
            var iniText = File.ReadAllText(portIniPath, Encoding.UTF8);

            // Hoisted into unified pooled PreSkin pipeline (`SkinnedRaw -> Tether -> PostMorphF32 -> SkinnedOut`)
            // so runtime preserves previous-frame `vb3` motion vectors (no TAA/DLSS ghosting) and command_list pooling.
            Assert.Contains("[Resource_Hair_SkinnedRaw]", iniText);
            Assert.Contains("[Resource_Hair_PostMorphF32]", iniText);
            Assert.Contains("format = R32_FLOAT", iniText);
            Assert.Contains("cs = shaders\\generic_f32_to_vb40_dx12.cso", iniText);
            Assert.Contains("cs = shaders\\v4_cs_CustomShaderTether.cso", iniText);
            Assert.Contains("cs-t0 = Resource_Hair_SkinnedRaw", iniText);
            Assert.Contains("cs-t1 = ResourceTetherMask", iniText);
            Assert.Contains("cs-u0 = Resource_Hair_PostMorphF32", iniText);
            Assert.Contains("cs-u0 = Resource_Hair_SkinnedOut", iniText);
            Assert.Contains("run = CustomShaderTether", iniText);
            Assert.Contains("run = CustomShader_Hair_F32ToVb40", iniText);

            // Draw section has no manual `vb0`/`vb3` overrides (preventing TAA ghosting) and no transient copy resources
            Assert.DoesNotContain("vb3 =", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ResourceTetherInput", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ResourceTetherOutput", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ResourceTetherVB", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ResourceTetherOriginal", iniText, StringComparison.OrdinalIgnoreCase);

            Assert.True(File.Exists(Path.Combine(outDir, "shaders", "v4_cs_CustomShaderTether.cso")));
            Assert.True(File.Exists(Path.Combine(outDir, "shaders", "generic_f32_to_vb40_dx12.cso")));
            Assert.True(File.Exists(Path.Combine(outDir, "PortMeshes", "tension_mask.buf")));

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_SafelyStripsSlotFixCleanUp_AndRewritesSlotFixSetTextures()
    {
        var profilesDir = FindRepoProfilesDirectory();
        var shadersDir = FindRepoBundledShadersDirectory();
        var tempRoot = Path.Combine(Path.GetTempPath(), "pb-v4-slotfix-cleanup-" + Guid.NewGuid().ToString("N"));
        var srcDir = Path.Combine(tempRoot, "src");
        var outDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(outDir);

        try
        {
            File.WriteAllBytes(Path.Combine(srcDir, "ellenhairPosition.buf"), new byte[4 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "ellenhairBlend.buf"), CreateValidBlendBuffer(4));
            File.WriteAllBytes(Path.Combine(srcDir, "ellenhairTexcoord.buf"), new byte[4 * 24]);
            File.WriteAllBytes(Path.Combine(srcDir, "ellenhairA.ib"), new byte[6 * 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "hairD.dds"), CreateMinimalDdsBytes());

            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), """
                [TextureOverrideHairBlend]
                hash = e91c93e0
                handling = skip
                vb2 = ResourceHairBlend
                if DRAW_TYPE == 1
                    vb0 = ResourceHairPosition
                    draw = 4, 0
                endif

                [TextureOverrideHairTexcoord]
                hash = a27a8e1a
                vb1 = ResourceHairTexcoord

                [TextureOverrideHairIB]
                hash = d44a8015
                handling = skip

                [TextureOverrideHairA]
                hash = d44a8015
                match_first_index = 0
                ib = ResourceHairAIB
                Resource\ZZMI\Diffuse = ref ResourceHairD
                run = CommandList\SlotFix\SetTextures
                drawindexed = auto
                post run = CommandList\SlotFix\CleanUp
                run = CommandList\SlotFix\CleanUp

                [ResourceHairPosition]
                type = Buffer
                stride = 40
                filename = ellenhairPosition.buf

                [ResourceHairBlend]
                type = Buffer
                stride = 32
                filename = ellenhairBlend.buf

                [ResourceHairTexcoord]
                type = Buffer
                stride = 24
                filename = ellenhairTexcoord.buf

                [ResourceHairAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = ellenhairA.ib

                [ResourceHairD]
                filename = hairD.dds
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([profilesDir]);
            var v4 = new V4ConverterService(profileSvc, shadersDir);
            var outZip = Path.Combine(tempRoot, "slotfix_cleanup_out.zip");
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(
                    UseSharedCoreFallbackResources: true,
                    EngineVersion: ConverterEngineVersion.V4,
                    EnableProfileAutoLearn: false));

            Assert.True(res.Success, res.Message);
            ZipFile.ExtractToDirectory(outZip, outDir);
            var portIniPath = Path.Combine(outDir, "port_v2.ini");
            var iniText = File.ReadAllText(portIniPath, Encoding.UTF8);

            Assert.Contains(@"run = CommandList\PB\SetTextures", iniText);
            Assert.DoesNotContain(@"SlotFix\CleanUp", iniText, StringComparison.OrdinalIgnoreCase);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void UnsupportedEffectPruner_PreservesPresentHighSlot2dUiTextureBindings()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "pb-v4-present-t100-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            File.WriteAllBytes(Path.Combine(tempRoot, "help.dds"), CreateMinimalDdsBytes());
            File.WriteAllText(Path.Combine(tempRoot, "draw_2d.hlsl"), """
                Texture1D<float4> IniParams : register(t120);
                struct vs2ps { float4 pos : SV_Position0; float2 uv : TEXCOORD1; };
                #ifdef VERTEX_SHADER
                void main(out vs2ps o, uint v : SV_VertexID) { o.pos = float4(0, 0, 0, 1); o.uv = float2(0, 0); }
                #endif
                #ifdef PIXEL_SHADER
                Texture2D<float4> tex : register(t100);
                void main(vs2ps i, out float4 r : SV_Target0) { r = tex.Load(int3(0, 0, 0)); }
                #endif
                """, Encoding.UTF8);
            File.WriteAllText(Path.Combine(tempRoot, "mod.ini"), """
                [Constants]
                global $help = 0

                [ResourceImageToRender]
                filename = help.dds

                [Present]
                if $help == 1
                    ps-t100 = ResourceImageToRender
                    run = CustomShaderDraw
                endif

                [CustomShaderDraw]
                vs = draw_2d.hlsl
                ps = draw_2d.hlsl
                o0 = set_viewport bb
                draw = 4, 0
                clear = ps-t100
                """, Encoding.UTF8);

            using var vfs = ModSourceVfs.Open(tempRoot, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tempRoot);
            UnsupportedEffectPruner.Apply(meg);

            var formatted = IniParser.FormatDocument(meg.Documents.Single());
            Assert.Contains("ps-t100 = ResourceImageToRender", formatted, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("run = CustomShaderDraw", formatted, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_SharedExplicitNamespaceAcrossMultipleInis_DoesNotDoubleFlatten()
    {
        var profilesDir = FindRepoProfilesDirectory();
        var shadersDir = FindRepoBundledShadersDirectory();
        var tempRoot = Path.Combine(Path.GetTempPath(), "pb-v4-shared-ns-" + Guid.NewGuid().ToString("N"));
        var srcDir = Path.Combine(tempRoot, "src");
        var outDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(srcDir);

        try
        {
            File.WriteAllBytes(Path.Combine(srcDir, "ellenhairPosition.buf"), new byte[4 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "ellenhairBlend.buf"), new byte[4 * 32]);
            File.WriteAllBytes(Path.Combine(srcDir, "ellenhairTexcoord.buf"), new byte[4 * 24]);
            File.WriteAllBytes(Path.Combine(srcDir, "ellenhairA.ib"), new byte[6 * 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "hairD.dds"), CreateMinimalDdsBytes());

            File.WriteAllText(Path.Combine(srcDir, "Main.ini"), """
                namespace = C:\Mods\SharedWedding\Hero

                [Constants]
                global persist $veil = 1
                global $active = 0

                [TextureOverrideHairBlend]
                hash = e91c93e0
                handling = skip
                vb2 = ResourceHairBlend
                if DRAW_TYPE == 1
                    vb0 = ResourceHairPosition
                    draw = 4, 0
                endif

                [TextureOverrideHairTexcoord]
                hash = a27a8e1a
                vb1 = ResourceHairTexcoord

                [TextureOverrideHairIB]
                hash = d44a8015
                handling = skip

                [TextureOverrideHairA]
                hash = d44a8015
                match_first_index = 0
                ib = ResourceHairAIB
                ps-t3 = ResourceHairD
                if $veil == 1
                    run = CustomShaderTransparencyV
                endif
                drawindexed = auto

                [CustomShaderTransparencyV]
                blend = ADD SRC_ALPHA INV_SRC_ALPHA
                drawindexed = auto

                [ResourceHairPosition]
                type = Buffer
                stride = 40
                filename = ellenhairPosition.buf

                [ResourceHairBlend]
                type = Buffer
                stride = 32
                filename = ellenhairBlend.buf

                [ResourceHairTexcoord]
                type = Buffer
                stride = 24
                filename = ellenhairTexcoord.buf

                [ResourceHairAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = ellenhairA.ib

                [ResourceHairD]
                filename = hairD.dds
                """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(srcDir, "UIBlock.ini"), """
                namespace = C:\Mods\SharedWedding\Hero

                [KeyToggleVeil]
                condition = $active == 1
                key = k
                type = cycle
                $veil = 0, 1
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([profilesDir]);
            var v4 = new V4ConverterService(profileSvc, shadersDir);
            var outZip = Path.Combine(tempRoot, "shared_ns_out.zip");
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(
                    UseSharedCoreFallbackResources: true,
                    EngineVersion: ConverterEngineVersion.V4,
                    EnableProfileAutoLearn: false));

            Assert.True(res.Success, res.Message);
            Assert.NotNull(res.Diagnostics);
            Assert.True(res.Diagnostics!.IsV3PreSkin);
            Assert.Equal(0, res.Diagnostics.ErrorCount);

            ZipFile.ExtractToDirectory(outZip, outDir);
            var portIniPath = Path.Combine(outDir, "port_v2.ini");
            var iniText = File.ReadAllText(portIniPath, Encoding.UTF8);

            Assert.DoesNotContain("ini0_", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ini1_", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("__ns_", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[CustomShader_ns_C_Mods_SharedWedding_Hero_TransparencyV]", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("run = CustomShader_ns_C_Mods_SharedWedding_Hero_TransparencyV", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("$ns_c_mods_sharedwedding_hero_veil", iniText, StringComparison.OrdinalIgnoreCase);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4_LowersDrawType1BonePaletteRewriteCompute_IntoPreSkinBridgeAndRangedSkin()
    {
        var profilesDir = FindRepoProfilesDirectory();
        var shadersDir = FindRepoBundledShadersDirectory();
        var tempRoot = Path.Combine(Path.GetTempPath(), "pbmm-v4-bone-rewrite-" + Guid.NewGuid().ToString("N"));
        var srcDir = Path.Combine(tempRoot, "src");
        var outDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(srcDir);

        try
        {
            const int totalVerts = 128;
            const int pass1Verts = 96;
            const int pass2Verts = 32;

            File.WriteAllBytes(Path.Combine(srcDir, "BodyPosition.buf"), new byte[totalVerts * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyBlend.buf"), new byte[totalVerts * 32]);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyTexcoord.buf"), new byte[totalVerts * 20]);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyA.ib"), new byte[36 * 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "RigData.buf"), new byte[16 * 16]);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyD.dds"), CreateMinimalDdsBytes());

            File.WriteAllText(Path.Combine(srcDir, "bone_rewrite.hlsl"), """
                Buffer<float4> OrigBones : register(t0);
                StructuredBuffer<float4> RigData : register(t1);
                RWBuffer<float4> OutBones : register(u0);

                [numthreads(1, 1, 1)]
                void main(uint3 gtid : SV_GroupThreadID) {
                    uint n = 0;
                    OrigBones.GetDimensions(n);
                    if (n >= 6u) {
                        OutBones[3u] = OrigBones[0u] + RigData[0u] * 0.0f;
                        OutBones[4u] = OrigBones[1u];
                        OutBones[5u] = OrigBones[2u];
                    }
                }
                """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(srcDir, "Mod.ini"), $$"""
                [Constants]
                global $active = 0

                [Present]
                post $active = 0

                [TextureOverrideEldredaBody1Blend]
                hash = 72328ad0
                $active = 1
                handling = skip
                if DRAW_TYPE == 2 || DRAW_TYPE == 4
                    vb1 = ResourceBodyTexcoord
                    vb2 = ResourceBodyBlend
                    checkTextureOverride = ib
                elif DRAW_TYPE == 1
                    ResourceOrigBones = ref vs-t0
                    vb0 = ResourceBodyPosition
                    vb2 = ResourceBodyBlend
                    Draw = {{pass1Verts}}, 0
                    ResourceBonesOut = copy vs-t0
                    run = CustomShaderBoneRewrite
                    vs-t0 = ref ResourceBonesOut unless_null
                    Draw = {{pass2Verts}}, {{pass1Verts}}
                endif
                post vs-t0 = ref ResourceOrigBones unless_null
                post ResourceOrigBones = null

                [TextureOverrideEldredaBody1Texcoord]
                hash = 03f36789
                vb1 = ResourceBodyTexcoord

                [TextureOverrideEldredaBody1VertexLimitRaise]
                hash = 84ee898b
                override_vertex_count = {{totalVerts}}
                override_byte_stride = 40

                [TextureOverrideEldredaBody1]
                hash = 31c1e79c
                match_first_index = 0
                match_index_count = 50724
                handling = skip
                ib = ResourceBodyIB
                ps-t3 = ResourceBodyD
                drawindexed = 36, 0, 0

                [CustomShaderBoneRewrite]
                flags = skip_optimization
                cs = bone_rewrite.hlsl
                vs = null
                ps = null
                cs-t0 = ref ResourceOrigBones
                cs-t1 = ref ResourceRigData
                cs-u0 = ref ResourceBonesOut
                dispatch = 1, 1, 1
                post cs-t0 = null
                post cs-t1 = null
                post cs-u0 = null

                [ResourceOrigBones]

                [ResourceBonesOut]
                bind_flags = shader_resource unordered_access

                [ResourceRigData]
                type = StructuredBuffer
                stride = 16
                filename = RigData.buf

                [ResourceBodyPosition]
                type = Buffer
                stride = 40
                filename = BodyPosition.buf

                [ResourceBodyBlend]
                type = Buffer
                stride = 32
                filename = BodyBlend.buf

                [ResourceBodyTexcoord]
                type = Buffer
                stride = 20
                filename = BodyTexcoord.buf

                [ResourceBodyIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = BodyA.ib

                [ResourceBodyD]
                filename = BodyD.dds
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([profilesDir]);
            var v4 = new V4ConverterService(profileSvc, shadersDir);
            var outZip = Path.Combine(tempRoot, "bone_rewrite_out.zip");
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(
                    UseSharedCoreFallbackResources: true,
                    EngineVersion: ConverterEngineVersion.V4,
                    EnableProfileAutoLearn: false));

            Assert.True(res.Success, res.Message);
            Assert.NotNull(res.Diagnostics);
            Assert.True(res.Diagnostics!.IsV3PreSkin);
            Assert.Equal(0, res.Diagnostics.ErrorCount);

            ZipFile.ExtractToDirectory(outZip, outDir);
            var portIniPath = Path.Combine(outDir, "port_v2.ini");
            var iniText = File.ReadAllText(portIniPath, Encoding.UTF8);

            Assert.Contains("[Resource_Body_Dx11OrigBones]", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[Resource_Body_Dx11BonesOut]", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[Resource_Body_ModPalette]", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[CustomShader_Body_Dx12ToDx11Bones]", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[CustomShader_Body_Dx11ToDx12Palette]", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[CustomShaderBoneRewrite]", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("cs-t0 = Resource_Body_Dx11OrigBones", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("cs-u0 = Resource_Body_Dx11BonesOut", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("x89 = 0", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"y89 = {pass1Verts}", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"x89 = {pass1Verts}", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"y89 = {pass2Verts}", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("run = CustomShader_Body_SkinRange_0", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("run = CustomShader_Body_SkinRange_1", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(Path.Combine(outDir, "shaders", "generic_dx12_palette_to_dx11_bones.cso")));
            Assert.True(File.Exists(Path.Combine(outDir, "shaders", "generic_dx11_bones_to_dx12_palette.cso")));
            Assert.True(File.Exists(Path.Combine(outDir, "shaders", "generic_lbs_skin_range_dx12.cso")));
            Assert.True(File.Exists(Path.Combine(outDir, "shaders", "v4_cs_CustomShaderBoneRewrite.cso")));
            Assert.True(File.Exists(Path.Combine(outDir, "PortMeshes", "RigData.buf")));

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4_EldredaOL_RealMod_LowersSkirtBoneRewriteCompute()
    {
        const string modZip = @"D:\ProjectBunny-Test\待测试mod\mod6\eldredaol_v12_OL.zip";
        if (!File.Exists(modZip)) return;

        var profilesDir = FindRepoProfilesDirectory();
        var shadersDir = FindRepoBundledShadersDirectory();
        var tempRoot = Path.Combine(Path.GetTempPath(), "pbmm-v4-eldreda-real-" + Guid.NewGuid().ToString("N"));
        var outDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var profileSvc = new CharacterProfileService([profilesDir]);
            var v4 = new V4ConverterService(profileSvc, shadersDir);
            var outZip = Path.Combine(tempRoot, "eldreda_out.zip");
            var res = v4.ConvertToDx12Zip(
                modZip,
                outZip,
                new AutoConvertOptions(
                    UseSharedCoreFallbackResources: true,
                    EngineVersion: ConverterEngineVersion.V4,
                    EnableProfileAutoLearn: false));

            Assert.True(res.Success, res.Message);
            ZipFile.ExtractToDirectory(outZip, outDir);
            var iniText = File.ReadAllText(Path.Combine(outDir, "port_v2.ini"), Encoding.UTF8);
            Assert.Contains("[Resource_Body_Dx11OrigBones]", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[CustomShaderEldredaOLSkirtBones]", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("run = CustomShader_Body_SkinRange_1", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(Path.Combine(outDir, "shaders", "generic_dx12_palette_to_dx11_bones.cso")));
            Assert.True(File.Exists(Path.Combine(outDir, "shaders", "generic_dx11_bones_to_dx12_palette.cso")));
            Assert.True(File.Exists(Path.Combine(outDir, "shaders", "generic_lbs_skin_range_dx12.cso")));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4_StudioSlidersPattern_MorphRawBuffer_HoistedRecolor_And_GBufferPrune()
    {
        var profilesDir = FindRepoProfilesDirectory();
        var shadersDir = FindRepoBundledShadersDirectory();
        var tempRoot = Path.Combine(Path.GetTempPath(), "pbmm-v4-studiosliders-" + Guid.NewGuid().ToString("N"));
        var srcDir = Path.Combine(tempRoot, "src");
        var outDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(srcDir);

        try
        {
            const int vertCount = 128;
            File.WriteAllBytes(Path.Combine(srcDir, "BodyPosition.buf"), new byte[vertCount * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyBlend.buf"), new byte[vertCount * 32]);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyTexcoord.buf"), new byte[vertCount * 20]);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyDelta.buf"), new byte[vertCount * 16]);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyA.ib"), new byte[36]);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyDiffuse.dds"), new byte[128]);

            // 1) RWByteAddressBuffer vertex morph CS
            File.WriteAllText(Path.Combine(srcDir, "deform.hlsl"), """
                ByteAddressBuffer Base : register(t50);
                ByteAddressBuffer Delta : register(t51);
                RWByteAddressBuffer Result : register(u5);
                [numthreads(64, 1, 1)]
                void main(uint3 id : SV_DispatchThreadID)
                {
                    if (id.x >= 128) return;
                    uint off = id.x * 40;
                    uint3 p = Base.Load3(off);
                    Result.Store3(off, p);
                }
                """, Encoding.UTF8);

            // 2) RWTexture2D compute texture recolor baker
            File.WriteAllText(Path.Combine(srcDir, "recolor.hlsl"), """
                Texture2D<float4> SrcTex : register(t50);
                RWTexture2D<float4> DstTex : register(u5);
                [numthreads(8, 8, 1)]
                void main(uint3 id : SV_DispatchThreadID)
                {
                    DstTex[id.xy] = SrcTex.Load(int3(id.xy, 0));
                }
                """, Encoding.UTF8);

            // 3) DX11 G-Buffer o3 normal-reading PS post-pass
            File.WriteAllText(Path.Combine(srcDir, "skin_gloss.hlsl"), """
                Texture2D<float4> NormalRT : register(t100);
                float4 main(float4 pos : SV_Position) : SV_Target0
                {
                    return NormalRT.Load(int3(pos.xy, 0));
                }
                """, Encoding.UTF8);

            // Use Eldreda Body hashes from profiles/eldreda.json (known valid profile in repo)
            var profileSvc = new CharacterProfileService([profilesDir]);
            const string vbHash = "72328ad0";
            const string ibHash = "31c1e79c";

            var modIni = $$"""
                [Constants]
                global $morph_on = 1
                global $recolor_on = 1
                global $recolor_source = 0
                global $recolor_w = 0
                global $recolor_h = 0
                post run = CommandListStartupInit

                [CommandListStartupInit]
                $morph_on = 1

                [CustomShaderMorphRaw]
                flags = optimization_level3
                cs = deform.hlsl
                cs-t50 = ResourceBodyPos
                cs-t51 = ResourceBodyDelta
                cs-u5 = ResourceBodyMorphed
                dispatch = 2, 1, 1

                [CommandListBodyDeform]
                run = CustomShaderMorphRaw

                [CustomShaderRecolor]
                flags = optimization_level3
                cs = recolor.hlsl
                ResourceSavedSRV = ref cs-t50
                ResourceSavedUAV = ref cs-u5
                cs-t50 = ref ResourceRecolorSrc
                cs-u5 = ref ResourceRecolorDst
                dispatch = ceil($recolor_w / 8), ceil($recolor_h / 8), 1
                cs-u5 = ref ResourceSavedUAV
                cs-t50 = ref ResourceSavedSRV

                [CommandListRecolorBody]
                if $recolor_on == 1
                    local $source = @Resource\ZZMI\Diffuse
                    if $source != 0
                        if $recolor_source != $source
                            $recolor_w = Resource\ZZMI\Diffuse->width
                            $recolor_h = Resource\ZZMI\Diffuse->height
                            ResourceRecolorOut = copy_desc Resource\ZZMI\Diffuse
                            if @ResourceRecolorOut != 0
                                ResourceRecolorSrc = ref Resource\ZZMI\Diffuse
                                ResourceRecolorDst = ref ResourceRecolorOut
                                run = CustomShaderRecolor
                                ResourceRecolorDst = null
                                ResourceRecolorSrc = null
                                $recolor_source = $source
                            endif
                        endif
                        if $recolor_source == $source
                            Resource\ZZMI\Diffuse = ref ResourceRecolorOut unless_null
                        endif
                    endif
                endif

                [CustomShaderSkinGloss]
                ps = skin_gloss.hlsl
                ps-t100 = ref ResourceNormalCopy
                drawindexed = auto

                [CommandListSkinGloss]
                ResourceNormalCap = ref o3
                ResourceNormalCopy = copy ResourceNormalCap
                run = CustomShaderSkinGloss
                ResourceNormalCopy = null
                ResourceNormalCap = null

                [TextureOverrideBodyVB]
                hash = {{vbHash}}
                if DRAW_TYPE == 8
                    vb0 = ResourceBodyPos
                    vb1 = ResourceBodyTexcoord
                    vb2 = ResourceBodyBlend
                    handling = skip
                    draw = {{vertCount}}, 0
                elif DRAW_TYPE == 1
                    vb0 = ResourceBodyPos
                    if $morph_on == 1
                        run = CommandListBodyDeform
                        vb0 = ResourceBodyMorphed unless_null
                    endif
                    vb2 = ResourceBodyBlend
                    handling = skip
                    draw = {{vertCount}}, 0
                endif

                [TextureOverrideBodyIB]
                hash = {{ibHash}}
                match_first_index = 0
                ib = ResourceBodyIB
                Resource\ZZMI\Diffuse = ref ResourceBodyDiffuse
                run = CommandListRecolorBody
                run = CommandList\ZZMI\SetTextures
                post run = CommandListSkinGloss

                [ResourceBodyPos]
                type = Buffer
                stride = 40
                filename = BodyPosition.buf

                [ResourceBodyBlend]
                type = Buffer
                stride = 32
                filename = BodyBlend.buf

                [ResourceBodyTexcoord]
                type = Buffer
                stride = 20
                filename = BodyTexcoord.buf

                [ResourceBodyDelta]
                type = Buffer
                stride = 16
                filename = BodyDelta.buf

                [ResourceBodyMorphed]
                type = RWByteAddressBuffer
                stride = 40
                array = {{vertCount}}

                [ResourceBodyIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = BodyA.ib

                [ResourceBodyDiffuse]
                filename = BodyDiffuse.dds

                [ResourceRecolorOut]
                [ResourceRecolorSrc]
                [ResourceRecolorDst]
                [ResourceSavedSRV]
                [ResourceSavedUAV]
                [ResourceNormalCap]
                [ResourceNormalCopy]
                """;
            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), modIni, Encoding.UTF8);

            var v4 = new V4ConverterService(profileSvc, shadersDir);
            var outZip = Path.Combine(tempRoot, "studiosliders_out.zip");
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(
                    UseSharedCoreFallbackResources: true,
                    EngineVersion: ConverterEngineVersion.V4,
                    EnableProfileAutoLearn: false));

            Assert.True(res.Success, res.Message);
            Assert.NotNull(res.Diagnostics);
            Assert.Equal(0, res.Diagnostics!.ErrorCount);

            ZipFile.ExtractToDirectory(outZip, outDir);
            var portIniPath = Path.Combine(outDir, "port_v2.ini");
            var iniText = File.ReadAllText(portIniPath, Encoding.UTF8);

            // 1) Raw40 RWByteAddressBuffer morph chain in PreSkin
            Assert.Contains("type = RWByteAddressBuffer", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("generic_lbs_skin_raw40_dx12.cso", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(Path.Combine(outDir, "shaders", "v4_cs_CustomShaderMorphRaw.cso")));

            // 2) DX11 G-Buffer o3 PS pruned
            Assert.DoesNotContain("CustomShaderSkinGloss", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("CommandListSkinGloss", iniText, StringComparison.OrdinalIgnoreCase);

            // 3) 3D-draw Compute RWTexture2D baker split & hoisted to PreSkin + draw-local PB alias shadowed globally
            Assert.Contains("[CommandListRecolorBody_V4Bake]", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("run = CommandListRecolorBody_V4Bake", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[ResourceV4PbBakeShadow_Diffuse]", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ResourceV4TexBakeSrc_CommandListRecolorBody = ref ResourceV4PbBakeShadow_Diffuse", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Resource\\ZZMI\\", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(Path.Combine(outDir, "shaders", "v4_cs_CustomShaderRecolor.cso")));

            // 4) [Constants] post run startup CommandList emitted
            Assert.Contains("[CommandListStartupInit]", iniText, StringComparison.OrdinalIgnoreCase);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4_DracaeneSweater_RealMod_ConvertsCleanlyWithZeroErrors()
    {
        const string modZip = @"D:\ProjectBunny-Test\待测试mod\mod6\sweater_dracaene_fe899.zip";
        if (!File.Exists(modZip)) return;

        var profilesDir = FindRepoProfilesDirectory();
        var shadersDir = FindRepoBundledShadersDirectory();
        var tempRoot = Path.Combine(Path.GetTempPath(), "pbmm-v4-dracaene-real-" + Guid.NewGuid().ToString("N"));
        var outDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var profileSvc = new CharacterProfileService([profilesDir]);
            var v4 = new V4ConverterService(profileSvc, shadersDir);
            var outZip = Path.Combine(tempRoot, "dracaene_out.zip");
            var res = v4.ConvertToDx12Zip(
                modZip,
                outZip,
                new AutoConvertOptions(
                    UseSharedCoreFallbackResources: true,
                    EngineVersion: ConverterEngineVersion.V4,
                    EnableProfileAutoLearn: false));

            Assert.True(res.Success, res.Message);
            Assert.NotNull(res.Diagnostics);
            Assert.Equal(0, res.Diagnostics!.ErrorCount);

            ZipFile.ExtractToDirectory(outZip, outDir);
            var portIniPath = Path.Combine(outDir, "port_v2.ini");
            var iniText = File.ReadAllText(portIniPath, Encoding.UTF8);

            Assert.DoesNotContain("CustomShaderMSSkinGloss", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Resource\\ZZMI\\", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("generic_lbs_skin_raw40_dx12.cso", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("CommandListMSColor_507d7214d3e364bab554669aca09f1e3_V4Bake", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(Path.Combine(outDir, "shaders", "v4_cs_CustomShaderMSColor.cso")));
            Assert.True(File.Exists(Path.Combine(outDir, "shaders", "v4_cs_CustomShaderMSColorWaist.cso")));

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4_InlineComputeTextureBakerIn3dDrawCommandList_Strips3dDrawAndZzmiFromHoistedBake()
    {
        var profilesDir = FindRepoProfilesDirectory();
        var shadersDir = FindRepoBundledShadersDirectory();
        var tempRoot = Path.Combine(Path.GetTempPath(), "pbmm-v4-inline-cs-bake-" + Guid.NewGuid().ToString("N"));
        var srcDir = Path.Combine(tempRoot, "src");
        var outDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(srcDir);

        try
        {
            var profileSvc = new CharacterProfileService([profilesDir]);
            const string dx11Ib = "31c1e79c";
            const string dx11Blend = "2cab3bb8";
            const string dx11Tex = "03f36789";
            const string dx11Draw = "72328ad0";

            const int vertCount = 64;
            File.WriteAllBytes(Path.Combine(srcDir, "BodyPosition.buf"), new byte[vertCount * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyBlend.buf"), new byte[vertCount * 32]);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyTexcoord.buf"), new byte[vertCount * 20]);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyA.ib"), new byte[12]);
            File.WriteAllBytes(Path.Combine(srcDir, "Scrambled.dds"), [0x44, 0x44, 0x53, 0x20, 0x7C, 0x00, 0x00, 0x00]);
            File.WriteAllBytes(Path.Combine(srcDir, "Normal.dds"), [0x44, 0x44, 0x53, 0x20, 0x7C, 0x00, 0x00, 0x00]);

            var csHlsl = """
                Texture2D<float4> tSrc : register(t50);
                RWTexture2D<unorm float4> uDst : register(u4);
                [numthreads(8, 8, 1)]
                void main(uint3 id : SV_DispatchThreadID)
                {
                    uDst[id.xy] = tSrc.Load(int3(id.xy, 0));
                }
                """;
            File.WriteAllText(Path.Combine(srcDir, "unscramble.hlsl"), csHlsl, Encoding.UTF8);

            var modIni = $$"""
                [Constants]
                global $baked = 0
                global $toggle = 1

                [TextureOverrideBodyBlend]
                hash = {{dx11Blend}}
                handling = skip
                vb2 = ResourceBodyBlend
                if DRAW_TYPE == 1
                    vb0 = ResourceBodyPosition
                    draw = {{vertCount}}, 0
                endif

                [TextureOverrideBodyTexcoord]
                hash = {{dx11Tex}}
                vb1 = ResourceBodyTexcoord

                [TextureOverrideBodyDraw]
                hash = {{dx11Draw}}
                override_vertex_count = {{vertCount}}
                override_byte_stride = 40

                [TextureOverrideBodyIB]
                hash = {{dx11Ib}}
                handling = skip

                [TextureOverrideBodyA]
                hash = {{dx11Ib}}
                match_first_index = 0
                run = CommandListBodyDraw

                [CommandListBodyDraw]
                ib = ResourceBodyIB
                if $toggle == 1
                    drawindexed = 3, 0, 0
                endif
                if $baked == 0
                    run = CustomShaderUnscramble
                    $baked = 1
                endif
                Resource\ZZMI\Diffuse = ref ResourceBakedDiffuse
                Resource\ZZMI\NormalMap = ref ResourceNormal
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0
                ResourceSavedVb0 = ref vb0
                vb0 = ref ResourceSavedVb0

                [CustomShaderUnscramble]
                cs = unscramble.hlsl
                ResourceSavedSrv = ref cs-t50
                ResourceSavedUav = ref cs-u4
                cs-t50 = ref ResourceScrambled
                cs-u4 = ResourceBakedDiffuse
                dispatch = 8, 8, 1
                cs-u4 = ref ResourceSavedUav
                cs-t50 = ref ResourceSavedSrv

                [ResourceBodyPosition]
                type = Buffer
                stride = 40
                filename = BodyPosition.buf

                [ResourceBodyBlend]
                type = Buffer
                stride = 32
                filename = BodyBlend.buf

                [ResourceBodyTexcoord]
                type = Buffer
                stride = 20
                filename = BodyTexcoord.buf

                [ResourceBodyIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = BodyA.ib

                [ResourceScrambled]
                filename = Scrambled.dds

                [ResourceNormal]
                filename = Normal.dds

                [ResourceBakedDiffuse]
                type = Texture2D
                width = 64
                height = 64
                mips = 1
                array = 1
                format = DXGI_FORMAT_R8G8B8A8_UNORM
                bind_flags = unordered_access shader_resource

                [ResourceSavedSrv]
                [ResourceSavedUav]
                [ResourceSavedVb0]
                """;
            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), modIni, Encoding.UTF8);

            var v4 = new V4ConverterService(profileSvc, shadersDir);
            var outZip = Path.Combine(tempRoot, "inline_bake_out.zip");
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(
                    UseSharedCoreFallbackResources: true,
                    EngineVersion: ConverterEngineVersion.V4,
                    EnableProfileAutoLearn: false));

            Assert.True(res.Success, res.Message);
            Assert.NotNull(res.Diagnostics);
            Assert.Equal(0, res.Diagnostics!.ErrorCount);

            ZipFile.ExtractToDirectory(outZip, outDir);
            var portIniPath = Path.Combine(outDir, "port_v2.ini");
            var iniText = File.ReadAllText(portIniPath, Encoding.UTF8);

            Assert.True(File.Exists(Path.Combine(outDir, "shaders", "v4_cs_CustomShaderUnscramble.cso")));
            var bakeMatch = System.Text.RegularExpressions.Regex.Match(
                iniText,
                @"(?ms)^\[CommandListBodyDraw_V4Bake\]\r?\n(?<body>.*?)(?=^\[|\z)");
            Assert.True(bakeMatch.Success, "Expected [CommandListBodyDraw_V4Bake] section.");
            var bakeBody = bakeMatch.Groups["body"].Value;
            Assert.Contains("run = CustomShaderUnscramble", bakeBody, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ZZMI", bakeBody, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("SetTextures", bakeBody, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("drawindexed", bakeBody, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ib =", bakeBody, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("vb0", bakeBody, StringComparison.OrdinalIgnoreCase);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V3ScheduleEmitter_PropagatesCrossCommandListTtlDrawArgs_WithoutAutoDrawClobber()
    {
        var ttlHelpers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CommandListMixedDraw" };
        var callerBody = """
            if $Glasses == 0
                $\TTL\_1 = 432
                $\TTL\_2 = 1051668
                ResourceMixedMask = ref ResourceLensMask
                run = CommandListMixedDraw
            endif
            """;
        var helperBody = """
            ResourcePrevMask = ref Resource\TTL\TransparencyTex
            Resource\TTL\TransparencyTex = ref ResourceMixedMask
            $\TTL\_3 = 0
            $\TTL\alpha = 1
            run = CommandList\TTL\Component
            """;

        var callerOut = V3ScheduleEmitter.TranslateDrawBody(
            callerBody,
            slotMap: null,
            drawRemap: null,
            referencedResources: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            useSharedCoreFallbackResources: true,
            ttlDrawingHelpers: ttlHelpers);

        var helperOut = V3ScheduleEmitter.TranslateDrawBody(
            helperBody,
            slotMap: null,
            drawRemap: null,
            referencedResources: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            useSharedCoreFallbackResources: true);

        Assert.Contains(@"$\PB\ttl_count = 432", callerOut);
        Assert.Contains(@"$\PB\ttl_start = 1051668", callerOut);
        Assert.Contains(@"$\PB\ttl_auto = 0", callerOut);
        Assert.Contains(@"ResourcePrevMask = ref Resource\PB\TTLMaskTex", helperOut);
        Assert.Contains(@"if $\PB\ttl_count <= 0", helperOut);
        Assert.Contains(@"run = CommandList\PB\TTLDraw", helperOut);
    }

    [Fact]
    public void V4_CbvPatchComputeShader_PreservesCbCaptureDispatchCopyRestoreAndAlignsDx12SizeBuckets()
    {
        var profilesDir = FindRepoProfilesDirectory();
        var shadersDir = FindRepoBundledShadersDirectory();
        var tempRoot = Path.Combine(Path.GetTempPath(), "pbmm-v4-cbv-patch-" + Guid.NewGuid().ToString("N"));
        var srcDir = Path.Combine(tempRoot, "src");
        var outDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(srcDir);

        try
        {
            var profileSvc = new CharacterProfileService([profilesDir]);
            const string dx11Ib = "31c1e79c";
            const string dx11Blend = "2cab3bb8";
            const string dx11Tex = "03f36789";
            const string dx11Draw = "72328ad0";

            const int vertCount = 64;
            File.WriteAllBytes(Path.Combine(srcDir, "BodyPosition.buf"), new byte[vertCount * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyBlend.buf"), new byte[vertCount * 32]);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyTexcoord.buf"), new byte[vertCount * 20]);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyA.ib"), new byte[12]);
            File.WriteAllBytes(Path.Combine(srcDir, "Diffuse.dds"), [0x44, 0x44, 0x53, 0x20, 0x7C, 0x00, 0x00, 0x00]);
            File.WriteAllBytes(Path.Combine(srcDir, "Normal.dds"), [0x44, 0x44, 0x53, 0x20, 0x7C, 0x00, 0x00, 0x00]);

            var patch132Hlsl = """
                cbuffer OriginalCB : register(b13)
                {
                    float4 originalRows[132];
                };
                RWBuffer<float4> patchedCB : register(u0);
                [numthreads(64, 1, 1)]
                void main(uint3 tid : SV_DispatchThreadID)
                {
                    uint idx = tid.x;
                    if (idx >= 132) return;
                    float4 val = originalRows[idx];
                    if (idx == 1) val = float4(1.0, 1.0, 1.0, 0.10);
                    patchedCB[idx] = val;
                }
                """;
            var patch133Hlsl = """
                cbuffer OriginalCB : register(b13)
                {
                    float4 originalRows[133];
                };
                RWBuffer<float4> patchedCB : register(u0);
                [numthreads(64, 1, 1)]
                void main(uint3 tid : SV_DispatchThreadID)
                {
                    uint idx = tid.x;
                    if (idx >= 133) return;
                    float4 val = originalRows[idx];
                    if (idx == 1) val = float4(1.0, 1.0, 1.0, 0.10);
                    patchedCB[idx] = val;
                }
                """;
            File.WriteAllText(Path.Combine(srcDir, "patch132.hlsl"), patch132Hlsl, Encoding.UTF8);
            File.WriteAllText(Path.Combine(srcDir, "patch133.hlsl"), patch133Hlsl, Encoding.UTF8);

            var modIni = $$"""
                [Constants]
                global $active = 1

                [TextureOverrideBodyBlend]
                hash = {{dx11Blend}}
                handling = skip
                vb2 = ResourceBodyBlend
                if DRAW_TYPE == 1
                    vb0 = ResourceBodyPosition
                    draw = {{vertCount}}, 0
                endif

                [TextureOverrideBodyTexcoord]
                hash = {{dx11Tex}}
                vb1 = ResourceBodyTexcoord

                [TextureOverrideBodyDraw]
                hash = {{dx11Draw}}
                override_vertex_count = {{vertCount}}
                override_byte_stride = 40

                [TextureOverrideBodyIB]
                hash = {{dx11Ib}}
                handling = skip

                [TextureOverrideBodyA]
                hash = {{dx11Ib}}
                match_first_index = 0
                run = CommandListBodyDraw

                [CommandListBodyDraw]
                ib = ResourceBodyIB
                Resource\ZZMI\Diffuse = ref ResourceDiffuse
                Resource\ZZMI\NormalMap = ref ResourceNormal
                run = CommandList\ZZMI\SetTextures
                ResourceSavedCb3 = ref ps-cb3
                if ResourceSavedCb3->Size == 2112
                    run = CustomShaderPatch132
                    ps-cb3 = copy ResourceOut132
                    drawindexed = 3, 0, 0
                    ps-cb3 = ref ResourceSavedCb3
                elif ResourceSavedCb3->Size == 2128
                    run = CustomShaderPatch133
                    ps-cb3 = copy ResourceOut133
                    drawindexed = 3, 0, 0
                    ps-cb3 = ref ResourceSavedCb3
                else
                    drawindexed = 3, 0, 0
                endif

                [CustomShaderPatch132]
                cs = patch132.hlsl
                ResourceSavedCsCb = ref cs-cb13
                ResourceSavedCsUav = ref cs-u0
                cs-cb13 = ref ResourceSavedCb3
                cs-u0 = ResourceOut132
                dispatch = 3, 1, 1
                cs-u0 = ref ResourceSavedCsUav
                cs-cb13 = ref ResourceSavedCsCb

                [CustomShaderPatch133]
                cs = patch133.hlsl
                ResourceSavedCsCb = ref cs-cb13
                ResourceSavedCsUav = ref cs-u0
                cs-cb13 = ref ResourceSavedCb3
                cs-u0 = ResourceOut133
                dispatch = 3, 1, 1
                cs-u0 = ref ResourceSavedCsUav
                cs-cb13 = ref ResourceSavedCsCb

                [ResourceBodyPosition]
                type = Buffer
                stride = 40
                filename = BodyPosition.buf

                [ResourceBodyBlend]
                type = Buffer
                stride = 32
                filename = BodyBlend.buf

                [ResourceBodyTexcoord]
                type = Buffer
                stride = 20
                filename = BodyTexcoord.buf

                [ResourceBodyIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = BodyA.ib

                [ResourceDiffuse]
                filename = Diffuse.dds

                [ResourceNormal]
                filename = Normal.dds

                [ResourceOut132]
                type = Buffer
                format = R32G32B32A32_FLOAT
                array = 132
                bind_flags = unordered_access

                [ResourceOut133]
                type = Buffer
                format = R32G32B32A32_FLOAT
                array = 133
                bind_flags = unordered_access

                [ResourceSavedCb3]
                [ResourceSavedCsCb]
                [ResourceSavedCsUav]
                """;
            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), modIni, Encoding.UTF8);

            var v4 = new V4ConverterService(profileSvc, shadersDir);
            var outZip = Path.Combine(tempRoot, "cbv_patch_out.zip");
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(
                    UseSharedCoreFallbackResources: true,
                    EngineVersion: ConverterEngineVersion.V4,
                    EnableProfileAutoLearn: false));

            Assert.True(res.Success, res.Message);
            Assert.NotNull(res.Diagnostics);
            Assert.Equal(0, res.Diagnostics!.ErrorCount);

            ZipFile.ExtractToDirectory(outZip, outDir);
            var portIniPath = Path.Combine(outDir, "port_v2.ini");
            var iniText = File.ReadAllText(portIniPath, Encoding.UTF8);

            Assert.True(File.Exists(Path.Combine(outDir, "shaders", "v4_cs_CustomShaderPatch132.cso")));
            Assert.True(File.Exists(Path.Combine(outDir, "shaders", "v4_cs_CustomShaderPatch133.cso")));

            Assert.Contains("ResourceSavedCb3 = ref ps-cb3", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("if ResourceSavedCb3->size == 2112", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("elif (ResourceSavedCb3->size == 2128 || ResourceSavedCb3->size == 2304)", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("|| ResourceSavedCb3->size == 2304) || ResourceSavedCb3->size == 2304", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("array = 144", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("array = 132", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("array = 133", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("run = CustomShaderPatch132", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("run = CustomShaderPatch133", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ps-cb3 = copy ResourceOut132", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ps-cb3 = copy ResourceOut133", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ps-cb3 = ref ResourceSavedCb3", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(@"cs = shaders\v4_cs_CustomShaderPatch132.cso", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(@"cs = shaders\v4_cs_CustomShaderPatch133.cso", iniText, StringComparison.OrdinalIgnoreCase);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4_LindverneSkinToggle_RealMod_ConvertsCleanlyWithZeroErrors()
    {
        const string modPath = @"D:\ProjectBunny-Test\PendingMods\Lindverne\lindverneskintoggle og foresta\lindverneskintoggle_og_foresta_cf170.zip";
        if (!File.Exists(modPath))
        {
            return;
        }

        var profilesDir = FindRepoProfilesDirectory();
        var shadersDir = FindRepoBundledShadersDirectory();
        var profileSvc = new CharacterProfileService([profilesDir]);
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pbmm_v4_lindverne_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var outZip = Path.Combine(tempRoot, "lindverne_dx12.zip");
            var v4 = new V4ConverterService(profileSvc, shadersDir);
            var res = v4.ConvertToDx12Zip(
                modPath,
                outZip,
                new AutoConvertOptions(UseSharedCoreFallbackResources: true, EnableProfileAutoLearn: false));

            Assert.True(res.Success, res.Message);
            Assert.NotNull(res.Diagnostics);
            Assert.Equal(0, res.Diagnostics!.ErrorCount);
            Assert.Equal(0, res.Diagnostics.WarningCount);
            Assert.True(res.Diagnostics.IsV3PreSkin);
            Assert.Equal("lindverne", res.MatchedSkin?.CharacterId);
            Assert.Equal("晴夜闲游", res.MatchedSkin?.SkinId);

            using var zip = System.IO.Compression.ZipFile.OpenRead(outZip);
            var portIniEntry = zip.Entries.First(e => e.FullName.EndsWith("port_v2.ini", StringComparison.OrdinalIgnoreCase));
            using var sr = new StreamReader(portIniEntry.Open(), Encoding.UTF8);
            var ini = sr.ReadToEnd();

            Assert.Contains("[CustomShader_Body_Skin_Stream]", ini, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[CustomShader_V4_Body_U32ToBlend32]", ini, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("generic_u32_to_blend32_dx12.cso", ini, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("generic_lbs_skin_raw40_dx12.cso", ini, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("run = CustomShaderq20958dfef864", ini, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("run = CustomShaderqc2831c3bf60b", ini, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("run = CustomShaderq2d8d0c94335a", ini, StringComparison.OrdinalIgnoreCase);

            // Dirty-cached LVD1/LVD2 working buffers must remain persistent (never transient command_list scope).
            foreach (var cachedRes in new[] { "Resourceq3faefc572b1e", "Resourceq58880a9953d1" })
            {
                var m = System.Text.RegularExpressions.Regex.Match(
                    ini,
                    $@"^\[{cachedRes}\]\r?\n(?<body>.*?)(?=^\[|\z)",
                    System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.Singleline);
                Assert.True(m.Success, $"Missing [{cachedRes}]");
                Assert.DoesNotContain("compute_scope", m.Groups["body"].Value, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4_3dDrawPsUavStripped_And_Draw2dNonT100RegisterPreserved()
    {
        var profilesDir = FindRepoProfilesDirectory();
        var shadersDir = FindRepoBundledShadersDirectory();
        var tempRoot = Path.Combine(Path.GetTempPath(), "pbmm-v4-psu-draw2d-" + Guid.NewGuid().ToString("N"));
        var srcDir = Path.Combine(tempRoot, "src");
        var outDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(srcDir);

        try
        {
            var profileSvc = new CharacterProfileService([profilesDir]);
            const string dx11Ib = "31c1e79c";
            const string dx11Blend = "2cab3bb8";
            const string dx11Tex = "03f36789";
            const string dx11Draw = "72328ad0";
            const int vertCount = 64;

            File.WriteAllBytes(Path.Combine(srcDir, "BodyPosition.buf"), new byte[vertCount * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyBlend.buf"), new byte[vertCount * 32]);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyTexcoord.buf"), new byte[vertCount * 20]);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyA.ib"), new byte[12]);
            File.WriteAllBytes(Path.Combine(srcDir, "Diffuse.dds"), [0x44, 0x44, 0x53, 0x20, 0x7C, 0x00, 0x00, 0x00]);
            File.WriteAllBytes(Path.Combine(srcDir, "Normal.dds"), [0x44, 0x44, 0x53, 0x20, 0x7C, 0x00, 0x00, 0x00]);
            File.WriteAllBytes(Path.Combine(srcDir, "Help.dds"), [0x44, 0x44, 0x53, 0x20, 0x7C, 0x00, 0x00, 0x00]);

            const string draw2dHlsl = """
                Texture1D<float4> IniParams : register(t120);
                struct vs2ps { float4 pos : SV_Position0; float2 uv : TEXCOORD1; };
                #ifdef VERTEX_SHADER
                void main(out vs2ps output, uint vertex : SV_VertexID) {
                    output.pos = float4(0, 0, 0, 1);
                    output.uv = float2(0, 0);
                }
                #endif
                #ifdef PIXEL_SHADER
                Texture2D<float4> tex : register(t127);
                void main(vs2ps input, out float4 result : SV_Target0) {
                    uint w, h;
                    tex.GetDimensions(w, h);
                    if (!w || !h) discard;
                    result = tex.Load(int3(0, 0, 0));
                }
                #endif
                """;
            File.WriteAllText(Path.Combine(srcDir, "Draw_2D.hlsl"), draw2dHlsl, Encoding.UTF8);

            var modIni = $$"""
                [Constants]
                global $active = 0
                global $help = 0

                [KeyHelp]
                condition = $active == 1
                key = h
                type = cycle
                $help = 0,1

                [Present]
                post $active = 0
                if $help == 1 && $active == 1
                    ps-t127 = ResourceHelpImage
                    run = CustomShaderDraw
                endif

                [CustomShaderDraw]
                vs = Draw_2D.hlsl
                ps = Draw_2D.hlsl
                x87 = 0.5
                y87 = 0.5
                z87 = 0.25
                w87 = 0.25
                blend = ADD SRC_ALPHA INV_SRC_ALPHA
                cull = none
                topology = triangle_strip
                o0 = set_viewport bb
                draw = 4, 0
                clear = ps-t127

                [TextureOverrideBodyBlend]
                hash = {{dx11Blend}}
                handling = skip
                vb2 = ResourceBodyBlend
                if DRAW_TYPE == 1
                    vb0 = ResourceBodyPosition
                    draw = {{vertCount}}, 0
                endif

                [TextureOverrideBodyTexcoord]
                hash = {{dx11Tex}}
                vb1 = ResourceBodyTexcoord

                [TextureOverrideBodyDraw]
                hash = {{dx11Draw}}
                override_vertex_count = {{vertCount}}
                override_byte_stride = 40

                [TextureOverrideBodyIB]
                hash = {{dx11Ib}}
                handling = skip

                [TextureOverrideBodyA]
                hash = {{dx11Ib}}
                match_first_index = 0
                $active = 1
                ib = ResourceBodyIB
                ps-u4 = ResourceEngineRGB
                Resource\ZZMI\Diffuse = ref ResourceDiffuse
                Resource\ZZMI\NormalMap = ref ResourceNormal
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0

                [ResourceBodyPosition]
                type = Buffer
                stride = 40
                filename = BodyPosition.buf

                [ResourceBodyBlend]
                type = Buffer
                stride = 32
                filename = BodyBlend.buf

                [ResourceBodyTexcoord]
                type = Buffer
                stride = 20
                filename = BodyTexcoord.buf

                [ResourceBodyIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = BodyA.ib

                [ResourceDiffuse]
                filename = Diffuse.dds

                [ResourceNormal]
                filename = Normal.dds

                [ResourceHelpImage]
                filename = Help.dds
                """;
            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), modIni, Encoding.UTF8);

            var outZip = Path.Combine(tempRoot, "out-v4.zip");
            var v4 = new V4ConverterService(profileSvc, shadersDir);
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(
                    UseSharedCoreFallbackResources: true,
                    EngineVersion: ConverterEngineVersion.V4,
                    EnableProfileAutoLearn: false));

            Assert.True(res.Success, res.Message);
            Assert.NotNull(res.Diagnostics);
            Assert.Equal(0, res.Diagnostics!.ErrorCount);

            ZipFile.ExtractToDirectory(outZip, outDir);
            var portIniPath = Path.Combine(outDir, "port_v2.ini");
            var iniText = File.ReadAllText(portIniPath, Encoding.UTF8);

            Assert.DoesNotContain("ps-u4", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ResourceEngineRGB", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("generic_draw_2d_dx12.hlsl", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(@"shaders\pb_ui_1_draw_2d.hlsl", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ps-t127 = ResourceHelpImage", iniText, StringComparison.OrdinalIgnoreCase);

            var emittedUiShader = Path.Combine(outDir, "shaders", "pb_ui_1_draw_2d.hlsl");
            Assert.True(File.Exists(emittedUiShader));
            Assert.Contains("register(t127)", File.ReadAllText(emittedUiShader, Encoding.UTF8), StringComparison.OrdinalIgnoreCase);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4_MultiPartSkeletonAssembly_EndToEnd_GenericBarrierAndMergedBoneCeiling()
    {
        var profilesDir = FindRepoProfilesDirectory();
        var shadersDir = FindRepoBundledShadersDirectory();
        var tempRoot = Path.Combine(Path.GetTempPath(), "pbmm-v4-mp-skel-" + Guid.NewGuid().ToString("N"));
        var srcDir = Path.Combine(tempRoot, "src");
        var outDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(srcDir);

        try
        {
            var profileSvc = new CharacterProfileService([profilesDir]);
            // Dynamically select any real skin with >= 2 PreSkin parts having KnownDx11Hashes + KnownDx11VbHashes (zero hardcoding).
            CharacterSkinProfile? chosenSkin = null;
            List<CharacterPartProfile>? chosenParts = null;
            foreach (var prof in profileSvc.LoadAllProfiles())
            {
                foreach (var skin in prof.Skins)
                {
                    var candidates = skin.Parts
                        .Where(p => p.PreSkin?.BoneCount >= 10
                                    && p.KnownDx11Hashes is { Count: > 0 }
                                    && p.KnownDx11VbHashes is { Count: > 0 })
                        .GroupBy(p => p.KnownDx11Hashes![0], StringComparer.OrdinalIgnoreCase)
                        .Select(g => g.First())
                        .ToList();
                    if (candidates.Count >= 2
                        && !string.Equals(candidates[0].KnownDx11VbHashes![0], candidates[1].KnownDx11VbHashes![0], StringComparison.OrdinalIgnoreCase))
                    {
                        chosenSkin = skin;
                        chosenParts = [candidates[0], candidates[1]];
                        break;
                    }
                }
                if (chosenSkin is not null) break;
            }

            Assert.NotNull(chosenSkin);
            Assert.NotNull(chosenParts);
            var partA = chosenParts![0];
            var partB = chosenParts[1];
            var ibHashA = partA.KnownDx11Hashes![0];
            var vbHashA = partA.KnownDx11VbHashes![0];
            var ibHashB = partB.KnownDx11Hashes![0];
            var vbHashB = partB.KnownDx11VbHashes![0];
            var boneA = partA.PreSkin!.BoneCount!.Value;
            var boneB = partB.PreSkin!.BoneCount!.Value;
            var totalBones = boneA + boneB;
            var rowsA = boneA * 3;
            var totalRows = totalBones * 3;
            const int vertCount = 64;

            // Build Blend buffers where partA intentionally uses cross-part bone indices (> boneA, < totalBones).
            var crossBoneLow = boneA + Math.Min(5, boneB - 1);
            var crossBoneHigh = totalBones - 1;
            var blendA = new byte[vertCount * 32];
            var blendB = new byte[vertCount * 32];
            for (var v = 0; v < vertCount; v++)
            {
                var off = v * 32;
                BitConverter.TryWriteBytes(blendA.AsSpan(off + 0, 4), 0.6f);
                BitConverter.TryWriteBytes(blendA.AsSpan(off + 4, 4), 0.4f);
                BitConverter.TryWriteBytes(blendA.AsSpan(off + 16, 4), (uint)crossBoneLow);
                BitConverter.TryWriteBytes(blendA.AsSpan(off + 20, 4), (uint)crossBoneHigh);

                BitConverter.TryWriteBytes(blendB.AsSpan(off + 0, 4), 0.5f);
                BitConverter.TryWriteBytes(blendB.AsSpan(off + 4, 4), 0.5f);
                BitConverter.TryWriteBytes(blendB.AsSpan(off + 16, 4), 0u);
                BitConverter.TryWriteBytes(blendB.AsSpan(off + 20, 4), (uint)(boneA + 1));
            }

            File.WriteAllBytes(Path.Combine(srcDir, "AlphaPos.buf"), new byte[vertCount * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "AlphaBlend.buf"), blendA);
            File.WriteAllBytes(Path.Combine(srcDir, "AlphaTex.buf"), new byte[vertCount * 20]);
            File.WriteAllBytes(Path.Combine(srcDir, "Alpha.ib"), new byte[12]);

            File.WriteAllBytes(Path.Combine(srcDir, "BetaPos.buf"), new byte[vertCount * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "BetaBlend.buf"), blendB);
            File.WriteAllBytes(Path.Combine(srcDir, "BetaTex.buf"), new byte[vertCount * 20]);
            File.WriteAllBytes(Path.Combine(srcDir, "Beta.ib"), new byte[12]);

            File.WriteAllBytes(Path.Combine(srcDir, "Diff.dds"), [0x44, 0x44, 0x53, 0x20, 0x7C, 0x00, 0x00, 0x00]);

            var concatHlsl = $$"""
                Buffer<float4> t0 : register(t0);
                Buffer<float4> t1 : register(t1);
                RWBuffer<float4> u0 : register(u0);
                [numthreads(64, 1, 1)]
                void main(uint3 tid : SV_DispatchThreadID)
                {
                    uint id = tid.x;
                    if (id < {{rowsA}}u) { u0[id] = t0[id]; return; }
                    if (id < {{totalRows}}u) { u0[id] = t1[id - {{rowsA}}u]; return; }
                }
                """;
            File.WriteAllText(Path.Combine(srcDir, "concat_bones.hlsl"), concatHlsl, Encoding.UTF8);

            const string mergedLbsHlsl = """
                ByteAddressBuffer srcPos : register(t0);
                ByteAddressBuffer srcBlend : register(t1);
                Buffer<float4> mergedBones : register(t2);
                RWBuffer<float> dstPos : register(u0);
                [numthreads(64, 1, 1)]
                void main(uint3 tid : SV_DispatchThreadID)
                {
                    uint v = tid.x;
                    if (v >= 64u) return;
                    float3 p = asfloat(srcPos.Load3(v * 40u));
                    uint4 bi = srcBlend.Load4(v * 32u + 16u);
                    float4 bw = asfloat(srcBlend.Load4(v * 32u));
                    float4 r0 = mergedBones[bi.x * 3u];
                    float3 outP = p * bw.x + r0.xyz * bw.y;
                    dstPos[v * 10u + 0u] = outP.x;
                    dstPos[v * 10u + 1u] = outP.y;
                    dstPos[v * 10u + 2u] = outP.z;
                }
                """;
            File.WriteAllText(Path.Combine(srcDir, "merged_lbs.hlsl"), mergedLbsHlsl, Encoding.UTF8);

            var modIni = $$"""
                [Constants]
                global $active = 0

                [Present]
                post $active = 0

                [ResourceCapturedBonesA]
                [ResourceCapturedBonesB]

                [ResourceCombinedBones]
                type = RWBuffer
                format = R32G32B32A32_FLOAT
                array = {{totalRows}}

                [ResourceSkinnedOutA]
                type = RWBuffer
                format = R32_FLOAT
                array = {{vertCount * 10}}

                [ResourceSkinnedOutB]
                type = RWBuffer
                format = R32_FLOAT
                array = {{vertCount * 10}}

                [CustomShaderConcatPalette]
                cs = concat_bones.hlsl
                cs-t0 = ResourceCapturedBonesA
                cs-t1 = ResourceCapturedBonesB
                cs-u0 = ResourceCombinedBones
                Dispatch = {{(totalRows + 63) / 64}}, 1, 1
                cs-t0 = null
                cs-t1 = null
                cs-u0 = null

                [CustomShaderMergedLbsAlpha]
                cs = merged_lbs.hlsl
                cs-t0 = ResourceAlphaPos
                cs-t1 = ResourceAlphaBlend
                cs-t2 = ResourceCombinedBones
                cs-u0 = ResourceSkinnedOutA
                Dispatch = 1, 1, 1
                cs-u0 = null

                [CustomShaderMergedLbsBeta]
                cs = merged_lbs.hlsl
                cs-t0 = ResourceBetaPos
                cs-t1 = ResourceBetaBlend
                cs-t2 = ResourceCombinedBones
                cs-u0 = ResourceSkinnedOutB
                Dispatch = 1, 1, 1
                cs-u0 = null

                [TextureOverrideAlphaBlend]
                hash = {{vbHashA}}
                handling = skip
                vb2 = ResourceAlphaBlend
                ResourceCapturedBonesA = copy vs-t0
                if DRAW_TYPE == 1
                    run = CustomShaderConcatPalette
                    run = CustomShaderMergedLbsAlpha
                endif

                [TextureOverrideAlphaTex]
                hash = aaaa1111
                vb1 = ResourceAlphaTex

                [TextureOverrideAlphaDraw]
                hash = aaaa2222
                vb0 = ResourceSkinnedOutA
                override_vertex_count = {{vertCount}}
                override_byte_stride = 40

                [TextureOverrideAlphaIB]
                hash = {{ibHashA}}
                handling = skip

                [TextureOverrideAlphaSub]
                hash = {{ibHashA}}
                match_first_index = 0
                $active = 1
                ib = ResourceAlphaIB
                Resource\ZZMI\Diffuse = ref ResourceDiff
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0

                [TextureOverrideBetaBlend]
                hash = {{vbHashB}}
                handling = skip
                vb2 = ResourceBetaBlend
                ResourceCapturedBonesB = copy vs-t0
                if DRAW_TYPE == 1
                    run = CustomShaderConcatPalette
                    run = CustomShaderMergedLbsBeta
                endif

                [TextureOverrideBetaTex]
                hash = bbbb1111
                vb1 = ResourceBetaTex

                [TextureOverrideBetaDraw]
                hash = bbbb2222
                vb0 = ResourceSkinnedOutB
                override_vertex_count = {{vertCount}}
                override_byte_stride = 40

                [TextureOverrideBetaIB]
                hash = {{ibHashB}}
                handling = skip

                [TextureOverrideBetaSub]
                hash = {{ibHashB}}
                match_first_index = 0
                $active = 1
                ib = ResourceBetaIB
                Resource\ZZMI\Diffuse = ref ResourceDiff
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0

                [ResourceAlphaPos]
                type = Buffer
                stride = 40
                filename = AlphaPos.buf

                [ResourceAlphaBlend]
                type = Buffer
                stride = 32
                filename = AlphaBlend.buf

                [ResourceAlphaTex]
                type = Buffer
                stride = 20
                filename = AlphaTex.buf

                [ResourceAlphaIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = Alpha.ib

                [ResourceBetaPos]
                type = Buffer
                stride = 40
                filename = BetaPos.buf

                [ResourceBetaBlend]
                type = Buffer
                stride = 32
                filename = BetaBlend.buf

                [ResourceBetaTex]
                type = Buffer
                stride = 20
                filename = BetaTex.buf

                [ResourceBetaIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = Beta.ib

                [ResourceDiff]
                filename = Diff.dds
                """;
            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), modIni, Encoding.UTF8);

            var outZip = Path.Combine(tempRoot, "out-mp-skel.zip");
            var v4 = new V4ConverterService(profileSvc, shadersDir);
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(
                    UseSharedCoreFallbackResources: true,
                    EngineVersion: ConverterEngineVersion.V4,
                    EnableProfileAutoLearn: false));

            Assert.True(res.Success, res.Message);
            Assert.NotNull(res.Diagnostics);
            Assert.Equal(0, res.Diagnostics!.ErrorCount);

            ZipFile.ExtractToDirectory(outZip, outDir);
            var portIniPath = Path.Combine(outDir, "port_v2.ini");
            var ini = File.ReadAllText(portIniPath, Encoding.UTF8);

            // Verify merged palette, command-list-scoped merged buffers, barrier without $v4_sa0_done
            // or cross-part skinning, globals, and rewired Skin shaders.
            Assert.Contains("[Resource_V4_sa0_MergedDx12Palette]", ini, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"array = {totalBones}", ini, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[CustomShader_V4_sa0_Assemble]", ini, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[CustomShader_V4_sa0_Dx11ToDx12]", ini, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[CommandList_V4_SkelBarrier_sa0]", ini, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("global $v4_sa0_cap_0 = 0", ini, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("global $v4_sa0_ever_ready = 0", ini, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("$v4_sa0_done", ini, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("cs-t2 = Resource_V4_sa0_MergedDx12Palette", ini, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(Path.Combine(outDir, "shaders", "v4_cs_sa0_assemble.cso")));
            Assert.True(File.Exists(Path.Combine(outDir, "shaders", "generic_dx12_palette_to_dx11_bones.cso")));
            Assert.True(File.Exists(Path.Combine(outDir, "shaders", "generic_dx11_bones_to_dx12_palette.cso")));

            foreach (var mergedRes in new[] { "Resource_V4_sa0_MergedDx11Bones", "Resource_V4_sa0_MergedDx12Palette" })
            {
                var mergedMatch = System.Text.RegularExpressions.Regex.Match(
                    ini,
                    $@"^\[{System.Text.RegularExpressions.Regex.Escape(mergedRes)}\]\r?\n(?<body>.*?)(?=^\[|\z)",
                    System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.Singleline);
                Assert.True(mergedMatch.Success, $"Missing [{mergedRes}]");
                Assert.Contains("compute_scope = command_list", mergedMatch.Groups["body"].Value, StringComparison.OrdinalIgnoreCase);
            }

            var barrierMatch = System.Text.RegularExpressions.Regex.Match(
                ini,
                @"^\[CommandList_V4_SkelBarrier_sa0\]\r?\n(?<body>.*?)(?=^\[|\z)",
                System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.Singleline);
            Assert.True(barrierMatch.Success, "Missing [CommandList_V4_SkelBarrier_sa0]");
            Assert.Contains("run = CustomShader_V4_sa0_Assemble", barrierMatch.Groups["body"].Value, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("run = CustomShader_V4_sa0_Dx11ToDx12", barrierMatch.Groups["body"].Value, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("_Skin", barrierMatch.Groups["body"].Value, StringComparison.OrdinalIgnoreCase);

            // Verify SkinnedOut buffers for merged-skeleton parts are persistent (never compute_scope = command_list).
            foreach (var partId in new[] { partA.PartId, partB.PartId })
            {
                var skinnedMatch = System.Text.RegularExpressions.Regex.Match(
                    ini,
                    $@"^\[Resource_{System.Text.RegularExpressions.Regex.Escape(partId)}_SkinnedOut\]\r?\n(?<body>.*?)(?=^\[|\z)",
                    System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.Singleline);
                Assert.True(skinnedMatch.Success, $"Missing [Resource_{partId}_SkinnedOut]");
                Assert.DoesNotContain("compute_scope", skinnedMatch.Groups["body"].Value, StringComparison.OrdinalIgnoreCase);
            }

            // Verify AlphaBlend.buf preserved cross-part bone indices without sanitization zeroing.
            var exportedAlphaBlend = Path.Combine(outDir, "PortMeshes", "AlphaBlend.buf");
            Assert.True(File.Exists(exportedAlphaBlend));
            var outBytes = File.ReadAllBytes(exportedAlphaBlend);
            var outIdx0 = BitConverter.ToUInt32(outBytes, 16);
            var outIdx1 = BitConverter.ToUInt32(outBytes, 20);
            Assert.Equal((uint)crossBoneLow, outIdx0);
            Assert.Equal((uint)crossBoneHigh, outIdx1);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4_FixedPointDeadConsumerCascadePruning_PrunesTransitiveConsumersAndPreservesSelfFeedback()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "pbmm-v4-cascade-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            File.WriteAllText(Path.Combine(tempRoot, "probe_gs.hlsl"), """
                [maxvertexcount(3)]
                void main(triangle float4 inp[3] : SV_Position, inout TriangleStream<float4> stream) {}
                """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(tempRoot, "consumer1.hlsl"), """
                Texture2D<float4> src : register(t0);
                RWTexture2D<float4> dst : register(u0);
                [numthreads(1,1,1)]
                void main(uint3 tid : SV_DispatchThreadID) { dst[tid.xy] = src.Load(int3(tid.xy, 0)); }
                """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(tempRoot, "consumer2.hlsl"), """
                Texture2D<float4> src : register(t0);
                RWTexture2D<float4> dst : register(u0);
                [numthreads(1,1,1)]
                void main(uint3 tid : SV_DispatchThreadID) { dst[tid.xy] = src.Load(int3(tid.xy, 0)) * 2.0; }
                """, Encoding.UTF8);

            File.WriteAllBytes(Path.Combine(tempRoot, "self_seed.buf"), new byte[64]);
            File.WriteAllText(Path.Combine(tempRoot, "self_feedback.hlsl"), """
                Buffer<float4> seed : register(t0);
                RWBuffer<float4> state : register(u0);
                [numthreads(1,1,1)]
                void main(uint3 tid : SV_DispatchThreadID) { state[tid.x] = state[tid.x] + seed[tid.x]; }
                """, Encoding.UTF8);

            const string modIni = """
                [ResourceUavStage0]
                type = RWTexture2D
                format = R32G32B32A32_FLOAT
                width = 4
                height = 4

                [ResourceUavStage1]
                type = RWTexture2D
                format = R32G32B32A32_FLOAT
                width = 4
                height = 4

                [ResourceUavStage2]
                type = RWTexture2D
                format = R32G32B32A32_FLOAT
                width = 4
                height = 4

                [ResourceSelfSeed]
                type = Buffer
                format = R32G32B32A32_FLOAT
                filename = self_seed.buf

                [ResourceSelfState]
                type = RWBuffer
                format = R32G32B32A32_FLOAT
                array = 4

                [CustomShaderProbeGS]
                gs = probe_gs.hlsl
                u0 = ResourceUavStage0
                draw = 3, 0

                [CustomShaderConsumer1]
                cs = consumer1.hlsl
                cs-t0 = ResourceUavStage0
                cs-u0 = ResourceUavStage1
                Dispatch = 1, 1, 1

                [CustomShaderConsumer2]
                cs = consumer2.hlsl
                cs-t0 = ResourceUavStage1
                cs-u0 = ResourceUavStage2
                Dispatch = 1, 1, 1

                [CustomShaderSelfFeedback]
                cs = self_feedback.hlsl
                cs-t0 = ResourceSelfSeed
                cs-u0 = ResourceSelfState
                Dispatch = 1, 1, 1

                [Present]
                run = CustomShaderProbeGS
                run = CustomShaderConsumer1
                run = CustomShaderConsumer2
                run = CustomShaderSelfFeedback

                [TextureOverrideConsumedStage2]
                hash = 11223344
                vb0 = ResourceUavStage2

                [TextureOverrideConsumedSelf]
                hash = 55667788
                vb0 = ResourceSelfState
                """;
            File.WriteAllText(Path.Combine(tempRoot, "mod.ini"), modIni, Encoding.UTF8);

            using var vfs = ModSourceVfs.Open(tempRoot, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tempRoot);
            UnsupportedEffectPruner.Apply(meg);

            var formatted = IniParser.FormatDocument(meg.Documents.Single());
            Assert.DoesNotContain("[CustomShaderProbeGS]", formatted, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("[CustomShaderConsumer1]", formatted, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("[CustomShaderConsumer2]", formatted, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[CustomShaderSelfFeedback]", formatted, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(meg.Diagnostics.Entries, d => d.Code == "V4_SHADER_DEAD_CONSUMER_CASCADE_PRUNED");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void UnsupportedEffectPruner_PreservesOuterStaticIbGuard_WhenNestedBranchBindsPrunedNonIbUav()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pb_v4_non_ib_uav_guard_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            const string topoComputeHlsl = """
                RWBuffer<uint> outIB : register(u0);
                RWByteAddressBuffer outTempVB : register(u1);
                RWByteAddressBuffer outDebugDump : register(u2);

                [numthreads(1, 1, 1)]
                void main(uint3 tid : SV_DispatchThreadID)
                {
                    outIB[tid.x] = tid.x;
                    outTempVB.Store(tid.x * 4, tid.x);
                    outDebugDump.Store(tid.x * 4, tid.x);
                }
                """;
            File.WriteAllText(Path.Combine(tempRoot, "topo_compute.hlsl"), topoComputeHlsl, Encoding.UTF8);

            const string modIni = """
                [Constants]
                global $skin_on = 0
                global $detect_on = 0
                global $deform_on = 0

                [ResourceStaticIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = static.ib

                [ResourceDynIB]
                type = RWBuffer
                format = R32_UINT
                array = 64

                [ResourceTempVB0]
                type = RWBuffer
                stride = 40
                array = 64

                [ResourceDebugDump]
                type = RWBuffer
                stride = 16
                array = 4

                [CustomShaderTopoCompute]
                cs = topo_compute.hlsl
                cs-u0 = ResourceDynIB
                cs-u1 = ResourceTempVB0
                cs-u2 = ResourceDebugDump
                Dispatch = 1, 1, 1

                [TextureOverrideDynIbConsumer]
                hash = 11223344
                ib = ResourceDynIB

                [CommandListPartDraw]
                if $skin_on == 1
                    if $detect_on == 1
                        dump = ResourceDebugDump
                    endif
                    if $deform_on == 1
                        vb0 = ResourceTempVB0
                    endif
                    ib = ResourceStaticIB
                    drawindexed = 120, 0, 0
                endif
                """;
            File.WriteAllText(Path.Combine(tempRoot, "mod.ini"), modIni, Encoding.UTF8);

            using var vfs = ModSourceVfs.Open(tempRoot, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tempRoot);
            UnsupportedEffectPruner.Apply(meg);

            Assert.Contains("ResourceDynIB", meg.PrunedDynamicIbResources);
            Assert.DoesNotContain("ResourceTempVB0", meg.PrunedDynamicIbResources);
            Assert.DoesNotContain("ResourceDebugDump", meg.PrunedDynamicIbResources);
            Assert.Contains("ResourceTempVB0", meg.PrunedRuntimeVbResources);
            Assert.Contains("ResourceDebugDump", meg.PrunedRuntimeVbResources);

            var formatted = IniParser.FormatDocument(meg.Documents.Single());
            Assert.Contains("ib = ResourceStaticIB", formatted, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("drawindexed = 120, 0, 0", formatted, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("dump = ResourceDebugDump", formatted, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("vb0 = ResourceTempVB0", formatted, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void MultiplePresentSections_InSameIni_ArePreservedWithoutOverwritingOrDuplicating()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pb_v4_multi_present_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            const string probeGsHlsl = """
                RWTexture2D<float4> outTex : register(u0);
                [maxvertexcount(1)]
                void main(point float4 input[1] : SV_Position, inout PointStream<float4> stream)
                {
                    outTex[uint2(0, 0)] = float4(1, 0, 0, 1);
                    stream.Append(input[0]);
                }
                """;
            File.WriteAllText(Path.Combine(tempRoot, "probe_gs.hlsl"), probeGsHlsl, Encoding.UTF8);

            const string modIni = """
                [Constants]
                global $state_a = 0
                global $seen_a = 0
                global $mode = 1
                global $derived_cover = 0

                [ResourceProbeOut]
                type = RWTexture2D
                format = R32G32B32A32_FLOAT
                width = 4
                height = 4

                [CustomShaderDeadGS]
                gs = probe_gs.hlsl
                u0 = ResourceProbeOut
                draw = 3, 0

                [Present]
                $state_a = $seen_a
                $seen_a = 0

                [Present]
                if $mode == 1
                    $derived_cover = 1
                endif

                [Present]
                run = CustomShaderDeadGS
                run = CommandListAfterPresent

                [CommandListAfterPresent]
                $mode = 1
                """;
            File.WriteAllText(Path.Combine(tempRoot, "mod.ini"), modIni, Encoding.UTF8);

            using var vfs = ModSourceVfs.Open(tempRoot, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tempRoot);
            UnsupportedEffectPruner.Apply(meg);

            var formatted = IniParser.FormatDocument(meg.Documents.Single());
            Assert.Contains("$state_a = $seen_a", formatted, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("$derived_cover = 1", formatted, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("run = CustomShaderDeadGS", formatted, StringComparison.OrdinalIgnoreCase);

            var afterPresentMatches = System.Text.RegularExpressions.Regex.Matches(
                formatted,
                @"run\s*=\s*CommandListAfterPresent",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            Assert.Single(afterPresentMatches);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void RelocateCrossPartVsCb1BorrowedDraws_CarriesConsumerSiblingAndInlineTexturesIntoProducer()
    {
        var preSkin = new PreSkinSignature("00000000", "11111111", "22222222", PaletteSrvSlot: 2, BlendStride: 32, ThreadsX: 64, BoneCount: 128, OriginalVertexCount: 128);
        var hairPart = new CharacterPartProfile("Hair", "Hair", "aaaaaaaa", [new PartDrawRange("HairA", 0, 300)], PreSkin: preSkin);
        var bodyPart = new CharacterPartProfile("Body", "Body", "bbbbbbbb", [new PartDrawRange("BodyA", 0, 600)], PreSkin: preSkin);

        var hairDraw = new IbDrawInfo(
            SourceIni: "mod.ini",
            SectionName: "TextureOverrideHairA",
            Body: """
                hash = 1111aaaa
                match_first_index = 0
                ib = ResourceHairIB
                ResourceHairCB1 = copy vs-cb1
                ps-t3 = ResourceHairDiff
                drawindexed = 300, 0, 0
                """,
            Dx11Hash: "1111aaaa",
            FirstIndex: 0,
            IndexCount: 300,
            IndexResource: "ResourceHairIB",
            InlineVb1Texcoord: null);

        var bodyDraw = new IbDrawInfo(
            SourceIni: "mod.ini",
            SectionName: "TextureOverrideBodyA",
            Body: """
                hash = 2222bbbb
                match_first_index = 0
                ps-t4 = ResourceBodySkinNorm
                ib = ResourceBodyIB
                drawindexed = 400, 0, 0
                ib = ResourceLowerBodyBorrowedIB
                ResourceBodyCB1 = ref vs-cb1
                vs-cb1 = ResourceHairCB1
                drawindexed = 200, 400, 0
                vs-cb1 = ResourceBodyCB1
                """,
            Dx11Hash: "2222bbbb",
            FirstIndex: 0,
            IndexCount: 600,
            IndexResource: "ResourceBodyIB",
            InlineVb1Texcoord: null,
            SiblingTextures: [("Diffuse", "hash = 3333cccc\nthis = ResourceBodySkinDiff\n", "3333cccc")]);

        var matched = new List<(IbDrawInfo Draw, CharacterPartProfile Part, PartDrawRange Range, VbGroupInfo? VbGroup)>
        {
            (hairDraw, hairPart, hairPart.Ranges[0], null),
            (bodyDraw, bodyPart, bodyPart.Ranges[0], null)
        };

        V3ScheduleEmitter.RelocateCrossPartVsCb1BorrowedDraws(matched);

        var updatedHairBody = matched[0].Draw.Body;
        var updatedBodyBody = matched[1].Draw.Body;

        Assert.DoesNotContain("vs-cb1 = ResourceHairCB1", updatedBodyBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("drawindexed = 200, 400, 0", updatedBodyBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("drawindexed = 400, 0, 0", updatedBodyBody, StringComparison.OrdinalIgnoreCase);

        var hairOwnDrawIdx = updatedHairBody.IndexOf("drawindexed = 300, 0, 0", StringComparison.OrdinalIgnoreCase);
        var consumerDiffIdx = updatedHairBody.IndexOf("ps-t3 = ResourceBodySkinDiff", StringComparison.OrdinalIgnoreCase);
        var consumerNormIdx = updatedHairBody.IndexOf("ps-t4 = ResourceBodySkinNorm", StringComparison.OrdinalIgnoreCase);
        var borrowedDrawIdx = updatedHairBody.IndexOf("drawindexed = 200, 400, 0", StringComparison.OrdinalIgnoreCase);

        Assert.True(hairOwnDrawIdx >= 0);
        Assert.True(consumerDiffIdx > hairOwnDrawIdx, "Relocated consumer Diffuse must be bound after producer's own draw.");
        Assert.True(consumerNormIdx > hairOwnDrawIdx, "Relocated consumer inline NormalMap must be bound after producer's own draw.");
        Assert.True(borrowedDrawIdx > consumerDiffIdx && borrowedDrawIdx > consumerNormIdx, "Consumer textures must be bound before the relocated drawindexed call.");
    }

    [Fact]
    public void V4Converter_PreservesMatCapHighSlotSaveRestore_AndPreventsLeakToSubsequentSubDraws()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pb_v4_matcap_sr_{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "src");
        var outZip = Path.Combine(tempRoot, "out.zip");
        var extractDir = Path.Combine(tempRoot, "extracted");
        Directory.CreateDirectory(srcDir);

        try
        {
            const int vCount = 4;
            File.WriteAllBytes(Path.Combine(srcDir, "pos.buf"), new byte[vCount * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "blend.buf"), new byte[vCount * 32]);
            File.WriteAllBytes(Path.Combine(srcDir, "tc.buf"), new byte[vCount * 20]);
            var ibBytes = new byte[12 * 4];
            for (var i = 0; i < 12; i++) BitConverter.TryWriteBytes(ibBytes.AsSpan(i * 4, 4), (uint)(i % vCount));
            File.WriteAllBytes(Path.Combine(srcDir, "body.ib"), ibBytes);
            File.WriteAllBytes(Path.Combine(srcDir, "matcap.dds"), new byte[256]);
            File.WriteAllBytes(Path.Combine(srcDir, "shoes.dds"), new byte[256]);

            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), """
                [TextureOverrideBodyPos]
                hash = 84ee898b
                override_byte_stride = 40
                override_vertex_count = 4

                [TextureOverrideBodyDraw]
                hash = 2cab3bb8
                vb0 = ref ResourcePos
                vb2 = ref ResourceBlend
                handling = skip
                draw = 4, 0

                [TextureOverrideBodyTc]
                hash = 03f36789
                vb1 = ref ResourceTc

                [TextureOverrideBodyIb]
                hash = 31c1e79c
                match_first_index = 0
                handling = skip
                ib = ref ResourceBodyIb
                run = CommandListStockingsMatCap
                Resource\ZZMI\Diffuse = ref ResourceShoesDiff
                run = CommandList\ZZMI\SetTextures
                drawindexed = 6, 6, 0

                [CommandListStockingsMatCap]
                if !$\SlotFix\is_outline_shader && (ps-t7->Array > 1 || ps-t8->Array > 1)
                    ResourceSavedMatCap = ref ps-t38
                    ps-t38 = ref ResourceMatCap
                    drawindexed = 6, 0, 0
                    ps-t38 = ref ResourceSavedMatCap
                    ResourceSavedMatCap = null
                else
                    drawindexed = 6, 0, 0
                endif

                [ShaderRegexMatCap]
                shader_model = ps_5_0
                [ShaderRegexMatCap.Pattern]
                sample_indexable(texture2darray)(float,float,float,float) r0.xyzw, r0.xyzx, t7.xyzw, s0
                [ShaderRegexMatCap.InsertDeclarations]
                dcl_resource_texture2darray (float,float,float,float) t38
                [ShaderRegexMatCap.Replace]
                sample_indexable(texture2darray)(float,float,float,float) r0.xyzw, r0.xyzx, t38.xyzw, s0

                [ResourcePos]
                type = Buffer
                stride = 40
                filename = pos.buf
                [ResourceBlend]
                type = Buffer
                stride = 32
                filename = blend.buf
                [ResourceTc]
                type = Buffer
                stride = 20
                filename = tc.buf
                [ResourceBodyIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body.ib
                [ResourceMatCap]
                filename = matcap.dds
                [ResourceShoesDiff]
                filename = shoes.dds
                [ResourceSavedMatCap]
                """, Encoding.UTF8);

            var profilesDir = FindRepoProfilesDirectory();
            var profileSvc = new CharacterProfileService([profilesDir]);
            var v4 = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));
            Assert.True(res.Success, res.Message);

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIni = File.ReadAllText(Path.Combine(extractDir, "port_v2.ini"), Encoding.UTF8);

            Assert.Contains("[ResourceSavedMatCap]", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ResourceSavedMatCap = ref ps-t8", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ResourceSavedMatCap = ref ps-t7", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ps-t8 = ref ResourceMatCap", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ps-t7 = ref ResourceMatCap", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ps-t8 = ref ResourceSavedMatCap", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ps-t7 = ref ResourceSavedMatCap", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ResourceSavedMatCap = null", portIni, StringComparison.OrdinalIgnoreCase);

            var helperIdx = portIni.IndexOf("[CommandListStockingsMatCap]", StringComparison.OrdinalIgnoreCase);
            var nextSecIdx = portIni.IndexOf("\n[", helperIdx + 1, StringComparison.Ordinal);
            var helperSection = nextSecIdx > helperIdx ? portIni[helperIdx..nextSecIdx] : portIni[helperIdx..];
            Assert.DoesNotContain(@"CommandList\PB\SetTextures", helperSection, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(@"Resource\PB\GlowMap", helperSection, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_InjectsMatCapSliceOverride_FromShaderRegexIntoCbvPatchCompute()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pb_v4_matcap_slice_{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "src");
        var outZip = Path.Combine(tempRoot, "out.zip");
        var extractDir = Path.Combine(tempRoot, "extracted");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(Path.Combine(srcDir, "hlsl"));

        try
        {
            File.WriteAllBytes(Path.Combine(srcDir, "pos.buf"), new byte[40 * 3]);
            File.WriteAllBytes(Path.Combine(srcDir, "blend.buf"), new byte[32 * 3]);
            File.WriteAllBytes(Path.Combine(srcDir, "tc.buf"), new byte[20 * 3]);
            File.WriteAllBytes(Path.Combine(srcDir, "body.ib"), new byte[4 * 3]);
            File.WriteAllBytes(Path.Combine(srcDir, "matcap.dds"), new byte[128]);

            File.WriteAllText(Path.Combine(srcDir, "hlsl", "patch_common.hlsl"), """
                cbuffer Material : register(b0)
                {
                    uint4 originalRows[NV_ROWS];
                };
                RWBuffer<uint4> outputRows : register(u0);

                [numthreads(64, 1, 1)]
                void main(uint3 thread : SV_DispatchThreadID)
                {
                    uint index = thread.x;
                    if (index >= NV_ROWS)
                        return;
                    uint4 row = originalRows[index];
                    float4 optical = asfloat(originalRows[11]);
                    bool fabricPalette = abs(optical.y - 0.85) < 0.005 && abs(optical.z - 0.50) < 0.005;
                    if (fabricPalette)
                    {
                        if (index == NV_DIFFUSE || index == NV_SHADOW)
                            row.xyz = asuint(float3(1.0, 1.0, 1.0));
                        if (index == NV_WIDTH)
                            row[NV_CHANNEL] = asuint(0.10);
                    }
                    outputRows[index] = row;
                }
                """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(srcDir, "hlsl", "patch_world.hlsl"), """
                #define NV_ROWS 172
                #define NV_DIFFUSE 61
                #define NV_SHADOW 66
                #define NV_WIDTH 137
                #define NV_CHANNEL 1
                #include "patch_common.hlsl"
                """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), """
                [ShaderRegexMatCap]
                shader_model = ps_5_0
                temps = silk

                [ShaderRegexMatCap.Pattern]
                (?<gate>lt (?<test>r\d+\.[xyzw]), (?<palette>cb[34])\[(?<row>r\d+\.[xyzw])\h*\+\h*10\]\.x, l\(50\.000000\)\n)
                (?<before>mov (?<coord>r\d+)\.z, \k<palette>\[\k<row>\h*\+\h*10\]\.x\n)
                (?<stock>sample_indexable\(texture2darray\)\(float,float,float,float\) (?<result>r\d+\.[xyzw]+), \k<coord>\.[xyzw]+, t[78]\.xyzw, (?<sampler>s\d+)\n)

                [ShaderRegexMatCap.InsertDeclarations]
                dcl_resource_texture2darray (float,float,float,float) t38
                dcl_resource_buffer (float,float,float,float) t40

                [ShaderRegexMatCap.Pattern.Replace]
                ${gate}
                ld_indexable(buffer)(float,float,float,float) ${silk}.x, l(0,0,0,0), t40.xxxx\n
                eq ${silk}.x, ${silk}.x, l(8406.875)\n
                ieq ${silk}.y, ${row}, l(1)\n
                and ${silk}.x, ${silk}.x, ${silk}.y\n
                or ${test}, ${test}, ${silk}.x\n
                ${before}
                if_nz ${silk}.x\n
                    mov ${silk}.xy, ${coord}.xyxx\n
                    mov ${silk}.z, l(7.0)\n
                    sample_indexable(texture2darray)(float,float,float,float) ${result}, ${silk}.xyzx, t38.xyzw, ${sampler}\n
                else\n
                ${stock}
                endif\n

                [TextureOverrideBodyPos]
                hash = 2cab3bb8
                vb0 = ref ResourcePos
                vb2 = ref ResourceBlend
                handling = skip
                draw = 3, 0

                [TextureOverrideBodyTc]
                hash = 03f36789
                vb1 = ref ResourceTc

                [TextureOverrideBodyIb]
                hash = 31c1e79c
                match_first_index = 0
                handling = skip
                run = CommandListPatchDraw

                [CommandListPatchDraw]
                if ps-t7->Array > 1
                    ResourceSavedT7 = ref ps-t38
                    ps-t38 = ref ResourceMatCap
                    ResourceMatCb = ref ps-cb4
                    if ResourceMatCb->Size == 2752
                        run = CustomShaderPatchWorld
                        ps-cb4 = copy ResourceOutCb
                        ib = ResourceBodyIb
                        drawindexed = 3, 0, 0
                        ps-cb4 = ref ResourceMatCb
                    endif
                    ps-t38 = ref ResourceSavedT7
                    ResourceSavedT7 = null
                    ResourceMatCb = null
                endif

                [CustomShaderPatchWorld]
                cs = hlsl/patch_world.hlsl
                cs-cb0 = ref ResourceMatCb
                cs-u0 = ref ResourceOutCb
                dispatch = 3, 1, 1
                cs-cb0 = null
                cs-u0 = null

                [ResourcePos]
                type = Buffer
                stride = 40
                filename = pos.buf
                [ResourceBlend]
                type = Buffer
                stride = 32
                filename = blend.buf
                [ResourceTc]
                type = Buffer
                stride = 20
                filename = tc.buf
                [ResourceBodyIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body.ib
                [ResourceMatCap]
                filename = matcap.dds
                [ResourceSavedT7]
                [ResourceMatCb]
                [ResourceOutCb]
                type = RWBuffer
                format = R32G32B32A32_UINT
                array = 176
                """, Encoding.UTF8);

            var profilesDir = FindRepoProfilesDirectory();
            var profileSvc = new CharacterProfileService([profilesDir]);
            var v4 = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));
            Assert.True(res.Success, res.Message);

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var csoPath = Path.Combine(extractDir, "shaders", "v4_cs_CustomShaderPatchWorld.cso");
            Assert.True(File.Exists(csoPath), "Expected precompiled CBV patch SM6 CSO.");

            var csoBytes = File.ReadAllBytes(csoPath);
            Assert.True(DxcCompilerInterop.IsDxilContainer(csoBytes, out _));
            var astDocs = new[] { IniParser.Parse(File.ReadAllText(Path.Combine(srcDir, "mod.ini")), "mod.ini") };
            var intents = ShaderRegexIntentMatcher.AnalyzeDocuments(astDocs);
            var mc = Assert.Single(intents, i => i.Kind == ShaderRegexIntentKind.MatCapArrayOverride);
            Assert.Equal(11, mc.MatCapOverrideCbvRow);
            Assert.Equal(7.0f, mc.MatCapOverrideSlice);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void SharedCoreIni_CharOutlineBranchPs2_BindsDiffuseAndLightMapForSingleSidedBackfaces()
    {
        var tempGameDir = Path.Combine(Path.GetTempPath(), $"pb_core_ps2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempGameDir);
        try
        {
            Dx12ModService.EnsureSharedCoreResources(tempGameDir, mountInD3dxIni: false);
            var coreIni = File.ReadAllText(Path.Combine(tempGameDir, "DX12ModManager", "core", "pb_core.ini"), Encoding.UTF8);

            var ps2Idx = coreIni.IndexOf("if ps == 2", StringComparison.Ordinal);
            Assert.True(ps2Idx >= 0, "Expected `if ps == 2` branch in pb_core.ini");
            var ps4Idx = coreIni.IndexOf("elif ps == 4", ps2Idx, StringComparison.Ordinal);
            Assert.True(ps4Idx > ps2Idx, "Expected `elif ps == 4` after `if ps == 2`");

            var ps2Branch = coreIni[ps2Idx..ps4Idx];
            Assert.Contains("$pb_is_outline_pass = 1", ps2Branch, StringComparison.Ordinal);
            Assert.Contains(@"ps-t2 = ref Resource\PB\Diffuse unless_null", ps2Branch, StringComparison.Ordinal);
            Assert.Contains(@"ps-t3 = ref Resource\PB\LightMap unless_null", ps2Branch, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempGameDir))
            {
                Directory.Delete(tempGameDir, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_DoesNotHoistTransientUltActiveFlag_FromFlagOnlyTriggerIntoBodyDraws()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pb_v4_ult_flag_{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "src");
        var outZip = Path.Combine(tempRoot, "out.zip");
        var extractDir = Path.Combine(tempRoot, "extract");
        Directory.CreateDirectory(srcDir);

        try
        {
            File.WriteAllBytes(Path.Combine(srcDir, "pos.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "blend.buf"), CreateValidBlendBuffer(3));
            File.WriteAllBytes(Path.Combine(srcDir, "tc.buf"), new byte[3 * 20]);
            var ib = new byte[3 * 4];
            BitConverter.GetBytes(0u).CopyTo(ib, 0);
            BitConverter.GetBytes(1u).CopyTo(ib, 4);
            BitConverter.GetBytes(2u).CopyTo(ib, 8);
            File.WriteAllBytes(Path.Combine(srcDir, "body.ib"), ib);
            File.WriteAllBytes(Path.Combine(srcDir, "body_d.dds"), CreateMinimalDdsBytes());

            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), """
                [Constants]
                global $active1 = 0
                global $ult_active = 0
                global $prev_ult_state = 0
                global $pre_ult_swapkey1 = 0
                global persist $swapkey1 = 0

                [Present]
                post $active1 = 0
                post $prev_ult_state = $ult_active
                post $ult_active = 0
                if $prev_ult_state == 1 && $ult_active == 0
                    $swapkey1 = $pre_ult_swapkey1
                endif
                if $ult_active == 0 && $prev_ult_state == 0
                    $pre_ult_swapkey1 = $swapkey1
                endif

                [KeySwap_Mode]
                condition = $active1 == 1 && $ult_active == 0
                key = No_Alt No_Ctrl down
                type = cycle
                $swapkey1 = 0,1

                [TextureOverride_VB_c209c22b_Position]
                hash = 79c7949c
                vb0 = ResourcePos
                vb2 = ResourceBlend
                $active1 = 1
                handling = skip
                draw = 3, 0

                [TextureOverride_VB_c209c22b_Texcoord]
                hash = cf0b69fc
                vb1 = ResourceTc

                [TextureOverride_IB_c209c22b]
                hash = c209c22b
                match_first_index = 0
                handling = skip
                ib = ResourceBodyIb
                Resource\ZZMI\Diffuse = ref ResourceBodyD
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0

                [TextureOverride_Ultimate_Start]
                hash = dd46b065
                $ult_active = 1
                $swapkey1 = 1

                [ResourcePos]
                type = Buffer
                stride = 40
                filename = pos.buf
                [ResourceBlend]
                type = Buffer
                stride = 32
                filename = blend.buf
                [ResourceTc]
                type = Buffer
                stride = 20
                filename = tc.buf
                [ResourceBodyIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body.ib
                [ResourceBodyD]
                filename = body_d.dds
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([FindRepoProfilesDirectory()]);
            var v4 = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));
            Assert.True(res.Success, res.Message);

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8);

            // Body draw must set `$active1 = 1`, NEVER `$ult_active = 1`!
            var bodyIdx = portIni.IndexOf("[TextureOverride_Body_BodyA_", StringComparison.Ordinal);
            Assert.True(bodyIdx >= 0, "Expected Body draw section.");
            var nextSecIdx = portIni.IndexOf("\n[", bodyIdx + 1, StringComparison.Ordinal);
            var bodyBlock = nextSecIdx > bodyIdx ? portIni[bodyIdx..nextSecIdx] : portIni[bodyIdx..];
            Assert.Contains("$active1 = 1", bodyBlock, StringComparison.Ordinal);
            Assert.DoesNotContain("$ult_active = 1", bodyBlock, StringComparison.Ordinal);

            // WhiteBackRing FlagOnly trigger must keep `$ult_active = 1` and `$swapkey1 = 1`.
            var flagIdx = portIni.IndexOf("[TextureOverride_WhiteBackRing_Flag_", StringComparison.Ordinal);
            Assert.True(flagIdx >= 0, "Expected WhiteBackRing Flag section.");
            var flagEndIdx = portIni.IndexOf("\n[", flagIdx + 1, StringComparison.Ordinal);
            var flagBlock = flagEndIdx > flagIdx ? portIni[flagIdx..flagEndIdx] : portIni[flagIdx..];
            Assert.Contains("hash = b134e131", flagBlock, StringComparison.Ordinal);
            Assert.Contains("$ult_active = 1", flagBlock, StringComparison.Ordinal);
            Assert.Contains("$swapkey1 = 1", flagBlock, StringComparison.Ordinal);

            // Key condition must preserve `$ult_active == 0`.
            Assert.Contains("$ult_active == 0", portIni, StringComparison.Ordinal);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_AssociatesContiguousCommandListSkinTextureIbGroup_WithSharedThisPureTexAcrossAllPartsAndUnrelatedNames()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pb_v4_skintex_grp_{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "src");
        var outZip = Path.Combine(tempRoot, "out.zip");
        var extractDir = Path.Combine(tempRoot, "extract");
        Directory.CreateDirectory(srcDir);

        try
        {
            File.WriteAllBytes(Path.Combine(srcDir, "pos.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "blend.buf"), CreateValidBlendBuffer(3));
            File.WriteAllBytes(Path.Combine(srcDir, "tc.buf"), new byte[3 * 20]);
            var ib = new byte[3 * 4];
            BitConverter.GetBytes(0u).CopyTo(ib, 0);
            BitConverter.GetBytes(1u).CopyTo(ib, 4);
            BitConverter.GetBytes(2u).CopyTo(ib, 8);
            File.WriteAllBytes(Path.Combine(srcDir, "body.ib"), ib);
            File.WriteAllBytes(Path.Combine(srcDir, "body_d.dds"), CreateMinimalDdsBytes());
            File.WriteAllBytes(Path.Combine(srcDir, "face1.dds"), CreateMinimalDdsBytes());
            File.WriteAllBytes(Path.Combine(srcDir, "face2.dds"), CreateMinimalDdsBytes());
            File.WriteAllBytes(Path.Combine(srcDir, "hair1.dds"), CreateMinimalDdsBytes());
            File.WriteAllBytes(Path.Combine(srcDir, "hair2.dds"), CreateMinimalDdsBytes());

            // Separate INI using a copy-pasted section name (`Ellen.HeadA.Diffuse.1024`) after `[TextureOverrideFaceIB]`.
            File.WriteAllText(Path.Combine(srcDir, "face.ini"), """
                [Constants]
                global $active0 = 0
                global persist $swapkey0 = 0

                [Present]
                post $active0 = 0

                [KeySwap0]
                condition = $active0 == 1
                key = 0
                type = cycle
                $swapkey0 = 0,1

                [TextureOverrideFaceIB]
                hash = c28e6303
                run = CommandListSkinTexture

                [TextureOverrideEllen.HeadA.Diffuse.1024]
                hash = 6ed0c951
                $active0 = 1
                this = Resource_Face1
                if $swapkey0 == 1
                    this = Resource_Face2
                endif

                [Resource_Face1]
                filename = face1.dds
                [Resource_Face2]
                filename = face2.dds
                """, Encoding.UTF8);

            // Main INI with 3 contiguous hair IB triggers sharing one `[TextureOverridehair]` PureTex.
            File.WriteAllText(Path.Combine(srcDir, "main.ini"), """
                [Constants]
                global $active1 = 0
                global persist $swapkey1 = 0

                [Present]
                post $active1 = 0

                [KeySwap1]
                condition = $active1 == 1
                key = 1
                type = cycle
                $swapkey1 = 0,1

                [TextureOverride_VB_c209c22b_Position]
                hash = 79c7949c
                vb0 = ResourcePos
                vb2 = ResourceBlend
                $active1 = 1
                handling = skip
                draw = 3, 0

                [TextureOverride_VB_c209c22b_Texcoord]
                hash = cf0b69fc
                vb1 = ResourceTc

                [TextureOverride_IB_c209c22b]
                hash = c209c22b
                match_first_index = 0
                handling = skip
                ib = ResourceBodyIb
                Resource\ZZMI\Diffuse = ref ResourceBodyD
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0

                [TextureOverridehairIB]
                hash = 01ef4403
                run = CommandListSkinTexture

                [TextureOverridehairIB2]
                hash = 999bff94
                run = CommandListSkinTexture

                [TextureOverridehairIB3]
                hash = 38b3bd13
                run = CommandListSkinTexture

                [TextureOverridehair]
                hash = 79f6acd7
                this = Resource_hair1
                if $swapkey1 == 1
                    this = Resource_hair2
                endif

                [ResourcePos]
                type = Buffer
                stride = 40
                filename = pos.buf
                [ResourceBlend]
                type = Buffer
                stride = 32
                filename = blend.buf
                [ResourceTc]
                type = Buffer
                stride = 20
                filename = tc.buf
                [ResourceBodyIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body.ib
                [ResourceBodyD]
                filename = body_d.dds
                [Resource_hair1]
                filename = hair1.dds
                [Resource_hair2]
                filename = hair2.dds
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([FindRepoProfilesDirectory()]);
            var v4 = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));
            Assert.True(res.Success, res.Message);

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8);

            // Face (`471ce033`) must be emitted via its preceding `[TextureOverrideFaceIB]` (`c28e6303`) despite copy-pasted name.
            Assert.Contains("[TextureOverride_Face_FaceA_", portIni, StringComparison.Ordinal);
            Assert.Contains("hash = 471ce033", portIni, StringComparison.Ordinal);
            Assert.Contains("face1.dds", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("face2.dds", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("_Face1", portIni, StringComparison.Ordinal);
            Assert.Contains("_Face2", portIni, StringComparison.Ordinal);

            // ALL THREE hair IB triggers (`01ef4403` -> Part4, `999bff94` -> Hair, `38b3bd13` -> Part7) must emit PureTex!
            Assert.Contains("[TextureOverride_Part4_Part4A_", portIni, StringComparison.Ordinal);
            Assert.Contains("hash = 41759657", portIni, StringComparison.Ordinal);
            Assert.Contains("[TextureOverride_Hair_HairA_", portIni, StringComparison.Ordinal);
            Assert.Contains("hash = 3791bbf0", portIni, StringComparison.Ordinal);
            Assert.Contains("[TextureOverride_Part7_Part7A_", portIni, StringComparison.Ordinal);
            Assert.Contains("hash = 372b9800", portIni, StringComparison.Ordinal);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_BindsNullForMissingFileUiTextureResource_InsteadOfFailingUndefinedResourceValidation()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pb_v4_missing_ui_res_{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "src");
        var outZip = Path.Combine(tempRoot, "out.zip");
        var extractDir = Path.Combine(tempRoot, "extract");
        Directory.CreateDirectory(srcDir);

        try
        {
            File.WriteAllBytes(Path.Combine(srcDir, "pos.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "blend.buf"), CreateValidBlendBuffer(3));
            File.WriteAllBytes(Path.Combine(srcDir, "tc.buf"), new byte[3 * 20]);
            var ib = new byte[3 * 4];
            BitConverter.GetBytes(0u).CopyTo(ib, 0);
            BitConverter.GetBytes(1u).CopyTo(ib, 4);
            BitConverter.GetBytes(2u).CopyTo(ib, 8);
            File.WriteAllBytes(Path.Combine(srcDir, "body.ib"), ib);
            File.WriteAllBytes(Path.Combine(srcDir, "body_d.dds"), CreateMinimalDdsBytes());
            File.WriteAllBytes(Path.Combine(srcDir, "btn.png"), new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
            File.WriteAllText(Path.Combine(srcDir, "draw_2d.hlsl"), """
                Texture1D<float4> IniParams : register(t120);
                struct vs2ps { float4 pos : SV_Position0; float2 uv : TEXCOORD1; };
                #ifdef VERTEX_SHADER
                void main(out vs2ps o, uint v : SV_VertexID) { o.pos = float4(0, 0, 0, 1); o.uv = float2(0, 0); }
                #endif
                #ifdef PIXEL_SHADER
                Texture2D<float4> tex : register(t100);
                void main(vs2ps i, out float4 r : SV_Target0) { r = tex.Load(int3(0, 0, 0)); }
                #endif
                """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), """
                [Constants]
                global $active = 0
                global $show_ui = 1

                [Present]
                post $active = 0
                if $active == 1 && $show_ui == 1
                    run = CommandListDrawUi
                endif

                [CommandListDrawUi]
                ps-t100 = ResourceUiButton
                run = CustomShaderDrawUi
                ps-t100 = ResourceMissingHeader
                run = CustomShaderDrawUi

                [CustomShaderDrawUi]
                vs = draw_2d.hlsl
                ps = draw_2d.hlsl
                blend = ADD SRC_ALPHA INV_SRC_ALPHA
                cull = none
                topology = triangle_strip
                o0 = set_viewport bb
                Draw = 4, 0
                clear = ps-t100

                [TextureOverride_VB_c209c22b_Position]
                hash = 79c7949c
                vb0 = ResourcePos
                vb2 = ResourceBlend
                $active = 1
                handling = skip
                draw = 3, 0

                [TextureOverride_VB_c209c22b_Texcoord]
                hash = cf0b69fc
                vb1 = ResourceTc

                [TextureOverride_IB_c209c22b]
                hash = c209c22b
                match_first_index = 0
                handling = skip
                ib = ResourceBodyIb
                Resource\ZZMI\Diffuse = ref ResourceBodyD
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0

                [ResourcePos]
                type = Buffer
                stride = 40
                filename = pos.buf
                [ResourceBlend]
                type = Buffer
                stride = 32
                filename = blend.buf
                [ResourceTc]
                type = Buffer
                stride = 20
                filename = tc.buf
                [ResourceBodyIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body.ib
                [ResourceBodyD]
                filename = body_d.dds
                [ResourceUiButton]
                filename = btn.png
                [ResourceMissingHeader]
                filename = missing_header.png
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([FindRepoProfilesDirectory()]);
            var v4 = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));
            Assert.True(res.Success, res.Message);

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8);

            Assert.DoesNotContain("ResourceMissingHeader", portIni, StringComparison.Ordinal);
            Assert.Contains("ps-t100 = null", portIni, StringComparison.Ordinal);
            Assert.Contains("ResourceUiButton", portIni, StringComparison.Ordinal);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_InheritsSo0ProducerSiblingTextures_WhenMergedConsumerLacksDiffuseEvenWithoutProfileTextureHashes()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pb_v4_so0_tex_inherit_{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "src");
        var profDir = Path.Combine(tempRoot, "profiles");
        var outZip = Path.Combine(tempRoot, "out.zip");
        var extractDir = Path.Combine(tempRoot, "extract");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(profDir);

        try
        {
            // Minimal profile where Legs has KnownDx11TextureHashes == null (forces generic so0-producer inheritance).
            File.WriteAllText(Path.Combine(profDir, "testchar.json"), """
                {
                  "id": "testchar",
                  "displayName": "TestChar",
                  "aliases": ["TestChar", "YZ"],
                  "skins": [
                    {
                      "skinId": "default",
                      "displayName": "默认皮肤",
                      "aliases": ["default"],
                      "gameVersion": "3.4.0",
                      "parts": [
                        {
                          "partId": "Body",
                          "displayName": "Body",
                          "dx12IbHash": "cb5f8553",
                          "ranges": [{ "subpartName": "BodyA", "firstIndex": 0, "indexCount": 100, "instances": 1 }],
                          "preSkin": {
                            "csHash": "0e413398e86f7c2d",
                            "t0PositionHash": "42b137da",
                            "t1BlendHash": "8cddc4ef",
                            "paletteSrvSlot": 2,
                            "blendStride": 32,
                            "threadsX": 64,
                            "boneCount": 106,
                            "originalVertexCount": 100
                          },
                          "knownDx11Hashes": ["5144c409"],
                          "knownDx11VbHashes": ["0db66603", "688588f1"],
                          "knownDx11TextureHashes": { "ps-t3": ["be85f061"] }
                        },
                        {
                          "partId": "Legs",
                          "displayName": "Legs",
                          "dx12IbHash": "8ad20694",
                          "ranges": [{ "subpartName": "LegsA", "firstIndex": 0, "indexCount": 100, "instances": 1 }],
                          "preSkin": {
                            "csHash": "0e413398e86f7c2d",
                            "t0PositionHash": "ef795d3c",
                            "t1BlendHash": "d78207b5",
                            "paletteSrvSlot": 2,
                            "blendStride": 32,
                            "threadsX": 64,
                            "boneCount": 102,
                            "originalVertexCount": 100
                          },
                          "knownDx11Hashes": ["73757570"],
                          "knownDx11VbHashes": ["6fe5c40e", "882cf302"],
                          "knownDx11TextureHashes": null
                        }
                      ]
                    }
                  ]
                }
                """, Encoding.UTF8);

            File.WriteAllBytes(Path.Combine(srcDir, "BodyPos.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyBlend.buf"), CreateValidBlendBuffer(3));
            File.WriteAllBytes(Path.Combine(srcDir, "BodyTc.buf"), new byte[3 * 20]);
            File.WriteAllBytes(Path.Combine(srcDir, "LegPos.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "LegBlend.buf"), CreateValidBlendBuffer(3));
            File.WriteAllBytes(Path.Combine(srcDir, "LegTc.buf"), new byte[3 * 20]);
            var ib = new byte[6 * 4];
            BitConverter.GetBytes(0u).CopyTo(ib, 0);
            BitConverter.GetBytes(1u).CopyTo(ib, 4);
            BitConverter.GetBytes(2u).CopyTo(ib, 8);
            BitConverter.GetBytes(0u).CopyTo(ib, 12);
            BitConverter.GetBytes(1u).CopyTo(ib, 16);
            BitConverter.GetBytes(2u).CopyTo(ib, 20);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyA.ib"), ib);
            File.WriteAllBytes(Path.Combine(srcDir, "LegA.ib"), ib[..12]);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyD.dds"), CreateMinimalDdsBytes());
            File.WriteAllBytes(Path.Combine(srcDir, "BodyN.dds"), CreateMinimalDdsBytes());

            File.WriteAllText(Path.Combine(srcDir, "YZ.ini"), """
                [ResourceBodyVB0]
                type = Buffer
                stride = 40

                [TextureOverrideYZbodyBlend]
                hash = 0db66603
                handling = skip
                vb2 = ResourceBodyBlend
                if DRAW_TYPE == 1
                    vb0 = ResourceBodyPos
                    draw = 3, 0
                    ResourceBodyVB0 = ref so0
                endif
                ps-t4 = ResourceBodyN

                [TextureOverrideYZbodyTexcoord]
                hash = 688588f1
                vb1 = ResourceBodyTc

                [TextureOverrideYZlegBlend]
                hash = 6fe5c40e
                handling = skip
                vb2 = ResourceLegBlend
                if DRAW_TYPE == 1
                    vb0 = ResourceLegPos
                    draw = 3, 0
                endif

                [TextureOverrideYZlegTexcoord]
                hash = 882cf302
                vb1 = ResourceLegTc

                [TextureOverrideYZlegIB]
                hash = 73757570
                handling = skip

                [TextureOverrideYZlegA]
                hash = 73757570
                match_first_index = 0
                run = CommandListSkinTexture
                ib = ResourceLegAIB
                drawindexed = 3, 0, 0
                ib = ResourceBodyAIB
                vb0 = ResourceBodyVB0
                vb1 = ResourceBodyTc
                drawindexed = 3, 3, 0

                [TextureOverrideYZbodyIB]
                hash = 5144c409
                handling = skip

                [TextureOverrideYZbodyA]
                hash = 5144c409
                match_first_index = 0
                run = CommandListSkinTexture
                ib = ResourceBodyAIB
                drawindexed = 3, 0, 0

                [TextureOverrideYZbodyADiffuse]
                hash = be85f061
                this = ResourceBodyD

                [ResourceBodyPos]
                type = Buffer
                stride = 40
                filename = BodyPos.buf
                [ResourceBodyBlend]
                type = Buffer
                stride = 32
                filename = BodyBlend.buf
                [ResourceBodyTc]
                type = Buffer
                stride = 20
                filename = BodyTc.buf
                [ResourceLegPos]
                type = Buffer
                stride = 40
                filename = LegPos.buf
                [ResourceLegBlend]
                type = Buffer
                stride = 32
                filename = LegBlend.buf
                [ResourceLegTc]
                type = Buffer
                stride = 20
                filename = LegTc.buf
                [ResourceBodyAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = BodyA.ib
                [ResourceLegAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = LegA.ib
                [ResourceBodyD]
                filename = BodyD.dds
                [ResourceBodyN]
                filename = BodyN.dds
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([profDir]);
            var v4 = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));
            Assert.True(res.Success, res.Message);

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8);

            var legsIdx = portIni.IndexOf("[TextureOverride_Legs_LegsA_", StringComparison.Ordinal);
            Assert.True(legsIdx >= 0, "Expected Legs merged draw section.");
            var legsEnd = portIni.IndexOf("\n[", legsIdx + 1, StringComparison.Ordinal);
            var legsBlock = legsEnd > legsIdx ? portIni[legsIdx..legsEnd] : portIni[legsIdx..];

            Assert.Contains(@"Resource\PB\Diffuse = ref ResourceBodyD", legsBlock, StringComparison.Ordinal);
            Assert.Contains(@"Resource\PB\NormalMap = ref ResourceBodyN", legsBlock, StringComparison.Ordinal);
            Assert.Contains(@"run = CommandList\PB\SetTextures", legsBlock, StringComparison.Ordinal);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_ReparsesConditionAstAfterNeutralizingExternalRabbitFxFilterInHelperCommandList()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pb_v4_rfx_filter_cond_{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "src");
        var outZip = Path.Combine(tempRoot, "out.zip");
        var extractDir = Path.Combine(tempRoot, "extract");
        Directory.CreateDirectory(srcDir);

        try
        {
            File.WriteAllBytes(Path.Combine(srcDir, "pos.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "blend.buf"), CreateValidBlendBuffer(3));
            File.WriteAllBytes(Path.Combine(srcDir, "tc.buf"), new byte[3 * 20]);
            var ib = new byte[3 * 4];
            BitConverter.GetBytes(0u).CopyTo(ib, 0);
            BitConverter.GetBytes(1u).CopyTo(ib, 4);
            BitConverter.GetBytes(2u).CopyTo(ib, 8);
            File.WriteAllBytes(Path.Combine(srcDir, "body.ib"), ib);
            File.WriteAllBytes(Path.Combine(srcDir, "body_d.dds"), CreateMinimalDdsBytes());

            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), """
                [TextureOverride_VB_c209c22b_Position]
                hash = 79c7949c
                vb0 = ResourcePos
                vb2 = ResourceBlend
                handling = skip
                draw = 3, 0

                [TextureOverride_VB_c209c22b_Texcoord]
                hash = cf0b69fc
                vb1 = ResourceTc

                [TextureOverride_IB_c209c22b]
                hash = c209c22b
                match_first_index = 0
                handling = skip
                ib = ResourceBodyIb
                Resource\ZZMI\Diffuse = ref ResourceBodyD
                run = CommandList\ZZMI\SetTextures
                run = CommandListWingDraw

                [CommandListWingDraw]
                if ps == $\RabbitFX\RabbitFXFilter
                    drawindexed = 3, 0, 0
                else
                    drawindexed = 3, 0, 0
                endif

                [ResourcePos]
                type = Buffer
                stride = 40
                filename = pos.buf
                [ResourceBlend]
                type = Buffer
                stride = 32
                filename = blend.buf
                [ResourceTc]
                type = Buffer
                stride = 20
                filename = tc.buf
                [ResourceBodyIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body.ib
                [ResourceBodyD]
                filename = body_d.dds
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([FindRepoProfilesDirectory()]);
            var v4 = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));
            Assert.True(res.Success, res.Message);

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8);

            Assert.DoesNotContain(@"$\RabbitFX\RabbitFXFilter", portIni, StringComparison.OrdinalIgnoreCase);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_DoesNotDuplicateFileBackedWorkBuffers_WhenVbStreamPreSkinEmitsRwBuffer()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pb_v4_vbstream_nodup_{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "src");
        var outZip = Path.Combine(tempRoot, "out.zip");
        var extractDir = Path.Combine(tempRoot, "extract");
        Directory.CreateDirectory(srcDir);

        try
        {
            File.WriteAllBytes(Path.Combine(srcDir, "pos.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "blend.buf"), CreateValidBlendBuffer(3));
            File.WriteAllBytes(Path.Combine(srcDir, "tc.buf"), new byte[3 * 24]);
            File.WriteAllBytes(Path.Combine(srcDir, "delta.buf"), new byte[3 * 16]);
            var ib = new byte[3 * 4];
            BitConverter.GetBytes(0u).CopyTo(ib, 0);
            BitConverter.GetBytes(1u).CopyTo(ib, 4);
            BitConverter.GetBytes(2u).CopyTo(ib, 8);
            File.WriteAllBytes(Path.Combine(srcDir, "body.ib"), ib);
            File.WriteAllBytes(Path.Combine(srcDir, "body_d.dds"), CreateMinimalDdsBytes());

            File.WriteAllText(Path.Combine(srcDir, "morph.hlsl"), """
                Texture1D<float4> IniParams : register(t120);
                Buffer<uint> DeltaBuf : register(t51);
                RWBuffer<uint> WorkVb : register(u5);
                [numthreads(64, 1, 1)]
                void main(uint3 tid : SV_DispatchThreadID)
                {
                    uint idx = tid.x;
                    if (idx < 3)
                    {
                        float w = IniParams[118].x;
                        uint d = DeltaBuf[idx];
                        WorkVb[idx * 10] = asuint(asfloat(WorkVb[idx * 10]) + w * asfloat(d));
                    }
                }
                """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), """
                [Constants]
                global persist $slider = 0.5
                global $morph_ok = 0

                [CustomShaderMorph]
                cs = morph.hlsl
                x118 = $slider
                cs-t51 = ResourceDelta
                cs-u5 = ResourceWorkVb
                dispatch = 1, 1, 1

                [CommandListRunMorph]
                $morph_ok = 0
                if $slider > 0
                    ResourceWorkVb = copy vb0
                    run = CustomShaderMorph
                    vb0 = ref ResourceWorkVb
                    $morph_ok = 1
                endif

                [TextureOverride_VB_Pos]
                hash = f01b4f96
                vb0 = ResourcePos
                vb2 = ResourceBlend
                handling = skip
                if DRAW_TYPE == 1
                    run = CommandListRunMorph
                    draw = 3, 0
                endif

                [TextureOverride_VB_Tc]
                hash = 0cd61bf8
                vb1 = ResourceTc

                [TextureOverride_IB_Body]
                hash = 0a2f8d89
                match_first_index = 0
                handling = skip
                ib = ResourceBodyIb
                Resource\ZZMI\Diffuse = ref ResourceBodyD
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0

                [ResourcePos]
                type = Buffer
                stride = 40
                filename = pos.buf
                [ResourceBlend]
                type = Buffer
                stride = 32
                filename = blend.buf
                [ResourceTc]
                type = Buffer
                stride = 24
                filename = tc.buf
                [ResourceDelta]
                type = Buffer
                format = R32_UINT
                stride = 4
                bind_flags = shader_resource
                filename = delta.buf
                [ResourceWorkVb]
                type = RWBuffer
                format = R32_UINT
                stride = 40
                bind_flags = unordered_access vertex_buffer
                filename = pos.buf
                [ResourceBodyIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body.ib
                [ResourceBodyD]
                filename = body_d.dds
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([FindRepoProfilesDirectory()]);
            var v4 = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));
            Assert.True(res.Success, res.Message);

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8);

            var workMatches = System.Text.RegularExpressions.Regex.Matches(
                portIni,
                @"^\[ResourceWorkVb\]\r?\n",
                System.Text.RegularExpressions.RegexOptions.Multiline);
            Assert.Single(workMatches);

            var workSec = System.Text.RegularExpressions.Regex.Match(
                portIni,
                @"^\[ResourceWorkVb\]\r?\n(?<body>.*?)(?=^\[|\z)",
                System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.Singleline);
            Assert.True(workSec.Success);
            Assert.Contains("type = RWBuffer", workSec.Groups["body"].Value, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("array = 30", workSec.Groups["body"].Value, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("filename =", workSec.Groups["body"].Value, StringComparison.OrdinalIgnoreCase);

            // `ResourceWorkVb = copy vb0` must be lowered to a compute copy shader (`generic_copy_u32_dx12.cso`)
            // so DX12 never replaces the RWBuffer with a non-UAV session copy snapshot.
            Assert.DoesNotContain("ResourceWorkVb = copy", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(@"shaders\generic_copy_u32_dx12.cso", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("run = CustomShader_V4_CopyU32_", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(Path.Combine(extractDir, "shaders", "generic_copy_u32_dx12.cso")));

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_LowersIaSlotSaveRestoreBrackets_ToModSideAliasTrackers()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"v4_ia_saverestore_{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "mod");
        var outZip = Path.Combine(tempRoot, "out.zip");
        var extractDir = Path.Combine(tempRoot, "extracted");
        Directory.CreateDirectory(srcDir);

        try
        {
            File.WriteAllBytes(Path.Combine(srcDir, "pos.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "blend.buf"), new byte[3 * 32]);
            File.WriteAllBytes(Path.Combine(srcDir, "tc.buf"), new byte[3 * 24]);
            File.WriteAllBytes(Path.Combine(srcDir, "tc_tmp.buf"), new byte[3 * 24]);
            File.WriteAllBytes(Path.Combine(srcDir, "body.ib"), new byte[6 * 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "tmp.ib"), new byte[3 * 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "body_d.dds"), CreateMinimalDdsBytes());

            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), """
                [TextureOverride_VB_Pos]
                hash = f01b4f96
                vb0 = ResourcePos
                vb2 = ResourceBlend
                handling = skip
                if DRAW_TYPE == 1
                    draw = 3, 0
                endif

                [TextureOverride_VB_Tc]
                hash = 0cd61bf8
                vb1 = ResourceTc

                [TextureOverride_IB_Body]
                hash = 0a2f8d89
                match_first_index = 0
                handling = skip
                ib = ResourceBodyIb
                Resource\ZZMI\Diffuse = ref ResourceBodyD
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0
                ResourceSaveVb1 = ref vb1
                vb1 = ResourceTmpTc
                drawindexed = 3, 0, 0
                vb1 = ref ResourceSaveVb1
                ResourceSaveVb1 = null
                run = CommandListDrawHelper

                [CommandListDrawHelper]
                ResourceSaveIb = ref ib
                ib = ResourceTmpIb
                drawindexed = 3, 0, 0
                ib = ref ResourceSaveIb
                ResourceSaveIb = null
                drawindexed = 3, 3, 0

                [ResourceSaveVb1]
                [ResourceSaveIb]
                [ResourcePos]
                type = Buffer
                stride = 40
                filename = pos.buf
                [ResourceBlend]
                type = Buffer
                stride = 32
                filename = blend.buf
                [ResourceTc]
                type = Buffer
                stride = 24
                filename = tc.buf
                [ResourceTmpTc]
                type = Buffer
                stride = 24
                filename = tc_tmp.buf
                [ResourceBodyIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body.ib
                [ResourceTmpIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = tmp.ib
                [ResourceBodyD]
                filename = body_d.dds
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([FindRepoProfilesDirectory()]);
            var v4 = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));
            Assert.True(res.Success, res.Message);

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8);

            Assert.Contains("[Resource_V4_CurVb1]", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[Resource_V4_CurIb]", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Resource_V4_CurVb1 = ref Resource_Body_Texcoord", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Resource_V4_CurIb = ref Resource_Body_BodyA_1_Index", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("vb1 = ref Resource_V4_CurVb1", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ib = ref Resource_V4_CurIb", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ResourceSaveVb1 = ref vb1", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ResourceSaveIb = ref ib", portIni, StringComparison.OrdinalIgnoreCase);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_DropsDanglingUndefinedIbBinding_InPureTextureRangeDraw()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"v4_dangling_ib_{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "mod");
        var outZip = Path.Combine(tempRoot, "out.zip");
        var extractDir = Path.Combine(tempRoot, "extracted");
        Directory.CreateDirectory(srcDir);

        try
        {
            File.WriteAllBytes(Path.Combine(srcDir, "pos.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "blend.buf"), new byte[3 * 32]);
            File.WriteAllBytes(Path.Combine(srcDir, "tc.buf"), new byte[3 * 24]);
            File.WriteAllBytes(Path.Combine(srcDir, "body.ib"), new byte[3 * 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "body_d.dds"), CreateMinimalDdsBytes());
            File.WriteAllBytes(Path.Combine(srcDir, "face_d.dds"), CreateMinimalDdsBytes());

            // Author deleted [ResourceMissingFaceIB] to turn Face into pure-texture override but left `ib = ResourceMissingFaceIB`.
            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), """
                [TextureOverride_VB_Pos]
                hash = f01b4f96
                vb0 = ResourcePos
                vb2 = ResourceBlend
                handling = skip
                if DRAW_TYPE == 1
                    draw = 3, 0
                endif

                [TextureOverride_VB_Tc]
                hash = 0cd61bf8
                vb1 = ResourceTc

                [TextureOverride_IB_Body]
                hash = 0a2f8d89
                match_first_index = 0
                handling = skip
                ib = ResourceBodyIb
                Resource\ZZMI\Diffuse = ref ResourceBodyD
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0

                [TextureOverride_FaceA]
                hash = 7bc7dc59
                match_first_index = 5418
                ib = ResourceMissingFaceIB
                Resource\ZZMI\Diffuse = ref ResourceFaceD
                run = CommandList\ZZMI\SetTextures

                [ResourcePos]
                type = Buffer
                stride = 40
                filename = pos.buf
                [ResourceBlend]
                type = Buffer
                stride = 32
                filename = blend.buf
                [ResourceTc]
                type = Buffer
                stride = 24
                filename = tc.buf
                [ResourceBodyIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body.ib
                [ResourceBodyD]
                filename = body_d.dds
                [ResourceFaceD]
                filename = face_d.dds
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([FindRepoProfilesDirectory()]);
            var v4 = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));
            Assert.True(res.Success, res.Message);

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8);

            Assert.DoesNotContain("ResourceMissingFaceIB", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ResourceFaceD", portIni, StringComparison.OrdinalIgnoreCase);
            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_NormalizesUint4StridePosBuffer_AndStripsIaDrawStmts_InPreSkinMorphDriver()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"v4_pos_stride4_{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "mod");
        var outZip = Path.Combine(tempRoot, "out.zip");
        var extractDir = Path.Combine(tempRoot, "extracted");
        Directory.CreateDirectory(srcDir);

        try
        {
            File.WriteAllBytes(Path.Combine(srcDir, "pos.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "blend.buf"), new byte[3 * 32]);
            File.WriteAllBytes(Path.Combine(srcDir, "tc.buf"), new byte[3 * 24]);
            File.WriteAllBytes(Path.Combine(srcDir, "delta.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "body.ib"), new byte[3 * 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "body_d.dds"), CreateMinimalDdsBytes());

            File.WriteAllText(Path.Combine(srcDir, "morph.hlsl"), """
                Texture1D<float4> IniParams : register(t120);
                Buffer<uint> BasePos : register(t0);
                Buffer<uint> DeltaPos : register(t1);
                RWBuffer<uint> OutPos : register(u0);
                [numthreads(64, 1, 1)]
                void main(uint3 tid : SV_DispatchThreadID)
                {
                    uint idx = tid.x;
                    if (idx < 30)
                    {
                        float w = IniParams[162].x;
                        OutPos[idx] = BasePos[idx] + (uint)(w * (float)DeltaPos[idx]);
                    }
                }
                """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), """
                [Constants]
                global persist $slider = 0.5
                global $prev = -1

                [CustomShaderMorph]
                cs = morph.hlsl
                x162 = $slider
                cs-t0 = ref ResourcePosU32
                cs-t1 = ref ResourceDelta
                cs-u0 = ref ResourceMorphedPos
                dispatch = 1, 1, 1
                cs-u0 = null

                [CommandListDrive]
                if $prev != $slider
                    run = CustomShaderMorph
                    $prev = $slider
                endif
                vb0 = ref ResourceMorphedPos
                vb2 = ref ResourceBlend
                handling = skip
                draw = 3, 0

                [TextureOverride_VB_Pos]
                hash = 8688f9f0
                if DRAW_TYPE == 1
                    run = CommandListDrive
                endif

                [TextureOverride_VB_Tc]
                hash = a41c9122
                vb1 = ResourceTc

                [TextureOverride_IB_Body]
                hash = c0975bbf
                match_first_index = 0
                handling = skip
                ib = ResourceBodyIb
                Resource\ZZMI\Diffuse = ref ResourceBodyD
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0

                [ResourcePosU32]
                type = Buffer
                format = R32_UINT
                stride = 4
                filename = pos.buf
                [ResourceDelta]
                type = Buffer
                format = R32_UINT
                stride = 4
                filename = delta.buf
                [ResourceMorphedPos]
                type = RWBuffer
                format = R32_UINT
                array = 30
                [ResourceBlend]
                type = Buffer
                stride = 32
                filename = blend.buf
                [ResourceTc]
                type = Buffer
                stride = 24
                filename = tc.buf
                [ResourceBodyIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body.ib
                [ResourceBodyD]
                filename = body_d.dds
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([FindRepoProfilesDirectory()]);
            var v4 = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));
            Assert.True(res.Success, res.Message);

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8);

            var skinnedSec = System.Text.RegularExpressions.Regex.Match(
                portIni,
                @"^\[Resource_Body_SkinnedOut\]\r?\n(?<body>.*?)(?=^\[|\z)",
                System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.Singleline);
            Assert.True(skinnedSec.Success);
            Assert.Contains("stride = 40", skinnedSec.Groups["body"].Value, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("array = 3", skinnedSec.Groups["body"].Value, StringComparison.OrdinalIgnoreCase);

            var preSkinCmd = System.Text.RegularExpressions.Regex.Match(
                portIni,
                @"^\[CommandList_PreSkin_Body\]\r?\n(?<body>.*?)(?=^\[|\z)",
                System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.Singleline);
            Assert.True(preSkinCmd.Success);
            Assert.DoesNotContain("handling = skip", preSkinCmd.Groups["body"].Value, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("draw =", preSkinCmd.Groups["body"].Value, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("vb2 =", preSkinCmd.Groups["body"].Value, StringComparison.OrdinalIgnoreCase);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_HoistsStructured48ByteBonePaletteRewrite_InsideIfGuard_ToDx12PreSkin()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"v4_bones48_{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "mod");
        var outZip = Path.Combine(tempRoot, "out.zip");
        var extractDir = Path.Combine(tempRoot, "extracted");
        Directory.CreateDirectory(srcDir);

        try
        {
            File.WriteAllBytes(Path.Combine(srcDir, "pos.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "blend.buf"), new byte[3 * 32]);
            File.WriteAllBytes(Path.Combine(srcDir, "tc.buf"), new byte[3 * 24]);
            File.WriteAllBytes(Path.Combine(srcDir, "rig.buf"), new byte[16 * 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "body.ib"), new byte[3 * 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "body_d.dds"), CreateMinimalDdsBytes());

            File.WriteAllText(Path.Combine(srcDir, "bones48.hlsl"), """
                struct BoneMat {
                    float4 r0;
                    float4 r1;
                    float4 r2;
                };
                StructuredBuffer<BoneMat> OrigBones : register(t0);
                StructuredBuffer<float4> RigData : register(t1);
                RWStructuredBuffer<BoneMat> OutBones : register(u0);

                [numthreads(32, 1, 1)]
                void main(uint3 gtid : SV_GroupThreadID)
                {
                    uint cnt = 0, stride = 0;
                    OrigBones.GetDimensions(cnt, stride);
                    uint i = gtid.x;
                    if (i < cnt)
                    {
                        BoneMat b = OrigBones[i];
                        b.r0.w += RigData[0].x * 0.001f;
                        OutBones[i] = b;
                    }
                }
                """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), """
                [Constants]
                global $ran = 0

                [Present]
                $ran = 0

                [CustomShaderSkirtBones]
                cs = bones48.hlsl
                cs-t0 = ref ResourceOrigBones
                cs-t1 = ref ResourceRigData
                cs-u0 = ref ResourceOutBones
                dispatch = 1, 1, 1
                post cs-t0 = null
                post cs-t1 = null
                post cs-u0 = null

                [TextureOverride_VB_Pos]
                hash = 8688f9f0
                handling = skip
                if DRAW_TYPE == 1
                    if $ran == 0
                        $ran = 1
                        ResourceOrigBones = ref vs-t0
                        run = CustomShaderSkirtBones
                    endif
                    vs-t0 = ref ResourceOutBones
                    vb0 = ResourcePos
                    vb2 = ResourceBlend
                    Draw = 3, 0
                endif
                post ResourceOrigBones = null

                [TextureOverride_VB_Tc]
                hash = a41c9122
                vb1 = ResourceTc

                [TextureOverride_IB_Body]
                hash = c0975bbf
                match_first_index = 0
                handling = skip
                ib = ResourceBodyIb
                Resource\ZZMI\Diffuse = ref ResourceBodyD
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0

                [ResourceOrigBones]
                [ResourceRigData]
                type = StructuredBuffer
                stride = 16
                filename = rig.buf
                [ResourceOutBones]
                type = RWStructuredBuffer
                stride = 48
                array = 256
                [ResourcePos]
                type = Buffer
                stride = 40
                filename = pos.buf
                [ResourceBlend]
                type = Buffer
                stride = 32
                filename = blend.buf
                [ResourceTc]
                type = Buffer
                stride = 24
                filename = tc.buf
                [ResourceBodyIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body.ib
                [ResourceBodyD]
                filename = body_d.dds
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([FindRepoProfilesDirectory()]);
            var v4 = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));
            Assert.True(res.Success, res.Message);

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8);

            Assert.Contains("generic_dx12_palette_to_dx11_bones48.cso", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("generic_dx11_bones48_to_dx12_palette.cso", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[CustomShaderSkirtBones]", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("run = CustomShaderSkirtBones", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("stride = 48", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("array = 256", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(Path.Combine(extractDir, "shaders", "generic_dx12_palette_to_dx11_bones48.cso")));
            Assert.True(File.Exists(Path.Combine(extractDir, "shaders", "generic_dx11_bones48_to_dx12_palette.cso")));

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_PreservesConditionalGuard_OnSkipOnlyTextureOverride()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"v4_cond_skip_{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "mod");
        var outZip = Path.Combine(tempRoot, "out.zip");
        var extractDir = Path.Combine(tempRoot, "extracted");
        Directory.CreateDirectory(srcDir);

        try
        {
            File.WriteAllBytes(Path.Combine(srcDir, "pos.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "blend.buf"), new byte[3 * 32]);
            File.WriteAllBytes(Path.Combine(srcDir, "tc.buf"), new byte[3 * 24]);
            File.WriteAllBytes(Path.Combine(srcDir, "body.ib"), new byte[3 * 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "body_d.dds"), CreateMinimalDdsBytes());

            // Lindverne default skin: Body (8688f9f0 / c0975bbf) + conditional skip on Part4 (579862b0).
            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), """
                [Constants]
                global persist $HidePart = 0

                [KeyTogglePart]
                key = alt VK_UP
                type = cycle
                $HidePart = 0, 1

                [TextureOverride_VB_Pos]
                hash = 8688f9f0
                vb0 = ResourcePos
                vb2 = ResourceBlend
                handling = skip
                if DRAW_TYPE == 1
                    draw = 3, 0
                endif

                [TextureOverride_VB_Tc]
                hash = a41c9122
                vb1 = ResourceTc

                [TextureOverride_IB_Body]
                hash = c0975bbf
                match_first_index = 0
                handling = skip
                ib = ResourceBodyIb
                Resource\ZZMI\Diffuse = ref ResourceBodyD
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0

                [TextureOverride_HidePart4]
                hash = 579862b0
                if $HidePart == 1
                    handling = skip
                endif

                [ResourcePos]
                type = Buffer
                stride = 40
                filename = pos.buf
                [ResourceBlend]
                type = Buffer
                stride = 32
                filename = blend.buf
                [ResourceTc]
                type = Buffer
                stride = 24
                filename = tc.buf
                [ResourceBodyIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body.ib
                [ResourceBodyD]
                filename = body_d.dds
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([FindRepoProfilesDirectory()]);
            var v4 = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));
            Assert.True(res.Success, res.Message);

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8);

            var skipSec = System.Text.RegularExpressions.Regex.Match(
                portIni,
                @"^\[TextureOverride_Part4_Skip_1\]\r?\n(?<body>.*?)(?=^\[|\z)",
                System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.Singleline);
            Assert.True(skipSec.Success);
            Assert.Contains("if $HidePart == 1", skipSec.Groups["body"].Value, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("handling = skip", skipSec.Groups["body"].Value, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("endif", skipSec.Groups["body"].Value, StringComparison.OrdinalIgnoreCase);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_PreservesConditionalGuard_OnRangeSkipOnlyTextureOverride()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"v4_range_cond_skip_{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "mod");
        var outZip = Path.Combine(tempRoot, "out.zip");
        var extractDir = Path.Combine(tempRoot, "extracted");
        Directory.CreateDirectory(srcDir);

        try
        {
            File.WriteAllBytes(Path.Combine(srcDir, "pos.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "blend.buf"), new byte[3 * 32]);
            File.WriteAllBytes(Path.Combine(srcDir, "tc.buf"), new byte[3 * 24]);
            File.WriteAllBytes(Path.Combine(srcDir, "body.ib"), new byte[3 * 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "body_d.dds"), CreateMinimalDdsBytes());

            // Lindverne default skin: Body (8688f9f0 / c0975bbf) + range-scoped conditional skip on Part4 (579862b0)
            // with `match_first_index = 0` and multiple `if` guards (KB-057).
            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), """
                [Constants]
                global persist $HidePart = 0

                [KeyTogglePart]
                key = /
                type = cycle
                $HidePart = 0, 1, 2

                [TextureOverride_VB_Pos]
                hash = 8688f9f0
                vb0 = ResourcePos
                vb2 = ResourceBlend
                handling = skip
                if DRAW_TYPE == 1
                    draw = 3, 0
                endif

                [TextureOverride_VB_Tc]
                hash = a41c9122
                vb1 = ResourceTc

                [TextureOverride_IB_Body]
                hash = c0975bbf
                match_first_index = 0
                handling = skip
                ib = ResourceBodyIb
                Resource\ZZMI\Diffuse = ref ResourceBodyD
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0

                [TextureOverride_HidePart4_Range]
                hash = 579862b0
                match_first_index = 0
                if $HidePart == 1
                    handling = skip
                endif
                if $HidePart == 2
                    handling = skip
                endif

                [ResourcePos]
                type = Buffer
                stride = 40
                filename = pos.buf
                [ResourceBlend]
                type = Buffer
                stride = 32
                filename = blend.buf
                [ResourceTc]
                type = Buffer
                stride = 24
                filename = tc.buf
                [ResourceBodyIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body.ib
                [ResourceBodyD]
                filename = body_d.dds
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([FindRepoProfilesDirectory()]);
            var v4 = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));
            Assert.True(res.Success, res.Message);

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8);

            var skipSec = System.Text.RegularExpressions.Regex.Match(
                portIni,
                @"^\[TextureOverride_Part4_[^\]]*Draw\]\r?\n(?<body>.*?)(?=^\[|\z)",
                System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.Singleline);
            Assert.True(skipSec.Success, $"Expected Part4 Draw section in port_v2.ini:\n{portIni}");
            var secBody = skipSec.Groups["body"].Value;
            Assert.Contains("if $HidePart == 1", secBody, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("if $HidePart == 2", secBody, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("    handling = skip", secBody, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotMatch(new System.Text.RegularExpressions.Regex(@"^handling\s*=\s*skip\b", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase), secBody);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_PreservesSpacedCommandListDraws_AcrossMultiIniFlattening()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"v4_spaced_cmdlist_{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "mod");
        var outZip = Path.Combine(tempRoot, "out.zip");
        var extractDir = Path.Combine(tempRoot, "extracted");
        Directory.CreateDirectory(srcDir);

        try
        {
            File.WriteAllBytes(Path.Combine(srcDir, "pos.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "blend.buf"), new byte[3 * 32]);
            File.WriteAllBytes(Path.Combine(srcDir, "tc.buf"), new byte[3 * 24]);
            File.WriteAllBytes(Path.Combine(srcDir, "body.ib"), new byte[3 * 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "body_d.dds"), CreateMinimalDdsBytes());

            // Multi-INI mod with colliding `$active0` (forces NamespaceResolver flattening) and spaces in
            // CommandList section names (`CommandList_IB_My Mod_Body_Component1`, KB-063).
            File.WriteAllText(Path.Combine(srcDir, "My Mod.ini"), """
                [Constants]
                global $active0
                global persist $swap0 = 0

                [Present]
                post $active0 = 0

                [KeySwap0]
                condition = $active0 == 1
                key = 8
                type = cycle
                $swap0 = 0, 1

                [TextureOverride_VB_Pos]
                hash = 8688f9f0
                vb0 = ResourcePos
                vb2 = ResourceBlend
                handling = skip
                draw = 3, 0
                $active0 = 1

                [TextureOverride_VB_Tc]
                hash = a41c9122
                vb1 = ResourceTc

                [TextureOverride_IB_My Mod_Body_Component1]
                hash = c0975bbf
                match_first_index = 0
                handling = skip
                ib = ResourceBodyIb
                Resource\ZZMI\Diffuse = ref ResourceBodyD
                run = CommandList\ZZMI\SetTextures
                run = CommandList_IB_My Mod_Body_Component1

                [CommandList_IB_My Mod_Body_Component1]
                if $swap0 == 0
                    drawindexed = 3, 0, 0
                endif

                [ResourcePos]
                type = Buffer
                stride = 40
                filename = pos.buf
                [ResourceBlend]
                type = Buffer
                stride = 32
                filename = blend.buf
                [ResourceTc]
                type = Buffer
                stride = 24
                filename = tc.buf
                [ResourceBodyIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body.ib
                [ResourceBodyD]
                filename = body_d.dds
                """, Encoding.UTF8);

            // Second INI with colliding `global $active0` to trigger NamespaceResolver multi-INI flattening.
            File.WriteAllText(Path.Combine(srcDir, "My Mod_Tex.ini"), """
                [Constants]
                global $active0
                [Present]
                post $active0 = 0
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([FindRepoProfilesDirectory()]);
            var v4 = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));
            Assert.True(res.Success, res.Message);

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8);

            Assert.Contains("TextureOverride_PreSkin_Body", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("drawindexed = 3, 0, 0", portIni, StringComparison.OrdinalIgnoreCase);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_PreservesKeyAndCommandList_WhenHelpIniNotificationCoexistsWithStateUpdates()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"v4_helpini_state_{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "mod");
        var outZip = Path.Combine(tempRoot, "out.zip");
        var extractDir = Path.Combine(tempRoot, "extracted");
        Directory.CreateDirectory(srcDir);

        try
        {
            File.WriteAllBytes(Path.Combine(srcDir, "pos.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "blend.buf"), new byte[3 * 32]);
            File.WriteAllBytes(Path.Combine(srcDir, "tc.buf"), new byte[3 * 24]);
            File.WriteAllBytes(Path.Combine(srcDir, "body.ib"), new byte[3 * 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "body_d.dds"), CreateMinimalDdsBytes());

            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), """
                [Constants]
                global $active = 0
                global $creditinfo = 0
                global persist $outfit = 0
                global persist $Top = 0

                [Present]
                post $active = 0
                if $creditinfo == 0 && $active == 1
                    run = CommandListCreditInfo
                endif

                [KeyOutfitNext]
                condition = $active == 1
                key = alt .
                run = CommandListCycleOutfitNext

                [CommandListCreditInfo]
                pre Resource\ShaderFixes\help.ini\Notification = ResourceCreditInfo
                pre run = CustomShader\ShaderFixes\help.ini\FormatText
                pre $\ShaderFixes\help.ini\notification_timeout = time + 5.0
                $creditinfo = 1

                [CommandListCycleOutfitNext]
                if $outfit == 0
                    $outfit = 1
                else
                    $outfit = 0
                endif
                run = CommandListApplyOutfit

                [CommandListApplyOutfit]
                if $outfit == 0
                    $Top = 0
                    pre Resource\ShaderFixes\help.ini\Notification = ResourceOutfit0Info
                    pre run = CustomShader\ShaderFixes\help.ini\FormatText
                    pre $\ShaderFixes\help.ini\notification_timeout = time + 2.0
                elif $outfit == 1
                    $Top = 1
                    pre Resource\ShaderFixes\help.ini\Notification = ResourceOutfit1Info
                    pre run = CustomShader\ShaderFixes\help.ini\FormatText
                    pre $\ShaderFixes\help.ini\notification_timeout = time + 2.0
                endif

                [TextureOverride_VB_Pos]
                hash = 8688f9f0
                vb0 = ResourcePos
                vb2 = ResourceBlend
                handling = skip
                if DRAW_TYPE == 1
                    draw = 3, 0
                    $active = 1
                endif

                [TextureOverride_VB_Tc]
                hash = a41c9122
                vb1 = ResourceTc

                [TextureOverride_IB_Body]
                hash = c0975bbf
                match_first_index = 0
                handling = skip
                ib = ResourceBodyIb
                Resource\ZZMI\Diffuse = ref ResourceBodyD
                run = CommandList\ZZMI\SetTextures
                if $Top == 0
                    drawindexed = 3, 0, 0
                endif

                [ResourceCreditInfo]
                type = Buffer
                data = "Credit"
                [ResourceOutfit0Info]
                type = Buffer
                data = "Outfit 0"
                [ResourceOutfit1Info]
                type = Buffer
                data = "Outfit 1"
                [ResourcePos]
                type = Buffer
                stride = 40
                filename = pos.buf
                [ResourceBlend]
                type = Buffer
                stride = 32
                filename = blend.buf
                [ResourceTc]
                type = Buffer
                stride = 24
                filename = tc.buf
                [ResourceBodyIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body.ib
                [ResourceBodyD]
                filename = body_d.dds
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([FindRepoProfilesDirectory()]);
            var v4 = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));
            Assert.True(res.Success, res.Message);

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8);

            Assert.Contains("[KeyOutfitNext]", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[CommandListCycleOutfitNext]", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[CommandListApplyOutfit]", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("$Top = 1", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("CommandListCreditInfo", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(@"ShaderFixes\help.ini", portIni, StringComparison.OrdinalIgnoreCase);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_MergesDualSkinConditionalLightMaps_OnSharedIbPart()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"v4_dualskin_cond_lm_{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "mod");
        var outZip = Path.Combine(tempRoot, "out.zip");
        var extractDir = Path.Combine(tempRoot, "extracted");
        Directory.CreateDirectory(srcDir);

        try
        {
            File.WriteAllBytes(Path.Combine(srcDir, "body_pos.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "body_blend.buf"), new byte[3 * 32]);
            File.WriteAllBytes(Path.Combine(srcDir, "body_tc.buf"), new byte[3 * 20]);
            File.WriteAllBytes(Path.Combine(srcDir, "body.ib"), new byte[3 * 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "extra_pos.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "extra_blend.buf"), new byte[3 * 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "extra_tc.buf"), new byte[3 * 20]);
            File.WriteAllBytes(Path.Combine(srcDir, "extra.ib"), new byte[3 * 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "d.dds"), CreateMinimalDdsBytes());
            File.WriteAllBytes(Path.Combine(srcDir, "at5.dds"), CreateMinimalDdsBytes());
            File.WriteAllBytes(Path.Combine(srcDir, "bt5.dds"), CreateMinimalDdsBytes());
            File.WriteAllBytes(Path.Combine(srcDir, "at5a.dds"), CreateMinimalDdsBytes());
            File.WriteAllBytes(Path.Combine(srcDir, "bt5a.dds"), CreateMinimalDdsBytes());

            // Aria dual-skin robot mod: Form2Body (`046400d3` -> shared DX12 IB `e5209571`) + Form2Extra (`ac9c2ebb`)
            // with strictly-conditional LightMap overrides for both Dissonance (`263f8811`/`99f9094c`, `$active4 == 1`)
            // and default robot (`ba534b39`/`a588ea59`, `$active4 == 0`) (KB-064).
            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), """
                [Constants]
                global $active4 = 0
                global persist $T5 = 0

                [Present]
                post $active4 = 0

                [KeySwapT5]
                key = 9
                type = cycle
                $T5 = 0, 1

                [TextureOverride_VB_Body_Pos]
                hash = 608bff86
                vb0 = ResourceBodyPos
                vb2 = ResourceBodyBlend
                handling = skip
                draw = 3, 0

                [TextureOverride_VB_Body_Tc]
                hash = b019dae2
                vb1 = ResourceBodyTc

                [TextureOverride_VB_Extra_Pos]
                hash = 09998ea7
                vb0 = ResourceExtraPos
                vb2 = ResourceExtraBlend
                handling = skip
                draw = 3, 0

                [TextureOverride_VB_Extra_Tc]
                hash = 9f6fa4fe
                vb1 = ResourceExtraTc

                [TextureOverride_IB_A]
                hash = ac9c2ebb
                $active4 = 1

                [TextureOverride_IB_Body]
                hash = 046400d3
                match_first_index = 0
                handling = skip
                ib = ResourceBodyIb
                Resource\ZZMI\Diffuse = ref ResourceD
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0

                [TextureOverride_IB_Extra]
                hash = ac9c2ebb
                match_first_index = 0
                handling = skip
                ib = ResourceExtraIb
                drawindexed = 3, 0, 0

                [TextureOverride_T5a]
                hash = 263f8811
                if $T5 == 0 && $active4 == 1
                    this = ResourceAT5a
                endif
                if $T5 == 1 && $active4 == 1
                    this = ResourceBT5a
                endif

                [TextureOverride_T5a.1024]
                hash = 99f9094c
                if $T5 == 0 && $active4 == 1
                    this = ResourceAT5a
                endif
                if $T5 == 1 && $active4 == 1
                    this = ResourceBT5a
                endif

                [TextureOverride_T5b]
                hash = ba534b39
                if $T5 == 0 && $active4 == 0
                    this = ResourceAT5
                endif
                if $T5 == 1 && $active4 == 0
                    this = ResourceBT5
                endif

                [TextureOverride_T5b.1024]
                hash = a588ea59
                if $T5 == 0 && $active4 == 0
                    this = ResourceAT5
                endif
                if $T5 == 1 && $active4 == 0
                    this = ResourceBT5
                endif

                [ResourceBodyPos]
                type = Buffer
                stride = 40
                filename = body_pos.buf
                [ResourceBodyBlend]
                type = Buffer
                stride = 32
                filename = body_blend.buf
                [ResourceBodyTc]
                type = Buffer
                stride = 20
                filename = body_tc.buf
                [ResourceBodyIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body.ib
                [ResourceExtraPos]
                type = Buffer
                stride = 40
                filename = extra_pos.buf
                [ResourceExtraBlend]
                type = Buffer
                stride = 4
                filename = extra_blend.buf
                [ResourceExtraTc]
                type = Buffer
                stride = 20
                filename = extra_tc.buf
                [ResourceExtraIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = extra.ib
                [ResourceD]
                filename = d.dds
                [ResourceAT5]
                filename = at5.dds
                [ResourceBT5]
                filename = bt5.dds
                [ResourceAT5a]
                filename = at5a.dds
                [ResourceBT5a]
                filename = bt5a.dds
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([FindRepoProfilesDirectory()]);
            var v4 = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));
            Assert.True(res.Success, res.Message);

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8);

            var bodyDraw = System.Text.RegularExpressions.Regex.Match(
                portIni,
                @"^\[TextureOverride_Form2Body_Form2BodyA_\d+Draw\]\r?\n(?<body>.*?)(?=^\[|\z)",
                System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.Singleline);
            Assert.True(bodyDraw.Success, $"Expected Form2BodyA Draw section in port_v2.ini:\n{portIni}");
            var secBody = bodyDraw.Groups["body"].Value;
            Assert.Contains("Resource\\PB\\LightMap = ref ResourceAT5a", secBody, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Resource\\PB\\LightMap = ref ResourceBT5a", secBody, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Resource\\PB\\LightMap = ref ResourceAT5", secBody, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Resource\\PB\\LightMap = ref ResourceBT5", secBody, StringComparison.OrdinalIgnoreCase);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_DefersTwoStageLiveMorphRetarget_FromSingleStagePreSkinMorphChain()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"v4_livemorph_defer_{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "mod");
        var outZip = Path.Combine(tempRoot, "out.zip");
        var extractDir = Path.Combine(tempRoot, "extracted");
        Directory.CreateDirectory(srcDir);

        try
        {
            File.WriteAllBytes(Path.Combine(srcDir, "pos.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "blend.buf"), new byte[3 * 32]);
            File.WriteAllBytes(Path.Combine(srcDir, "tc.buf"), new byte[3 * 24]);
            File.WriteAllBytes(Path.Combine(srcDir, "neutral.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "probes.buf"), new byte[3 * 12]);
            File.WriteAllBytes(Path.Combine(srcDir, "weights.buf"), new byte[4 * 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "morph.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "body.ib"), new byte[3 * 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "body_d.dds"), CreateMinimalDdsBytes());

            File.WriteAllText(Path.Combine(srcDir, "recover.hlsl"), """
                struct Vert { float3 p; float3 n; float4 t; };
                StructuredBuffer<Vert> Cur : register(t50);
                StructuredBuffer<Vert> Neutral : register(t51);
                StructuredBuffer<float3> Probes : register(t54);
                RWStructuredBuffer<float> Weights : register(u6);
                [numthreads(1, 1, 1)]
                void main(uint3 tid : SV_DispatchThreadID)
                {
                    uint cnt, str;
                    Cur.GetDimensions(cnt, str);
                    if (tid.x < 4 && cnt > 0)
                        Weights[tid.x] = dot(Cur[0].p - Neutral[0].p, Probes[0]);
                }
                """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(srcDir, "apply.hlsl"), """
                struct Vert { float3 p; float3 n; float4 t; };
                StructuredBuffer<Vert> Basis : register(t52);
                StructuredBuffer<Vert> Delta : register(t54);
                StructuredBuffer<float> Weights : register(t55);
                RWByteAddressBuffer OutVerts : register(u0);
                [numthreads(64, 1, 1)]
                void main(uint3 tid : SV_DispatchThreadID)
                {
                    uint i = tid.x;
                    if (i < 3)
                    {
                        float3 p = Basis[i].p + Weights[0] * Delta[i].p;
                        OutVerts.Store3(i * 40, asuint(p));
                        OutVerts.Store3(i * 40 + 12, asuint(Basis[i].n));
                        OutVerts.Store4(i * 40 + 24, asuint(Basis[i].t));
                    }
                }
                """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), """
                [TextureOverride_VB_Pos]
                hash = 8688f9f0
                handling = skip
                if DRAW_TYPE == 1
                    ResourceCur = copy vb0
                    run = CustomShaderRecover
                    run = CustomShaderApply
                    vb0 = ResourceMorphed
                    vb2 = ResourceBlend
                    Draw = 3, 0
                endif

                [TextureOverride_VB_Tc]
                hash = a41c9122
                vb1 = ResourceTc

                [TextureOverride_IB_Body]
                hash = c0975bbf
                match_first_index = 0
                handling = skip
                ib = ResourceBodyIb
                Resource\ZZMI\Diffuse = ref ResourceBodyD
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0

                [CustomShaderRecover]
                cs = recover.hlsl
                cs-t50 = ref ResourceCur
                cs-t51 = ref ResourceNeutral
                cs-t54 = ref ResourceProbes
                cs-u6 = ref ResourceWeights
                dispatch = 4, 1, 1

                [CustomShaderApply]
                cs = apply.hlsl
                cs-t52 = ref ResourceBasis
                cs-t54 = ref ResourceDelta
                cs-t55 = ref ResourceWeights
                cs-u0 = ref ResourceMorphed
                dispatch = 1, 1, 1

                [ResourceCur]
                [ResourceNeutral]
                type = StructuredBuffer
                stride = 40
                filename = neutral.buf
                [ResourceProbes]
                type = StructuredBuffer
                stride = 12
                filename = probes.buf
                [ResourceWeights]
                type = StructuredBuffer
                stride = 4
                filename = weights.buf
                [ResourceBasis]
                type = StructuredBuffer
                stride = 40
                filename = pos.buf
                [ResourceDelta]
                type = StructuredBuffer
                stride = 40
                filename = morph.buf
                [ResourceMorphed]
                type = ByteAddressBuffer
                stride = 40
                filename = pos.buf
                [ResourceBlend]
                type = Buffer
                stride = 32
                filename = blend.buf
                [ResourceTc]
                type = Buffer
                stride = 24
                filename = tc.buf
                [ResourceBodyIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body.ib
                [ResourceBodyD]
                filename = body_d.dds
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([FindRepoProfilesDirectory()]);
            var v4 = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));
            Assert.True(res.Success, res.Message);

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8);

            Assert.Contains("CustomShader_Body_MorphRecover", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("CustomShader_Body_MorphApply", portIni, StringComparison.OrdinalIgnoreCase);
            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_RecognizesConditionalCustomLbsSkinning_PerPartWithoutCrossPartFallback()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"v4_cond_lbs_{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "mod");
        var outZip = Path.Combine(tempRoot, "out.zip");
        var extractDir = Path.Combine(tempRoot, "extracted");
        Directory.CreateDirectory(srcDir);
        try
        {
            File.WriteAllBytes(Path.Combine(srcDir, "body_pos.buf"), new byte[10 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "body_blend.buf"), new byte[10 * 32]);
            File.WriteAllBytes(Path.Combine(srcDir, "body_tc.buf"), new byte[10 * 20]);
            File.WriteAllBytes(Path.Combine(srcDir, "body.ib"), new byte[3 * 4]);

            File.WriteAllBytes(Path.Combine(srcDir, "horns_pos.buf"), new byte[4 * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "horns_blend.buf"), new byte[4 * 32]);
            File.WriteAllBytes(Path.Combine(srcDir, "horns_tc.buf"), new byte[4 * 20]);
            File.WriteAllBytes(Path.Combine(srcDir, "horns.ib"), new byte[3 * 4]);

            File.WriteAllText(Path.Combine(srcDir, "skin.hlsl"), """
                Buffer<float4> BoneBuf : register(t0);
                Texture1D<float4> IniParams : register(t120);
                struct Position { float3 position; float3 normal; float4 tangent; };
                struct Blend { float4 weights; int4 indices; };
                StructuredBuffer<Position> BasePos : register(t1);
                StructuredBuffer<Blend> BlendBuf : register(t2);
                RWStructuredBuffer<Position> OutPos : register(u0);
                [numthreads(64, 1, 1)]
                void main(uint3 threadID : SV_DispatchThreadID)
                {
                    uint vid = threadID.x;
                    if (vid >= 4) return;
                    float3 v0 = BasePos[vid].position;
                    float3 v1 = BasePos[vid].normal;
                    float4 v2 = BasePos[vid].tangent;
                    float4 v3 = BlendBuf[vid].weights;
                    int4   v4 = BlendBuf[vid].indices;
                    int4 b3 = v4 * int4(3, 3, 3, 3);
                    float4 m0 = v3.x * BoneBuf.Load(b3.x) + v3.y * BoneBuf.Load(b3.y) + v3.z * BoneBuf.Load(b3.z) + v3.w * BoneBuf.Load(b3.w);
                    float4 m1 = v3.x * BoneBuf.Load(b3.x + 1) + v3.y * BoneBuf.Load(b3.y + 1) + v3.z * BoneBuf.Load(b3.z + 1) + v3.w * BoneBuf.Load(b3.w + 1);
                    float4 m2 = v3.x * BoneBuf.Load(b3.x + 2) + v3.y * BoneBuf.Load(b3.y + 2) + v3.z * BoneBuf.Load(b3.z + 2) + v3.w * BoneBuf.Load(b3.w + 2);
                    float4 p4 = float4(v0, 1.0);
                    Position o;
                    o.position = float3(dot(p4, m0), dot(p4, m1), dot(p4, m2));
                    o.normal   = float3(dot(v1, m0.xyz), dot(v1, m1.xyz), dot(v1, m2.xyz));
                    o.tangent  = float4(dot(v2.xyz, m0.xyz), dot(v2.xyz, m1.xyz), dot(v2.xyz, m2.xyz), v2.w);
                    OutPos[vid] = o;
                }
                """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), """
                [Constants]
                global persist $neck_fur = 0
                global persist $horns = 0

                [TextureOverrideBodyPosition]
                hash = 9d012702
                handling = skip
                run = CommandListBodyCSPose

                [CommandListBodyCSPose]
                cs-t0 = copy vs-t0
                cs-t1 = copy ResourceBodyPos
                cs-t2 = copy ResourceBodyBlend
                cs-u0 = copy ResourceBodyPosed
                run = CustomShaderLbsSkinning

                [TextureOverrideBodyIB]
                hash = c0975bbf
                match_first_index = 0
                vb0 = ResourceBodyPosed
                vb1 = ResourceBodyTc
                vb3 = ResourceBodyPosed
                ib = ResourceBodyIb
                handling = skip
                drawindexed = 3, 0, 0

                [TextureOverrideHornsPosition]
                hash = 482b0998
                if $neck_fur == 0 || $horns == 1
                    handling = skip
                    run = CommandListHornsCSPose
                endif

                [CommandListHornsCSPose]
                cs-t0 = copy vs-t0
                cs-t1 = copy ResourceHornsPos
                cs-t2 = copy ResourceHornsBlend
                cs-u0 = copy ResourceHornsPosed
                run = CustomShaderLbsSkinning

                [TextureOverrideHornsIB]
                hash = 41a44a7a
                match_first_index = 0
                if $neck_fur == 0 || $horns == 1
                    vb0 = ResourceHornsPosed
                    vb1 = ResourceHornsTc
                    vb3 = ResourceHornsPosed
                    ib = ResourceHornsIb
                    handling = skip
                    drawindexed = 3, 0, 0
                endif

                [CustomShaderLbsSkinning]
                cs = skin.hlsl
                dispatch = 1, 1, 1

                [ResourceBodyPos]
                type = StructuredBuffer
                stride = 40
                filename = body_pos.buf
                [ResourceBodyBlend]
                type = StructuredBuffer
                stride = 32
                filename = body_blend.buf
                [ResourceBodyPosed]
                type = StructuredBuffer
                stride = 40
                array = 10
                [ResourceBodyTc]
                type = Buffer
                stride = 20
                filename = body_tc.buf
                [ResourceBodyIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body.ib

                [ResourceHornsPos]
                type = StructuredBuffer
                stride = 40
                filename = horns_pos.buf
                [ResourceHornsBlend]
                type = StructuredBuffer
                stride = 32
                filename = horns_blend.buf
                [ResourceHornsPosed]
                type = StructuredBuffer
                stride = 40
                array = 4
                [ResourceHornsTc]
                type = Buffer
                stride = 20
                filename = horns_tc.buf
                [ResourceHornsIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = horns.ib
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([FindRepoProfilesDirectory()]);
            var v4 = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));
            Assert.True(res.Success, res.Message);
            Assert.DoesNotContain(res.Warnings ?? [], w => w.Contains("TextureOverrideHornsPosition", StringComparison.OrdinalIgnoreCase));

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8);

            Assert.Contains("horns_pos.buf", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("horns_blend.buf", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Matches(@"\[Resource_Part3_Position\][\s\S]*?filename\s*=\s*PortMeshes\\horns_pos\.buf", portIni);
            Assert.Matches(@"\[Resource_Part3_Blend\][\s\S]*?filename\s*=\s*PortMeshes\\horns_blend\.buf", portIni);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_SplitsHybridSo0BorrowedDraw_WhenPrefixUsesCommandListAndProducerHasTextureStub()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pb-v4-hybrid-so0-cmdlist-{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "src");
        var outZip = Path.Combine(tempRoot, "out.zip");
        var extractDir = Path.Combine(tempRoot, "extract");
        Directory.CreateDirectory(srcDir);

        try
        {
            File.WriteAllBytes(Path.Combine(srcDir, "outfit_pos.buf"), new byte[40 * 12]);
            File.WriteAllBytes(Path.Combine(srcDir, "outfit_blend.buf"), new byte[32 * 12]);
            File.WriteAllBytes(Path.Combine(srcDir, "outfit_tc.buf"), new byte[20 * 12]);
            File.WriteAllBytes(Path.Combine(srcDir, "outfit_a.ib"), new byte[4 * 6]);
            File.WriteAllBytes(Path.Combine(srcDir, "skin_pos.buf"), new byte[40 * 10]);
            File.WriteAllBytes(Path.Combine(srcDir, "skin_blend.buf"), new byte[32 * 10]);
            File.WriteAllBytes(Path.Combine(srcDir, "skin_tc.buf"), new byte[20 * 10]);
            File.WriteAllBytes(Path.Combine(srcDir, "skin_a.ib"), new byte[4 * 6]);

            File.WriteAllText(Path.Combine(srcDir, "Yuzuha.ini"), """
                [ResourceBodyVB0]

                [TextureOverrideYuzuhaOutfitBlend]
                hash = 0db66603
                handling = skip
                vb2 = ResourceYuzuhaOutfitBlend
                if DRAW_TYPE == 1
                    vb0 = ResourceYuzuhaOutfitPosition
                    ResourceBodyVB0 = ref so0
                    draw = 12, 0
                endif

                [TextureOverrideYuzuhaOutfitTexcoord]
                hash = 688588f1
                vb1 = ResourceYuzuhaOutfitTexcoord

                [TextureOverrideYuzuhaOutfitVLR]
                hash = 2a99e69b
                override_vertex_count = 12
                override_byte_stride = 92

                [TextureOverrideYuzuhaSkinBlend]
                hash = 6fe5c40e
                handling = skip
                vb2 = ResourceYuzuhaSkinBlend
                if DRAW_TYPE == 1
                    vb0 = ResourceYuzuhaSkinPosition
                    draw = 10, 0
                endif

                [TextureOverrideYuzuhaSkinTexcoord]
                hash = 882cf302
                vb1 = ResourceYuzuhaSkinTexcoord

                [TextureOverrideYuzuhaSkinVLR]
                hash = 93b3c078
                override_vertex_count = 10
                override_byte_stride = 92

                [TextureOverrideYuzuhaOutfitIB]
                hash = 5144c409
                handling = skip

                [TextureOverrideYuzuhaOutfitA]
                hash = 5144c409
                match_first_index = 0
                run = CommandListSkinTexture

                [TextureOverrideYuzuhaOutfitB]
                hash = 5144c409
                match_first_index = 17364
                ib = null

                [TextureOverrideYuzuhaSkinIB]
                hash = 73757570
                handling = skip

                [TextureOverrideYuzuhaSkinA]
                hash = 73757570
                match_first_index = 0
                ib = ResourceYuzuhaSkinAIB
                run = CommandListYuzuhaSkinA

                ib = ResourceYuzuhaOutfitAIB
                vb0 = ResourceBodyVB0
                vb1 = ResourceYuzuhaOutfitTexcoord
                vb2 = ResourceYuzuhaOutfitBlend
                vb3 = ResourceBodyVB0
                run = CommandListYuzuhaOutfitA

                [CommandListYuzuhaSkinA]
                drawindexed = 6, 0, 0

                [CommandListYuzuhaOutfitA]
                drawindexed = 6, 0, 0

                [ResourceYuzuhaOutfitPosition]
                type = Buffer
                stride = 40
                filename = outfit_pos.buf

                [ResourceYuzuhaOutfitBlend]
                type = Buffer
                stride = 32
                filename = outfit_blend.buf

                [ResourceYuzuhaOutfitTexcoord]
                type = Buffer
                stride = 20
                filename = outfit_tc.buf

                [ResourceYuzuhaOutfitAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = outfit_a.ib

                [ResourceYuzuhaSkinPosition]
                type = Buffer
                stride = 40
                filename = skin_pos.buf

                [ResourceYuzuhaSkinBlend]
                type = Buffer
                stride = 32
                filename = skin_blend.buf

                [ResourceYuzuhaSkinTexcoord]
                type = Buffer
                stride = 20
                filename = skin_tc.buf

                [ResourceYuzuhaSkinAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = skin_a.ib
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([FindRepoProfilesDirectory()]);
            var v4 = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));
            Assert.True(res.Success, res.Message);

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8);

            // Body PreSkin producer must be emitted and bound before CommandListYuzuhaOutfitA inside LegsA.
            Assert.Contains("[TextureOverride_PreSkin_Body]", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Resource_Body_SkinnedOut", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("drawindexed = 17364, 0, 0", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Matches(@"vb0\s*=\s*Resource_Body_SkinnedOut[\s\S]*?run\s*=\s*CommandListYuzuhaOutfitA", portIni);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_MatchesYuzuhaTanukiBodyDx11TextureHashes()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pb-v4-yuzuha-tanuki-tex-{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "src");
        var outZip = Path.Combine(tempRoot, "out.zip");
        var extractDir = Path.Combine(tempRoot, "extract");
        Directory.CreateDirectory(srcDir);

        try
        {
            File.WriteAllBytes(Path.Combine(srcDir, "pos.buf"), new byte[40 * 8]);
            File.WriteAllBytes(Path.Combine(srcDir, "blend.buf"), new byte[32 * 8]);
            File.WriteAllBytes(Path.Combine(srcDir, "tc.buf"), new byte[20 * 8]);
            File.WriteAllBytes(Path.Combine(srcDir, "body.ib"), new byte[4 * 6]);
            File.WriteAllBytes(Path.Combine(srcDir, "diff.dds"), [0x44, 0x44, 0x53, 0x20, 0x7C, 0x00, 0x00, 0x00]);
            File.WriteAllBytes(Path.Combine(srcDir, "light.dds"), [0x44, 0x44, 0x53, 0x20, 0x7C, 0x00, 0x00, 0x00]);
            File.WriteAllBytes(Path.Combine(srcDir, "mat.dds"), [0x44, 0x44, 0x53, 0x20, 0x7C, 0x00, 0x00, 0x00]);

            File.WriteAllText(Path.Combine(srcDir, "Yuzuha_C1.ini"), """
                [TextureOverride_b298482d_VLR]
                hash = 07437c27
                override_byte_stride = 40
                override_vertex_count = 8
                uav_byte_stride = 4

                [TextureOverride_VB_b298482d_Position]
                hash = 2a7b9144
                vb0 = ResourceBodyPos
                vb2 = ResourceBodyBlend
                handling = skip
                draw = 8, 0

                [TextureOverride_VB_b298482d_Texcoord]
                hash = 0c9062c5
                vb1 = ResourceBodyTc

                [TextureOverride_VB_b298482d_Blend]
                hash = 523cf99d

                [TextureOverride_IB_b298482d_Component1]
                hash = b298482d
                match_first_index = 0
                handling = skip
                ib = ResourceBodyIb
                run = CommandListSkinTexture
                drawindexed = 6, 0, 0

                [TextureOverride_4f4c2b65]
                hash = 4f4c2b65
                this = ResourceDiff

                [TextureOverride_c3e64779]
                hash = c3e64779
                this = ResourceLight

                [TextureOverride_ac2f3dcb]
                hash = ac2f3dcb
                this = ResourceMat

                [ResourceBodyPos]
                type = Buffer
                stride = 40
                filename = pos.buf
                [ResourceBodyBlend]
                type = Buffer
                stride = 32
                filename = blend.buf
                [ResourceBodyTc]
                type = Buffer
                stride = 20
                filename = tc.buf
                [ResourceBodyIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body.ib
                [ResourceDiff]
                filename = diff.dds
                [ResourceLight]
                filename = light.dds
                [ResourceMat]
                filename = mat.dds
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([FindRepoProfilesDirectory()]);
            var v4 = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));
            Assert.True(res.Success, res.Message);
            Assert.DoesNotContain(res.Warnings ?? [], w => w.Contains("疑似缺少历史贴图哈希", StringComparison.OrdinalIgnoreCase));

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8);

            Assert.Contains(@"Resource\PB\Diffuse = ref ResourceDiff", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(@"Resource\PB\LightMap = ref ResourceLight", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(@"Resource\PB\MaterialMap = ref ResourceMat", portIni, StringComparison.OrdinalIgnoreCase);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void V4Converter_FlushesSetTexturesAfterCommandList_WhenSetTexturesIsOnlyInsideConditionalBranch()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pb-v4-cond-settextures-{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "src");
        var outZip = Path.Combine(tempRoot, "out.zip");
        var extractDir = Path.Combine(tempRoot, "extract");
        Directory.CreateDirectory(srcDir);

        try
        {
            File.WriteAllBytes(Path.Combine(srcDir, "hair_pos.buf"), new byte[40 * 8]);
            File.WriteAllBytes(Path.Combine(srcDir, "hair_blend.buf"), new byte[32 * 8]);
            File.WriteAllBytes(Path.Combine(srcDir, "hair_tc.buf"), new byte[20 * 8]);
            File.WriteAllBytes(Path.Combine(srcDir, "hair_a.ib"), new byte[4 * 6]);
            File.WriteAllBytes(Path.Combine(srcDir, "diff.dds"), [0x44, 0x44, 0x53, 0x20, 0x7C, 0x00, 0x00, 0x00]);

            File.WriteAllText(Path.Combine(srcDir, "Yuzuha.ini"), """
                [TextureOverrideYuzuhaHairBlend]
                hash = 606c88ae
                handling = skip
                vb2 = ResourceYuzuhaHairBlend
                if DRAW_TYPE == 1
                    vb0 = ResourceYuzuhaHairPosition
                    draw = 8, 0
                endif

                [TextureOverrideYuzuhaHairTexcoord]
                hash = dc2821dc
                vb1 = ResourceYuzuhaHairTexcoord

                [TextureOverrideYuzuhaHairIB]
                hash = 7a504287
                handling = skip

                [TextureOverrideYuzuhaHairA]
                hash = 7a504287
                match_first_index = 0
                ib = ResourceYuzuhaHairAIB
                run = CommandListRunSlotFix
                run = CommandListYuzuhaHairA

                [CommandListYuzuhaHairA]
                drawindexed = 6, 0, 0

                [CommandListRunSlotFix]
                if CommandListSlotFix !== null
                    Resource\ZZMI\Diffuse = ResourceYuzuhaDiffuse
                    run = CommandList\ZZMI\SetTextures
                else
                    ps-t3 = ref ResourceYuzuhaDiffuse
                endif

                [ResourceYuzuhaHairPosition]
                type = Buffer
                stride = 40
                filename = hair_pos.buf
                [ResourceYuzuhaHairBlend]
                type = Buffer
                stride = 32
                filename = hair_blend.buf
                [ResourceYuzuhaHairTexcoord]
                type = Buffer
                stride = 20
                filename = hair_tc.buf
                [ResourceYuzuhaHairAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = hair_a.ib
                [ResourceYuzuhaDiffuse]
                filename = diff.dds
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([FindRepoProfilesDirectory()]);
            var v4 = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var res = v4.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));
            Assert.True(res.Success, res.Message);

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8);

            Assert.Matches(@"run\s*=\s*CommandListRunSlotFix\r?\n\s*run\s*=\s*CommandList\\PB\\SetTextures\r?\n\s*run\s*=\s*CommandListYuzuhaHairA", portIni);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void ConvertToDx12Zip_InPlaceVsCb1BorrowInheritingConsumerShader_StaysInConsumerWithPersistentSkinnedOut()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pb-v4-inplace-vscb1-{Guid.NewGuid():N}");
        var srcDir = Path.Combine(tempRoot, "src");
        var outDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(srcDir);

        try
        {
            var profilesDir = FindRepoProfilesDirectory();
            var shadersDir = FindRepoBundledShadersDirectory();

            // Minimal valid 40-byte position, 32-byte blend, 24-byte texcoord, R32_UINT IBs, and tiny DDS.
            File.WriteAllBytes(Path.Combine(srcDir, "BodyPos.buf"), new byte[40 * 6]);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyBlend.buf"), new byte[32 * 6]);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyTex.buf"), new byte[24 * 6]);
            File.WriteAllBytes(Path.Combine(srcDir, "HeadPos.buf"), new byte[40 * 6]);
            File.WriteAllBytes(Path.Combine(srcDir, "HeadBlend.buf"), new byte[32 * 6]);
            File.WriteAllBytes(Path.Combine(srcDir, "HeadTex.buf"), new byte[24 * 6]);

            var ibBytes = new byte[4 * 6];
            for (var idx = 0; idx < 6; idx++) BitConverter.TryWriteBytes(ibBytes.AsSpan(idx * 4, 4), (uint)idx);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyA.ib"), ibBytes);
            File.WriteAllBytes(Path.Combine(srcDir, "HeadA.ib"), ibBytes);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyDiff.dds"), new byte[128]);
            File.WriteAllBytes(Path.Combine(srcDir, "HeadDiff.dds"), new byte[128]);

            // Vivian Banshee default skin:
            //   Hair (c1500c51, DX11 cd609d98) = upper body skin shader (consumer)
            //   Body (be6302cd, DX11 c4eb6168) = head/hair shader (producer)
            // Consumer borrows producer's vb0 + vs-cb1 WITHOUT rebinding textures so lower body shares consumer's shader & ps-cb*.
            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), """
                [TextureOverrideBodyPos]
                hash = 64a6b06d
                handling = skip
                vb0 = ResourceBodyPos
                vb2 = ResourceBodyBlend
                draw = 6, 0

                [TextureOverrideBodyTex]
                hash = 55dae493
                vb1 = ResourceBodyTex

                [TextureOverrideHeadPos]
                hash = 71d0dfd9
                handling = skip
                vb0 = ResourceHeadPos
                vb2 = ResourceHeadBlend
                draw = 6, 0

                [TextureOverrideHeadTex]
                hash = 406beb54
                vb1 = ResourceHeadTex

                [TextureOverrideBodyIB]
                hash = cd609d98
                handling = skip

                [TextureOverrideBodyA]
                hash = cd609d98
                match_first_index = 0
                ib = ResourceBodyAIB
                ps-t3 = ResourceBodyDiff
                drawindexed = 3, 0, 0
                ib = ResourceHeadAIB
                vb0 = ResourceVirtualHeadPos
                vb1 = ResourceHeadTex
                vb2 = ResourceHeadBlend
                ResourceTmpCB1 = ref vs-cb1
                vs-cb1 = ResourceHeadCB1
                drawindexed = 3, 3, 0
                vs-cb1 = ResourceTmpCB1

                [TextureOverrideHeadIB]
                hash = c4eb6168
                handling = skip

                [TextureOverrideHeadA]
                hash = c4eb6168
                match_first_index = 0
                ResourceVirtualHeadPos = copy vb0
                ResourceHeadCB1 = copy vs-cb1 unless_null
                ib = ResourceHeadAIB
                ps-t3 = ResourceHeadDiff
                drawindexed = 3, 0, 0

                [ResourceVirtualHeadPos]
                [ResourceHeadCB1]
                [ResourceTmpCB1]
                [ResourceBodyPos]
                type = Buffer
                stride = 40
                filename = BodyPos.buf
                [ResourceBodyBlend]
                type = Buffer
                stride = 32
                filename = BodyBlend.buf
                [ResourceBodyTex]
                type = Buffer
                stride = 24
                filename = BodyTex.buf
                [ResourceHeadPos]
                type = Buffer
                stride = 40
                filename = HeadPos.buf
                [ResourceHeadBlend]
                type = Buffer
                stride = 32
                filename = HeadBlend.buf
                [ResourceHeadTex]
                type = Buffer
                stride = 24
                filename = HeadTex.buf
                [ResourceBodyAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = BodyA.ib
                [ResourceHeadAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = HeadA.ib
                [ResourceBodyDiff]
                filename = BodyDiff.dds
                [ResourceHeadDiff]
                filename = HeadDiff.dds
                """, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([profilesDir]);
            var autoConv = new Dx11AutoConverterService(profileSvc, shadersDir);
            var outZip = Path.Combine(tempRoot, "out.zip");
            var res = autoConv.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(ModName: "VivianInPlaceCb1Test", EngineVersion: ConverterEngineVersion.V4, EnableProfileAutoLearn: false));

            Assert.True(res.Success, res.Message);
            ZipFile.ExtractToDirectory(outZip, outDir);
            var ini = File.ReadAllText(Path.Combine(outDir, "port_v2.ini"), Encoding.UTF8);

            // Producer's SkinnedOut must be persistent (not command_list) for cross-draw vb0 binding.
            var bodySkinnedIdx = ini.IndexOf("[Resource_Body_SkinnedOut]", StringComparison.Ordinal);
            var bodyNextIdx = ini.IndexOf("[CustomShader_Body_Skin]", StringComparison.Ordinal);
            Assert.True(bodySkinnedIdx > 0 && bodyNextIdx > bodySkinnedIdx);
            Assert.DoesNotContain("compute_scope = command_list", ini[bodySkinnedIdx..bodyNextIdx], StringComparison.OrdinalIgnoreCase);

            // Consumer (HairA / c1500c51) must keep the borrowed draw in-place with producer's SkinnedOut, Texcoord, Blend, and vs-cb1.
            var hairDrawIdx = ini.IndexOf("[TextureOverride_Hair_HairA_", StringComparison.Ordinal);
            var bodyDrawIdx = ini.IndexOf("[TextureOverride_Body_BodyA_", StringComparison.Ordinal);
            Assert.True(hairDrawIdx > 0 && bodyDrawIdx > hairDrawIdx);
            var hairDrawBlock = ini[hairDrawIdx..bodyDrawIdx];
            Assert.Contains("vb0 = Resource_Body_SkinnedOut", hairDrawBlock, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("vb1 = Resource_Body_Texcoord", hairDrawBlock, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("vb2 = Resource_Body_Blend", hairDrawBlock, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("vs-cb1 = ResourceHeadCB1", hairDrawBlock, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("drawindexed = 3, 3, 0", hairDrawBlock, StringComparison.OrdinalIgnoreCase);

            // Producer (BodyA / be6302cd) must capture vs-cb1 and NOT contain the consumer's borrowed drawindexed = 3, 3, 0.
            var bodyDrawBlock = ini[bodyDrawIdx..];
            Assert.Contains("ResourceHeadCB1 = copy vs-cb1 unless_null", bodyDrawBlock, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("drawindexed = 3, 3, 0", bodyDrawBlock, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[ResourceHeadCB1]", ini, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void V4Converter_SplitsHybridSo0Borrow_WhenProducerHasDrawlessIbStubAndMidSectionBorrowedVb1()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "pb-v4-orphie-hybrid-" + Guid.NewGuid().ToString("N"));
        var srcDir = Path.Combine(tempRoot, "OrphieMod");
        var outDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(srcDir);

        try
        {
            var bufDir = Path.Combine(srcDir, "Buffer");
            Directory.CreateDirectory(bufDir);
            File.WriteAllBytes(Path.Combine(bufDir, "80017921-Position.buf"), new byte[12 * 40]);
            File.WriteAllBytes(Path.Combine(bufDir, "80017921-Blend.buf"), new byte[12 * 32]);
            File.WriteAllBytes(Path.Combine(bufDir, "80017921-Texcoord.buf"), new byte[12 * 20]);
            var ibOwn = new byte[12];
            BitConverter.GetBytes(0u).CopyTo(ibOwn, 0);
            BitConverter.GetBytes(1u).CopyTo(ibOwn, 4);
            BitConverter.GetBytes(2u).CopyTo(ibOwn, 8);
            File.WriteAllBytes(Path.Combine(bufDir, "80017921-Component1.buf"), ibOwn);

            File.WriteAllBytes(Path.Combine(bufDir, "a5eac582-Position.buf"), new byte[16 * 40]);
            File.WriteAllBytes(Path.Combine(bufDir, "a5eac582-Blend.buf"), new byte[16 * 32]);
            File.WriteAllBytes(Path.Combine(bufDir, "a5eac582-Texcoord.buf"), new byte[16 * 20]);
            var ibProd = new byte[9 * 4];
            for (uint k = 0; k < 9; k++)
            {
                BitConverter.GetBytes(k + 3u).CopyTo(ibProd, (int)(k * 4));
            }
            File.WriteAllBytes(Path.Combine(bufDir, "a5eac582-Component1.buf"), ibProd);

            File.WriteAllBytes(Path.Combine(srcDir, "base.dds"), CreateMinimalDdsBytes());

            File.WriteAllText(Path.Combine(srcDir, "Orphie.ini"), """
                [TextureOverride_80017921_t_VertexLimitRaise]
                hash = f7b4360a
                override_byte_stride = 40
                override_vertex_count = 12

                [TextureOverride_a5eac582_yf_VertexLimitRaise]
                hash = d4b12374
                override_byte_stride = 40
                override_vertex_count = 16

                [TextureOverride_VB_80017921_t_Position]
                hash = b4e15dc4
                vb0 = Resource80017921Position
                vb2 = Resource80017921Blend
                handling = skip
                draw = 12, 0

                [TextureOverride_VB_80017921_t_Texcoord]
                hash = f74b4cea
                vb1 = Resource80017921Texcoord

                [TextureOverride_VB_80017921_t_Blend]
                hash = 5ca9ed4e

                [ResourceBodyVB]
                type = Buffer
                stride = 40

                [TextureOverride_VB_a5eac582_yf_Position]
                hash = e0269fbf
                vb0 = Resourcea5eac582Position
                vb2 = Resourcea5eac582Blend
                handling = skip
                draw = 16, 0
                ResourceBodyVB = copy so0

                [TextureOverride_VB_a5eac582_yf_Texcoord]
                hash = d31ae32f
                vb1 = Resourcea5eac582Texcoord

                [TextureOverride_VB_a5eac582_yf_Blend]
                hash = b823fb44

                [TextureOverride_IB_80017921_t_Component1]
                hash = 80017921
                match_first_index = 0
                handling = skip
                run = CommandListSkinTexture
                ib = Resource_80017921_Component1
                ps-t3 = Resource_Body_Diffuse
                drawindexed = 3, 0, 0
                ib = Resource_a5eac582_Component1
                vb0 = ResourceBodyVB
                vb1 = Resourcea5eac582Texcoord
                vb2 = Resourcea5eac582Blend
                vb3 = ResourceBodyVB
                drawindexed = 6, 3, 0

                [TextureOverride_IB_a5eac582_yf_Component1]
                hash = a5eac582
                match_first_index = 0
                handling = skip
                run = CommandListSkinTexture
                ib = Resource_a5eac582_Component1

                [Resource_Body_Diffuse]
                filename = base.dds

                [Resource80017921Position]
                type = Buffer
                stride = 40
                filename = Buffer/80017921-Position.buf

                [Resource80017921Texcoord]
                type = Buffer
                stride = 20
                filename = Buffer/80017921-Texcoord.buf

                [Resource80017921Blend]
                type = Buffer
                stride = 32
                filename = Buffer/80017921-Blend.buf

                [Resource_80017921_Component1]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = Buffer/80017921-Component1.buf

                [Resourcea5eac582Position]
                type = Buffer
                stride = 40
                filename = Buffer/a5eac582-Position.buf

                [Resourcea5eac582Texcoord]
                type = Buffer
                stride = 20
                filename = Buffer/a5eac582-Texcoord.buf

                [Resourcea5eac582Blend]
                type = Buffer
                stride = 32
                filename = Buffer/a5eac582-Blend.buf

                [Resource_a5eac582_Component1]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = Buffer/a5eac582-Component1.buf
                """);

            var profileSvc = new CharacterProfileService([FindRepoProfilesDirectory()]);
            var v4 = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var outZip = Path.Combine(tempRoot, "orphie-hybrid-v4.zip");

            var res = v4.ConvertToDx12Zip(srcDir, outZip, new AutoConvertOptions(ModName: "OrphieHybrid", EnableProfileAutoLearn: false));
            Assert.True(res.Success, res.Message);

            ZipFile.ExtractToDirectory(outZip, outDir);
            var ini = File.ReadAllText(Path.Combine(outDir, "port_v2.ini"), Encoding.UTF8);

            // Both Part3 (80017921 / ae467bd1) and Hair (a5eac582 / d3df5da4) must have PreSkin sections!
            Assert.Contains("[TextureOverride_PreSkin_Part3]", ini, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[TextureOverride_PreSkin_Hair]", ini, StringComparison.OrdinalIgnoreCase);

            // Consumer Part3A must bind its own Texcoord/Blend for the prefix, then switch to Hair's SkinnedOut/Texcoord/Blend for the borrowed suffix!
            var part3DrawIdx = ini.IndexOf("[TextureOverride_Part3_Part3A_", StringComparison.Ordinal);
            Assert.True(part3DrawIdx > 0, "Expected Part3A draw override to be emitted.");
            var nextSecIdx = ini.IndexOf("\n[", part3DrawIdx + 10, StringComparison.Ordinal);
            var part3Block = nextSecIdx > part3DrawIdx ? ini[part3DrawIdx..nextSecIdx] : ini[part3DrawIdx..];
            Assert.Contains("vb1 = Resource_Part3_Texcoord", part3Block, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("vb0 = Resource_Hair_SkinnedOut", part3Block, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("vb1 = Resource_Hair_Texcoord", part3Block, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("vb2 = Resource_Hair_Blend", part3Block, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void V4Converter_PropagatesSharedAtlasTextures_AcrossEquivalenceGroupWithoutManualPerPartHashes()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "pb-v4-shared-atlas-" + Guid.NewGuid().ToString("N"));
        var srcDir = Path.Combine(tempRoot, "EvelynLegacyMod");
        var profDir = Path.Combine(tempRoot, "profiles");
        var outDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(profDir);

        try
        {
            // Synthetic Evelyn-like profile:
            // - Hair + Part3 + Part4 share atlas hash `5ae77976` (ps-t3) / `b5f80bec` (ps-t5),
            //   but NONE of them list legacy hash `deadbeef` / `feedface`.
            // - Body + Part6 share atlas hash `f1205121` (ps-t3),
            //   and ONLY Body lists legacy hash `a59b14c0` (Part6 omits it).
            // - Face is isolated and must NEVER receive Hair/Body textures.
            File.WriteAllText(Path.Combine(profDir, "shared-atlas-hero.json"), """
                {
                  "id": "shared-atlas-hero",
                  "displayName": "AtlasHero",
                  "aliases": ["AtlasHero"],
                  "skins": [{
                    "skinId": "default",
                    "displayName": "默认皮肤",
                    "gameVersion": "3.4.0",
                    "parts": [
                      {
                        "partId": "Body",
                        "dx12IbHash": "1729330d",
                        "ranges": [{ "subpartName": "BodyA", "firstIndex": 0, "indexCount": 3, "instances": 1 }],
                        "preSkin": { "csHash": "0e413398e86f7c2d", "t0PositionHash": "cee1795c", "t1BlendHash": "15441eb4", "paletteSrvSlot": 2, "blendStride": 32, "threadsX": 64, "boneCount": 16, "originalVertexCount": 4 },
                        "knownDx11Hashes": ["04b53ecd"],
                        "knownDx11VbHashes": ["5ea06832", "26f9ba95"],
                        "knownDx11TextureHashes": {
                          "ps-t2": ["d9a12c0a"],
                          "ps-t3": ["f1205121", "a59b14c0"]
                        }
                      },
                      {
                        "partId": "Part6",
                        "dx12IbHash": "74e96607",
                        "ranges": [{ "subpartName": "Part6A", "firstIndex": 0, "indexCount": 3, "instances": 1 }],
                        "preSkin": { "csHash": "0e413398e86f7c2d", "t0PositionHash": "3cb3ce46", "t1BlendHash": "e5cbc3d7", "paletteSrvSlot": 2, "blendStride": 32, "threadsX": 64, "boneCount": 9, "originalVertexCount": 4 },
                        "knownDx11Hashes": ["b3eaedb0"],
                        "knownDx11VbHashes": ["a6b42907", "3cecd299"],
                        "knownDx11TextureHashes": {
                          "ps-t2": ["d9a12c0a"],
                          "ps-t3": ["f1205121"]
                        }
                      },
                      {
                        "partId": "Part4",
                        "dx12IbHash": "d960d1ec",
                        "ranges": [{ "subpartName": "Part4A", "firstIndex": 0, "indexCount": 3, "instances": 1 }],
                        "preSkin": { "csHash": "0e413398e86f7c2d", "t0PositionHash": "b85c6ca0", "t1BlendHash": "828fcec8", "paletteSrvSlot": 2, "blendStride": 32, "threadsX": 64, "boneCount": 16, "originalVertexCount": 4 },
                        "knownDx11Hashes": ["2488810a"],
                        "knownDx11VbHashes": ["35070aca", "63d18ae4"],
                        "knownDx11TextureHashes": {
                          "ps-t2": ["d9a12c0a"],
                          "ps-t3": ["5ae77976"],
                          "ps-t5": ["b5f80bec"]
                        }
                      },
                      {
                        "partId": "Hair",
                        "dx12IbHash": "4495d42b",
                        "ranges": [{ "subpartName": "HairA", "firstIndex": 0, "indexCount": 3, "instances": 1 }],
                        "preSkin": { "csHash": "0e413398e86f7c2d", "t0PositionHash": "442b91ab", "t1BlendHash": "01b54f6c", "paletteSrvSlot": 2, "blendStride": 32, "threadsX": 64, "boneCount": 16, "originalVertexCount": 4 },
                        "knownDx11Hashes": ["10a5bde2"],
                        "knownDx11VbHashes": ["b43809d2", "066f6115"],
                        "knownDx11TextureHashes": {
                          "ps-t2": ["d9a12c0a"],
                          "ps-t3": ["5ae77976"],
                          "ps-t5": ["b5f80bec"]
                        }
                      },
                      {
                        "partId": "Part3",
                        "dx12IbHash": "225f1766",
                        "ranges": [{ "subpartName": "Part3A", "firstIndex": 0, "indexCount": 3, "instances": 1 }],
                        "preSkin": { "csHash": "0e413398e86f7c2d", "t0PositionHash": "db8208ef", "t1BlendHash": "7530ecd0", "paletteSrvSlot": 2, "blendStride": 32, "threadsX": 64, "boneCount": 16, "originalVertexCount": 4 },
                        "knownDx11Hashes": ["bb6d1023"],
                        "knownDx11VbHashes": ["022d390f", "8b3ed55f"],
                        "knownDx11TextureHashes": {
                          "ps-t2": ["d9a12c0a"],
                          "ps-t3": ["5ae77976"],
                          "ps-t5": ["b5f80bec"]
                        }
                      }
                    ]
                  }]
                }
                """);

            var ibBytes = new byte[12];
            BitConverter.GetBytes(0u).CopyTo(ibBytes, 0);
            BitConverter.GetBytes(1u).CopyTo(ibBytes, 4);
            BitConverter.GetBytes(2u).CopyTo(ibBytes, 8);

            foreach (var p in new[] { "0000", "1111", "2222", "3333", "4444" })
            {
                File.WriteAllBytes(Path.Combine(srcDir, $"Hero{p}Position.buf"), new byte[4 * 40]);
                File.WriteAllBytes(Path.Combine(srcDir, $"Hero{p}Blend.buf"), new byte[4 * 32]);
                File.WriteAllBytes(Path.Combine(srcDir, $"Hero{p}Texcoord.buf"), new byte[4 * 20]);
                File.WriteAllBytes(Path.Combine(srcDir, $"Hero{p}A.ib"), ibBytes);
            }

            File.WriteAllBytes(Path.Combine(srcDir, "HairDiffuse.dds"), CreateMinimalDdsBytes());
            File.WriteAllBytes(Path.Combine(srcDir, "HairLightMap.dds"), CreateMinimalDdsBytes());
            File.WriteAllBytes(Path.Combine(srcDir, "BodyDiffuse.dds"), CreateMinimalDdsBytes());

            File.WriteAllText(Path.Combine(srcDir, "AtlasHero.ini"), """
                [TextureOverrideHero0000Blend]
                hash = 35070aca
                handling = skip
                vb2 = ResourceHero0000Blend
                if DRAW_TYPE == 1
                    vb0 = ResourceHero0000Position
                    draw = 4, 0
                endif
                [TextureOverrideHero0000Texcoord]
                hash = 63d18ae4
                vb1 = ResourceHero0000Texcoord

                [TextureOverrideHero1111Blend]
                hash = b43809d2
                handling = skip
                vb2 = ResourceHero1111Blend
                if DRAW_TYPE == 1
                    vb0 = ResourceHero1111Position
                    draw = 4, 0
                endif
                [TextureOverrideHero1111Texcoord]
                hash = 066f6115
                vb1 = ResourceHero1111Texcoord

                [TextureOverrideHero2222Blend]
                hash = 022d390f
                handling = skip
                vb2 = ResourceHero2222Blend
                if DRAW_TYPE == 1
                    vb0 = ResourceHero2222Position
                    draw = 4, 0
                endif
                [TextureOverrideHero2222Texcoord]
                hash = 8b3ed55f
                vb1 = ResourceHero2222Texcoord

                [TextureOverrideHero3333Blend]
                hash = 5ea06832
                handling = skip
                vb2 = ResourceHero3333Blend
                if DRAW_TYPE == 1
                    vb0 = ResourceHero3333Position
                    draw = 4, 0
                endif
                [TextureOverrideHero3333Texcoord]
                hash = 26f9ba95
                vb1 = ResourceHero3333Texcoord

                [TextureOverrideHero4444Blend]
                hash = a6b42907
                handling = skip
                vb2 = ResourceHero4444Blend
                if DRAW_TYPE == 1
                    vb0 = ResourceHero4444Position
                    draw = 4, 0
                endif
                [TextureOverrideHero4444Texcoord]
                hash = 3cecd299
                vb1 = ResourceHero4444Texcoord

                [TextureOverrideHero0000IB]
                hash = 2488810a
                handling = skip
                [TextureOverrideHero0000A]
                hash = 2488810a
                match_first_index = 0
                run = CommandListSkinTexture
                ib = ResourceHero0000AIB
                drawindexed = 3, 0, 0
                [TextureOverrideHero0000ADiffuse]
                hash = deadbeef
                this = ResourceHairDiffuse
                [TextureOverrideHero0000ALightMap]
                hash = feedface
                this = ResourceHairLightMap

                [TextureOverrideHero1111IB]
                hash = 10a5bde2
                handling = skip
                [TextureOverrideHero1111A]
                hash = 10a5bde2
                match_first_index = 0
                run = CommandListSkinTexture
                ib = ResourceHero1111AIB
                drawindexed = 3, 0, 0

                [TextureOverrideHero2222IB]
                hash = bb6d1023
                handling = skip
                [TextureOverrideHero2222A]
                hash = bb6d1023
                match_first_index = 0
                run = CommandListSkinTexture
                ib = ResourceHero2222AIB
                drawindexed = 3, 0, 0

                [TextureOverrideHero3333IB]
                hash = 04b53ecd
                handling = skip
                [TextureOverrideHero3333A]
                hash = 04b53ecd
                match_first_index = 0
                run = CommandListSkinTexture
                ib = ResourceHero3333AIB
                drawindexed = 3, 0, 0
                [TextureOverrideHero3333ADiffuse]
                hash = a59b14c0
                this = ResourceBodyDiffuse

                [TextureOverrideHero4444IB]
                hash = b3eaedb0
                handling = skip
                [TextureOverrideHero4444A]
                hash = b3eaedb0
                match_first_index = 0
                run = CommandListSkinTexture
                ib = ResourceHero4444AIB
                drawindexed = 3, 0, 0

                [ResourceHero0000Position]
                type = Buffer
                stride = 40
                filename = Hero0000Position.buf
                [ResourceHero0000Blend]
                type = Buffer
                stride = 32
                filename = Hero0000Blend.buf
                [ResourceHero0000Texcoord]
                type = Buffer
                stride = 20
                filename = Hero0000Texcoord.buf
                [ResourceHero0000AIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = Hero0000A.ib

                [ResourceHero1111Position]
                type = Buffer
                stride = 40
                filename = Hero1111Position.buf
                [ResourceHero1111Blend]
                type = Buffer
                stride = 32
                filename = Hero1111Blend.buf
                [ResourceHero1111Texcoord]
                type = Buffer
                stride = 20
                filename = Hero1111Texcoord.buf
                [ResourceHero1111AIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = Hero1111A.ib

                [ResourceHero2222Position]
                type = Buffer
                stride = 40
                filename = Hero2222Position.buf
                [ResourceHero2222Blend]
                type = Buffer
                stride = 32
                filename = Hero2222Blend.buf
                [ResourceHero2222Texcoord]
                type = Buffer
                stride = 20
                filename = Hero2222Texcoord.buf
                [ResourceHero2222AIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = Hero2222A.ib

                [ResourceHero3333Position]
                type = Buffer
                stride = 40
                filename = Hero3333Position.buf
                [ResourceHero3333Blend]
                type = Buffer
                stride = 32
                filename = Hero3333Blend.buf
                [ResourceHero3333Texcoord]
                type = Buffer
                stride = 20
                filename = Hero3333Texcoord.buf
                [ResourceHero3333AIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = Hero3333A.ib

                [ResourceHero4444Position]
                type = Buffer
                stride = 40
                filename = Hero4444Position.buf
                [ResourceHero4444Blend]
                type = Buffer
                stride = 32
                filename = Hero4444Blend.buf
                [ResourceHero4444Texcoord]
                type = Buffer
                stride = 20
                filename = Hero4444Texcoord.buf
                [ResourceHero4444AIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = Hero4444A.ib

                [ResourceHairDiffuse]
                filename = HairDiffuse.dds
                [ResourceHairLightMap]
                filename = HairLightMap.dds
                [ResourceBodyDiffuse]
                filename = BodyDiffuse.dds
                """);

            var profileSvc = new CharacterProfileService([profDir]);
            var v4 = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var outZip = Path.Combine(tempRoot, "shared-atlas-v4.zip");

            var res = v4.ConvertToDx12Zip(srcDir, outZip, new AutoConvertOptions(ModName: "SharedAtlasTest", EnableProfileAutoLearn: false));
            Assert.True(res.Success, res.Message);

            ZipFile.ExtractToDirectory(outZip, outDir);
            var ini = File.ReadAllText(Path.Combine(outDir, "port_v2.ini"), Encoding.UTF8);

            static string ExtractSection(string text, string headerPrefix)
            {
                var start = text.IndexOf(headerPrefix, StringComparison.OrdinalIgnoreCase);
                Assert.True(start >= 0, $"Missing section {headerPrefix}");
                var next = text.IndexOf("\n[", start + headerPrefix.Length, StringComparison.Ordinal);
                return next > start ? text[start..next] : text[start..];
            }

            // Hair & Part3 must inherit uncatalogued `ResourceHairDiffuse` + `ResourceHairLightMap` from Part4 (same atlas group), NOT BodyDiffuse!
            var hairBlock = ExtractSection(ini, "[TextureOverride_Hair_HairA_");
            Assert.Contains("Resource\\PB\\Diffuse = ref ResourceHairDiffuse", hairBlock, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Resource\\PB\\LightMap = ref ResourceHairLightMap", hairBlock, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ResourceBodyDiffuse", hairBlock, StringComparison.OrdinalIgnoreCase);

            var part3Block = ExtractSection(ini, "[TextureOverride_Part3_Part3A_");
            Assert.Contains("Resource\\PB\\Diffuse = ref ResourceHairDiffuse", part3Block, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Resource\\PB\\LightMap = ref ResourceHairLightMap", part3Block, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ResourceBodyDiffuse", part3Block, StringComparison.OrdinalIgnoreCase);

            // Part6 must inherit `ResourceBodyDiffuse` from Body (same atlas group via `f1205121`), NOT HairDiffuse!
            var part6Block = ExtractSection(ini, "[TextureOverride_Part6_Part6A_");
            Assert.Contains("Resource\\PB\\Diffuse = ref ResourceBodyDiffuse", part6Block, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ResourceHairDiffuse", part6Block, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void GameCbCoupledCustomShader_SalvagesStaticPsTextures_AndEmitsCallerScopePureTex()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pb_v4_gamecb_salvage_{Guid.NewGuid():N}");
        var modDir = Path.Combine(tempRoot, "mod");
        var outZip = Path.Combine(tempRoot, "out.zip");
        var fakeShaders = Path.Combine(tempRoot, "shaders");
        Directory.CreateDirectory(modDir);
        Directory.CreateDirectory(fakeShaders);
        try
        {
            File.WriteAllBytes(Path.Combine(fakeShaders, "generic_lbs_skin_dx12.cso"), new byte[] { 0x44, 0x58, 0x42, 0x43 });
            File.WriteAllBytes(Path.Combine(fakeShaders, "generic_lbs_skin_raw40_dx12.cso"), new byte[] { 0x44, 0x58, 0x42, 0x43 });
            File.WriteAllBytes(Path.Combine(modDir, "BannerAlt1.dds"), new byte[] { 0x44, 0x44, 0x53, 0x20, 0x7C, 0, 0, 0 });
            File.WriteAllBytes(Path.Combine(modDir, "BannerAlt2.dds"), new byte[] { 0x44, 0x44, 0x53, 0x20, 0x7C, 0, 0, 0 });

            const string gameCbPsHlsl = """
                cbuffer cb0 : register(b0) { float4 cb0[16]; }
                cbuffer cb1 : register(b1) { float4 cb1[16]; }
                Texture2D<float4> t3 : register(t3);
                SamplerState s3_s : register(s3);
                float4 main(float4 pos : SV_POSITION, float2 uv : TEXCOORD0) : SV_Target0
                {
                    return t3.Sample(s3_s, uv) * cb0[0] * cb1[0];
                }
                """;
            File.WriteAllText(Path.Combine(modDir, "banner_ps.hlsl"), gameCbPsHlsl, Encoding.UTF8);

            const string modIni = """
                [Constants]
                global $probe_flag = 0
                global $dress_active = 1
                global $fd_on = 0
                global persist $design = 1

                [TextureOverrideBannerProbe]
                hash = deadbeef
                $probe_flag = 1

                [ShaderOverrideBannerStar]
                hash = 9048b1913a9b1adc
                $probe_flag = 0
                checktextureoverride = ib
                $fd_on = 0
                $fd_on = $dress_active
                if $probe_flag == 1 && $design > 0
                    run = CustomShaderBannerStar
                    handling = skip
                endif
                $probe_flag = 0

                [CustomShaderBannerStar]
                ps = banner_ps.hlsl
                x54 = 0.5
                if $fd_on == 1 && $design > 0
                    ResourceSavedT3 = ref ps-t3
                    if $design == 1
                        ps-t3 = ResourceBannerAlt1
                    elif $design == 2
                        ps-t3 = ResourceBannerAlt2
                    endif
                endif
                draw = from_caller
                if $fd_on == 1 && $design > 0
                    ps-t3 = ref ResourceSavedT3
                endif
                x54 = 0

                [ResourceSavedT3]

                [ResourceBannerAlt1]
                filename = BannerAlt1.dds

                [ResourceBannerAlt2]
                filename = BannerAlt2.dds
                """;
            File.WriteAllText(Path.Combine(modDir, "mod.ini"), modIni, Encoding.UTF8);

            var syntheticProfile = new CharacterProfile(
                "synth-banner",
                "SynthBanner",
                ["SynthBanner"],
                [
                    new CharacterSkinProfile(
                        "default",
                        "Default",
                        ["default"],
                        "3.4.0",
                        [
                            new CharacterPartProfile(
                                "Banner",
                                "Banner",
                                "12345678",
                                [new PartDrawRange("BannerA", 0, 3840, 1)],
                                KnownDx11Hashes: ["deadbeef"],
                                KnownDx12IbHashes: ["12345678"],
                                PureTextureFilterIndex: 91)
                        ],
                        ShaderFilters:
                        [
                            new CharacterShaderFilterProfile("ShaderOverride_PS_BannerStar", "43dc43d74fb09647", 91, "Banner star pass")
                        ])
                ]);

            var profileDir = Path.Combine(tempRoot, "profiles");
            Directory.CreateDirectory(profileDir);
            File.WriteAllText(
                Path.Combine(profileDir, "synth-banner.json"),
                System.Text.Json.JsonSerializer.Serialize(syntheticProfile, new System.Text.Json.JsonSerializerOptions
                {
                    PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
                    WriteIndented = true
                }),
                Encoding.UTF8);

            var profileSvc = new CharacterProfileService([profileDir]);
            var converter = new V4ConverterService(profileSvc, fakeShaders);
            var result = converter.ConvertToDx12Zip(modDir, outZip, new AutoConvertOptions(CharacterOverride: "synth-banner", SkinOverride: "default"));

            Assert.True(result.Success, result.Message);
            using var zip = ZipFile.OpenRead(outZip);
            Assert.NotNull(zip.GetEntry("PortTextures/BannerAlt1.dds"));
            Assert.NotNull(zip.GetEntry("PortTextures/BannerAlt2.dds"));
            using var sr = new StreamReader(zip.GetEntry("port_v2.ini")!.Open(), Encoding.UTF8);
            var portIni = sr.ReadToEnd();

            Assert.Contains("[ShaderOverride_PS_BannerStar]", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("filter_index = 91", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("hash = 12345678", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("if ps == 91", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ps-t3 = ResourceBannerAlt1", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ps-t3 = ResourceBannerAlt2", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("run = CustomShader_V4_PureTexCallerDraw_", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("scope = caller", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("drawindexed = 3840, 0, 0", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("[CustomShaderBannerStar]", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ResourceSavedT3", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ps_epilogue", portIni, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void GameCbCoupled3DmigotoDumpPs_ExtractsDxilPsEpilogue_PreservesIniParamsAndStaticTextures()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pb_v4_ps_epilogue_{Guid.NewGuid():N}");
        var modDir = Path.Combine(tempRoot, "src");
        var fakeShaders = Path.Combine(tempRoot, "shaders");
        var extractDir = Path.Combine(tempRoot, "extracted");
        var outZip = Path.Combine(tempRoot, "out.zip");
        Directory.CreateDirectory(modDir);
        Directory.CreateDirectory(fakeShaders);

        try
        {
            File.WriteAllBytes(Path.Combine(fakeShaders, "generic_lbs_skin_raw40_dx12.cso"), new byte[] { 0x44, 0x58, 0x42, 0x43 });
            File.WriteAllBytes(Path.Combine(modDir, "BannerAlt1.dds"), new byte[] { 0x44, 0x44, 0x53, 0x20, 0x7C, 0, 0, 0 });
            File.WriteAllBytes(Path.Combine(modDir, "BannerAlt2.dds"), new byte[] { 0x44, 0x44, 0x53, 0x20, 0x7C, 0, 0, 0 });

            const string clothDumpPs = """
                Texture2D<float4> t3 : register(t3);
                Texture1D<float4> IniParams : register(t120);
                SamplerState s3_s : register(s3);
                cbuffer cb1 : register(b1) { float4 cb1[70]; }
                cbuffer cb0 : register(b0) { float4 cb0[174]; }

                float3 EldHueRgb(float h) {
                  float3 p = abs(frac(h + float3(1.0, 2.0/3.0, 1.0/3.0)) * 6.0 - 3.0);
                  return saturate(p - 1.0);
                }
                float3 EldFlagColor(float3 c, float4 p) {
                  float lum = dot(c, float3(0.2126, 0.7152, 0.0722));
                  float peak = max(c.r, max(c.g, c.b));
                  float3 base = lerp(float3(1.0, 1.0, 1.0), EldHueRgb(p.x), p.y) * (p.z * peak);
                  return max(base + p.w * lum, 0.0);
                }

                void main(
                  float4 v0 : SV_Position0,
                  float4 v3 : TEXCOORD2,
                  out float4 o0 : SV_Target0)
                {
                  float4 r0, r1;
                  r0.xyzw = t3.Sample(s3_s, v3.xy).xyzw * cb0[0].xyzw;
                  r1.x = saturate(cb1[65].z * r0.w);
                  float4 eldOn = IniParams.Load(int2(55, 0));
                  if (eldOn.x > 0.5) r0.xyz = EldFlagColor(r0.xyz, IniParams.Load(int2(54, 0)));
                  o0.xyz = r0.xyz * r1.xxx;
                  o0.w = r1.x;
                  return;
                }
                """;

            const string starDumpPs = """
                Texture2D<float4> t3 : register(t3);
                Texture1D<float4> IniParams : register(t120);
                SamplerState s3_s : register(s3);
                cbuffer cb1 : register(b1) { float4 cb1[70]; }
                cbuffer cb0 : register(b0) { float4 cb0[174]; }

                float3 EldHueRgb(float h) {
                  float3 p = abs(frac(h + float3(1.0, 2.0/3.0, 1.0/3.0)) * 6.0 - 3.0);
                  return saturate(p - 1.0);
                }
                float3 EldFlagColor(float3 c, float4 p) {
                  float lum = dot(c, float3(0.2126, 0.7152, 0.0722));
                  float peak = max(c.r, max(c.g, c.b));
                  float3 base = lerp(float3(1.0, 1.0, 1.0), EldHueRgb(p.x), p.y) * (p.z * peak);
                  return max(base + p.w * lum, 0.0);
                }

                void main(
                  float4 v0 : SV_Position0,
                  float4 v3 : TEXCOORD2,
                  out float4 o0 : SV_Target0)
                {
                  const float4 icb[] = { { 1.0, 0, 0, 0 } };
                  float4 r0, r1, r3;
                  float4 eldD = IniParams.Load(int2(55, 0));
                  float4 eldUV = eldD.y > 1.5 ? IniParams.Load(int2(76, 0)) : cb1[11];
                  r3.xyzw = t3.Sample(s3_s, v3.xy * eldUV.xy + eldUV.zw).xyzw;
                  float4 eldArt = r3;
                  r0.x = dot(r3.xyzw, icb[0].xyzw);
                  if (eldD.y > 1.5) r0.x = eldArt.w;
                  r0.yzw = r3.xyz * cb0[1].xyz;
                  r1.x = saturate(cb1[65].z * r0.x);
                  r0.xyz = r0.yzw;
                  float4 eldOn = IniParams.Load(int2(55, 0));
                  if (eldD.y > 1.5) r0.xyz = eldArt.xyz * eldD.z;
                  else if (eldOn.x > 0.5) r0.xyz = EldFlagColor(r0.xyz, IniParams.Load(int2(54, 0)));
                  o0.xyz = r0.xyz * r1.xxx;
                  o0.w = r1.x;
                  return;
                }
                """;

            File.WriteAllText(Path.Combine(modDir, "cloth_ps.hlsl"), clothDumpPs, Encoding.UTF8);
            File.WriteAllText(Path.Combine(modDir, "star_ps.hlsl"), starDumpPs, Encoding.UTF8);
            // Regression guard: Korean Hangul + '+' in zip folder names must not fail DXC CLI CP936 ANSI conversion (`?` wildcard bug).
            var koreanPathEp = PsOutputEpilogueExtractor.TryExtract(
                starDumpPs,
                "엘드레다 무기+쉐이더 컬러 Ver 1.28/Shaders/eld_star_ps.hlsl",
                out var koreanReject);
            Assert.True(koreanPathEp is not null, $"Korean VFS path TryExtract failed: {koreanReject}");

            const string modIni = """
                [Constants]
                global $probe_flag = 0
                global $dress_active = 1
                global $fd_on = 0
                global persist $design = 1
                global persist $f_h = 0.08
                global persist $f_s = 0.92
                global persist $f_v = 1.0
                global persist $f_d = 0.15
                global $f_on = 1
                global $fd_gain = 1.1
                global $fa_sx = 1.04

                [TextureOverrideBannerProbe]
                hash = deadbeef
                $probe_flag = 1

                [ShaderOverrideBannerCloth]
                hash = e1ade218510a5636
                $probe_flag = 0
                checktextureoverride = ib
                if $probe_flag == 1 && $f_on == 1
                    run = CustomShaderBannerCloth
                    handling = skip
                endif
                $probe_flag = 0

                [ShaderOverrideBannerStar]
                hash = 9048b1913a9b1adc
                $probe_flag = 0
                checktextureoverride = ib
                $fd_on = 0
                $fd_on = $dress_active
                if $probe_flag == 1 && ($f_on == 1 || ($fd_on == 1 && $design > 0))
                    run = CustomShaderBannerStar
                    handling = skip
                endif
                $probe_flag = 0

                [CustomShaderBannerCloth]
                ps = cloth_ps.hlsl
                x54 = $f_h
                y54 = $f_s
                z54 = $f_v
                w54 = $f_d
                x55 = 1
                draw = from_caller
                x55 = 0

                [CustomShaderBannerStar]
                ps = star_ps.hlsl
                x54 = $f_h
                y54 = $f_s
                z54 = $f_v
                w54 = $f_d
                x55 = $f_on
                if $fd_on == 1 && $design > 0
                    ResourceSavedT3 = ref ps-t3
                    if $design == 1
                        y55 = 1
                        ps-t3 = ResourceBannerAlt1
                    elif $design == 2
                        y55 = 2
                        ps-t3 = ResourceBannerAlt2
                        x76 = $fa_sx
                    endif
                    z55 = $fd_gain
                endif
                draw = from_caller
                if $fd_on == 1 && $design > 0
                    ps-t3 = ref ResourceSavedT3
                endif
                x55 = 0
                y55 = 0
                z55 = 0

                [ResourceSavedT3]
                [ResourceBannerAlt1]
                filename = BannerAlt1.dds
                [ResourceBannerAlt2]
                filename = BannerAlt2.dds
                """;
            File.WriteAllText(Path.Combine(modDir, "mod.ini"), modIni, Encoding.UTF8);

            var syntheticProfile = new CharacterProfile(
                "synth-banner-ep",
                "SynthBannerEp",
                ["SynthBannerEp"],
                [
                    new CharacterSkinProfile(
                        "default",
                        "Default",
                        ["default"],
                        "3.4.0",
                        [
                            new CharacterPartProfile(
                                "Banner",
                                "Banner",
                                "12345678",
                                [new PartDrawRange("BannerA", 0, 3840, 1)],
                                KnownDx11Hashes: ["deadbeef"],
                                KnownDx12IbHashes: ["12345678"],
                                PureTextureFilterIndex: 91)
                        ],
                        ShaderFilters:
                        [
                            new CharacterShaderFilterProfile("ShaderOverride_PS_BannerStar", "43dc43d74fb09647", 91, "Banner star pass")
                        ])
                ]);

            var profileDir = Path.Combine(tempRoot, "profiles");
            Directory.CreateDirectory(profileDir);
            File.WriteAllText(
                Path.Combine(profileDir, "synth-banner-ep.json"),
                System.Text.Json.JsonSerializer.Serialize(syntheticProfile, new System.Text.Json.JsonSerializerOptions
                {
                    PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
                    WriteIndented = true
                }),
                Encoding.UTF8);

            var profileSvc = new CharacterProfileService([profileDir]);
            var converter = new V4ConverterService(profileSvc, fakeShaders);
            var result = converter.ConvertToDx12Zip(
                modDir,
                outZip,
                new AutoConvertOptions(CharacterOverride: "synth-banner-ep", SkinOverride: "default"));

            Assert.True(result.Success, result.Message);
            Assert.DoesNotContain(result.Preflight!.Warnings, w => w.Contains("引擎寄存器耦合降级", StringComparison.Ordinal));
            Assert.DoesNotContain(result.Warnings ?? [], w => w.Contains("引擎寄存器耦合降级", StringComparison.Ordinal));

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8);

            // Common tint IniParams must appear BEFORE `if ps == 91` so both cloth (`ps != 91`) and star (`ps == 91`) passes receive them.
            var idxX54 = portIni.IndexOf("x54 = $f_h", StringComparison.OrdinalIgnoreCase);
            var idxX55 = portIni.IndexOf("x55 = $f_on", StringComparison.OrdinalIgnoreCase);
            var idxIfPs91 = portIni.IndexOf("if ps == 91", StringComparison.OrdinalIgnoreCase);
            var idxRunCaller = portIni.IndexOf("run = CustomShader_V4_PureTexCallerDraw_", StringComparison.OrdinalIgnoreCase);
            var idxResetX55 = portIni.IndexOf("x55 = 0", Math.Max(0, idxRunCaller), StringComparison.OrdinalIgnoreCase);
            var idxResetY55 = portIni.IndexOf("y55 = 0", Math.Max(0, idxRunCaller), StringComparison.OrdinalIgnoreCase);

            Assert.True(idxX54 > 0 && idxX55 > idxX54, $"Expected x54..w54 and x55 = $f_on in port_v2.ini:\n{portIni}");
            Assert.True(idxIfPs91 > idxX55, $"Expected x54..x55 before `if ps == 91`:\n{portIni}");
            Assert.Contains("y55 = 1", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("y55 = 2", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("x76 = $fa_sx", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("z55 = $fd_gain", portIni, StringComparison.OrdinalIgnoreCase);
            var idxResetZ55 = portIni.IndexOf("z55 = 0", Math.Max(0, idxRunCaller), StringComparison.OrdinalIgnoreCase);
            Assert.True(idxRunCaller > idxIfPs91 && idxResetX55 > idxRunCaller && idxResetY55 > idxRunCaller && idxResetZ55 > idxRunCaller,
                $"Expected post-draw x55/y55/z55 resets after caller run:\n{portIni}");

            var epMatch = System.Text.RegularExpressions.Regex.Match(
                portIni,
                @"^[ \t]*ps_epilogue[ \t]*=[ \t]*(?<path>shaders/pb_epilogue_[0-9a-f]{8}\.dxilp)\s*$",
                System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            Assert.True(epMatch.Success, $"Expected ps_epilogue = shaders/pb_epilogue_*.dxilp in port_v2.ini:\n{portIni}");

            var dxilpFullPath = Path.Combine(extractDir, epMatch.Groups["path"].Value.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(dxilpFullPath), $"Expected materialized .dxilp file at {dxilpFullPath}");
            var dxilpText = File.ReadAllText(dxilpFullPath, Encoding.UTF8);
            Assert.StartsWith("; PB_DXIL_EPILOGUE_V1", dxilpText, StringComparison.Ordinal);
            Assert.Contains("uses_iniparams_buffer = 1", dxilpText, StringComparison.Ordinal);
            Assert.Contains("space = auto_unpremultiply", dxilpText, StringComparison.Ordinal);
            Assert.Contains("tex_sample_slot = 3", dxilpText, StringComparison.Ordinal);
            Assert.Contains("tex_uv_st_override = slot=3, cond_slot=55, cond_comp=1, cond_op=ogt", dxilpText, StringComparison.Ordinal);
            Assert.Contains("uv_slot=76", dxilpText, StringComparison.Ordinal);
            Assert.Contains("tex_mask_override = slot=3, cond_slot=55, cond_comp=1, cond_op=ogt", dxilpText, StringComparison.Ordinal);
            Assert.Contains("src_comp=3", dxilpText, StringComparison.Ordinal);
            Assert.Contains("${tex3_r}", dxilpText, StringComparison.Ordinal);
            Assert.Contains("${tex3_g}", dxilpText, StringComparison.Ordinal);
            Assert.Contains("${tex3_b}", dxilpText, StringComparison.Ordinal);
            Assert.Contains("declare = declare ", dxilpText, StringComparison.Ordinal);
            Assert.Contains("${iniparams_handle}", dxilpText, StringComparison.Ordinal);
            Assert.Contains("[Body]", dxilpText, StringComparison.Ordinal);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.Empty(findings);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void GameCbCoupled3DmigotoDumpPs_EpilogueOnlyAndNonDumpReject_GuardsConstantEnableAndPrunesFresnel()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pb_v4_ps_ep_only_{Guid.NewGuid():N}");
        var modDir = Path.Combine(tempRoot, "src");
        var fakeShaders = Path.Combine(tempRoot, "shaders");
        var extractDir = Path.Combine(tempRoot, "extracted");
        var outZip = Path.Combine(tempRoot, "out.zip");
        Directory.CreateDirectory(modDir);
        Directory.CreateDirectory(fakeShaders);

        try
        {
            File.WriteAllBytes(Path.Combine(fakeShaders, "generic_lbs_skin_raw40_dx12.cso"), new byte[] { 0x44, 0x58, 0x42, 0x43 });

            // 1. Pure tint-only 3Dmigoto dump PS (zero static textures).
            File.WriteAllText(Path.Combine(modDir, "tint_only_ps.hlsl"), """
                Texture1D<float4> IniParams : register(t120);
                cbuffer cb0 : register(b0) { float4 cb0[32]; }
                void main(float4 v0 : SV_Position0, out float4 o0 : SV_Target0)
                {
                  float4 r0 = cb0[0];
                  float4 p = IniParams.Load(int2(54, 0));
                  float4 on = IniParams.Load(int2(55, 0));
                  if (on.x > 0.5) r0.xyz = r0.xyz * p.xyz;
                  o0.xyz = r0.xyz;
                  o0.w = r0.w;
                  return;
                }
                """, Encoding.UTF8);

            // 2. Non-dump cb0/v1-coupled Fresnel PS whose output mutation directly reads `cb0[2]` and `v1` -> must NOT produce `.dxilp`.
            File.WriteAllText(Path.Combine(modDir, "fresnel_ps.hlsl"), """
                cbuffer cb0 : register(b0) { float4 cb0[32]; }
                void main(float4 v0 : SV_Position0, float4 v1 : TEXCOORD0, out float4 o0 : SV_Target0)
                {
                  float4 r0 = cb0[0];
                  r0.xyz = lerp(r0.xyz, cb0[2].xyz, saturate(dot(v1.xyz, cb0[3].xyz)));
                  o0.xyz = r0.xyz;
                  o0.w = 1.0;
                  return;
                }
                """, Encoding.UTF8);

            File.WriteAllText(Path.Combine(modDir, "mod.ini"), """
                [Constants]
                global $tint_probe = 0
                global $fresnel_probe = 0
                global persist $tint_on = 1
                global persist $tr = 1.0
                global persist $tg = 0.5
                global persist $tb = 0.2

                [TextureOverrideTintProbe]
                hash = deadbeef
                $tint_probe = 1

                [TextureOverrideFresnelProbe]
                hash = cafebabe
                $fresnel_probe = 1

                [ShaderOverrideTint]
                hash = e1ade218510a5636
                checktextureoverride = ib
                if $tint_probe == 1 && $tint_on == 1
                    run = CustomShaderTintOnly
                    handling = skip
                endif

                [ShaderOverrideFresnel]
                hash = 1122334455667788
                checktextureoverride = ib
                if $fresnel_probe == 1
                    run = CustomShaderFresnelCoupled
                    handling = skip
                endif

                [CustomShaderTintOnly]
                ps = tint_only_ps.hlsl
                x54 = $tr
                y54 = $tg
                z54 = $tb
                x55 = 1
                draw = from_caller
                x55 = 0

                [CustomShaderFresnelCoupled]
                ps = fresnel_ps.hlsl
                draw = from_caller
                """, Encoding.UTF8);

            var syntheticProfile = new CharacterProfile(
                "synth-tint-only",
                "SynthTintOnly",
                ["SynthTintOnly"],
                [
                    new CharacterSkinProfile(
                        "default",
                        "Default",
                        ["default"],
                        "3.4.0",
                        [
                            new CharacterPartProfile(
                                "Effect",
                                "Effect",
                                "12345678",
                                [new PartDrawRange("EffectA", 0, 600, 1)],
                                KnownDx11Hashes: ["deadbeef"],
                                KnownDx12IbHashes: ["12345678"]),
                            new CharacterPartProfile(
                                "Body",
                                "Body",
                                "87654321",
                                [new PartDrawRange("BodyA", 0, 1200, 1)],
                                KnownDx11Hashes: ["cafebabe"],
                                KnownDx12IbHashes: ["87654321"])
                        ])
                ]);

            var profileDir = Path.Combine(tempRoot, "profiles");
            Directory.CreateDirectory(profileDir);
            File.WriteAllText(
                Path.Combine(profileDir, "synth-tint-only.json"),
                System.Text.Json.JsonSerializer.Serialize(syntheticProfile, new System.Text.Json.JsonSerializerOptions
                {
                    PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
                    WriteIndented = true
                }),
                Encoding.UTF8);

            var profileSvc = new CharacterProfileService([profileDir]);
            var converter = new V4ConverterService(profileSvc, fakeShaders);
            var result = converter.ConvertToDx12Zip(
                modDir,
                outZip,
                new AutoConvertOptions(CharacterOverride: "synth-tint-only", SkinOverride: "default"));

            Assert.True(result.Success, result.Message);
            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8);

            // Tint-only dump PS must emit caller CustomShader with `ps_epilogue`, `space = direct`, and guarded `if $tint_on == 1 / x55 = 1 / endif`.
            Assert.Contains("if $tint_on == 1", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("x55 = 1", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ps_epilogue = shaders/pb_epilogue_", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("TextureOverride_Body_BodyA", portIni, StringComparison.OrdinalIgnoreCase); // Fresnel probe was NOT promoted to PureTex caller draw.
            Assert.Contains(result.Preflight!.Warnings, w => w.Contains("CustomShaderFresnelCoupled", StringComparison.Ordinal));
            Assert.DoesNotContain(result.Preflight!.Warnings, w => w.Contains("CustomShaderTintOnly", StringComparison.Ordinal));

            var dxilpFiles = Directory.GetFiles(Path.Combine(extractDir, "shaders"), "pb_epilogue_*.dxilp");
            Assert.Single(dxilpFiles);
            var dxilpText = File.ReadAllText(dxilpFiles[0], Encoding.UTF8);
            Assert.Contains("space = direct", dxilpText, StringComparison.Ordinal);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.Empty(findings);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void CombinedDrawTypeVbIbAndStandalonePreSkin_EmitsPreSkinForBothAndPrunesDeadDrawType1Branch()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"pb_v4_combined_vb_ib_{Guid.NewGuid():N}");
        var modDir = Path.Combine(tempRoot, "src");
        var extractDir = Path.Combine(tempRoot, "extracted");
        var outZip = Path.Combine(tempRoot, "out.zip");
        Directory.CreateDirectory(modDir);

        try
        {
            // 4 vertices * 40B = 160B for HairShadow; 3 vertices * 40B = 120B for Horn
            File.WriteAllBytes(Path.Combine(modDir, "HairShadow_Position.buf"), new byte[160]);
            File.WriteAllBytes(Path.Combine(modDir, "HairShadow_Blend.buf"), new byte[128]);
            File.WriteAllBytes(Path.Combine(modDir, "HairShadow_Texcoord.buf"), new byte[96]);
            File.WriteAllBytes(Path.Combine(modDir, "HairShadow.ib"), new byte[] { 0, 0, 1, 0, 2, 0 });
            File.WriteAllBytes(Path.Combine(modDir, "Horn_Position.buf"), new byte[120]);
            File.WriteAllBytes(Path.Combine(modDir, "Horn_Blend.buf"), new byte[12]);

            const string modIni = """
                namespace = TestCombinedHair
                [Constants]
                global $hsrc = 0
                global $horn = 1

                [TextureOverrideHairShadowVertexLimitRaise]
                hash = 9619ded9
                override_byte_stride = 40
                override_vertex_count = 4

                [TextureOverrideHairShadowBlend]
                hash = 97180b56
                if $hsrc == 0
                  handling = skip
                  if DRAW_TYPE == 2 || DRAW_TYPE == 4
                    vb1 = ResourceHairShadowTexcoord
                    vb2 = ResourceHairShadowBlend
                    ib = ResourceHairShadowIB
                    drawindexed = 3, 0, 0
                  elif DRAW_TYPE == 1
                    vb0 = ResourceHairShadowPosition
                    vb2 = ResourceHairShadowBlend
                    draw = 4, 0
                  endif
                endif

                [TextureOverrideHorns]
                hash = 4b55e749
                if $horn == 0
                  handling = skip
                endif

                [TextureOverrideHornsBlend]
                hash = 4397cbe0
                if $hsrc == 0
                  if DRAW_TYPE == 1
                    handling = skip
                    vb0 = ResourceHornPosition
                    vb2 = ResourceHornBlend
                    draw = 3, 0
                  endif
                endif

                [ResourceHairShadowPosition]
                type = Buffer
                stride = 40
                filename = HairShadow_Position.buf
                [ResourceHairShadowBlend]
                type = Buffer
                stride = 32
                filename = HairShadow_Blend.buf
                [ResourceHairShadowTexcoord]
                type = Buffer
                stride = 24
                filename = HairShadow_Texcoord.buf
                [ResourceHairShadowIB]
                type = Buffer
                format = DXGI_FORMAT_R16_UINT
                filename = HairShadow.ib
                [ResourceHornPosition]
                type = Buffer
                stride = 40
                filename = Horn_Position.buf
                [ResourceHornBlend]
                type = Buffer
                stride = 4
                filename = Horn_Blend.buf
                """;
            File.WriteAllText(Path.Combine(modDir, "mod.ini"), modIni, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([FindRepoProfilesDirectory()]);
            var converter = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var result = converter.ConvertToDx12Zip(
                modDir,
                outZip,
                new AutoConvertOptions(CharacterOverride: "eldreda", SkinOverride: "default"));

            Assert.True(result.Success, result.Message);
            Assert.DoesNotContain(result.Preflight!.Warnings, w => w.Contains("未关联到新的 Position/Blend", StringComparison.Ordinal));

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8);

            // 1. Combined VB+IB section must emit PreSkin_Part4 AND clean Draw without dead `elif 0 / draw = 4, 0`.
            Assert.Contains("[TextureOverride_PreSkin_Part4]", portIni, StringComparison.Ordinal);
            Assert.Contains("vb1 = Resource_Part4_Texcoord", portIni, StringComparison.Ordinal);
            Assert.Contains("vb2 = Resource_Part4_Blend", portIni, StringComparison.Ordinal);
            Assert.DoesNotContain("elif 0", portIni, StringComparison.Ordinal);
            Assert.DoesNotContain("draw = 4, 0", portIni, StringComparison.Ordinal);

            // 2. Standalone vanilla-topology Horn PreSkin deform must emit PreSkin_角 AND preserve conditional horn skip.
            Assert.Contains("[TextureOverride_PreSkin_角]", portIni, StringComparison.Ordinal);
            Assert.Contains("generic_1bone_skin_dx12.cso", portIni, StringComparison.Ordinal);
            Assert.Contains("[TextureOverride_角_Skip_", portIni, StringComparison.Ordinal);
            Assert.DoesNotContain("vb1 = Resource_Part4_Texcoord\n    handling = skip", portIni.Replace("\r\n", "\n"), StringComparison.Ordinal);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.Empty(findings);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void ConditionalGeometryDraw_PreservesPureHideHandlingSkipBranchesWithoutEmptyIfOrElse()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "pb-v4-cond-hide-branch-" + Guid.NewGuid().ToString("N"));
        var modDir = Path.Combine(tempRoot, "src");
        var outZip = Path.Combine(tempRoot, "out.zip");
        var extractDir = Path.Combine(tempRoot, "out");
        Directory.CreateDirectory(modDir);

        try
        {
            File.WriteAllBytes(Path.Combine(modDir, "Hair_Position.buf"), new byte[4 * 40]);
            File.WriteAllBytes(Path.Combine(modDir, "Hair_Blend.buf"), new byte[4 * 32]);
            File.WriteAllBytes(Path.Combine(modDir, "Hair_Texcoord.buf"), new byte[4 * 20]);
            File.WriteAllBytes(Path.Combine(modDir, "VoidHair_Position.buf"), new byte[4 * 40]);
            File.WriteAllBytes(Path.Combine(modDir, "VoidHair_Blend.buf"), new byte[4 * 32]);
            File.WriteAllBytes(Path.Combine(modDir, "VoidHair_Texcoord.buf"), new byte[4 * 20]);
            File.WriteAllBytes(Path.Combine(modDir, "HairA.ib"), new byte[3 * 2]);
            File.WriteAllBytes(Path.Combine(modDir, "VoidHairA.ib"), new byte[3 * 2]);
            File.WriteAllBytes(Path.Combine(modDir, "VoidHairB.ib"), new byte[3 * 2]);
            File.WriteAllBytes(Path.Combine(modDir, "Ornament_Position.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(modDir, "Ornament_Blend.buf"), new byte[3 * 32]);
            File.WriteAllBytes(Path.Combine(modDir, "Ornament_Texcoord.buf"), new byte[3 * 20]);
            File.WriteAllBytes(Path.Combine(modDir, "Ornament.ib"), new byte[3 * 2]);

            var modIni = """
                [Constants]
                global persist $hsrc = 0

                [TextureOverrideHairVertexLimitRaise]
                hash = 11fbb629
                override_byte_stride = 40
                override_vertex_count = 4

                [TextureOverrideHairTexcoord]
                hash = ef3b8813
                if $hsrc == 0
                  vb1 = ResourceHairTexcoord
                elif $hsrc >= 1
                  vb1 = ResourceVoidHairTexcoord
                endif

                [TextureOverrideHairBlend]
                hash = 5efba8f8
                if $hsrc == 0
                  handling = skip
                  if DRAW_TYPE == 2 || DRAW_TYPE == 4
                    vb1 = ResourceHairTexcoord
                    vb2 = ResourceHairBlend
                    checktextureoverride = ib
                  elif DRAW_TYPE == 1
                    vb0 = ResourceHairPosition
                    vb2 = ResourceHairBlend
                    draw = 4, 0
                  endif
                elif $hsrc >= 1
                  handling = skip
                  if DRAW_TYPE == 2 || DRAW_TYPE == 4
                    vb1 = ResourceVoidHairTexcoord
                    vb2 = ResourceVoidHairBlend
                    checktextureoverride = ib
                  elif DRAW_TYPE == 1
                    vb0 = ResourceVoidHairPosition
                    vb2 = ResourceVoidHairBlend
                    draw = 4, 0
                  endif
                endif

                [TextureOverrideHairA]
                hash = e12e13f8
                match_first_index = 0
                match_index_count = 33363
                if $hsrc >= 1
                  handling = skip
                  ib = ResourceVoidHairAIB
                  drawindexed = 3, 0, 0
                endif
                if $hsrc == 0
                  handling = skip
                  ib = ResourceHairAIB
                  drawindexed = 3, 0, 0
                endif

                [TextureOverrideHairB]
                hash = e12e13f8
                match_first_index = 33363
                match_index_count = 7044
                if $hsrc == 0
                  handling = skip
                elif $hsrc >= 1
                  handling = skip
                  ib = ResourceVoidHairBIB
                  drawindexed = 3, 0, 0
                endif

                [TextureOverrideOrnamentVertexLimitRaise]
                hash = 9925c5ac
                override_byte_stride = 40
                override_vertex_count = 3

                [TextureOverrideOrnamentTexcoord]
                hash = 949cf282
                if $hsrc >= 1
                  vb1 = ResourceOrnamentTexcoord
                endif

                [TextureOverrideOrnamentBlend]
                hash = 260dbf32
                if $hsrc >= 1
                  handling = skip
                  if DRAW_TYPE == 2 || DRAW_TYPE == 4
                    vb1 = ResourceOrnamentTexcoord
                    vb2 = ResourceOrnamentBlend
                    checktextureoverride = ib
                  elif DRAW_TYPE == 1
                    vb0 = ResourceOrnamentPosition
                    vb2 = ResourceOrnamentBlend
                    draw = 3, 0
                  endif
                endif

                [TextureOverrideHairClip]
                hash = f22a9f08
                match_first_index = 0
                match_index_count = 858
                if $hsrc >= 1
                  handling = skip
                  ib = ResourceOrnamentIB
                  drawindexed = 3, 0, 0
                else
                  handling = skip
                endif

                [ResourceHairPosition]
                type = Buffer
                stride = 40
                filename = Hair_Position.buf
                [ResourceHairBlend]
                type = Buffer
                stride = 32
                filename = Hair_Blend.buf
                [ResourceHairTexcoord]
                type = Buffer
                stride = 20
                filename = Hair_Texcoord.buf
                [ResourceVoidHairPosition]
                type = Buffer
                stride = 40
                filename = VoidHair_Position.buf
                [ResourceVoidHairBlend]
                type = Buffer
                stride = 32
                filename = VoidHair_Blend.buf
                [ResourceVoidHairTexcoord]
                type = Buffer
                stride = 20
                filename = VoidHair_Texcoord.buf
                [ResourceHairAIB]
                type = Buffer
                format = DXGI_FORMAT_R16_UINT
                filename = HairA.ib
                [ResourceVoidHairAIB]
                type = Buffer
                format = DXGI_FORMAT_R16_UINT
                filename = VoidHairA.ib
                [ResourceVoidHairBIB]
                type = Buffer
                format = DXGI_FORMAT_R16_UINT
                filename = VoidHairB.ib
                [ResourceOrnamentPosition]
                type = Buffer
                stride = 40
                filename = Ornament_Position.buf
                [ResourceOrnamentBlend]
                type = Buffer
                stride = 32
                filename = Ornament_Blend.buf
                [ResourceOrnamentTexcoord]
                type = Buffer
                stride = 20
                filename = Ornament_Texcoord.buf
                [ResourceOrnamentIB]
                type = Buffer
                format = DXGI_FORMAT_R16_UINT
                filename = Ornament.ib
                """;
            File.WriteAllText(Path.Combine(modDir, "mod.ini"), modIni, Encoding.UTF8);

            var profileSvc = new CharacterProfileService([FindRepoProfilesDirectory()]);
            var converter = new V4ConverterService(profileSvc, FindRepoBundledShadersDirectory());
            var result = converter.ConvertToDx12Zip(
                modDir,
                outZip,
                new AutoConvertOptions(CharacterOverride: "eldreda", SkinOverride: "default"));

            Assert.True(result.Success, result.Message);

            ZipFile.ExtractToDirectory(outZip, extractDir);
            var portIniPath = Path.Combine(extractDir, "port_v2.ini");
            var portIni = File.ReadAllText(portIniPath, Encoding.UTF8).Replace("\r\n", "\n");

            // Pure hide branches (`if $hsrc == 0` in HairB and `else` in HairClip) must preserve `handling = skip`
            // instead of becoming empty no-op branches that leak vanilla IB draws over replaced PreSkin VB0.
            Assert.Contains("if $hsrc == 0\n    handling = skip\nelif $hsrc >= 1", portIni, StringComparison.Ordinal);
            Assert.Contains("else\n    handling = skip\nendif", portIni, StringComparison.Ordinal);

            var findings = PortIniValidator.Validate(portIniPath, strictVariables: true);
            Assert.Empty(findings);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static string FindRepoProfilesDirectory()
    {
        foreach (var seed in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrWhiteSpace(seed) || !Directory.Exists(seed)) continue;
            var cur = new DirectoryInfo(seed);
            while (cur is not null)
            {
                var candidate = Path.Combine(cur.FullName, "profiles");
                if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "eldreda.json")))
                {
                    return candidate;
                }
                cur = cur.Parent;
            }
        }
        throw new DirectoryNotFoundException("Could not locate repo profiles/ directory.");
    }

    private static string FindRepoBundledShadersDirectory()
    {
        foreach (var seed in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrWhiteSpace(seed) || !Directory.Exists(seed)) continue;
            var cur = new DirectoryInfo(seed);
            while (cur is not null)
            {
                var candidate = Path.Combine(cur.FullName, "bundled-skills", "port-dx12-mods", "shaders");
                if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "generic_lbs_skin_raw40_dx12.cso")))
                {
                    return candidate;
                }
                cur = cur.Parent;
            }
        }
        throw new DirectoryNotFoundException("Could not locate bundled-skills/port-dx12-mods/shaders directory.");
    }
}
