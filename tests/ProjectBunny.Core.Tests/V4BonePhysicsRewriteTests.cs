using System.Text;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Graph;
using ProjectBunny.Core.Services.ConverterV4.Reflection;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class V4BonePhysicsRewriteTests
{
    private const string MultiLayoutSpringHlsl = """
        struct Bone { float4 a; float4 b; float4 c; };
        Buffer<float4> srcTyped : register(t30);
        StructuredBuffer<Bone> src48 : register(t32);
        StructuredBuffer<float4> cfgHull : register(t10);
        RWBuffer<float4> dstTyped : register(u0);
        RWStructuredBuffer<Bone> dst48 : register(u2);
        RWStructuredBuffer<float4> springState : register(u3);
        Texture1D<float4> ini : register(t120);

        [numthreads(1, 1, 1)]
        void main(uint3 tid : SV_DispatchThreadID)
        {
            float variant = ini.Load(int2(101, 0)).z;
            float4 h = cfgHull[0];
            springState[0] = springState[0] + float4(0.01f, 0.0f, 0.0f, 0.0f);
            if (variant < 1.0f) {
                dstTyped[0] = srcTyped[0] + h * 0.0001f;
            } else {
                Bone b = src48[0];
                dst48[0] = b;
            }
        }
        """;

    [Fact]
    public void BonePaletteRewrite_FoldsMultiLayoutSpringPhysics_RetainsPersistentStateAndWrappers()
    {
        if (!DxcCompilerInterop.IsAvailable)
        {
            return;
        }

        const string ini = """
            namespace = CustomSpring_Test

            [Constants]
            global persist $physEnabled = 1
            global $physVariant = -1
            global $physSaveZ101 = 0

            [Present]
            $physSaveZ101 = $physSaveZ101

            [TextureOverrideBodyBlend]
            hash = aaaaaaaa
            handling = skip
            vb2 = ResourceBodyBlend
            if DRAW_TYPE == 1
                vb0 = ResourceBodyPos
                run = CommandList\CustomSpring_Test\SpringBegin
                draw = 64, 0
                run = CommandList\CustomSpring_Test\SpringEnd
            endif

            [TextureOverrideBodyIB]
            hash = bbbbbbbb
            handling = skip
            run = CommandList\CustomSpring_Test\SpringBegin
            ib = ResourceBodyIB
            drawindexed = 96, 0, 0
            run = CommandList\CustomSpring_Test\SpringEnd

            [CommandListSpringBegin]
            $physVariant = -1
            if $physEnabled && (vs-t0->size >= 2400) && (vs-t0->size <= 12288)
                if vs-t0->format == 2
                    $physVariant = 0
                elif vs-t0->stride == 48
                    $physVariant = 48
                endif
            endif
            if $physVariant >= 0
                run = CommandList\CustomSpring_Test\SaveParams
                ResourceOrigPal = ref vs-t0
                run = CommandList\CustomSpring_Test\SetParams
                run = CustomShaderSpringSolve
                if $physVariant == 0
                    vs-t0 = ref ResourceOutPalTyped
                else
                    vs-t0 = ref ResourceOutPal48
                endif
            endif

            [CommandListSpringEnd]
            if $physVariant >= 0
                vs-t0 = ref ResourceOrigPal
                run = CommandList\CustomSpring_Test\RestoreParams
            endif

            [CommandListSaveParams]
            $physSaveZ101 = z101

            [CommandListSetParams]
            z101 = $physVariant

            [CommandListRestoreParams]
            z101 = $physSaveZ101

            [CustomShaderSpringSolve]
            cs = spring.hlsl
            ResourceSaveT10 = ref cs-t10
            ResourceSaveT30 = ref cs-t30
            ResourceSaveT32 = ref cs-t32
            ResourceSaveU0 = ref cs-u0
            ResourceSaveU2 = ref cs-u2
            ResourceSaveU3 = ref cs-u3
            if vs-t0->format == 2
                cs-t30 = ref vs-t0
            elif vs-t0->stride == 48
                cs-t32 = ref vs-t0
            endif
            cs-t10 = ref ResourceCfgHull
            cs-u0 = ref ResourceOutPalTyped
            cs-u2 = ref ResourceOutPal48
            cs-u3 = ref ResourceSpringState
            dispatch = 1, 1, 1
            cs-t10 = ref ResourceSaveT10
            cs-t30 = ref ResourceSaveT30
            cs-t32 = ref ResourceSaveT32
            cs-u0 = ref ResourceSaveU0
            cs-u2 = ref ResourceSaveU2
            cs-u3 = ref ResourceSaveU3

            [ResourceOrigPal]
            [ResourceSaveT10]
            [ResourceSaveT30]
            [ResourceSaveT32]
            [ResourceSaveU0]
            [ResourceSaveU2]
            [ResourceSaveU3]

            [ResourceCfgHull]
            type = StructuredBuffer
            stride = 16
            filename = hull.buf

            [ResourceSpringState]
            type = StructuredBuffer
            stride = 16
            array = 64
            bind_flags = unordered_access shader_resource

            [ResourceOutPalTyped]
            type = Buffer
            format = R32G32B32A32_FLOAT
            array = 384
            bind_flags = unordered_access shader_resource

            [ResourceOutPal48]
            type = StructuredBuffer
            stride = 48
            array = 128
            bind_flags = unordered_access shader_resource

            [ResourceBodyPos]
            type = Buffer
            stride = 40
            filename = pos.buf

            [ResourceBodyBlend]
            type = Buffer
            stride = 32
            filename = blend.buf

            [ResourceBodyIB]
            type = Buffer
            format = DXGI_FORMAT_R32_UINT
            filename = body.ib
            """;

        var tempDir = Path.Combine(Path.GetTempPath(), "pb-v4-bonephys-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "mod.ini"), ini, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(tempDir, "spring.hlsl"), MultiLayoutSpringHlsl, new UTF8Encoding(false));
            File.WriteAllBytes(Path.Combine(tempDir, "hull.buf"), new byte[64]);
            File.WriteAllBytes(Path.Combine(tempDir, "pos.buf"), new byte[64 * 40]);
            File.WriteAllBytes(Path.Combine(tempDir, "blend.buf"), new byte[64 * 32]);
            File.WriteAllBytes(Path.Combine(tempDir, "body.ib"), new byte[96 * 4]);

            using var vfs = ModSourceVfs.Open(tempDir, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tempDir);
            SaveRestoreEliminationPass.Apply(meg);
            UnsupportedEffectPruner.Apply(meg);
            PreSkinChainBuilder.Apply(meg);

            Assert.True(meg.BonePaletteRewriteChainsByVbHash.TryGetValue("aaaaaaaa", out var chain));
            Assert.False(chain!.UsesStructuredBones48);
            var pass = Assert.Single(chain.Passes);
            Assert.True(pass.UsesRewrittenPalette);
            Assert.NotNull(pass.EmittedRewriteShaderSection);
            Assert.NotNull(pass.WrappedDriverStatements);

            // Verify sanitized CS binds Typed cs-t30 & cs-u0 to bridge placeholders, nulls unused cs-t32/cs-u2,
            // and retains persistent state UAV `cs-u3` and read-only `cs-t10` hull buffer.
            var csText = IniParser.FormatSection(pass.EmittedRewriteShaderSection!);
            Assert.Contains("cs-t30 = __PB_DX11_ORIG_BONES__", csText);
            Assert.Contains("cs-u0 = __PB_DX11_OUT_BONES__", csText);
            Assert.Contains("cs-t32 = null", csText);
            Assert.Contains("cs-u2 = null", csText);
            Assert.Contains("Resource_ns_CustomSpring_Test_SpringState", csText);
            Assert.Contains("Resource_ns_CustomSpring_Test_CfgHull", csText);
            Assert.DoesNotContain("vs-t0->", csText);
            Assert.DoesNotContain("Resource_ns_CustomSpring_Test_Save", csText);

            // Verify wrapped driver folded `vs-t0->format == 2` and `vs-t0->size` while keeping `$physEnabled` and Save/Set/RestoreParams.
            var drvText = IniParser.FormatSection(new IniSectionNode("Drv", IniSectionKind.CommandList, 0, 0, pass.WrappedDriverStatements!));
            Assert.DoesNotContain("vs-t0", drvText);
            Assert.Contains("$ns_CustomSpring_Test_physEnabled", drvText);
            Assert.Contains("$ns_CustomSpring_Test_physVariant = 0", drvText);
            Assert.Contains("CommandList_ns_CustomSpring_Test_SaveParams", drvText);
            Assert.Contains("CommandList_ns_CustomSpring_Test_SetParams", drvText);
            Assert.Contains("CommandList_ns_CustomSpring_Test_RestoreParams", drvText);

            // Verify Begin/End wrapper CommandLists are pruned so 3D Draw residual calls are stripped.
            Assert.Contains("CommandList_ns_CustomSpring_Test_SpringBegin", meg.PrunedSectionNames);
            Assert.Contains("CommandList_ns_CustomSpring_Test_SpringEnd", meg.PrunedSectionNames);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void KatJiggerPhysic_SynthesizesUnbundledSharedLibrary_FoldsVarSizeGuards_AndHoistsRefHolders()
    {
        if (!DxcCompilerInterop.IsAvailable)
        {
            return;
        }

        const string modIni = """
            namespace = CharTest

            [TextureOverrideCharBodyBlend]
            hash = 11223344
            handling = skip
            vb2 = ResourceCharBodyBlend
            if DRAW_TYPE == 1
                vb0 = ResourceCharBodyPos
                Resource\KatJiggerPhysic\Config    = ref ResourceCharMPConfig
                Resource\KatJiggerPhysic\Centroids = ref ResourceCharMPCentroids
                Resource\KatJiggerPhysic\HullLeg   = ref ResourceCharMPHullLeg
                $\KatJiggerPhysic\activeSlot = 1
                $\KatJiggerPhysic\minSize    = 2400
                $\KatJiggerPhysic\maxSize    = 24576
                run = CommandList\KatJiggerPhysic\DispatchBegin
                draw = 128, 0
                run = CommandList\KatJiggerPhysic\DispatchEnd
            endif

            [ResourceCharBodyPos]
            type = Buffer
            stride = 40
            filename = pos.buf

            [ResourceCharBodyBlend]
            type = Buffer
            stride = 32
            filename = blend.buf

            [ResourceCharMPConfig]
            type = StructuredBuffer
            stride = 16
            filename = MPhysics/Char.config.buf

            [ResourceCharMPCentroids]
            type = StructuredBuffer
            stride = 16
            filename = MPhysics/Char.centroids.buf

            [ResourceCharMPHullLeg]
            type = StructuredBuffer
            stride = 48
            filename = MPhysics/Char.hull_leg.buf
            """;

        var tempDir = Path.Combine(Path.GetTempPath(), "pb-v4-katjigger-synth-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tempDir, "MPhysics"));
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "Char.ini"), modIni, new UTF8Encoding(false));
            File.WriteAllBytes(Path.Combine(tempDir, "pos.buf"), new byte[128 * 40]);
            File.WriteAllBytes(Path.Combine(tempDir, "blend.buf"), new byte[128 * 32]);
            File.WriteAllBytes(Path.Combine(tempDir, "MPhysics", "Char.config.buf"), new byte[128]);
            File.WriteAllBytes(Path.Combine(tempDir, "MPhysics", "Char.centroids.buf"), new byte[80]);
            File.WriteAllBytes(Path.Combine(tempDir, "MPhysics", "Char.hull_leg.buf"), new byte[192]);

            using var vfs = ModSourceVfs.Open(tempDir, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tempDir);
            Assert.Contains(meg.Diagnostics.Entries, d => d.Code == "V4_SHARED_LIBRARY_SYNTHESIZED");

            SaveRestoreEliminationPass.Apply(meg);
            UnsupportedEffectPruner.Apply(meg);
            PreSkinChainBuilder.Apply(meg);

            Assert.True(meg.BonePaletteRewriteChainsByVbHash.TryGetValue("11223344", out var chain));
            var pass = Assert.Single(chain!.Passes);
            Assert.True(pass.UsesRewrittenPalette);
            Assert.NotNull(pass.WrappedDriverStatements);

            var drvText = IniParser.FormatSection(new IniSectionNode("Drv", IniSectionKind.CommandList, 0, 0, pass.WrappedDriverStatements!));
            Assert.DoesNotContain("vs-t0", drvText);
            Assert.Contains("Resource_ns_KatJiggerPhysic_Config = ref Resource_ns_CharTest_CharMPConfig", drvText);
            Assert.Contains("Resource_ns_KatJiggerPhysic_Centroids = ref Resource_ns_CharTest_CharMPCentroids", drvText);
            Assert.Contains("Resource_ns_KatJiggerPhysic_HullLeg = ref Resource_ns_CharTest_CharMPHullLeg", drvText);
            Assert.Contains("Resource_ns_CharTest_CharMPConfig", pass.RequiredExtraResources);
            Assert.Contains("Resource_ns_CharTest_CharMPCentroids", pass.RequiredExtraResources);
            Assert.Contains("Resource_ns_CharTest_CharMPHullLeg", pass.RequiredExtraResources);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void BuildShapeKeyPipelines_MapsMultiRegister10TargetShapeKeysInExactRegisterAndComponentOrder()
    {
        var doc = new ParsedIniDoc(
            "ShapeKey.ini",
            "",
            "",
            [
                ("CustomShaderUpdateShapeKey", """
                    cs = ShapeKey.hlsl
                    x70 = $Big_Breast * $Mult
                    y70 = $Small_Breast * $Mult
                    z70 = $ASS * $Mult
                    w70 = $Waist_Corset * $Mult
                    x71 = $Leg_Fat * $Mult
                    y71 = $Leg_Slim * $Mult
                    z71 = $Nipple_Areola_Big * $Mult
                    w71 = $Nipple_Big * $Mult
                    x72 = $Nipple_Long * $Mult
                    y72 = $PREGNANT * $Mult
                    cs-u5 = copy ResourceBodyPos
                    cs-t50 = copy ResourceBodyPos
                    cs-t51 = copy ResourceSK1
                    cs-t52 = copy ResourceSK2
                    cs-t53 = copy ResourceSK3
                    cs-t54 = copy ResourceSK4
                    cs-t55 = copy ResourceSK5
                    cs-t56 = copy ResourceSK6
                    cs-t57 = copy ResourceSK7
                    cs-t58 = copy ResourceSK8
                    cs-t59 = copy ResourceSK9
                    cs-t60 = copy ResourceSK10
                    ResourceShapeKeyedPos = ref cs-u5
                    dispatch = 100, 1, 1
                    """)
            ]);

        var shapeShaders = new Dictionary<string, (string IniPath, string BaseDir, string Name, string Body, bool IsAnim)>(StringComparer.OrdinalIgnoreCase)
        {
            ["CustomShaderUpdateShapeKey"] = ("ShapeKey.ini", "", "CustomShaderUpdateShapeKey", doc.Sections[0].Body, false)
        };

        var pipes = HlslDx12Shim.BuildShapeKeyPipelines([doc], shapeShaders, out _);
        Assert.True(pipes.TryGetValue("ResourceShapeKeyedPos", out var pipe));
        Assert.Equal(10, pipe!.Steps.Count);
        Assert.Equal("$Big_Breast * $Mult", pipe.Steps[0].ParamExpr);
        Assert.Equal("ResourceSK1", pipe.Steps[0].ShapeResource);
        Assert.Equal("$Small_Breast * $Mult", pipe.Steps[1].ParamExpr);
        Assert.Equal("$ASS * $Mult", pipe.Steps[2].ParamExpr);
        Assert.Equal("$Waist_Corset * $Mult", pipe.Steps[3].ParamExpr);
        Assert.Equal("$Leg_Fat * $Mult", pipe.Steps[4].ParamExpr);
        Assert.Equal("$Leg_Slim * $Mult", pipe.Steps[5].ParamExpr);
        Assert.Equal("$Nipple_Areola_Big * $Mult", pipe.Steps[6].ParamExpr);
        Assert.Equal("$Nipple_Big * $Mult", pipe.Steps[7].ParamExpr);
        Assert.Equal("$Nipple_Long * $Mult", pipe.Steps[8].ParamExpr);
        Assert.Equal("$PREGNANT * $Mult", pipe.Steps[9].ParamExpr);
        Assert.Equal("ResourceSK10", pipe.Steps[9].ShapeResource);
    }

    [Fact]
    public void PortIniValidator_RecognizesSharedKmcDrawAsTransitiveDraw()
    {
        var tmpFile = Path.Combine(Path.GetTempPath(), "pb-kmc-val-" + Guid.NewGuid().ToString("N") + ".ini");
        try
        {
            File.WriteAllText(
                tmpFile,
                """
                [TextureOverride_Body_BodyA_1Draw]
                hash = 36ed097e
                handling = skip
                vb1 = Resource_Face_Texcoord
                ib = Resource_Face_Index
                $\PB\kmc_count = 7656
                $\PB\kmc_start = 0
                run = CommandList\PB\KMCDraw

                [Resource_Face_Texcoord]
                type = Buffer
                stride = 48

                [Resource_Face_Index]
                type = Buffer
                format = DXGI_FORMAT_R16_UINT
                """,
                new UTF8Encoding(false));

            var findings = ProjectBunny.Core.Services.PortIniValidator.Validate(tmpFile);
            Assert.DoesNotContain(findings, f => f.Code == "v3-skip-missing-draw");
        }
        finally
        {
            if (File.Exists(tmpFile)) File.Delete(tmpFile);
        }
    }
}
