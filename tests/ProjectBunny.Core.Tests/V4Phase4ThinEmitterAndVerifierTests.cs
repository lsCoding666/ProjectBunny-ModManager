using System.Text;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Emit;
using ProjectBunny.Core.Services.ConverterV4.Graph;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class V4Phase4ThinEmitterAndVerifierTests
{
    private static (V4CompiledPlan Plan, ModSourceVfs Vfs) CreateMinimalPlan(
        Dictionary<string, byte[]> files,
        CharacterPartProfile? partOverride = null,
        Action<ModExecutionGraph>? configureMeg = null)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pb-v4-p4-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        foreach (var (rel, bytes) in files)
        {
            var full = Path.Combine(tempDir, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, bytes);
        }

        var vfs = ModSourceVfs.Open(tempDir, iniOnly: false);
        var meg = ModExecutionGraph.Build(vfs, tempDir);
        configureMeg?.Invoke(meg);

        var sem = V4SemanticAnalyzer.Analyze(meg);
        var part = partOverride ?? new CharacterPartProfile(
            PartId: "Body",
            DisplayName: "Body",
            Dx12IbHash: "11111111",
            Ranges: [new PartDrawRange("A", 0, 3, 1)],
            PreSkin: new PreSkinSignature(
                CsHash: "cccccccccccccccc",
                T0PositionHash: "dddddddd",
                T1BlendHash: "eeeeeeee",
                PaletteSrvSlot: 2,
                BlendStride: 32,
                ThreadsX: 64,
                BoneCount: 10,
                OriginalVertexCount: 3),
            KnownDx11Hashes: ["bbbbbbbb"],
            KnownDx11VbHashes: ["aaaaaaaa"],
            TextureSlotMap: null,
            Dx12Vb1Hash: "22222222");
        var skin = new CharacterSkinProfile("default", "Default", [], "3.0", [part]);
        var profile = new CharacterProfile("test-char", "TestChar", [], [skin]);

        var draw = new IbDrawInfo(
            SourceIni: "mod.ini",
            SectionName: "TextureOverrideBodyA",
            Body: "handling = skip\nib = ResourceBodyIB\ndrawindexed = 3, 0, 0",
            Dx11Hash: "bbbbbbbb",
            FirstIndex: 0,
            IndexCount: 3,
            IndexResource: "ResourceBodyIB",
            InlineVb1Texcoord: null);
        var vg = new VbGroupInfo(
            SourceIni: "mod.ini",
            SectionName: "TextureOverrideBodyPosition",
            Body: "vb0 = ResourceBodyPos\nvb2 = ResourceBodyBlend",
            Dx11Hash: "aaaaaaaa",
            PositionResource: "ResourceBodyPos",
            BlendResource: "ResourceBodyBlend",
            TexcoordResource: "ResourceBodyTC",
            TexcoordSectionBody: null,
            ActiveFlags: [],
            Variants: [new VbVariantPair(null, "ResourceBodyPos", "ResourceBodyBlend")]);

        var report = new AutoConvertPreflightReport(
            AutoConvertReadiness.Ready, tempDir, null,
            1, 0, 0, false, [], [], []);
        var legacy = new Dx11MatchedModIr(
            report,
            sem.Frontend.Inis,
            profile,
            skin,
            [(draw, part, part.Ranges[0], vg)],
            [],
            [],
            sem.Frontend.ShapeKeyPipelines,
            sem.Frontend.StrippedSectionNames,
            sem.Frontend.LiveMorphPipelines,
            sem.Frontend.TextureComputeShaders,
            sem.Frontend.IbWrapperHasDrawAutoHashes,
            sem.Frontend.IbWrapperHasUnconditionalSkipHashes);

        var plan = new V4CompiledPlan
        {
            Graph = meg,
            Semantics = sem,
            LegacyMatch = legacy,
            SelectedProfile = profile,
            SelectedSkin = skin,
            Report = report
        };
        var srcSec = meg.Documents.SelectMany(d => d.Sections)
            .FirstOrDefault(s => s.Name.Equals("TextureOverrideBodyA", StringComparison.OrdinalIgnoreCase));
        plan.DrawPlans.Add(new CompiledDrawPlan
        {
            SourceSections = srcSec is not null ? [srcSec] : [],
            TargetPart = part,
            TargetRange = part.Ranges[0],
            VbGroup = vg,
            SourceDraw = draw,
            GeometryMerge = new GeometryMergePlan(
                DrawKind: CompiledDrawKind.StandardGeometry,
                DistinctIbResources: ["ResourceBodyIB"])
        });
        plan.PreSkinPlans.Add(new CompiledPreSkinPlan(part, vg, null));
        return (plan, vfs);
    }

    private static Dictionary<string, byte[]> BuildMinimalAssetFiles(string iniText, int vertexCount = 3, uint[]? indices = null)
    {
        var idx = indices ?? [0u, 1u, 2u];
        var ibBytes = new byte[idx.Length * 4];
        for (var i = 0; i < idx.Length; i++)
        {
            BitConverter.GetBytes(idx[i]).CopyTo(ibBytes, i * 4);
        }
        return new Dictionary<string, byte[]>
        {
            ["mod.ini"] = Encoding.UTF8.GetBytes(iniText),
            ["pos.buf"] = new byte[vertexCount * 40],
            ["blend.buf"] = new byte[vertexCount * 32],
            ["tc.buf"] = new byte[vertexCount * 20],
            ["body.ib"] = ibBytes
        };
    }

    private const string MinimalIni = """
        [ResourceBodyPos]
        type = Buffer
        stride = 40
        filename = pos.buf

        [ResourceBodyBlend]
        type = Buffer
        stride = 32
        filename = blend.buf

        [ResourceBodyTC]
        type = Buffer
        stride = 20
        filename = tc.buf

        [ResourceBodyIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = body.ib

        [TextureOverrideBodyA]
        hash = bbbbbbbb
        match_first_index = 0
        handling = skip
        ib = ResourceBodyIB
        drawindexed = 3, 0, 0
        """;

    [Fact]
    public void IrVerificationPass_PassesValidMinimalPlan_AndAllowsRuntimeBuiltins()
    {
        var (plan, vfs) = CreateMinimalPlan(BuildMinimalAssetFiles(MinimalIni));
        using (vfs)
        {
            plan.DrawPlans[0].Operations =
            [
                new PbTextureSlotOp(Dx12ModService.SharedDiffuseResourceName, "Resource_PB_FlatNormalMap"),
                new SetTexturesFlushOp(),
                new RunOp(LoweredDrawPhase.Normal, "CommandListSkinTexture"),
                new RunOp(LoweredDrawPhase.Normal, Dx12ModService.SharedSetTexturesCommandListName),
                new ResourceBindOp("ib", "ResourceBodyIB"),
                new DrawIndexedOp(3, 0, 0)
            ];

            PreSkinPlanAssemblyPass.Apply(plan);
            var ok = IrVerificationPass.Verify(plan);

            Assert.True(ok, string.Join("; ", plan.VerificationDiagnostics.Select(d => $"{d.Code}:{d.Message}")));
            Assert.DoesNotContain(plan.VerificationDiagnostics, d => d.Severity == V4DiagnosticSeverity.Error);
        }
    }

    [Fact]
    public void IrVerificationPass_DetectsDanglingCallableAndResource()
    {
        var (plan, vfs) = CreateMinimalPlan(BuildMinimalAssetFiles(MinimalIni));
        using (vfs)
        {
            plan.DrawPlans[0].Operations =
            [
                new RunOp(LoweredDrawPhase.Normal, "CommandListNonExistent"),
                new LegacyTextureSlotOp(LoweredDrawPhase.Normal, 3, "ResourceMissingTexture")
            ];

            PreSkinPlanAssemblyPass.Apply(plan);
            var ok = IrVerificationPass.Verify(plan);

            Assert.False(ok);
            Assert.Contains(plan.VerificationDiagnostics, d => d.Code == "IR_DANGLING_CALLABLE");
            Assert.Contains(plan.VerificationDiagnostics, d => d.Code == "IR_DANGLING_RESOURCE");
        }
    }

    [Fact]
    public void IrVerificationPass_DetectsMissingCrossPartTextureScope()
    {
        var (plan, vfs) = CreateMinimalPlan(BuildMinimalAssetFiles(MinimalIni));
        using (vfs)
        {
            plan.DrawPlans[0].RelocatedBlocks =
            [
                new RelocatedVsCb1Block(
                    "Legs",
                    "Body",
                    [],
                    new TextureScopeBinding("s1", [("Resource\\PB\\Diffuse", "ResourceBodyPos")]),
                    ProducerLacksIb: false)
            ];
            plan.DrawPlans[0].Operations = [new DrawIndexedOp(3, 0, 0)];

            PreSkinPlanAssemblyPass.Apply(plan);
            var ok = IrVerificationPass.Verify(plan);

            Assert.False(ok);
            Assert.Contains(plan.VerificationDiagnostics, d => d.Code == "IR_MISSING_TEX_SCOPE");
        }
    }

    [Fact]
    public void IrVerificationPass_DetectsDuplicateSectionAndLeftoverDx11Syntax()
    {
        var (plan, vfs) = CreateMinimalPlan(BuildMinimalAssetFiles(MinimalIni));
        using (vfs)
        {
            plan.DrawPlans[0].Operations =
            [
                new AssignOp(LoweredDrawPhase.Normal, "this", "ResourceBodyPos"),
                new AssignOp(LoweredDrawPhase.Normal, "vs-cb1", "copy ResourceBodyPos"),
                new RunOp(LoweredDrawPhase.Normal, "__PB_PRESKIN_REST__")
            ];

            PreSkinPlanAssemblyPass.Apply(plan);
            // Force a duplicate helper section name.
            var dup = new IniSectionNode("CommandList_PreSkin_Body", IniSectionKind.CommandList, 0, 0, []);
            plan.ReachableHelperSections.Add(dup);

            var ok = IrVerificationPass.Verify(plan);

            Assert.False(ok);
            Assert.Contains(plan.VerificationDiagnostics, d => d.Code == "IR_DUPLICATE_SECTION");
            Assert.Contains(plan.VerificationDiagnostics, d => d.Code == "IR_LEFTOVER_DX11_SYNTAX");
        }
    }

    [Fact]
    public void IrVerificationPass_DetectsIndexAndDrawIndexedOutOfBounds()
    {
        var (plan, vfs) = CreateMinimalPlan(BuildMinimalAssetFiles(MinimalIni, vertexCount: 3, indices: [0u, 1u, 99u]));
        using (vfs)
        {
            plan.DrawPlans[0].Operations =
            [
                new DrawIndexedOp(6, 0, 0) // exceeds IB length 3, and vertex 99 exceeds vertexCount 3
            ];

            PreSkinPlanAssemblyPass.Apply(plan);
            var ok = IrVerificationPass.Verify(plan);

            Assert.True(ok); // author tail-overhang / off-by-few indices emit Warnings so valid DX12 mods aren't blocked
            Assert.Contains(plan.VerificationDiagnostics, d => d.Code == "IR_DRAWINDEXED_OUT_OF_BOUNDS" && d.Severity == V4DiagnosticSeverity.Warning);
            Assert.Contains(plan.VerificationDiagnostics, d => d.Code == "IR_INDEX_OUT_OF_BOUNDS" && d.Severity == V4DiagnosticSeverity.Warning);

            // Completely out-of-buffer start index MUST still fail as Error.
            plan.DrawPlans[0].Operations = [new DrawIndexedOp(3, 10, 0)];
            Assert.False(IrVerificationPass.Verify(plan));
            Assert.Contains(plan.VerificationDiagnostics, d => d.Code == "IR_DRAWINDEXED_OUT_OF_BOUNDS" && d.Severity == V4DiagnosticSeverity.Error);
        }
    }

    [Fact]
    public void ThinEmitter_MatCapDirectPsT7_And_Cbv256ByteAlignment()
    {
        const string ini = """
            [ResourceBodyPos]
            type = Buffer
            stride = 40
            filename = pos.buf

            [ResourceBodyBlend]
            type = Buffer
            stride = 32
            filename = blend.buf

            [ResourceBodyTC]
            type = Buffer
            stride = 20
            filename = tc.buf

            [ResourceBodyIB]
            type = Buffer
            format = DXGI_FORMAT_R32_UINT
            filename = body.ib

            [ResourceMatCap]
            filename = matcap.dds

            [ResourceCbvBuf]
            type = RWBuffer
            format = R32G32B32A32_FLOAT
            array = 3

            [TextureOverrideBodyA]
            hash = bbbbbbbb
            match_first_index = 0
            handling = skip
            ib = ResourceBodyIB
            drawindexed = 3, 0, 0
            """;

        var files = BuildMinimalAssetFiles(ini);
        files["matcap.dds"] = [0x44, 0x44, 0x53, 0x20];

        var (plan, vfs) = CreateMinimalPlan(files, configureMeg: meg =>
        {
            meg.MatCapArrayResourceNames.Add("ResourceMatCap");
            meg.EmittedCbvPatchShaderSections.Add(new IniSectionNode(
                "CustomShaderCbvPatch",
                IniSectionKind.CustomShader,
                0,
                0,
                [new IniAssignmentStmt(0, IniStmtPhase.Normal, "cs-u0", "ResourceCbvBuf")]));
        });

        using (vfs)
        {
            plan.DrawPlans[0].Operations =
            [
                new PbTextureSlotOp(Dx12ModService.SharedGlowMapResourceName, "ResourceMatCap"),
                new SetTexturesFlushOp(),
                new ResourceBindOp("ib", "ResourceBodyIB"),
                new DrawIndexedOp(3, 0, 0)
            ];

            PreSkinPlanAssemblyPass.Apply(plan);
            Assert.True(IrVerificationPass.Verify(plan));

            var fakeShaders = Path.Combine(Path.GetTempPath(), "pb-v4-p4-shd-" + Guid.NewGuid().ToString("N"));
            var outDir = Path.Combine(Path.GetTempPath(), "pb-v4-p4-pkg-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(fakeShaders);
            Directory.CreateDirectory(outDir);
            File.WriteAllBytes(Path.Combine(fakeShaders, "generic_lbs_skin_dx12.cso"), [1, 2, 3, 4]);
            try
            {
                var opts = new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, ModName: "Phase4Test");
                var assets = V4AssetPackager.MaterializeAssets(plan, outDir, fakeShaders, opts);
                var iniText = V4DrawEmitter.Emit(plan, assets, opts);

                // MatCap Texture2DArray binds directly to ps-t7, never Resource\PB\GlowMap.
                Assert.Contains("ps-t7 = ref ResourceMatCap", iniText, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(@"Resource\PB\GlowMap = ref ResourceMatCap", iniText, StringComparison.OrdinalIgnoreCase);

                // CBV patch UAV RWBuffer array=3 (48B) is padded to 256B (array=16) with compute_scope = command_list.
                Assert.Contains("array = 16", iniText, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("compute_scope = command_list", iniText, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("compute_full_write = 1", iniText, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("Converter V4 Graph Compiler", iniText, StringComparison.Ordinal);
            }
            finally
            {
                if (Directory.Exists(fakeShaders)) Directory.Delete(fakeShaders, recursive: true);
                if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
            }
        }
    }

    [Fact]
    public void PreSkinEmitter_ComposesPreSkinAndPostSkinMorph_AndKeepsShapeKeyPersistent()
    {
        var files = BuildMinimalAssetFiles(MinimalIni);
        files["shape.buf"] = new byte[3 * 40];

        var (plan, vfs) = CreateMinimalPlan(files, configureMeg: meg =>
        {
            meg.PreSkinMorphChainsByVbHash["aaaaaaaa"] = new V4PreSkinMorphChain(
                "TextureOverrideBodyPosition", "aaaaaaaa", "ResourceBodyPos", "ResourceMorphedPos", "ResourceBodyBlend", "ResourceBodyTC",
                UsesRaw40SkinShader: true,
                ["CustomShaderMorphPre"],
                [
                    new IniRunStmt(0, IniStmtPhase.Normal, "CustomShaderMorphPre"),
                    new IniRunStmt(0, IniStmtPhase.Normal, "__PB_PRESKIN_MORPHED__")
                ],
                new IniSectionNode("ResourceMorphedPos", IniSectionKind.Resource, 0, 0,
                    [new IniAssignmentStmt(0, IniStmtPhase.Normal, "type", "RWStructuredBuffer")]),
                [new IniSectionNode("CustomShaderMorphPre", IniSectionKind.CustomShader, 0, 0,
                    [new IniAssignmentStmt(0, IniStmtPhase.Normal, "cs", "shaders\\morph_pre.cso")])],
                []);

            meg.PostSkinMorphChainsByVbHash["aaaaaaaa"] = new V4PostSkinMorphChain(
                "TextureOverrideBodyPosition", "aaaaaaaa", "Resource_Body_SkinnedOut", 3,
                "CustomShaderMorphPost", "cs-t0", false, "cs-u0", false, null,
                new IniSectionNode("CustomShaderMorphPost", IniSectionKind.CustomShader, 0, 0,
                [
                    new IniAssignmentStmt(0, IniStmtPhase.Normal, "cs", "shaders\\morph_post.cso"),
                    new IniAssignmentStmt(0, IniStmtPhase.Normal, "cs-t0", "__PB_POSTMORPH_IN__"),
                    new IniAssignmentStmt(0, IniStmtPhase.Normal, "cs-u0", "__PB_POSTMORPH_OUT__")
                ]),
                []);
        });

        using (vfs)
        {
            PreSkinPlanAssemblyPass.Apply(plan);
            Assert.True(IrVerificationPass.Verify(plan));

            var fakeShaders = Path.Combine(Path.GetTempPath(), "pb-v4-p4-comp-shd-" + Guid.NewGuid().ToString("N"));
            var outDir = Path.Combine(Path.GetTempPath(), "pb-v4-p4-comp-pkg-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(fakeShaders);
            Directory.CreateDirectory(outDir);
            File.WriteAllBytes(Path.Combine(fakeShaders, "generic_lbs_skin_dx12.cso"), [1, 2, 3, 4]);
            File.WriteAllBytes(Path.Combine(fakeShaders, "generic_lbs_skin_raw40_dx12.cso"), [5, 6, 7, 8]);
            try
            {
                var opts = new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, ModName: "ComposeTest");
                var assets = V4AssetPackager.MaterializeAssets(plan, outDir, fakeShaders, opts);
                var iniText = V4DrawEmitter.Emit(plan, assets, opts);

                // Both _Rest and _Morphed redirect cs-u0 to Resource_Body_SkinnedRaw cleanly at IR level!
                Assert.Contains("[CustomShader_Body_Skin_Rest]", iniText);
                Assert.Contains("[CustomShader_Body_Skin_Morphed]", iniText);
                Assert.Contains("cs-t0 = Resource_Body_SkinnedRaw", iniText);
                Assert.Contains("cs-u0 = Resource_Body_SkinnedOut", iniText);
                Assert.DoesNotContain("__PB_PRESKIN_", iniText);
                Assert.DoesNotContain("__PB_POSTMORPH_", iniText);
            }
            finally
            {
                if (Directory.Exists(fakeShaders)) Directory.Delete(fakeShaders, recursive: true);
                if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
            }
        }
    }

    [Fact]
    public void V4IniCodeGenerator_DoesNotCallV3ScheduleEmitterEmitPackage()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var facadePath = Path.Combine(repoRoot, "src", "ProjectBunny.Core", "Services", "ConverterV4", "Emit", "V4IniCodeGenerator.cs");
        var codeLines = File.ReadAllLines(facadePath)
            .Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal));
        var text = string.Join('\n', codeLines);
        Assert.DoesNotContain("V3ScheduleEmitter.EmitPackage", text, StringComparison.Ordinal);
        Assert.DoesNotContain("ApplyPreSkinMorphChains", text, StringComparison.Ordinal);
        Assert.DoesNotContain("ApplyPostSkinMorphChains", text, StringComparison.Ordinal);
        Assert.DoesNotContain("ApplyBonePaletteRewriteChains", text, StringComparison.Ordinal);
        Assert.DoesNotContain("ApplyMultiPartSkeletonAssemblyChains", text, StringComparison.Ordinal);
        Assert.DoesNotContain("ApplyVbStreamPreSkinChains", text, StringComparison.Ordinal);
    }

    [Fact]
    public void SeparateUiVsPsShaders_AndHoistedComputeBakePbShadow_AreEmittedCleanly()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "pb-v4-p4-ui-bake-" + Guid.NewGuid().ToString("N"));
        var fakeShaders = Path.Combine(Path.GetTempPath(), "pb-v4-p4-ui-shd-" + Guid.NewGuid().ToString("N"));
        var outDir = Path.Combine(Path.GetTempPath(), "pb-v4-p4-ui-out-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        Directory.CreateDirectory(fakeShaders);
        Directory.CreateDirectory(outDir);
        File.WriteAllBytes(Path.Combine(fakeShaders, "generic_lbs_skin_dx12.cso"), [1, 2, 3, 4]);
        try
        {
            const string menuHlsl = """
                #ifdef VERTEX_SHADER
                float4 main(uint id : SV_VertexID) : SV_Position { return float4(0, 0, 0, 1); }
                #endif
                #ifdef PIXEL_SHADER
                Texture2D<float4> Tex : register(t100);
                float4 main(float4 p : SV_Position) : SV_Target { return float4(1, 0, 0, 1); }
                #endif
                """;
            const string shapeMenuHlsl = """
                #ifdef VERTEX_SHADER
                float4 main(uint id : SV_VertexID) : SV_Position { return float4(0, 0, 0, 1); }
                #endif
                #ifdef PIXEL_SHADER
                Texture2D<float4> Tex : register(t100);
                float4 main(float4 p : SV_Position) : SV_Target { return float4(0, 1, 0, 1); }
                #endif
                """;
            const string recolorHlsl = """
                Texture2D<float4> Src : register(t50);
                RWTexture2D<unorm float4> Dst : register(u5);
                Texture1D<float4> IniParams : register(t120);
                [numthreads(8, 8, 1)]
                void main(uint3 id : SV_DispatchThreadID) {
                    Dst[id.xy] = Src.Load(int3(id.xy, 0));
                }
                """;
            const string modIni = """
                [Constants]
                global $hue = 0.7
                global $src_id = 0
                global $last_hue = 0.5
                global $w = 0
                global $h = 0

                [Present]
                run = CustomShaderHudPage3

                [CustomShaderHudPage3]
                vs = menu.hlsl
                ps = shape_menu.hlsl
                blend = ADD SRC_ALPHA INV_SRC_ALPHA
                cull = none
                depth_enable = false
                topology = triangle_strip
                o0 = set_viewport bb
                ps-t100 = ResourceUiTex
                draw = 4, 0

                [CustomShaderRecolor]
                cs = recolor.hlsl
                cs-t50 = ref ResourceRecolorSrc
                cs-u5 = ref ResourceRecolorDst
                dispatch = ceil($w / 8), ceil($h / 8), 1

                [CommandListRecolor]
                if $hue != 0.5
                    local $source = @Resource\ZZMI\Diffuse
                    if $source != 0
                        if $src_id != $source || $last_hue != $hue
                            $w = Resource\ZZMI\Diffuse->width
                            $h = Resource\ZZMI\Diffuse->height
                            ResourceRecolorOut = copy_desc Resource\ZZMI\Diffuse
                            ResourceRecolorSrc = ref Resource\ZZMI\Diffuse
                            ResourceRecolorDst = ref ResourceRecolorOut
                            run = CustomShaderRecolor
                            $src_id = $source
                            $last_hue = $hue
                        endif
                        if $src_id == $source
                            Resource\ZZMI\Diffuse = ref ResourceRecolorOut
                        endif
                    endif
                endif

                [TextureOverrideBodyBlend]
                hash = 11110001
                handling = skip
                vb2 = ResourceBodyBlend
                if DRAW_TYPE == 1
                    vb0 = ResourceBodyPos
                    draw = 3, 0
                endif

                [TextureOverrideBodyTexcoord]
                hash = 11110002
                vb1 = ResourceBodyTex

                [TextureOverrideBodyIB]
                hash = 22220001
                handling = skip

                [TextureOverrideBodyA]
                hash = 22220001
                match_first_index = 0
                ib = ResourceBodyAIB
                Resource\ZZMI\Diffuse = ref ResourceBodyDiffuse
                run = CommandListRecolor
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0

                [ResourceBodyPos]
                type = Buffer
                stride = 40
                filename = pos.buf
                [ResourceBodyBlend]
                type = Buffer
                stride = 32
                filename = blend.buf
                [ResourceBodyTex]
                type = Buffer
                stride = 20
                filename = tex.buf
                [ResourceBodyAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = ib.ib
                [ResourceBodyDiffuse]
                filename = diff.dds
                [ResourceUiTex]
                filename = ui.dds
                [ResourceRecolorSrc]
                [ResourceRecolorDst]
                [ResourceRecolorOut]
                type = Texture2D
                format = R8G8B8A8_UNORM
                mips = 1
                bind_flags = shader_resource unordered_access
                """;

            File.WriteAllText(Path.Combine(tmpDir, "mod.ini"), modIni);
            File.WriteAllText(Path.Combine(tmpDir, "menu.hlsl"), menuHlsl);
            File.WriteAllText(Path.Combine(tmpDir, "shape_menu.hlsl"), shapeMenuHlsl);
            File.WriteAllText(Path.Combine(tmpDir, "recolor.hlsl"), recolorHlsl);
            File.WriteAllBytes(Path.Combine(tmpDir, "pos.buf"), new byte[120]);
            File.WriteAllBytes(Path.Combine(tmpDir, "blend.buf"), new byte[96]);
            File.WriteAllBytes(Path.Combine(tmpDir, "tex.buf"), new byte[60]);
            File.WriteAllBytes(Path.Combine(tmpDir, "ib.ib"), new byte[12]);
            var diffDds = new byte[128];
            BitConverter.GetBytes(0x20534444u).CopyTo(diffDds, 0); // "DDS "
            BitConverter.GetBytes(124u).CopyTo(diffDds, 4);
            BitConverter.GetBytes(64u).CopyTo(diffDds, 12); // height = 64
            BitConverter.GetBytes(128u).CopyTo(diffDds, 16); // width = 128
            File.WriteAllBytes(Path.Combine(tmpDir, "diff.dds"), diffDds);
            File.WriteAllBytes(Path.Combine(tmpDir, "ui.dds"), new byte[128]);

            var part = new CharacterPartProfile(
                PartId: "Body",
                DisplayName: "Body",
                Dx12IbHash: "be6302cd",
                Ranges: [new PartDrawRange("BodyA", 0, 3)],
                PreSkin: new PreSkinSignature("ffff0001", "cccc0001", "dddd0001"),
                KnownDx11Hashes: ["22220001"],
                KnownDx11VbHashes: ["11110001", "11110002"]);
            var skin = new CharacterSkinProfile("default", "Default", [], "3.4.0", [part]);
            var profile = new CharacterProfile("ui_bake_test", "UiBakeTest", [], [skin]);

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tmpDir);
            OffscreenBakeBuilder.Apply(meg);
            var sem = V4SemanticAnalyzer.Analyze(meg);
            var plan = Dx11ProfileMatcher.MatchFromGraph(meg, sem, tmpDir, [profile], "ui_bake_test", "default", null, out _);
            Assert.NotNull(plan);

            CrossPartBorrowPass.Apply(plan);
            GeometryMergePass.Apply(plan);
            DrawLoweringPass.Apply(plan, useSharedCoreFallbackResources: true);
            PresentAndControlFlowPass.Apply(plan);
            PreSkinPlanAssemblyPass.Apply(plan);
            Assert.True(IrVerificationPass.Verify(plan));

            var opts = new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, ModName: "UiBakeTest");
            var assets = V4AssetPackager.MaterializeAssets(plan, outDir, fakeShaders, opts);
            var iniText = V4DrawEmitter.Emit(plan, assets, opts);

            // 1. Separate VS/PS 2D UI shaders must be preserved independently (never clobber PS with VS file).
            Assert.Contains("vs = shaders\\pb_ui_1_menu.hlsl", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ps = shaders\\pb_ui_2_shape_menu.hlsl", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(Path.Combine(outDir, "shaders", "pb_ui_1_menu.hlsl")));
            Assert.True(File.Exists(Path.Combine(outDir, "shaders", "pb_ui_2_shape_menu.hlsl")));

            // 2. Hoisted compute texture bake must shadow draw-local Resource\PB\Diffuse through a global resource,
            //    and promote copy_desc UAV target into a persistent RWTexture2D with static source dimensions + direct cs-u5/cs-t50 binding.
            Assert.Contains("[ResourceV4PbBakeShadow_Diffuse]", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ResourceV4PbBakeShadow_Diffuse = ref ResourceBodyDiffuse", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("local $source = @ResourceV4PbBakeShadow_Diffuse", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ResourceV4TexBakeSrc_CommandListRecolor = ref ResourceV4PbBakeShadow_Diffuse", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ResourceV4TexBakeSrc_CommandListRecolor = ref Resource\\PB\\Diffuse", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("type = RWTexture2D", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("width = 128", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("height = 64", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("cs-u5 = ResourceRecolorOut", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("cs-t50 = ref ResourceV4TexBakeSrc_CommandListRecolor", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ResourceRecolorOut = copy_desc", iniText, StringComparison.OrdinalIgnoreCase);
            // Output bind-back inside CommandListRecolor still writes Resource\PB\Diffuse without polluting shadow.
            Assert.Contains("Resource\\PB\\Diffuse = ref ResourceRecolorOut", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ResourceV4PbBakeShadow_Diffuse = ref ResourceRecolorOut", iniText, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
            if (Directory.Exists(fakeShaders)) Directory.Delete(fakeShaders, recursive: true);
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public void V4Emitter_EmitsProducerIaBindings_ForBorrowedSo0Draw_AndRewritesDeadActiveEqZero()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"pb_v4_borrow_so0_{Guid.NewGuid():N}");
        var fakeShaders = Path.Combine(Path.GetTempPath(), $"pb_v4_shaders_{Guid.NewGuid():N}");
        var outDir = Path.Combine(Path.GetTempPath(), $"pb_v4_out_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        Directory.CreateDirectory(fakeShaders);
        Directory.CreateDirectory(outDir);
        try
        {
            File.WriteAllBytes(Path.Combine(fakeShaders, "generic_lbs_skin_dx12.cso"), [0x44, 0x58, 0x42, 0x43]);
            File.WriteAllBytes(Path.Combine(fakeShaders, "generic_lbs_skin_1bone_dx12.cso"), [0x44, 0x58, 0x42, 0x43]);

            const string modIni = """
                [Constants]
                global persist $top = 1
                global $active

                [KeySwapTop]
                condition = $active == 0
                key = alt 1
                type = cycle
                $top = 1,2

                [KeySwapMirror]
                condition = 0 == $active && $top == 1
                key = alt 2
                type = cycle
                $top = 1,2

                [Present]
                post $active = 0

                [TextureOverridePartABlend]
                hash = 11110001
                handling = skip
                vb2 = ResourcePartABlend
                if DRAW_TYPE == 1
                    vb0 = ResourcePartAPosition
                    draw = 6, 0
                endif

                [TextureOverridePartATexcoord]
                hash = 11110002
                vb1 = ResourcePartATexcoord

                [ResourcePartBVB]
                type = Buffer
                stride = 40

                [TextureOverridePartBBlend]
                hash = 22220001
                handling = skip
                vb0 = ResourcePartBPosition
                if DRAW_TYPE == 1
                    vb2 = ResourcePartBBlend
                    draw = 3, 0
                    ResourcePartBVB = copy so0
                endif

                [TextureOverridePartBTexcoord]
                hash = 22220002
                vb1 = ResourcePartBTexcoord

                [TextureOverridePartAIB]
                hash = 33330001
                handling = skip

                [TextureOverridePartAA]
                hash = 33330001
                match_first_index = 0
                ib = ResourcePartAAIB
                Resource\ZZMI\Diffuse = ref ResourcePartADiffuse
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0
                ib = ResourcePartBAIB
                vb0 = ResourcePartBVB
                vb1 = ResourcePartBTexcoord
                vb2 = ResourcePartBBlend
                vb3 = ResourcePartBVB
                Resource\ZZMI\Diffuse = ref ResourcePartBDiffuse
                run = CommandList\ZZMI\SetTextures
                if $top == 1
                    drawindexed = 3, 0, 0
                endif

                [TextureOverridePartBIB]
                hash = 44440001
                handling = skip

                [TextureOverridePartBA]
                hash = 44440001
                match_first_index = 0
                ib = ResourcePartBAIB
                Resource\ZZMI\Diffuse = ref ResourcePartBDiffuse
                run = CommandList\ZZMI\SetTextures

                [ResourcePartAPosition]
                type = Buffer
                stride = 40
                filename = parta_pos.buf

                [ResourcePartABlend]
                type = Buffer
                stride = 32
                filename = parta_blend.buf

                [ResourcePartATexcoord]
                type = Buffer
                stride = 20
                filename = parta_tex.buf

                [ResourcePartAAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = parta.ib

                [ResourcePartBPosition]
                type = Buffer
                stride = 40
                filename = partb_pos.buf

                [ResourcePartBBlend]
                type = Buffer
                stride = 32
                filename = partb_blend.buf

                [ResourcePartBTexcoord]
                type = Buffer
                stride = 24
                filename = partb_tex.buf

                [ResourcePartBAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = partb.ib

                [ResourcePartADiffuse]
                filename = parta_diff.dds

                [ResourcePartBDiffuse]
                filename = partb_diff.dds
                """;

            File.WriteAllText(Path.Combine(tmpDir, "mod.ini"), modIni);
            File.WriteAllBytes(Path.Combine(tmpDir, "parta_pos.buf"), new byte[6 * 40]);
            File.WriteAllBytes(Path.Combine(tmpDir, "parta_blend.buf"), new byte[6 * 32]);
            File.WriteAllBytes(Path.Combine(tmpDir, "parta_tex.buf"), new byte[6 * 20]);
            File.WriteAllBytes(Path.Combine(tmpDir, "partb_pos.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(tmpDir, "partb_blend.buf"), new byte[3 * 32]);
            File.WriteAllBytes(Path.Combine(tmpDir, "partb_tex.buf"), new byte[3 * 24]);

            static byte[] MakeR32Ib(params uint[] indices)
            {
                var bytes = new byte[indices.Length * 4];
                for (var i = 0; i < indices.Length; i++)
                {
                    BitConverter.GetBytes(indices[i]).CopyTo(bytes, i * 4);
                }
                return bytes;
            }
            File.WriteAllBytes(Path.Combine(tmpDir, "parta.ib"), MakeR32Ib(0, 1, 2));
            File.WriteAllBytes(Path.Combine(tmpDir, "partb.ib"), MakeR32Ib(0, 1, 2));
            File.WriteAllBytes(Path.Combine(tmpDir, "parta_diff.dds"), new byte[128]);
            File.WriteAllBytes(Path.Combine(tmpDir, "partb_diff.dds"), new byte[128]);

            var partA = new CharacterPartProfile(
                PartId: "PartA",
                DisplayName: "PartA",
                Dx12IbHash: "aaaa0001",
                Ranges: [new PartDrawRange("PartAA", 0, 3)],
                PreSkin: new PreSkinSignature("aaaa1001", "aaaa1002", "aaaa1003"),
                KnownDx11Hashes: ["33330001"],
                KnownDx11VbHashes: ["11110001", "11110002"]);
            var partB = new CharacterPartProfile(
                PartId: "PartB",
                DisplayName: "PartB",
                Dx12IbHash: "bbbb0001",
                Ranges: [new PartDrawRange("PartBA", 0, 3)],
                PreSkin: new PreSkinSignature("bbbb1001", "bbbb1002", "bbbb1003"),
                KnownDx11Hashes: ["44440001"],
                KnownDx11VbHashes: ["22220001", "22220002"]);
            var skin = new CharacterSkinProfile("default", "Default", [], "3.4.0", [partA, partB]);
            var profile = new CharacterProfile("borrow_so0_test", "BorrowSo0Test", [], [skin]);

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tmpDir);
            OffscreenBakeBuilder.Apply(meg);
            var sem = V4SemanticAnalyzer.Analyze(meg);
            var plan = Dx11ProfileMatcher.MatchFromGraph(meg, sem, tmpDir, [profile], "borrow_so0_test", "default", null, out _);
            Assert.NotNull(plan);

            CrossPartBorrowPass.Apply(plan);
            GeometryMergePass.Apply(plan);
            DrawLoweringPass.Apply(plan, useSharedCoreFallbackResources: true);
            PresentAndControlFlowPass.Apply(plan);
            PreSkinPlanAssemblyPass.Apply(plan);
            Assert.True(IrVerificationPass.Verify(plan));

            var opts = new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, ModName: "BorrowSo0Test");
            var assets = V4AssetPackager.MaterializeAssets(plan, outDir, fakeShaders, opts);
            var iniText = V4DrawEmitter.Emit(plan, assets, opts);

            // 1. Borrowed so0 draw inside PartA must switch vb0/vb1/vb2/vb3 to PartB's producer buffers before drawing.
            Assert.Contains("vb0 = Resource_PartB_SkinnedOut", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("vb1 = Resource_PartB_Texcoord", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("vb2 = Resource_PartB_Blend", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("vb3 = Resource_PartB_SkinnedOut", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ib = Resource_PartB_PartBA_1_Borrowed1_Index", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("format = DXGI_FORMAT_R16_UINT", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("format = r16_uint", iniText, StringComparison.Ordinal);

            // 2. Dead `$active == 0` / `0 == $active` must become `$pb_active > 0` (never `$pb_active > 0 == 0`).
            Assert.Contains("[KeySwapTop]\ncondition = $pb_active > 0\n", iniText.Replace("\r\n", "\n"), StringComparison.Ordinal);
            Assert.Contains("[KeySwapMirror]\ncondition = $pb_active > 0 && $top == 1\n", iniText.Replace("\r\n", "\n"), StringComparison.Ordinal);
            Assert.DoesNotContain("$pb_active > 0 == 0", iniText, StringComparison.Ordinal);
            Assert.DoesNotContain("0 == $pb_active > 0", iniText, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
            if (Directory.Exists(fakeShaders)) Directory.Delete(fakeShaders, recursive: true);
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public void V4AssetPackager_DisambiguatesSameLengthDifferentSubdirTextures_AndLowers3dHelperPsT3()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"pb_v4_tex_dedup_{Guid.NewGuid():N}");
        var fakeShaders = Path.Combine(Path.GetTempPath(), $"pb_v4_shaders_{Guid.NewGuid():N}");
        var outDir = Path.Combine(Path.GetTempPath(), $"pb_v4_out_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tmpDir, "VarA"));
        Directory.CreateDirectory(Path.Combine(tmpDir, "VarB"));
        Directory.CreateDirectory(fakeShaders);
        Directory.CreateDirectory(outDir);
        try
        {
            File.WriteAllBytes(Path.Combine(fakeShaders, "generic_lbs_skin_dx12.cso"), [0x44, 0x58, 0x42, 0x43]);
            File.WriteAllBytes(Path.Combine(fakeShaders, "generic_lbs_skin_1bone_dx12.cso"), [0x44, 0x58, 0x42, 0x43]);

            const string modIni = """
                [Constants]
                global persist $colour = 0
                global $active = 0

                [KeyColour]
                condition = $active == 1
                key = y
                type = cycle
                $colour = 0,1

                [Present]
                post $active = 0

                [TextureOverrideHairBlend]
                hash = 11110001
                handling = skip
                $active = 1
                vb2 = ResourceHairBlend
                if DRAW_TYPE == 1
                    vb0 = ResourceHairPosition
                    draw = 3, 0
                endif

                [TextureOverrideHairTexcoord]
                hash = 11110002
                vb1 = ResourceHairTexcoord

                [TextureOverrideHairIB]
                hash = 22220001
                handling = skip
                drawindexed = auto

                [TextureOverrideHairA]
                hash = 22220001
                match_first_index = 0
                ib = ResourceHairAIB
                run = CommandListLoadHairDiffuse

                [CommandListLoadHairDiffuse]
                if $colour == 0
                    ps-t3 = ResourceHairDiffuse.VarA
                else
                    ps-t3 = ResourceHairDiffuse.VarB
                endif

                [ResourceHairPosition]
                type = Buffer
                stride = 40
                filename = pos.buf

                [ResourceHairBlend]
                type = Buffer
                stride = 32
                filename = blend.buf

                [ResourceHairTexcoord]
                type = Buffer
                stride = 24
                filename = tex.buf

                [ResourceHairAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = hair.ib

                [ResourceHairDiffuse.VarA]
                filename = ./VarA/HairDiffuse.dds

                [ResourceHairDiffuse.VarB]
                filename = ./VarB/HairDiffuse.dds
                """;

            File.WriteAllText(Path.Combine(tmpDir, "mod.ini"), modIni);
            File.WriteAllBytes(Path.Combine(tmpDir, "pos.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(tmpDir, "blend.buf"), new byte[3 * 32]);
            File.WriteAllBytes(Path.Combine(tmpDir, "tex.buf"), new byte[3 * 24]);
            var ib = new byte[12];
            BitConverter.GetBytes(0u).CopyTo(ib, 0);
            BitConverter.GetBytes(1u).CopyTo(ib, 4);
            BitConverter.GetBytes(2u).CopyTo(ib, 8);
            File.WriteAllBytes(Path.Combine(tmpDir, "hair.ib"), ib);

            // Two DDS files with identical byte length (128 bytes) and identical basename, but different contents.
            var ddsA = new byte[128];
            var ddsB = new byte[128];
            ddsA[0] = 0x44; ddsA[1] = 0x44; ddsA[2] = 0x53; ddsA[3] = 0x20; ddsA[120] = 0xAA;
            ddsB[0] = 0x44; ddsB[1] = 0x44; ddsB[2] = 0x53; ddsB[3] = 0x20; ddsB[120] = 0xBB;
            File.WriteAllBytes(Path.Combine(tmpDir, "VarA", "HairDiffuse.dds"), ddsA);
            File.WriteAllBytes(Path.Combine(tmpDir, "VarB", "HairDiffuse.dds"), ddsB);

            var part = new CharacterPartProfile(
                PartId: "Hair",
                DisplayName: "Hair",
                Dx12IbHash: "cccc0001",
                Ranges: [new PartDrawRange("HairA", 0, 3)],
                PreSkin: new PreSkinSignature("cccc1001", "cccc1002", "cccc1003"),
                KnownDx11Hashes: ["22220001"],
                KnownDx11VbHashes: ["11110001", "11110002"]);
            var skin = new CharacterSkinProfile("default", "Default", [], "3.4.0", [part]);
            var profile = new CharacterProfile("tex_dedup_test", "TexDedupTest", [], [skin]);

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tmpDir);
            OffscreenBakeBuilder.Apply(meg);
            var sem = V4SemanticAnalyzer.Analyze(meg);
            var plan = Dx11ProfileMatcher.MatchFromGraph(meg, sem, tmpDir, [profile], "tex_dedup_test", "default", null, out _);
            Assert.NotNull(plan);

            CrossPartBorrowPass.Apply(plan);
            GeometryMergePass.Apply(plan);
            DrawLoweringPass.Apply(plan, useSharedCoreFallbackResources: true);
            PresentAndControlFlowPass.Apply(plan);
            PreSkinPlanAssemblyPass.Apply(plan);
            Assert.True(IrVerificationPass.Verify(plan));

            var opts = new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, ModName: "TexDedupTest");
            var assets = V4AssetPackager.MaterializeAssets(plan, outDir, fakeShaders, opts);
            var iniText = V4DrawEmitter.Emit(plan, assets, opts);

            // 1. Both DDS variants must resolve to distinct files on disk with their respective bytes intact.
            var resA = Assert.Single(assets.LiveResources, r => r.ResourceName.Equals("ResourceHairDiffuse.VarA", StringComparison.OrdinalIgnoreCase));
            var resB = Assert.Single(assets.LiveResources, r => r.ResourceName.Equals("ResourceHairDiffuse.VarB", StringComparison.OrdinalIgnoreCase));
            Assert.NotEqual(resA.RelFilePath, resB.RelFilePath, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(0xAA, File.ReadAllBytes(Path.Combine(outDir, resA.RelFilePath!))[120]);
            Assert.Equal(0xBB, File.ReadAllBytes(Path.Combine(outDir, resB.RelFilePath!))[120]);

            // 2. 3D-draw-only helper CommandListLoadHairDiffuse must lower `ps-t3` into `Resource\PB\Diffuse`
            //    and trigger `CommandList\PB\SetTextures` before `drawindexed = auto`.
            Assert.Contains("Resource\\PB\\Diffuse = ref ResourceHairDiffuse.VarA", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Resource\\PB\\Diffuse = ref ResourceHairDiffuse.VarB", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("run = CommandList\\PB\\SetTextures", iniText, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
            if (Directory.Exists(fakeShaders)) Directory.Delete(fakeShaders, recursive: true);
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public void V4SemanticAnalyzer_PreservesDbmtCommentLines_ForMultiSubpartSiblingTextureAttachment()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"pb_v4_dbmt_comments_{Guid.NewGuid():N}");
        var fakeShaders = Path.Combine(Path.GetTempPath(), $"pb_v4_shaders_{Guid.NewGuid():N}");
        var outDir = Path.Combine(Path.GetTempPath(), $"pb_v4_out_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        Directory.CreateDirectory(fakeShaders);
        Directory.CreateDirectory(outDir);
        try
        {
            File.WriteAllBytes(Path.Combine(fakeShaders, "generic_lbs_skin_dx12.cso"), [0x44, 0x58, 0x42, 0x43]);
            File.WriteAllBytes(Path.Combine(fakeShaders, "generic_lbs_skin_1bone_dx12.cso"), [0x44, 0x58, 0x42, 0x43]);

            const string modIni = """
                [TextureOverride_VB_0479bb8f_Body_Position]
                hash = 11110001
                vb2 = ResourceBodyBlend
                vb0 = ResourceBodyPosition
                handling = skip
                draw = 6, 0

                [TextureOverride_VB_0479bb8f_Body_Texcoord]
                hash = 11110002
                vb1 = ResourceBodyTexcoord

                [TextureOverride_IB_0479bb8f]
                hash = 0479bb8f
                handling = skip

                [TextureOverride_LOD0.0479bb8f_0]
                hash = 0479bb8f
                match_first_index = 0
                ib = ResourceBodyAIB
                drawindexed = 3, 0, 0

                [TextureOverride_LOD0.0479bb8f_1]
                hash = 0479bb8f
                match_first_index = 3
                ib = ResourceBodyBIB
                drawindexed = 3, 0, 0

                [TextureOverride_988ded22]
                ; 0479bb8f-3-0-DiffuseMap.dds
                hash = 988ded22
                this = ResourceTexBodyA

                [TextureOverride_2ca3f765]
                ; 0479bb8f-3-3-DiffuseMap.dds
                hash = 2ca3f765
                this = ResourceTexBodyB

                [ResourceBodyPosition]
                type = Buffer
                stride = 40
                filename = pos.buf

                [ResourceBodyBlend]
                type = Buffer
                stride = 32
                filename = blend.buf

                [ResourceBodyTexcoord]
                type = Buffer
                stride = 20
                filename = tex.buf

                [ResourceBodyAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = iba.ib

                [ResourceBodyBIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = ibb.ib

                [ResourceTexBodyA]
                filename = bodya_diff.dds

                [ResourceTexBodyB]
                filename = bodyb_diff.dds
                """;

            File.WriteAllText(Path.Combine(tmpDir, "mod.ini"), modIni);
            File.WriteAllBytes(Path.Combine(tmpDir, "pos.buf"), new byte[6 * 40]);
            File.WriteAllBytes(Path.Combine(tmpDir, "blend.buf"), new byte[6 * 32]);
            File.WriteAllBytes(Path.Combine(tmpDir, "tex.buf"), new byte[6 * 20]);
            var ibBytes = new byte[12];
            BitConverter.GetBytes(0u).CopyTo(ibBytes, 0);
            BitConverter.GetBytes(1u).CopyTo(ibBytes, 4);
            BitConverter.GetBytes(2u).CopyTo(ibBytes, 8);
            File.WriteAllBytes(Path.Combine(tmpDir, "iba.ib"), ibBytes);
            File.WriteAllBytes(Path.Combine(tmpDir, "ibb.ib"), ibBytes);
            File.WriteAllBytes(Path.Combine(tmpDir, "bodya_diff.dds"), [0x44, 0x44, 0x53, 0x20, 1, 2, 3, 4]);
            File.WriteAllBytes(Path.Combine(tmpDir, "bodyb_diff.dds"), [0x44, 0x44, 0x53, 0x20, 5, 6, 7, 8]);

            var part = new CharacterPartProfile(
                PartId: "Body",
                DisplayName: "Body",
                Dx12IbHash: "dddd0001",
                Ranges: [new PartDrawRange("BodyA", 0, 3), new PartDrawRange("BodyB", 3, 3)],
                PreSkin: new PreSkinSignature("dddd1001", "dddd1002", "dddd1003"),
                KnownDx11Hashes: ["0479bb8f"],
                KnownDx11VbHashes: ["11110001", "11110002"]);
            var skin = new CharacterSkinProfile("default", "Default", [], "3.4.0", [part]);
            var profile = new CharacterProfile("dbmt_comment_test", "DbmtCommentTest", [], [skin]);

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tmpDir);
            OffscreenBakeBuilder.Apply(meg);
            var sem = V4SemanticAnalyzer.Analyze(meg);
            var plan = Dx11ProfileMatcher.MatchFromGraph(meg, sem, tmpDir, [profile], "dbmt_comment_test", "default", null, out _);
            Assert.NotNull(plan);

            CrossPartBorrowPass.Apply(plan);
            GeometryMergePass.Apply(plan);
            DrawLoweringPass.Apply(plan, useSharedCoreFallbackResources: true);
            PresentAndControlFlowPass.Apply(plan);
            PreSkinPlanAssemblyPass.Apply(plan);
            Assert.True(IrVerificationPass.Verify(plan));

            var opts = new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, ModName: "DbmtCommentTest");
            var assets = V4AssetPackager.MaterializeAssets(plan, outDir, fakeShaders, opts);
            var iniText = V4DrawEmitter.Emit(plan, assets, opts);

            var bodyAIdx = iniText.IndexOf("[TextureOverride_Body_BodyA_1Draw]", StringComparison.Ordinal);
            var bodyBIdx = iniText.IndexOf("[TextureOverride_Body_BodyB_2Draw]", StringComparison.Ordinal);
            var nextSecIdx = iniText.IndexOf("\n[", bodyBIdx + 1, StringComparison.Ordinal);
            Assert.True(bodyAIdx >= 0 && bodyBIdx > bodyAIdx && nextSecIdx > bodyBIdx);
            var bodyASection = iniText[bodyAIdx..bodyBIdx];
            var bodyBSection = iniText[bodyBIdx..nextSecIdx];

            Assert.Contains("Resource\\PB\\Diffuse = ref ResourceTexBodyA", bodyASection, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ResourceTexBodyB", bodyASection, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Resource\\PB\\Diffuse = ref ResourceTexBodyB", bodyBSection, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ResourceTexBodyA", bodyBSection, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
            if (Directory.Exists(fakeShaders)) Directory.Delete(fakeShaders, recursive: true);
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public void V4Converter_BlocksNullAndBodyGlowLeakOntoFace_AndLowersPureTexThisHelper()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"pb_v4_face_guard_{Guid.NewGuid():N}");
        var fakeShaders = Path.Combine(Path.GetTempPath(), $"pb_v4_shaders_{Guid.NewGuid():N}");
        var outDir = Path.Combine(Path.GetTempPath(), $"pb_v4_out_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        Directory.CreateDirectory(fakeShaders);
        Directory.CreateDirectory(outDir);
        try
        {
            File.WriteAllBytes(Path.Combine(fakeShaders, "generic_lbs_skin_dx12.cso"), [0x44, 0x58, 0x42, 0x43]);
            File.WriteAllBytes(Path.Combine(fakeShaders, "generic_lbs_skin_1bone_dx12.cso"), [0x44, 0x58, 0x42, 0x43]);

            const string modIni = """
                [Constants]
                global persist $swapvar = 0
                global $active = 0

                [Present]
                post $active = 0

                [TextureOverrideBodyBlend]
                hash = 11110001
                handling = skip
                $active = 1
                vb2 = ResourceBodyBlend
                if DRAW_TYPE == 1
                    vb0 = ResourceBodyPosition
                    draw = 3, 0
                endif

                [TextureOverrideBodyTexcoord]
                hash = 11110002
                vb1 = ResourceBodyTexcoord

                [TextureOverrideBodyIB]
                hash = 22220001
                handling = skip

                [TextureOverrideBodyA]
                hash = 22220001
                match_first_index = 0
                ib = ResourceBodyAIB
                Resource\ZZMI\Diffuse = ref ResourceBodyDiffuse
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0

                [TextureOverrideFaceIB]
                hash = 33330001
                run = CommandListSkinTexture

                [TextureOverrideFaceADiffuse]
                hash = a1eabb9f
                run = CommandListFaceADiffuse

                [TextureOverrideChar.FaceA.Diffuse.1024]
                hash = 138c7d76
                run = CommandListFaceADiffuse

                [TextureOverrideCharDash]
                hash = bf91767c
                this = null

                [TextureOverrideCharBodyGlowADiffuse]
                hash = bfde25a6
                this = ResourceBodyGlow

                [CommandListFaceADiffuse]
                if $swapvar == 0
                    this = ResourceFaceDiff0
                else
                    this = ResourceFaceDiff1
                endif

                [ResourceBodyPosition]
                type = Buffer
                stride = 40
                filename = pos.buf

                [ResourceBodyBlend]
                type = Buffer
                stride = 32
                filename = blend.buf

                [ResourceBodyTexcoord]
                type = Buffer
                stride = 20
                filename = tex.buf

                [ResourceBodyAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body.ib

                [ResourceBodyDiffuse]
                filename = body.dds

                [ResourceBodyGlow]
                filename = glow.dds

                [ResourceFaceDiff0]
                filename = face0.dds

                [ResourceFaceDiff1]
                filename = face1.dds
                """;

            File.WriteAllText(Path.Combine(tmpDir, "mod.ini"), modIni);
            File.WriteAllBytes(Path.Combine(tmpDir, "pos.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(tmpDir, "blend.buf"), new byte[3 * 32]);
            File.WriteAllBytes(Path.Combine(tmpDir, "tex.buf"), new byte[3 * 20]);
            var ibBytes = new byte[12];
            BitConverter.GetBytes(0u).CopyTo(ibBytes, 0);
            BitConverter.GetBytes(1u).CopyTo(ibBytes, 4);
            BitConverter.GetBytes(2u).CopyTo(ibBytes, 8);
            File.WriteAllBytes(Path.Combine(tmpDir, "body.ib"), ibBytes);
            File.WriteAllBytes(Path.Combine(tmpDir, "body.dds"), [0x44, 0x44, 0x53, 0x20, 1]);
            File.WriteAllBytes(Path.Combine(tmpDir, "glow.dds"), [0x44, 0x44, 0x53, 0x20, 2]);
            File.WriteAllBytes(Path.Combine(tmpDir, "face0.dds"), [0x44, 0x44, 0x53, 0x20, 3]);
            File.WriteAllBytes(Path.Combine(tmpDir, "face1.dds"), [0x44, 0x44, 0x53, 0x20, 4]);

            var bodyPart = new CharacterPartProfile(
                PartId: "Body",
                DisplayName: "Body",
                Dx12IbHash: "eeee0001",
                Ranges: [new PartDrawRange("BodyA", 0, 3)],
                PreSkin: new PreSkinSignature("eeee1001", "eeee1002", "eeee1003"),
                KnownDx11Hashes: ["22220001"],
                KnownDx11VbHashes: ["11110001", "11110002"]);
            var facePart = new CharacterPartProfile(
                PartId: "Face",
                DisplayName: "Face",
                Dx12IbHash: "ffff0001",
                Ranges: [new PartDrawRange("FaceA", 0, 3)],
                PreSkin: null,
                KnownDx11Hashes: ["33330001"],
                KnownDx11TextureHashes: new Dictionary<string, List<string>> { ["ps-t3"] = ["a1eabb9f", "138c7d76"] });
            var skin = new CharacterSkinProfile("default", "Default", [], "3.4.0", [bodyPart, facePart]);
            var profile = new CharacterProfile("face_guard_test", "FaceGuardTest", [], [skin]);

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tmpDir);
            OffscreenBakeBuilder.Apply(meg);
            var sem = V4SemanticAnalyzer.Analyze(meg);
            var plan = Dx11ProfileMatcher.MatchFromGraph(meg, sem, tmpDir, [profile], "face_guard_test", "default", null, out _);
            Assert.NotNull(plan);

            CrossPartBorrowPass.Apply(plan);
            GeometryMergePass.Apply(plan);
            DrawLoweringPass.Apply(plan, useSharedCoreFallbackResources: true);
            PresentAndControlFlowPass.Apply(plan);
            PreSkinPlanAssemblyPass.Apply(plan);
            Assert.True(IrVerificationPass.Verify(plan));

            var opts = new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, ModName: "FaceGuardTest");
            var assets = V4AssetPackager.MaterializeAssets(plan, outDir, fakeShaders, opts);
            var iniText = V4DrawEmitter.Emit(plan, assets, opts);

            // 1. Neither `this = null` (Dash) nor `BodyGlow` may leak onto Face.
            Assert.DoesNotContain("ps-t3 = null", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ResourceBodyGlow", iniText, StringComparison.OrdinalIgnoreCase);

            // 2. CommandListFaceADiffuse must lower `this =` to `Resource\PB\Diffuse` (never emit literal `this =`).
            Assert.Contains("Resource\\PB\\Diffuse = ref ResourceFaceDiff0", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Resource\\PB\\Diffuse = ref ResourceFaceDiff1", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("this =", iniText, StringComparison.OrdinalIgnoreCase);

            // 3. Face PureTex section must deduplicate `run = CommandListFaceADiffuse` and flush `SetTextures`.
            var faceStart = iniText.IndexOf("[TextureOverride_Face_FaceA_1PureTex]", StringComparison.Ordinal);
            var faceEnd = iniText.IndexOf("\n[", faceStart + 1, StringComparison.Ordinal);
            Assert.True(faceStart >= 0 && faceEnd > faceStart);
            var faceSec = iniText[faceStart..faceEnd];
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(faceSec, @"run\s*=\s*CommandListFaceADiffuse", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
            Assert.Contains("run = CommandList\\PB\\SetTextures", faceSec, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
            if (Directory.Exists(fakeShaders)) Directory.Delete(fakeShaders, recursive: true);
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public void V4Converter_HoistsNamespacedActiveFlag_WithPresentSelfDecrementCountdown()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"pb_v4_countdown_active_{Guid.NewGuid():N}");
        var fakeShaders = Path.Combine(Path.GetTempPath(), $"pb_v4_shaders_{Guid.NewGuid():N}");
        var outDir = Path.Combine(Path.GetTempPath(), $"pb_v4_out_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        Directory.CreateDirectory(fakeShaders);
        Directory.CreateDirectory(outDir);
        try
        {
            File.WriteAllBytes(Path.Combine(fakeShaders, "generic_lbs_skin_dx12.cso"), [0x44, 0x58, 0x42, 0x43]);
            File.WriteAllBytes(Path.Combine(fakeShaders, "generic_lbs_skin_1bone_dx12.cso"), [0x44, 0x58, 0x42, 0x43]);

            const string modIni = """
                namespace = CustomAuthor

                [Constants]
                global $active = 0
                global persist $color = 0

                [Present]
                if $active > 0
                    post $active = $active - 1
                endif

                [KeyToggleColor]
                condition = $active > 0
                key = f
                type = cycle
                $color = 0,1

                [TextureOverrideBodyBlend]
                hash = 11110001
                handling = skip
                if DRAW_TYPE == 2 || DRAW_TYPE == 4
                    vb1 = ResourceBodyTexcoord
                    vb2 = ResourceBodyBlend
                elif DRAW_TYPE == 1
                    vb0 = ResourceBodyPosition
                    vb2 = ResourceBodyBlend
                    draw = 3, 0
                    $active = 2
                endif

                [TextureOverrideBodyTexcoord]
                hash = 11110002
                vb1 = ResourceBodyTexcoord

                [TextureOverrideBodyIB]
                hash = 22220001
                handling = skip

                [TextureOverrideBodyA]
                hash = 22220001
                match_first_index = 0
                ib = ResourceBodyAIB
                Resource\ZZMI\Diffuse = ref ResourceBodyDiffuse
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0

                [ResourceBodyPosition]
                type = Buffer
                stride = 40
                filename = pos.buf

                [ResourceBodyBlend]
                type = Buffer
                stride = 32
                filename = blend.buf

                [ResourceBodyTexcoord]
                type = Buffer
                stride = 20
                filename = tex.buf

                [ResourceBodyAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body.ib

                [ResourceBodyDiffuse]
                filename = body.dds
                """;

            File.WriteAllText(Path.Combine(tmpDir, "mod.ini"), modIni);
            File.WriteAllBytes(Path.Combine(tmpDir, "pos.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(tmpDir, "blend.buf"), new byte[3 * 32]);
            File.WriteAllBytes(Path.Combine(tmpDir, "tex.buf"), new byte[3 * 20]);
            var ibBytes = new byte[12];
            BitConverter.GetBytes(0u).CopyTo(ibBytes, 0);
            BitConverter.GetBytes(1u).CopyTo(ibBytes, 4);
            BitConverter.GetBytes(2u).CopyTo(ibBytes, 8);
            File.WriteAllBytes(Path.Combine(tmpDir, "body.ib"), ibBytes);
            File.WriteAllBytes(Path.Combine(tmpDir, "body.dds"), [0x44, 0x44, 0x53, 0x20, 1]);

            var bodyPart = new CharacterPartProfile(
                PartId: "Body",
                DisplayName: "Body",
                Dx12IbHash: "eeee0001",
                Ranges: [new PartDrawRange("BodyA", 0, 3)],
                PreSkin: new PreSkinSignature("eeee1001", "eeee1002", "eeee1003"),
                KnownDx11Hashes: ["22220001"],
                KnownDx11VbHashes: ["11110001", "11110002"]);
            var skin = new CharacterSkinProfile("default", "Default", [], "3.4.0", [bodyPart]);
            var profile = new CharacterProfile("countdown_active_test", "CountdownActiveTest", [], [skin]);

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tmpDir);
            OffscreenBakeBuilder.Apply(meg);
            var sem = V4SemanticAnalyzer.Analyze(meg);
            var plan = Dx11ProfileMatcher.MatchFromGraph(meg, sem, tmpDir, [profile], "countdown_active_test", "default", null, out _);
            Assert.NotNull(plan);

            CrossPartBorrowPass.Apply(plan);
            GeometryMergePass.Apply(plan);
            DrawLoweringPass.Apply(plan, useSharedCoreFallbackResources: true);
            PresentAndControlFlowPass.Apply(plan);
            PreSkinPlanAssemblyPass.Apply(plan);
            Assert.True(IrVerificationPass.Verify(plan));

            var opts = new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, ModName: "CountdownActiveTest");
            var assets = V4AssetPackager.MaterializeAssets(plan, outDir, fakeShaders, opts);
            var iniText = V4DrawEmitter.Emit(plan, assets, opts);

            // Namespaced `$ns_CustomAuthor_active` inside `elif DRAW_TYPE == 1` with `post $ns_CustomAuthor_active = $ns_CustomAuthor_active - 1`
            // must be preserved (`= 2`) on PreSkin and Draw so hotkeys gated by `condition = $ns_CustomAuthor_active > 0` work.
            Assert.Contains("[CommandList_PreSkin_Body]\r\n$ns_CustomAuthor_active = 2", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("handling = skip\r\n$ns_CustomAuthor_active = 2", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("condition = $ns_CustomAuthor_active > 0", iniText, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
            if (Directory.Exists(fakeShaders)) Directory.Delete(fakeShaders, recursive: true);
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public void V4Converter_PreservesCompoundDrawType1VariantConds_AndFlushesWrapperAutoIbBranch()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"pb_v4_compound_dt1_{Guid.NewGuid():N}");
        var fakeShaders = Path.Combine(Path.GetTempPath(), $"pb_v4_shaders_{Guid.NewGuid():N}");
        var outDir = Path.Combine(Path.GetTempPath(), $"pb_v4_out_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        Directory.CreateDirectory(fakeShaders);
        Directory.CreateDirectory(outDir);
        try
        {
            File.WriteAllBytes(Path.Combine(fakeShaders, "generic_lbs_skin_dx12.cso"), [0x44, 0x58, 0x42, 0x43]);
            File.WriteAllBytes(Path.Combine(fakeShaders, "generic_lbs_skin_1bone_dx12.cso"), [0x44, 0x58, 0x42, 0x43]);

            const string modIni = """
                [Constants]
                global persist $controlHair = 0
                global $active = 0

                [Present]
                post $active = 0

                [TextureOverrideHairBlend]
                hash = 11110001
                handling = skip
                if $controlHair == 0
                    vb2 = ResourceHairBlend1
                endif
                if $controlHair == 1
                    vb2 = ResourceHairBlend2
                endif
                if DRAW_TYPE == 1 && $controlHair == 0
                    vb0 = ResourceHairPos1
                    draw = 3, 0
                endif
                if DRAW_TYPE == 1 && $controlHair == 1
                    vb0 = ResourceHairPos2
                    draw = 3, 0
                endif
                $active = 1

                [TextureOverrideHairTexcoord]
                hash = 11110002
                match_priority = 0
                if $controlHair == 0
                    vb1 = ResourceHairTc1
                endif
                if $controlHair == 1
                    vb1 = ResourceHairTc2
                endif

                [TextureOverrideHairIB]
                hash = 22220001
                handling = skip
                drawindexed = auto

                [TextureOverrideHairA]
                hash = 22220001
                match_first_index = 0
                if $controlHair == 0
                    ib = ResourceHairAIB1
                    ps-t4 = ResourceHairNorm1
                endif
                if $controlHair == 1
                    ib = ResourceHairAIB2
                    ps-t3 = ResourceHairDiff2
                    drawindexed = auto
                endif

                [TextureOverrideHairADiffuse]
                hash = 09a2bbd1
                this = ResourceHairDiff1

                [TextureOverrideHairADiffuse1024]
                hash = 1a3644e7
                this = ResourceHairDiff1

                [ResourceHairPos1]
                type = Buffer
                stride = 40
                filename = pos1.buf

                [ResourceHairPos2]
                type = Buffer
                stride = 40
                filename = pos2.buf

                [ResourceHairBlend1]
                type = Buffer
                stride = 32
                filename = blend1.buf

                [ResourceHairBlend2]
                type = Buffer
                stride = 32
                filename = blend2.buf

                [ResourceHairTc1]
                type = Buffer
                stride = 20
                filename = tc1.buf

                [ResourceHairTc2]
                type = Buffer
                stride = 20
                filename = tc2.buf

                [ResourceHairAIB1]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = ib1.ib

                [ResourceHairAIB2]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = ib2.ib

                [ResourceHairDiff1]
                filename = diff1.dds

                [ResourceHairNorm1]
                filename = norm1.dds

                [ResourceHairDiff2]
                filename = diff2.dds
                """;

            const string fxIni = """
                [Constants]
                global persist $bodyPaint = 1

                [TextureOverrideHairGlow2048]
                hash = 09a2bbd1
                if $bodyPaint == 1
                    $\RabbitFX\brightness = 10
                    ps-t17 = ResourceGlowFX
                endif
                run = CommandList\RabbitFX\Run

                [TextureOverrideHairGlow1024]
                hash = 1a3644e7
                if $bodyPaint == 1
                    $\RabbitFX\brightness = 10
                    ps-t17 = ResourceGlowFX
                endif
                run = CommandList\RabbitFX\Run

                [ResourceGlowFX]
                filename = glowfx.dds
                """;

            File.WriteAllText(Path.Combine(tmpDir, "mod.ini"), modIni);
            Directory.CreateDirectory(Path.Combine(tmpDir, "FX"));
            File.WriteAllText(Path.Combine(tmpDir, "FX", "fx.ini"), fxIni);
            File.WriteAllBytes(Path.Combine(tmpDir, "FX", "glowfx.dds"), [0x44, 0x44, 0x53, 0x20, 9]);
            File.WriteAllBytes(Path.Combine(tmpDir, "pos1.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(tmpDir, "pos2.buf"), new byte[3 * 40]);
            File.WriteAllBytes(Path.Combine(tmpDir, "blend1.buf"), new byte[3 * 32]);
            File.WriteAllBytes(Path.Combine(tmpDir, "blend2.buf"), new byte[3 * 32]);
            File.WriteAllBytes(Path.Combine(tmpDir, "tc1.buf"), new byte[3 * 20]);
            File.WriteAllBytes(Path.Combine(tmpDir, "tc2.buf"), new byte[3 * 20]);
            var ibBytes = new byte[12];
            BitConverter.GetBytes(0u).CopyTo(ibBytes, 0);
            BitConverter.GetBytes(1u).CopyTo(ibBytes, 4);
            BitConverter.GetBytes(2u).CopyTo(ibBytes, 8);
            File.WriteAllBytes(Path.Combine(tmpDir, "ib1.ib"), ibBytes);
            File.WriteAllBytes(Path.Combine(tmpDir, "ib2.ib"), ibBytes);
            File.WriteAllBytes(Path.Combine(tmpDir, "diff1.dds"), [0x44, 0x44, 0x53, 0x20, 1]);
            File.WriteAllBytes(Path.Combine(tmpDir, "norm1.dds"), [0x44, 0x44, 0x53, 0x20, 3]);
            File.WriteAllBytes(Path.Combine(tmpDir, "diff2.dds"), [0x44, 0x44, 0x53, 0x20, 2]);

            var part = new CharacterPartProfile(
                PartId: "Hair",
                DisplayName: "Hair",
                Dx12IbHash: "cccc0001",
                Ranges: [new PartDrawRange("HairA", 0, 3)],
                PreSkin: new PreSkinSignature("cccc1001", "cccc1002", "cccc1003"),
                KnownDx11Hashes: ["22220001"],
                KnownDx11VbHashes: ["11110001", "11110002"]);
            var skin = new CharacterSkinProfile("default", "Default", [], "3.4.0", [part]);
            var profile = new CharacterProfile("compound_dt1_test", "CompoundDt1Test", [], [skin]);

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tmpDir);
            OffscreenBakeBuilder.Apply(meg);
            var sem = V4SemanticAnalyzer.Analyze(meg);
            var plan = Dx11ProfileMatcher.MatchFromGraph(meg, sem, tmpDir, [profile], "compound_dt1_test", "default", null, out _);
            Assert.NotNull(plan);

            CrossPartBorrowPass.Apply(plan);
            GeometryMergePass.Apply(plan);
            DrawLoweringPass.Apply(plan, useSharedCoreFallbackResources: true);
            PresentAndControlFlowPass.Apply(plan);
            PreSkinPlanAssemblyPass.Apply(plan);
            Assert.True(IrVerificationPass.Verify(plan));

            var opts = new AutoConvertOptions(EngineVersion: ConverterEngineVersion.V4, ModName: "CompoundDt1Test");
            var assets = V4AssetPackager.MaterializeAssets(plan, outDir, fakeShaders, opts);
            var iniText = V4DrawEmitter.Emit(plan, assets, opts);

            // 1. Compound `DRAW_TYPE == 1 && $controlHair == 0/1` must preserve `$controlHair == 0/1` (never `if 1 == 1`).
            Assert.DoesNotContain("if 1 == 1", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("elif 1 == 1", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("if $controlHair == 0\r\n    run = CustomShader_Hair_Skin_v1", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("elif $controlHair == 1\r\n    run = CustomShader_Hair_Skin_v2", iniText, StringComparison.OrdinalIgnoreCase);

            // 2. Branch 0 (wrapper-auto IB without explicit drawindexed) must emit a draw while Branch 1 must not double-draw,
            //    sibling `ResourceHairDiff1` must NOT be suppressed by conditional `$controlHair == 1`'s `ps-t3`,
            //    separate-INI additive RabbitFX glow (`09a2bbd1`/`1a3644e7`) must inline once onto the 3D draw with RFXDraw/RFXReset
            //    and never emit a duplicate standalone `PureTex` section, and `match_priority` must not leak.
            Assert.DoesNotContain("match_priority", iniText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("PureTex]", iniText, StringComparison.OrdinalIgnoreCase);
            var drawStart = iniText.IndexOf("[TextureOverride_Hair_HairA_1Draw]", StringComparison.Ordinal);
            var drawEnd = iniText.IndexOf("\n[", drawStart + 1, StringComparison.Ordinal);
            Assert.True(drawStart >= 0 && drawEnd > drawStart);
            var drawSec = iniText[drawStart..drawEnd];
            Assert.Contains("Resource\\PB\\Diffuse = ref ResourceHairDiff1", drawSec, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Resource\\PB\\RFXPendingGlow = ref ResourceGlowFX", drawSec, StringComparison.OrdinalIgnoreCase);
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(drawSec, @"run\s*=\s*CommandList\\PB\\RFXRun", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
            Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(drawSec, @"run\s*=\s*CommandList\\PB\\RFXDraw", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Count);
            Assert.Contains("run = CommandList\\PB\\RFXReset", drawSec, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
            if (Directory.Exists(fakeShaders)) Directory.Delete(fakeShaders, recursive: true);
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        }
    }
}
