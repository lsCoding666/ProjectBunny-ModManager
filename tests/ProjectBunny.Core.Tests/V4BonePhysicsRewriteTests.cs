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
}
