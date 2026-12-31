using System.Buffers.Binary;
using System.Text;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Contracts;
using ProjectBunny.Core.Services.ConverterV4.Graph;
using ProjectBunny.Core.Services.ConverterV4.Reflection;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class V4DxbcAlbedoLifterTests
{
    private static byte[] MakeMinimalDds(int width, int height)
    {
        var bytes = new byte[148];
        bytes[0] = (byte)'D';
        bytes[1] = (byte)'D';
        bytes[2] = (byte)'S';
        bytes[3] = (byte)' ';
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), 124);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12, 4), (uint)height);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, 4), (uint)width);
        bytes[84] = (byte)'D';
        bytes[85] = (byte)'X';
        bytes[86] = (byte)'1';
        bytes[87] = (byte)'0';
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(128, 4), 99); // BC7_UNORM_SRGB
        return bytes;
    }

    [Fact]
    public void Lifter_TranslatesArbitraryObfuscatedDxbcAlbedoPatch_WithMaskAlignedSwizzlesAndCompilesToSm6()
    {
        const string ini = """
            [ShaderRegexObfLayer_V1]
            shader_model = ps_4_0 ps_5_0
            temps = tmp0 tmp1 tmp2 tmp3

            [ShaderRegexObfLayer_V1.Pattern]
            (?<hdr>mul\h+r\d+\.xyz,[^\n]*\n\h*mul\h+(?<obf_n>r\d+)\.xyz,[^\n]*\n\h*movc\h+(?<obf_alb>r\d+)\.xyz,[^\n]*\n\h*mul\h+(?<obf_v>r\d+)\.xyz,[^\n]*\n)

            [ShaderRegexObfLayer_V1.InsertDeclarations]
            dcl_resource_texture1d (float,float,float,float) t120
            dcl_resource_texture2d (float,float,float,float) t45
            dcl_resource_texture2d (float,float,float,float) t51

            [ShaderRegexObfLayer_V1.Pattern.Replace]
            ${hdr}
            ld_indexable(texture1d)(float,float,float,float) ${tmp0}.xyzw, l(91, 0), t120.xyzw\n
            if_nz ${tmp0}.x\n
              ge ${tmp1}.xy, v0.xyxx, l(0.10, 0.20, 0.0, 0.0)\n
              lt ${tmp1}.zw, v0.xxxy, l(0.0, 0.0, 0.90, 0.80)\n
              and ${tmp1}.x, ${tmp1}.x, ${tmp1}.y\n
              and ${tmp1}.z, ${tmp1}.z, ${tmp1}.w\n
              and ${tmp1}.x, ${tmp1}.x, ${tmp1}.z\n
              if_nz ${tmp1}.x\n
                sample_l_indexable(texture2d)(float,float,float,float) ${tmp2}.xyzw, v0.xyxx, t45.xyzw, s0, l(0.0)\n
                deriv_rtx_coarse ${tmp3}.xy, v0.xyxx\n
                deriv_rty_coarse ${tmp3}.zw, v0.xyxy\n
                sample_d_indexable(texture2d)(float,float,float,float) ${tmp3}.xyzw, v0.xyxx, t51.xyzw, s0, ${tmp3}.xyxx, ${tmp3}.zwzz\n
                dp3 ${tmp1}.y, ${obf_n}.xyzx, ${obf_v}.xyzx\n
                mul ${tmp1}.z, ${tmp1}.y, l(-1.442695)\n
                exp ${tmp1}.z, ${tmp1}.z\n
                log ${tmp1}.w, l(0.5)\n
                movc ${tmp2}.xyz, ${tmp1}.xxxx, ${tmp3}.xyzx, ${tmp2}.xyzx\n
                mad_sat ${obf_alb}.xyz, ${tmp2}.xyzx, ${tmp1}.zzzz, ${obf_alb}.xyzx\n
              endif\n
            endif\n
            """;

        var doc = IniParser.Parse(ini, "obf.ini");
        var intents = ShaderRegexIntentMatcher.AnalyzeDocuments([doc]);
        var intent = Assert.Single(intents);

        Assert.Equal(ShaderRegexIntentKind.AlbedoSurfaceBakeInjection, intent.Kind);
        Assert.Equal("obf_alb", intent.AlbedoCaptureName);
        Assert.Equal("obf_n", intent.NormalCaptureName);
        Assert.Equal("obf_v", intent.ViewCaptureName);
        Assert.Equal("xyz", intent.AlbedoWriteSwizzle);
        Assert.Equal([45, 51], intent.DeclaredHighSrvSlots);
        Assert.Equal([91], intent.ReferencedIniParamSlots);

        var lifted = DxbcAsmToHlslLifter.TryLiftToComputeHlsl(intent);
        Assert.True(lifted.Succeeded, lifted.FailureReason);
        Assert.True(lifted.UsesViewNormalDot);
        Assert.Equal([45, 51], lifted.BoundTextureSlots);
        Assert.Equal([91], lifted.ReferencedIniParamSlots);

        var hlsl = lifted.ComputeHlslSource!;
        // Verify mask-aligned swizzle: `lt tmp1.zw, v0.xxxy, l(0,0,0.9,0.8)` must read v0.xy & float2(0.9, 0.8), NOT v0.xx & float2(0,0)!
        Assert.Contains("pb_cmp_lt(v0.xy, float2(0.9f, 0.8f))", hlsl);
        // Verify DXBC `exp`/`log` are lifted to base-2 `exp2`/`log2`!
        Assert.Contains("exp2(", hlsl);
        Assert.Contains("log2(", hlsl);
        // Verify samplerless Texture2D.Load (no .Sample / .SampleLevel forbidden in Unity D3D12 CS).
        Assert.DoesNotContain(".Sample", hlsl);
        // Verify Phase 3 3-node optical basis emission (u0 mid fallback + u1 graze + u2 face).
        Assert.Contains("RWTexture2D<float3> pb_dst_graze : register(u1);", hlsl);
        Assert.Contains("RWTexture2D<float3> pb_dst_face : register(u2);", hlsl);
        Assert.Contains("pb_eval_albedo(", hlsl);

        if (DxcCompilerInterop.IsAvailable)
        {
            var bytes = new UTF8Encoding(false).GetBytes(hlsl);
            var compiled = DxcCompilerInterop.CompileToSm6(bytes, "obf_lifted.hlsl", HlslStageKind.Compute);
            Assert.True(compiled.Succeeded, compiled.Diagnostics);
            Assert.NotNull(compiled.DxilBytecode);
            Assert.NotEmpty(compiled.DxilBytecode!);
        }
    }

    [Fact]
    public void IntentMatcher_ExcludesRimAndOutlinePatches_WhileRecognizingAlbedoVariants()
    {
        const string ini = """
            [ShaderRegexSheer_Rim_XYZ]
            shader_model = ps_4_0 ps_5_0
            temps = sfr0 sfr1

            [ShaderRegexSheer_Rim_XYZ.Pattern]
            (?<rblk>dcl_sampler\h+s0[^\n]*\n\h*sqrt\h+r\d+\.xyz,[^\n]*\n\h*mul\h+(?<oreg>r\d+)\.xyz,\h+r\d+\.xyzw,\h+l\(0\.200000[^\n]*\n)

            [ShaderRegexSheer_Rim_XYZ.InsertDeclarations]
            dcl_resource_texture1d (float,float,float,float) t120
            dcl_resource_texture2d (float,float,float,float) t72

            [ShaderRegexSheer_Rim_XYZ.Pattern.Replace]
            ${rblk}
            mov ${oreg}.xyz, l(0.0, 0.0, 0.0, 0.0)\n

            [ShaderRegexSheer_Outline]
            shader_model = ps_4_0 ps_5_0
            temps = sfol0

            [ShaderRegexSheer_Outline.Pattern]
            (?<olpre>dcl_input_ps\h+linear\h+v1\.xy[^\n]*\n\h*and\h+o1\.w,\h+r\d+\.x,\h+l\(0x3f800000\)[^\n]*\n)\h*(?<olmov>mov\h+o0\.xyz,\h+(?<olreg>r\d+)\.xyzx[^\n]*\n)

            [ShaderRegexSheer_Outline.InsertDeclarations]
            dcl_resource_texture1d (float,float,float,float) t120
            dcl_resource_texture2d (float,float,float,float) t72

            [ShaderRegexSheer_Outline.Pattern.Replace]
            ${olpre}
            mov ${olreg}.xyz, l(0.0, 0.0, 0.0, 0.0)\n
            ${olmov}
            """;

        var doc = IniParser.Parse(ini, "rim_outline.ini");
        var intents = ShaderRegexIntentMatcher.AnalyzeDocuments([doc]);
        Assert.Equal(2, intents.Count);
        Assert.DoesNotContain(intents, i => i.Kind == ShaderRegexIntentKind.AlbedoSurfaceBakeInjection);
        Assert.Contains(intents, i => i.BaseSectionName == "ShaderRegexSheer_Rim_XYZ" && i.Kind == ShaderRegexIntentKind.RimLightInlineInjection);
        Assert.Contains(intents, i => i.BaseSectionName == "ShaderRegexSheer_Outline" && i.Kind == ShaderRegexIntentKind.OutlineInlineInjection);
    }

    [Fact]
    public void AlbedoBakePass_TracksDirtyCheckGlobalsAndPreservesPostSetupGlowBeforeDraw()
    {
        if (!DxcCompilerInterop.IsAvailable)
        {
            return;
        }

        const string ini = """
            [Constants]
            global persist $style = 1
            global persist $tint_str = 0.5

            [TextureOverrideBodyA]
            hash = bbbbbbbb
            match_first_index = 0
            Resource\ZZMI\Diffuse = ref ResourceBodyDiff
            run = CommandList\ZZMI\SetTextures
            run = CommandListApplyLayer
            run = CommandListApplyGlow
            drawindexed = 300, 0, 0
            run = CommandListClearLayer

            [CommandListApplyLayer]
            local $s = $tint_str
            x91 = $style
            y91 = $s
            ps-t45 = ref ResourceLayerMask

            [CommandListClearLayer]
            x91 = 0
            ps-t45 = null

            [CommandListApplyGlow]
            Resource\RabbitFX\Glowmap = ref ResourceGlow
            run = CommandList\RabbitFX\Run

            [ResourceBodyDiff]
            filename = diff.dds

            [ResourceLayerMask]
            filename = mask.dds

            [ResourceGlow]
            filename = glow.dds

            [ShaderRegexLayer_A]
            shader_model = ps_5_0
            temps = t0 t1

            [ShaderRegexLayer_A.Pattern]
            (?<blk>movc\h+(?<dreg>r\d+)\.xyz,[^\n]*\n)

            [ShaderRegexLayer_A.InsertDeclarations]
            dcl_resource_texture1d (float,float,float,float) t120
            dcl_resource_texture2d (float,float,float,float) t45

            [ShaderRegexLayer_A.Pattern.Replace]
            ${blk}
            ld_indexable(texture1d)(float,float,float,float) ${t0}.xyzw, l(91, 0), t120.xyzw\n
            if_nz ${t0}.x\n
              sample_l_indexable(texture2d)(float,float,float,float) ${t1}.xyzw, v0.xyxx, t45.xyzw, s0, l(0.0)\n
              mul ${t1}.xyz, ${t1}.xyzx, ${t0}.yyyy\n
              add_sat ${dreg}.xyz, ${dreg}.xyzx, ${t1}.xyzx\n
            endif\n
            """;

        var tempDir = Path.Combine(Path.GetTempPath(), "pb-v4-albk-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "mod.ini"), ini, new UTF8Encoding(false));
            File.WriteAllBytes(Path.Combine(tempDir, "diff.dds"), MakeMinimalDds(1024, 512));
            File.WriteAllBytes(Path.Combine(tempDir, "mask.dds"), MakeMinimalDds(512, 512));
            File.WriteAllBytes(Path.Combine(tempDir, "glow.dds"), MakeMinimalDds(256, 256));

            using var vfs = ModSourceVfs.Open(tempDir, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tempDir);
            ShaderRegexAlbedoBakePass.Apply(meg);

            Assert.Contains("ShaderRegexLayer_A", meg.LiftedAlbedoRegexNames);
            var bake = Assert.Single(meg.HoistedComputeTextureBakes);
            Assert.True(bake.AttachToAllSkinPrimaryParts);
            Assert.Contains("ResourceLayerMask", meg.RetainedExtraResourceNames);
            Assert.Contains("Resource_PbAlbedoBake_0_0", meg.RetainedExtraResourceNames);

            // Verify RWTexture2D matches source DDS dimensions (1024x512).
            Assert.True(meg.Resources.TryGetValue("Resource_PbAlbedoBake_0_0", out var outRes));
            Assert.Equal("1024", outRes!.Properties["width"]);
            Assert.Equal("512", outRes.Properties["height"]);

            // Verify both `$style` and `$tint_str` (read via `local $s = $tint_str`) were captured into dirty-check!
            var driverText = IniParser.FormatSection(new IniSectionNode("Driver", IniSectionKind.CommandList, 0, 0, bake.HoistedCommandListStatements));
            Assert.Contains("$style !=", driverText);
            Assert.Contains("$tint_str !=", driverText);

            // Verify baked Diffuse + SetTextures is inserted BEFORE `run = CommandListApplyGlow` so RabbitFX Glowmap is never clobbered!
            var bodySec = meg.FindSection("TextureOverrideBodyA")!.Value.Section;
            var bodyText = IniParser.FormatSection(bodySec);
            var bakeDiffPos = bodyText.IndexOf("Resource_PbAlbedoBake_0_0", StringComparison.Ordinal);
            var glowPos = bodyText.IndexOf("CommandListApplyGlow", StringComparison.Ordinal);
            Assert.True(bakeDiffPos >= 0 && glowPos > bakeDiffPos, $"Expected baked Diffuse before Glow:\n{bodyText}");
            // Pure UV-only patch (no dp3 N, V) must NOT emit unnecessary Phase 3 Graze/Face Aux textures!
            Assert.Empty(meg.AlbedoOpticsByBakeResource);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void AlbedoBakePass_ViewDependentPatch_EmitsThreeNodeBasisAndOpticsDxilp()
    {
        if (!DxcCompilerInterop.IsAvailable)
        {
            return;
        }

        const string ini = """
            [Constants]
            global persist $sheer = 1

            [TextureOverrideLegs]
            hash = cccccccc
            match_first_index = 0
            Resource\ZZMI\Diffuse = ref ResourceLegDiff
            run = CommandList\ZZMI\SetTextures
            x91 = $sheer
            ps-t45 = ref ResourceLegMask
            drawindexed = 600, 0, 0
            ps-t45 = null

            [ResourceLegDiff]
            filename = diff.dds

            [ResourceLegMask]
            filename = mask.dds

            [ShaderRegexFresnel_A]
            shader_model = ps_5_0
            temps = t0 t1

            [ShaderRegexFresnel_A.Pattern]
            (?<blk>mul\h+(?<nreg>r\d+)\.xyz,[^\n]*\n\h*movc\h+(?<dreg>r\d+)\.xyz,[^\n]*\n\h*mul\h+(?<vreg>r\d+)\.xyz,[^\n]*\n)

            [ShaderRegexFresnel_A.InsertDeclarations]
            dcl_resource_texture1d (float,float,float,float) t120
            dcl_resource_texture2d (float,float,float,float) t45

            [ShaderRegexFresnel_A.Pattern.Replace]
            ${blk}
            ld_indexable(texture1d)(float,float,float,float) ${t0}.xyzw, l(91, 0), t120.xyzw\n
            if_nz ${t0}.x\n
              sample_l_indexable(texture2d)(float,float,float,float) ${t1}.xyzw, v0.xyxx, t45.xyzw, s0, l(0.0)\n
              dp3 ${t0}.y, ${nreg}.xyzx, ${vreg}.xyzx\n
              mul ${dreg}.xyz, ${dreg}.xyzx, ${t0}.yyyy\n
            endif\n
            """;

        var tempDir = Path.Combine(Path.GetTempPath(), "pb-v4-optics-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "mod.ini"), ini, new UTF8Encoding(false));
            File.WriteAllBytes(Path.Combine(tempDir, "diff.dds"), MakeMinimalDds(512, 512));
            File.WriteAllBytes(Path.Combine(tempDir, "mask.dds"), MakeMinimalDds(512, 512));

            using var vfs = ModSourceVfs.Open(tempDir, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tempDir);
            ShaderRegexAlbedoBakePass.Apply(meg);

            Assert.True(meg.AlbedoOpticsByBakeResource.TryGetValue("Resource_PbAlbedoBake_0_0", out var binding));
            Assert.Equal("shaders/pb_albedo_optics_v1.dxilp", binding!.EpilogueRelativePath);
            Assert.Equal("Resource_PbAlbedoGraze_0_0", binding.GrazeResourceName);
            Assert.Equal("Resource_PbAlbedoFace_0_0", binding.FaceResourceName);
            Assert.True(meg.Resources.TryGetValue("Resource_PbAlbedoGraze_0_0", out var grazeRes));
            Assert.Equal("R11G11B10_FLOAT", grazeRes!.Properties["format"]);
            Assert.Contains(meg.PrecompiledShaders, p => p.RelativePackagePath == "shaders/pb_albedo_optics_v1.dxilp");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Lifter_FailsGracefullyOnUnsupportedOpcodeWithoutThrowing()
    {
        var intent = new MatchedShaderRegexIntent(
            BaseSectionName: "ShaderRegexBad",
            SourceIniPath: "bad.ini",
            Kind: ShaderRegexIntentKind.AlbedoSurfaceBakeInjection,
            Summary: "bad",
            ShaderModel: "ps_5_0",
            FilterIndexLiteral: null,
            DeclaredHighSrvSlots: [45],
            CutoutMaskSlots: [],
            MatCapHighSlot: null,
            TargetNativeMatCapSlot: null,
            PatternText: "",
            InsertDeclarationsText: "dcl_resource_texture2d (float,float,float,float) t45",
            ReplaceText: "unknown_exotic_op ${dreg}.xyz, l(1.0)\n",
            TempNames: [],
            AlbedoCaptureName: "dreg",
            NormalCaptureName: null,
            ViewCaptureName: null,
            AlbedoWriteSwizzle: "xyz",
            ReferencedIniParamSlots: []);

        var res = DxbcAsmToHlslLifter.TryLiftToComputeHlsl(intent);
        Assert.False(res.Succeeded);
        Assert.Contains("Unsupported", res.FailureReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Lifter_SynthesizesCapturedNormalViewLightVectors_AndDynamicComponentSwizzles()
    {
        var intent = new MatchedShaderRegexIntent(
            BaseSectionName: "ShaderRegexAnisoSheen",
            SourceIniPath: "sheen.ini",
            Kind: ShaderRegexIntentKind.AlbedoSurfaceBakeInjection,
            Summary: "test",
            ShaderModel: "ps_5_0",
            FilterIndexLiteral: null,
            DeclaredHighSrvSlots: [72],
            CutoutMaskSlots: [],
            MatCapHighSlot: null,
            TargetNativeMatCapSlot: null,
            PatternText: "",
            InsertDeclarationsText: "dcl_resource_texture2d (float,float,float,float) t72",
            ReplaceText: """
                ${blk}
                ld_indexable(texture1d)(float,float,float,float) ${t0}.xyzw, l(160, 0), t120.xyzw\n
                if_nz ${t0}.x\n
                  sample_l_indexable(texture2d)(float,float,float,float) ${t1}.xyzw, v0.xyxx, t72.xyzw, s0, l(0.0)\n
                  dp3 ${t2}.x, ${light}.xyzx, ${light}.xyzx\n
                  rsq ${t2}.x, ${t2}.x\n
                  mul ${t2}.xyz, ${light}.xyzx, ${t2}.xxxx\n
                  mul ${t1}.xyz, ${nreg}.xywx, l(1.0, 0.45, 1.0, 0.0)\n
                  dp3 ${t1}.w, ${t1}.xyzx, ${vreg}.xyzx\n
                  mad ${dreg}.xyz, ${t1}.wwww, ${t2}.xyzx, ${dreg}.xyzx\n
                endif\n
                ${tone}
                if_nz ${t0}.x\n
                  add ${t1}.x, ${dreg}.x, -${paint}.${red}\n
                  mad ${paint}.${red}, ${t1}.x, ${t0}.x, ${paint}.${red}\n
                endif\n
                """,
            TempNames: ["t0", "t1", "t2"],
            AlbedoCaptureName: "dreg",
            NormalCaptureName: "nreg",
            ViewCaptureName: "vreg",
            AlbedoWriteSwizzle: "xyz",
            ReferencedIniParamSlots: [160]);

        var res = DxbcAsmToHlslLifter.TryLiftToComputeHlsl(intent);
        Assert.True(res.Succeeded, res.FailureReason);
        Assert.True(res.UsesViewNormalDot);
        Assert.Contains("pb_r_nreg = float4(0.0f, 0.0f, 1.0f, 1.0f)", res.ComputeHlslSource!);
        Assert.Contains("pb_r_vreg = float4(pb_sin_ndv, 0.0f, pb_ndv, pb_ndv)", res.ComputeHlslSource!);
        Assert.Contains("pb_r_light = float4(0.0f, 0.12f, 0.9928f, 0.9928f)", res.ComputeHlslSource!);

        if (DxcCompilerInterop.IsAvailable)
        {
            var compiled = DxcCompilerInterop.CompileToSm6(
                Encoding.UTF8.GetBytes(res.ComputeHlslSource!),
                "test_aniso_sheen.hlsl",
                HlslStageKind.Compute);
            Assert.True(compiled.Succeeded, compiled.Diagnostics);
            Assert.True(compiled.SignedDxil);
        }
    }

    [Fact]
    public void Lifter_TracksUvDerivativeScale_AndExtractsPostAlbedoCelSoftenAndPaintBlend()
    {
        var intent = new MatchedShaderRegexIntent(
            BaseSectionName: "ShaderRegexSheerPostTone",
            SourceIniPath: "sheer.ini",
            Kind: ShaderRegexIntentKind.AlbedoSurfaceBakeInjection,
            Summary: "test",
            ShaderModel: "ps_5_0",
            FilterIndexLiteral: null,
            DeclaredHighSrvSlots: [72, 76],
            CutoutMaskSlots: [],
            MatCapHighSlot: null,
            TargetNativeMatCapSlot: null,
            PatternText: "",
            InsertDeclarationsText: "dcl_resource_texture2d (float,float,float,float) t72\ndcl_resource_texture2d (float,float,float,float) t76",
            ReplaceText: """
                ${blk}
                ${mid}
                mov ${sf4}.x, l(0.0)\n
                ld_indexable(texture1d)(float,float,float,float) ${sf0}.xyzw, l(160, 0), t120.xyzw\n
                if_nz ${sf0}.x\n
                  ld_indexable(texture1d)(float,float,float,float) ${sf2}.xyzw, l(162, 0), t120.xyzw\n
                  sample_l_indexable(texture2d)(float,float,float,float) ${sf3}.xyzw, v0.xyxx, t72.xyzw, s0, l(0.0)\n
                  sample_l_indexable(texture2d)(float,float,float,float) ${sf6}.xyzw, v0.xyxx, t76.xyzw, s0, l(0.0)\n
                  add ${sf5}.y, ${sf6}.x, l(-0.5)\n
                  lt ${sf5}.z, ${sf6}.x, l(0.1)\n
                  movc ${sf5}.y, ${sf5}.z, v0.y, ${sf5}.y\n
                  mov ${sf5}.x, v0.x\n
                  mul ${sf9}.xy, ${sf5}.xyxx, ${sf2}.xxxx\n
                  deriv_rtx_coarse ${sf5}.xy, ${sf9}.xyxx\n
                  deriv_rty_coarse ${sf5}.zw, ${sf9}.xxxy\n
                  mul_sat ${sf4}.x, ${sf3}.x, l(2.0)\n
                  dp3 ${sf4}.z, ${nreg}.xywx, ${vreg}.xyzx\n
                  dp3 ${sf8}.x, ${light}.xyzx, ${light}.xyzx\n
                  rsq ${sf8}.x, ${sf8}.x\n
                  mul ${sf9}.xyz, ${light}.xyzx, ${sf8}.xxxx\n
                  dp3 ${sf8}.x, ${nreg}.xywx, ${sf9}.xyzx\n
                  mov_sat ${sf8}.x, ${sf8}.x\n
                  mad ${sf8}.w, ${sf8}.x, l(0.098039), l(0.750000)\n
                  mul ${sf9}.xyz, ${sf3}.xyzx, ${sf8}.wwww\n
                  add ${sf3}.xyz, ${sf3}.xyzx, -${dreg}.xyzx\n
                  mad ${dreg}.xyz, ${sf3}.xyzx, ${sf4}.xxxx, ${dreg}.xyzx\n
                endif\n
                ${ramp}
                if_nz ${sf4}.x\n
                  mad ${sf5}.x, ${sf8}.x, l(0.14), l(0.85)\n
                  add ${sf5}.x, ${sf5}.x, -${shade}.z\n
                  mad ${shade}.z, ${sf5}.x, ${sf4}.x, ${shade}.z\n
                endif\n
                ${tone}
                if_nz ${sf4}.x\n
                  mul ${sf4}.y, ${sf4}.x, l(0.9)\n
                  add ${sf5}.x, ${sf9}.x, -${paint}.${red}\n
                  add ${sf5}.y, ${sf9}.y, -${paint}.${green}\n
                  add ${sf5}.z, ${sf9}.z, -${paint}.${blue}\n
                  mad ${paint}.${red}, ${sf5}.x, ${sf4}.y, ${paint}.${red}\n
                  mad ${paint}.${green}, ${sf5}.y, ${sf4}.y, ${paint}.${green}\n
                  mad ${paint}.${blue}, ${sf5}.z, ${sf4}.y, ${paint}.${blue}\n
                endif\n
                """,
            TempNames: ["sf0", "sf2", "sf3", "sf4", "sf5", "sf6", "sf8", "sf9"],
            AlbedoCaptureName: "dreg",
            NormalCaptureName: "nreg",
            ViewCaptureName: "vreg",
            AlbedoWriteSwizzle: "xyz",
            ReferencedIniParamSlots: [160, 162]);

        var res = DxbcAsmToHlslLifter.TryLiftToComputeHlsl(intent);
        Assert.True(res.Succeeded, res.FailureReason);
        Assert.True(res.UsesViewNormalDot);
        Assert.Contains("abs(pb_r_sf2.x)", res.ComputeHlslSource!);
        Assert.NotNull(res.CelSoften);
        Assert.Equal(0.85f, res.CelSoften!.BaseValue, precision: 4);
        Assert.Equal(0.14f, res.CelSoften!.NdlScale, precision: 4);
        Assert.NotNull(res.PaintBlend);
        Assert.Equal(0.90f, res.PaintBlend!.BlendWeight, precision: 4);
        Assert.Equal(0.75f, res.PaintBlend!.BaseScale, precision: 4);
        Assert.Equal(0.098039f, res.PaintBlend!.NdlScale, precision: 5);
        Assert.Contains("RWTexture2D<float4> pb_dst_graze : register(u1);", res.ComputeHlslSource!);
        Assert.Contains("saturate(pb_r_sf4.x)", res.ComputeHlslSource!);

        if (DxcCompilerInterop.IsAvailable)
        {
            var compiled = DxcCompilerInterop.CompileToSm6(
                Encoding.UTF8.GetBytes(res.ComputeHlslSource!),
                "test_sheer_post_tone.hlsl",
                HlslStageKind.Compute);
            Assert.True(compiled.Succeeded, compiled.Diagnostics);
            Assert.True(compiled.SignedDxil);
        }
    }

    [Fact]
    public void InlinePsPass_LiftsFull5StageSuitePlusOutline_AndCompilesAllStagesToPs6Dxil()
    {
        if (!DxcCompilerInterop.IsAvailable)
        {
            return;
        }

        const string ini = """
            [Constants]
            global persist $mode = 1

            [CommandListApplyStock]
            x160 = $mode
            ps-t72 = ref ResourceTexA
            ps-t73 = ref ResourceTexB

            [CommandListClearStock]
            x160 = 0
            ps-t72 = null
            ps-t73 = null

            [TextureOverrideLegs]
            hash = dddddddd
            match_first_index = 0
            run = CommandListApplyStock
            drawindexed = 900, 0, 0
            run = CommandListClearStock

            [ResourceTexA]
            filename = a.dds

            [ResourceTexB]
            filename = b.dds

            [ShaderRegexLayered_A]
            shader_model = ps_4_0 ps_5_0
            temps = sf0 sf1 sf2 sf3 sf4 sf5 sf6 sf8 sf9

            [ShaderRegexLayered_A.Pattern]
            (?<blk>mul\h+(?<nreg>r\d+)\.xyw,[^\n]*\n\h*movc\h+(?<dreg>r\d+)\.xyz,[^\n]*\n\h*mul\h+(?<vreg>r\d+)\.xyz,[^\n]*\n)(?<mid>dp3\h+r\d+\.x,\h+r\d+\.xyzw,\h+(?<light>r\d+)\.xyzx[^\n]*\n)(?<ramp>mad\h+(?<shade>r\d+)\.z,[^\n]*\n)(?<tone>movc\h+(?<paint>r\d+)\.(?<red>[xyzw])(?<green>[xyzw])(?<blue>[xyzw]),[^\n]*\n)

            [ShaderRegexLayered_A.InsertDeclarations]
            dcl_resource_texture1d (float,float,float,float) t120
            dcl_resource_texture2d (float,float,float,float) t72
            dcl_resource_texture2d (float,float,float,float) t73

            [ShaderRegexLayered_A.Pattern.Replace]
            ${blk}
            ${mid}
            mov ${sf4}.x, l(0.0)\n
            ld_indexable(texture1d)(float,float,float,float) ${sf0}.xyzw, l(160, 0), t120.xyzw\n
            if_nz ${sf0}.x\n
              sample_l_indexable(texture2d)(float,float,float,float) ${sf3}.xyzw, v0.xyxx, t72.xyzw, s0, l(0.0)\n
              ge ${sf1}.xy, v0.xyxx, l(0.05, 0.05, 0.0, 0.0)\n
              lt ${sf1}.zw, v0.xxxy, l(0.0, 0.0, 0.95, 0.95)\n
              and ${sf1}.x, ${sf1}.x, ${sf1}.y\n
              and ${sf1}.z, ${sf1}.z, ${sf1}.w\n
              and ${sf1}.x, ${sf1}.x, ${sf1}.z\n
              if_nz ${sf1}.x\n
                deriv_rtx_coarse ${sf5}.xy, v0.xyxx\n
                deriv_rty_coarse ${sf5}.zw, v0.xyxy\n
                sample_d_indexable(texture2d)(float,float,float,float) ${sf6}.xyzw, v0.xyxx, t73.xyzw, s0, ${sf5}.xyxx, ${sf5}.zwzz\n
                mul_sat ${sf4}.x, ${sf3}.x, l(2.0)\n
                dp3 ${sf8}.x, ${nreg}.xywx, ${light}.xyzx\n
                dp3 ${sf8}.y, ${nreg}.xywx, ${vreg}.xyzx\n
                mad ${sf9}.xyz, ${sf6}.xyzx, ${sf8}.yyyy, ${sf3}.xyzx\n
                add ${sf2}.xyz, ${sf9}.xyzx, -${dreg}.xyzx\n
                mad ${dreg}.xyz, ${sf2}.xyzx, ${sf4}.xxxx, ${dreg}.xyzx\n
              endif\n
            endif\n
            ${ramp}
            if_nz ${sf4}.x\n
              mad ${sf5}.x, ${sf8}.x, l(0.14), l(0.85)\n
              add ${sf5}.x, ${sf5}.x, -${shade}.z\n
              mad ${shade}.z, ${sf5}.x, ${sf4}.x, ${shade}.z\n
            endif\n
            ${tone}
            if_nz ${sf4}.x\n
              mul ${sf4}.y, ${sf4}.x, l(0.9)\n
              add ${sf5}.x, ${sf9}.x, -${paint}.${red}\n
              add ${sf5}.y, ${sf9}.y, -${paint}.${green}\n
              add ${sf5}.z, ${sf9}.z, -${paint}.${blue}\n
              mad ${paint}.${red}, ${sf5}.x, ${sf4}.y, ${paint}.${red}\n
              mad ${paint}.${green}, ${sf5}.y, ${sf4}.y, ${paint}.${green}\n
              mad ${paint}.${blue}, ${sf5}.z, ${sf4}.y, ${paint}.${blue}\n
            endif\n

            [ShaderRegexLayered_B]
            shader_model = ps_4_0 ps_5_0
            temps = sf0 sf1 sf2 sf3 sf4 sf5 sf6 sf8 sf9

            [ShaderRegexLayered_B.Pattern]
            (?<blk>mul\h+(?<nreg>r\d+)\.xyz,[^\n]*\n\h*movc\h+(?<dreg>r\d+)\.xyz,[^\n]*\n\h*mul\h+(?<vreg>r\d+)\.xyz,[^\n]*\n)(?<mid>dp3\h+r\d+\.x,\h+r\d+\.xyzw,\h+(?<light>r\d+)\.xyzx[^\n]*\n)(?<ramp>mad\h+(?<shade>r\d+)\.z,[^\n]*\n)(?<tone>movc\h+(?<paint>r\d+)\.(?<red>[xyzw])(?<green>[xyzw])(?<blue>[xyzw]),[^\n]*\n)

            [ShaderRegexLayered_B.InsertDeclarations]
            dcl_resource_texture1d (float,float,float,float) t120
            dcl_resource_texture2d (float,float,float,float) t72
            dcl_resource_texture2d (float,float,float,float) t73

            [ShaderRegexLayered_B.Pattern.Replace]
            ${blk}
            ${mid}
            ld_indexable(texture1d)(float,float,float,float) ${sf0}.xyzw, l(160, 0), t120.xyzw\n
            if_nz ${sf0}.x\n
              sample_l_indexable(texture2d)(float,float,float,float) ${sf3}.xyzw, v0.xyxx, t72.xyzw, s0, l(0.0)\n
              mov ${dreg}.xyz, ${sf3}.xyzx\n
            endif\n

            [ShaderRegexLayered_Rim_XYZ]
            shader_model = ps_4_0 ps_5_0
            temps = sfr0 sfr1 sfr2

            [ShaderRegexLayered_Rim_XYZ.Pattern]
            (?<rblk>dcl_sampler\h+s0,\h+mode_default[^\n]*\n\h*sqrt\h+r\d+\.[xyzw]{3},[^\n]*\n\h*mul\h+(?<oreg>r\d+)\.xyz,\h+r\d+\.[xyzw]{4},\h+l\(0\.200000[^\n]*\n)

            [ShaderRegexLayered_Rim_XYZ.InsertDeclarations]
            dcl_resource_texture1d (float,float,float,float) t120
            dcl_resource_texture2d (float,float,float,float) t72

            [ShaderRegexLayered_Rim_XYZ.Pattern.Replace]
            ${rblk}
            ld_indexable(texture1d)(float,float,float,float) ${sfr0}.xyzw, l(160, 0), t120.xyzw\n
            if_nz ${sfr0}.x\n
              sample_l_indexable(texture2d)(float,float,float,float) ${sfr1}.xyzw, v0.xyxx, t72.xyzw, s0, l(0.0)\n
              mul_sat ${sfr2}.y, ${sfr1}.x, l(2.0)\n
              if_nz ${sfr2}.y\n
                dp3 ${sfr2}.z, ${oreg}.xyzx, l(0.299, 0.587, 0.114, 0.0)\n
                add ${sfr1}.xyz, ${sfr2}.zzzz, -${oreg}.xyzx\n
                mad ${oreg}.xyz, ${sfr1}.xyzx, ${sfr2}.yyyy, ${oreg}.xyzw\n
              endif\n
            endif\n

            [ShaderRegexLayered_Rim_XZW]
            shader_model = ps_4_0 ps_5_0
            temps = sfr0 sfr1 sfr2

            [ShaderRegexLayered_Rim_XZW.Pattern]
            (?<rblk>dcl_sampler\h+s0,\h+mode_default[^\n]*\n\h*sqrt\h+r\d+\.[xyzw]{3},[^\n]*\n\h*mul\h+(?<oreg>r\d+)\.xzw,\h+r\d+\.[xyzw]{4},\h+l\(0\.200000[^\n]*\n)

            [ShaderRegexLayered_Rim_XZW.InsertDeclarations]
            dcl_resource_texture1d (float,float,float,float) t120
            dcl_resource_texture2d (float,float,float,float) t72

            [ShaderRegexLayered_Rim_XZW.Pattern.Replace]
            ${rblk}
            ld_indexable(texture1d)(float,float,float,float) ${sfr0}.xyzw, l(160, 0), t120.xyzw\n
            if_nz ${sfr0}.x\n
              sample_l_indexable(texture2d)(float,float,float,float) ${sfr1}.xyzw, v0.xyxx, t72.xyzw, s0, l(0.0)\n
              mul_sat ${sfr2}.y, ${sfr1}.x, l(2.0)\n
              mad ${oreg}.xzw, ${sfr1}.xxyz, ${sfr2}.yyyy, ${oreg}.xyzw\n
            endif\n

            [ShaderRegexLayered_O2W]
            shader_model = ps_4_0 ps_5_0
            temps = sfo0 sfo1

            [ShaderRegexLayered_O2W.Pattern]
            (?<oblk>dcl_sampler\h+s0,\h+mode_default[^\n]*\n\h*movc\h+o2\.w,[^\n]*\n)

            [ShaderRegexLayered_O2W.InsertDeclarations]
            dcl_resource_texture1d (float,float,float,float) t120
            dcl_resource_texture2d (float,float,float,float) t72

            [ShaderRegexLayered_O2W.Pattern.Replace]
            ${oblk}
            ld_indexable(texture1d)(float,float,float,float) ${sfo0}.xyzw, l(160, 0), t120.xyzw\n
            if_nz ${sfo0}.x\n
              sample_l_indexable(texture2d)(float,float,float,float) ${sfo1}.xyzw, v0.xyxx, t72.xyzw, s0, l(0.0)\n
              ge ${sfo0}.w, ${sfo1}.x, l(0.125)\n
              if_nz ${sfo0}.w\n
                mov o2.w, l(0.0)\n
              endif\n
            endif\n

            [ShaderRegexLayered_Outline]
            shader_model = ps_4_0 ps_5_0
            temps = sfol0 sfol1 sfol2

            [ShaderRegexLayered_Outline.Pattern]
            (?<olpre>dcl_sampler\h+s0,\h+mode_default[^\n]*\n\h*dcl_input_ps\h+linear\h+v1\.xy[^\n]*\n\h*and\h+o1\.w,\h+r\d+\.x,\h+l\(0x3f800000\)[^\n]*\n)\h*(?<olmov>mov\h+o0\.xyz,\h+(?<olreg>r\d+)\.xyzx[^\n]*\n)

            [ShaderRegexLayered_Outline.InsertDeclarations]
            dcl_resource_texture1d (float,float,float,float) t120
            dcl_resource_texture2d (float,float,float,float) t72

            [ShaderRegexLayered_Outline.Pattern.Replace]
            ${olpre}
            ld_indexable(texture1d)(float,float,float,float) ${sfol0}.xyzw, l(160, 0), t120.xyzw\n
            if_nz ${sfol0}.x\n
              sample_l_indexable(texture2d)(float,float,float,float) ${sfol1}.xyzw, v1.xyxx, t72.xyzw, s0, l(0.0)\n
              mul_sat ${sfol2}.y, ${sfol1}.x, l(2.0)\n
              if_nz ${sfol2}.y\n
                dp3 ${sfol2}.z, ${olreg}.xyzx, l(0.212673, 0.715152, 0.072175, 0.0)\n
                add ${sfol1}.xyz, ${sfol2}.zzzz, -${olreg}.xyzx\n
                mad ${olreg}.xyz, ${sfol1}.xyzx, ${sfol2}.yyyy, ${olreg}.xyzx\n
                ge ${sfol2}.w, ${sfol2}.y, l(0.125)\n
                if_nz ${sfol2}.w\n
                  mov o1.w, l(0.0)\n
                endif\n
              endif\n
            endif\n
            ${olmov}
            """;

        var tempDir = Path.Combine(Path.GetTempPath(), "pb-v4-inline-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "mod.ini"), ini, new UTF8Encoding(false));
            File.WriteAllBytes(Path.Combine(tempDir, "a.dds"), MakeMinimalDds(512, 512));
            File.WriteAllBytes(Path.Combine(tempDir, "b.dds"), MakeMinimalDds(512, 512));

            using var vfs = ModSourceVfs.Open(tempDir, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tempDir);
            ShaderRegexInlinePsPass.Apply(meg);
            ShaderRegexAlbedoBakePass.Apply(meg);

            // All variants deduplicated & claimed by inline pass; zero bake fallback!
            Assert.Contains("ShaderRegexLayered_A", meg.LiftedInlineRegexNames);
            Assert.Contains("ShaderRegexLayered_B", meg.LiftedInlineRegexNames);
            Assert.Contains("ShaderRegexLayered_Rim_XYZ", meg.LiftedInlineRegexNames);
            Assert.Contains("ShaderRegexLayered_Rim_XZW", meg.LiftedInlineRegexNames);
            Assert.Contains("ShaderRegexLayered_O2W", meg.LiftedInlineRegexNames);
            Assert.Contains("ShaderRegexLayered_Outline", meg.LiftedInlineRegexNames);
            Assert.Empty(meg.HoistedComputeTextureBakes);
            Assert.Empty(meg.LiftedAlbedoRegexNames);
            Assert.Contains(72, meg.RetainedInlineAuxPsSlots);
            Assert.Contains(73, meg.RetainedInlineAuxPsSlots);
            Assert.Contains("ResourceTexA", meg.RetainedExtraResourceNames);
            Assert.Contains("ResourceTexB", meg.RetainedExtraResourceNames);

            // Verify PB_DXIL_INLINE_V2 manifests.
            var mainMan = meg.PrecompiledShaders.Single(p => p.RelativePackagePath == "shaders/pb_inline_main_0.dxilp");
            var mainManText = Encoding.UTF8.GetString(mainMan.Bytecode);
            Assert.Contains("; PB_DXIL_INLINE_V2", mainManText);
            Assert.Contains("uses_iniparams_buffer = 1", mainManText);
            Assert.Contains("aux_srv_count = 2", mainManText);
            Assert.Contains("carry_float4_count = 2", mainManText);
            Assert.Contains("stage = toon_albedo, blob=pb_inl_0_toon_albedo.dxil", mainManText);
            Assert.Contains("stage = toon_cel_shade, blob=pb_inl_0_toon_cel_shade.dxil, optional=1", mainManText);
            Assert.Contains("stage = toon_paint, blob=pb_inl_0_toon_paint.dxil, optional=1", mainManText);
            Assert.Contains("stage = toon_rim, blob=pb_inl_0_toon_rim.dxil, optional=1", mainManText);
            Assert.Contains("stage = toon_mrt_o2w, blob=pb_inl_0_toon_mrt_o2w.dxil, optional=1", mainManText);

            var outMan = meg.PrecompiledShaders.Single(p => p.RelativePackagePath == "shaders/pb_inline_outline_0.dxilp");
            var outManText = Encoding.UTF8.GetString(outMan.Bytecode);
            Assert.Contains("; PB_DXIL_INLINE_V2", outManText);
            Assert.Contains("aux_srv_count = 1", outManText);
            Assert.Contains("carry_float4_count = 0", outManText);
            Assert.Contains("stage = outline_main, blob=pb_inl_0_outline_main.dxil", outManText);

            // Verify all 6 DXIL blobs are non-empty valid DXIL containers.
            foreach (var stage in new[] { "toon_albedo", "toon_cel_shade", "toon_paint", "toon_rim", "toon_mrt_o2w", "outline_main" })
            {
                var blob = meg.PrecompiledShaders.Single(p => p.RelativePackagePath == $"shaders/pb_inl_0_{stage}.dxil");
                Assert.True(DxcCompilerInterop.IsDxilContainer(blob.Bytecode, out _), $"Stage {stage} is not a valid DXIL container");
            }

            // Verify emitted CustomShaders and pass-gated TextureOverride rewrite.
            Assert.Contains(meg.EmittedInlinePsShaderSections, s => s.Name.StartsWith("CustomShader_PbInlineMain_0_"));
            Assert.Contains(meg.EmittedInlinePsShaderSections, s => s.Name.StartsWith("CustomShader_PbInlineOutline_0_"));
            var legsText = IniParser.FormatSection(meg.FindSection("TextureOverrideLegs")!.Value.Section);
            Assert.Contains(@"$\PB\pb_is_color_pass == 1", legsText);
            Assert.Contains(@"$\PB\pb_is_outline_pass == 1", legsText);
            Assert.Contains("CustomShader_PbInlineMain_0_", legsText);
            Assert.Contains("CustomShader_PbInlineOutline_0_", legsText);
            Assert.Contains("CommandListApplyStock", legsText);

            // Verify UnsupportedEffectPruner preserves ps-t72 / ps-t73 bindings verbatim.
            UnsupportedEffectPruner.Apply(meg);
            var applyText = IniParser.FormatSection(meg.FindSection("CommandListApplyStock")!.Value.Section);
            Assert.Contains("ps-t72 = ref ResourceTexA", applyText);
            Assert.Contains("ps-t73 = ref ResourceTexB", applyText);
            Assert.DoesNotContain(meg.Diagnostics.GetUserFacingWarnings(), w => w.Contains("ShaderRegexLayered"));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void InlinePsPass_Over16AuxTextures_DeclinesAndFallsBackToAlbedoBake()
    {
        if (!DxcCompilerInterop.IsAvailable)
        {
            return;
        }

        var declSb = new StringBuilder();
        var repSb = new StringBuilder();
        var setupSb = new StringBuilder();
        var clearSb = new StringBuilder();
        declSb.AppendLine("dcl_resource_texture1d (float,float,float,float) t120");
        repSb.AppendLine("${blk}");
        repSb.AppendLine(@"ld_indexable(texture1d)(float,float,float,float) ${t0}.xyzw, l(160, 0), t120.xyzw\n");
        repSb.AppendLine(@"if_nz ${t0}.x\n");
        for (var i = 0; i < 17; i++)
        {
            var slot = 70 + i;
            declSb.AppendLine($"dcl_resource_texture2d (float,float,float,float) t{slot}");
            repSb.AppendLine($@"  sample_l_indexable(texture2d)(float,float,float,float) ${{t1}}.xyzw, v0.xyxx, t{slot}.xyzw, s0, l(0.0)\n");
            repSb.AppendLine(@"  add_sat ${dreg}.xyz, ${dreg}.xyzx, ${t1}.xyzx\n");
            setupSb.AppendLine($"ps-t{slot} = ref ResourceMask");
            clearSb.AppendLine($"ps-t{slot} = null");
        }
        repSb.AppendLine(@"endif\n");

        var ini = $"""
            [Constants]
            global persist $on = 1

            [TextureOverrideTooMany]
            hash = eeeeeeee
            match_first_index = 0
            Resource\ZZMI\Diffuse = ref ResourceDiff
            run = CommandList\ZZMI\SetTextures
            x160 = $on
            {setupSb}
            drawindexed = 300, 0, 0
            x160 = 0
            {clearSb}

            [ResourceDiff]
            filename = diff.dds

            [ResourceMask]
            filename = mask.dds

            [ShaderRegexTooMany_A]
            shader_model = ps_5_0
            temps = t0 t1

            [ShaderRegexTooMany_A.Pattern]
            (?<blk>movc\h+(?<dreg>r\d+)\.xyz,[^\n]*\n)

            [ShaderRegexTooMany_A.InsertDeclarations]
            {declSb}

            [ShaderRegexTooMany_A.Pattern.Replace]
            {repSb}
            """;

        var tempDir = Path.Combine(Path.GetTempPath(), "pb-v4-fallback-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "mod.ini"), ini, new UTF8Encoding(false));
            File.WriteAllBytes(Path.Combine(tempDir, "diff.dds"), MakeMinimalDds(512, 512));
            File.WriteAllBytes(Path.Combine(tempDir, "mask.dds"), MakeMinimalDds(512, 512));

            using var vfs = ModSourceVfs.Open(tempDir, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tempDir);
            ShaderRegexInlinePsPass.Apply(meg);
            Assert.Empty(meg.LiftedInlineRegexNames);
            Assert.Empty(meg.EmittedInlinePsShaderSections);

            ShaderRegexAlbedoBakePass.Apply(meg);
            Assert.Contains("ShaderRegexTooMany_A", meg.LiftedAlbedoRegexNames);
            Assert.Single(meg.HoistedComputeTextureBakes);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void InlinePsPass_TenAuxTexturesWithSampleGradAndBitwiseOps_EmitsAuxSlotsWithoutBakeResources()
    {
        if (!DxcCompilerInterop.IsAvailable)
        {
            return;
        }

        const string ini = """
            [Constants]
            global persist $enable = 1

            [CommandListBindTen]
            x160 = $enable
            ps-t72 = ref ResourceM0
            ps-t73 = ref ResourceM1
            ps-t76 = ref ResourceM2
            ps-t77 = ref ResourceM3
            ps-t78 = ref ResourceM4
            ps-t79 = ref ResourceM5
            ps-t80 = ref ResourceM6
            ps-t81 = ref ResourceM7
            ps-t83 = ref ResourceM8
            ps-t84 = ref ResourceM9

            [CommandListClearTen]
            x160 = 0
            ps-t72 = null
            ps-t73 = null
            ps-t76 = null
            ps-t77 = null
            ps-t78 = null
            ps-t79 = null
            ps-t80 = null
            ps-t81 = null
            ps-t83 = null
            ps-t84 = null

            [TextureOverrideMulti]
            hash = ffffffff
            match_first_index = 0
            run = CommandListBindTen
            drawindexed = 1200, 0, 0
            run = CommandListClearTen

            [ResourceM0]
            filename = m.dds
            [ResourceM1]
            filename = m.dds
            [ResourceM2]
            filename = m.dds
            [ResourceM3]
            filename = m.dds
            [ResourceM4]
            filename = m.dds
            [ResourceM5]
            filename = m.dds
            [ResourceM6]
            filename = m.dds
            [ResourceM7]
            filename = m.dds
            [ResourceM8]
            filename = m.dds
            [ResourceM9]
            filename = m.dds

            [ShaderRegexTenTex_A]
            shader_model = ps_5_0
            temps = r0 r1 r2 r3 r4

            [ShaderRegexTenTex_A.Pattern]
            (?<blk>mul\h+(?<nreg>r\d+)\.xyw,[^\n]*\n\h*movc\h+(?<dreg>r\d+)\.xyz,[^\n]*\n\h*mul\h+(?<vreg>r\d+)\.xyz,[^\n]*\n)

            [ShaderRegexTenTex_A.InsertDeclarations]
            dcl_resource_texture1d (float,float,float,float) t120
            dcl_resource_texture2d (float,float,float,float) t72
            dcl_resource_texture2d (float,float,float,float) t73
            dcl_resource_texture2d (float,float,float,float) t76
            dcl_resource_texture2d (float,float,float,float) t77
            dcl_resource_texture2d (float,float,float,float) t78
            dcl_resource_texture2d (float,float,float,float) t79
            dcl_resource_texture2d (float,float,float,float) t80
            dcl_resource_texture2d (float,float,float,float) t81
            dcl_resource_texture2d (float,float,float,float) t83
            dcl_resource_texture2d (float,float,float,float) t84

            [ShaderRegexTenTex_A.Pattern.Replace]
            ${blk}
            ld_indexable(texture1d)(float,float,float,float) ${r0}.xyzw, l(160, 0), t120.xyzw\n
            if_nz ${r0}.x\n
              sample_l_indexable(texture2d)(float,float,float,float) ${r1}.xyzw, v0.xyxx, t72.xyzw, s0, l(0.0)\n
              sample_l_indexable(texture2d)(float,float,float,float) ${r2}.xyzw, v0.xyxx, t73.xyzw, s0, l(0.0)\n
              sample_l_indexable(texture2d)(float,float,float,float) ${r3}.xyzw, v0.xyxx, t76.xyzw, s0, l(0.0)\n
              sample_l_indexable(texture2d)(float,float,float,float) ${r4}.xyzw, v0.xyxx, t77.xyzw, s0, l(0.0)\n
              deriv_rtx_coarse ${r2}.xy, v0.xyxx\n
              deriv_rty_coarse ${r2}.zw, v0.xyxy\n
              round_ne ${r3}.xy, ${r2}.xyxx\n
              frc ${r3}.zw, v0.xxxy\n
              sample_d_indexable(texture2d)(float,float,float,float) ${r2}.xyzw, ${r3}.zwzz, t78.xyzw, s0, ${r2}.xyxx, ${r2}.zwzz\n
              sample_l_indexable(texture2d)(float,float,float,float) ${r3}.xyzw, v0.xyxx, t79.xyzw, s0, l(0.0)\n
              sample_l_indexable(texture2d)(float,float,float,float) ${r4}.xyzw, v0.xyxx, t80.xyzw, s0, l(0.0)\n
              sample_l_indexable(texture2d)(float,float,float,float) ${r1}.xyzw, v0.xyxx, t81.xyzw, s0, l(0.0)\n
              sample_l_indexable(texture2d)(float,float,float,float) ${r2}.xyzw, v0.xyxx, t83.xyzw, s0, l(0.0)\n
              sample_l_indexable(texture2d)(float,float,float,float) ${r3}.xyzw, v0.xyxx, t84.xyzw, s0, l(0.0)\n
              ne ${r4}.x, ${r0}.x, l(0.0)\n
              or ${r4}.y, ${r4}.x, l(0)\n
              movc ${r4}.z, ${r4}.y, l(0xffffffff), l(0)\n
              if_nz ${r4}.z\n
                add_sat ${dreg}.xyz, ${dreg}.xyzx, ${r3}.xyzx\n
              endif\n
            endif\n
            """;

        var tempDir = Path.Combine(Path.GetTempPath(), "pb-v4-ten-aux-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "mod.ini"), ini, new UTF8Encoding(false));
            File.WriteAllBytes(Path.Combine(tempDir, "m.dds"), MakeMinimalDds(512, 512));

            using var vfs = ModSourceVfs.Open(tempDir, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tempDir);
            ShaderRegexInlinePsPass.Apply(meg);
            ShaderRegexAlbedoBakePass.Apply(meg);

            Assert.Contains("ShaderRegexTenTex_A", meg.LiftedInlineRegexNames);
            Assert.Empty(meg.HoistedComputeTextureBakes);
            Assert.DoesNotContain(meg.Resources.Keys, k => k.StartsWith("Resource_PbAlbedoBake_", StringComparison.OrdinalIgnoreCase));

            var mainMan = meg.PrecompiledShaders.Single(p => p.RelativePackagePath == "shaders/pb_inline_main_0.dxilp");
            var manText = Encoding.UTF8.GetString(mainMan.Bytecode);
            Assert.Contains("aux_srv_count = 10", manText);
            Assert.Contains("carry_float4_count = 0", manText);

            var mainCs = meg.EmittedInlinePsShaderSections.Single(s => s.Name.StartsWith("CustomShader_PbInlineMain_0_"));
            var csText = IniParser.FormatSection(mainCs);
            Assert.Contains("ps_aux_slots = 72, 73, 76, 77, 78, 79, 80, 81, 83, 84", csText);
            Assert.Contains("scope = caller", csText);
            Assert.Contains("ps_epilogue = shaders/pb_inline_main_0.dxilp", csText);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
