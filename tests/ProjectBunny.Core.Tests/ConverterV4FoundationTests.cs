using System.Text;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Reflection;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class ConverterV4FoundationTests
{
    [Fact]
    public void IniParser_HandlesWild3dMigotoDialects_AndPreservesRoundTripIsomorphism()
    {
        const string wildIni = """
            namespace = Author\MyMod
            :author_colon_comment_typo

            [Constants]
            global persist $Body = 0
            global $active = 0

            [KeySwap]
            condition = ($active == 1 && ps-t3->width > 0) || $\PB\ttl_enabled == 1
            key = ;
            type = cycle
            $Body = 0,1

            [TextureOverrideBody]
            hash = 484dc6ff
            Hands----------------------------------------------------------------
            '
            elif $Body == 0
                Resource\ZZMI\Diffuse = ref ResourceBodyDiff unless_null
                drawindexed = 1200, 0, 0
            else if ($Body == 1)
                drawindexed = auto
            endif
            endif
            drawindexed = , , 0

            [ShaderRegex001.Pattern]
            dcl_resource_texture2d (float,float,float,float) t[0-9]+
            sample_indexable\(texture2d\)\(float,float,float,float\) r0\.xyzw, v1\.xyxx, t3\.xyzw, s0
            """;

        var doc1 = IniParser.Parse(wildIni, "Mod/wild.ini");
        Assert.Equal(@"Author\MyMod", doc1.DeclaredNamespace);
        Assert.Equal(4, doc1.Sections.Count);
        Assert.DoesNotContain(doc1.Diagnostics, d => d.Code == "AST_UNKNOWN_STATEMENT");
        Assert.Contains(doc1.Diagnostics, d => d.Code == "AST_ORPHAN_ELIF_PROMOTED");
        Assert.Contains(doc1.Diagnostics, d => d.Code == "AST_EXTRA_ENDIF_DROPPED");
        Assert.Contains(doc1.Diagnostics, d => d.Code == "AST_MALFORMED_EMPTY_DRAW_DROPPED");
        Assert.Contains(doc1.Diagnostics, d => d.Code == "AST_UNCOMMENTED_DECORATOR_SKIPPED");

        var keySec = Assert.Single(doc1.Sections, s => s.Name == "KeySwap");
        var keyAssign = Assert.Single(keySec.Statements.OfType<IniAssignmentStmt>(), a => a.LeftTarget == "key");
        Assert.Equal(";", keyAssign.RightRawValue);

        var regexSec = Assert.Single(doc1.Sections, s => s.Name == "ShaderRegex001.Pattern");
        Assert.Equal(IniSectionKind.ShaderRegexPattern, regexSec.Kind);
        Assert.Contains("t[0-9]+", regexSec.RawPayloadBody);

        var formatted = IniParser.FormatDocument(doc1);
        var doc2 = IniParser.Parse(formatted, "Mod/wild.ini");
        Assert.True(V4CorpusAuditService.VerifyAstStructuralEquivalence(doc1, doc2, out var mismatch), mismatch);
    }

    [Fact]
    public void NamespaceResolver_ResolvesCrossFileQualifiedSymbols_WithoutTouchingExternalLibrariesOrFilePaths()
    {
        var docRoster = IniParser.Parse("""
            namespace = NightVine\Roster
            [Constants]
            global $smallSeen = 0
            [ResourceLut]
            filename = res\NightVine\Lut.dds
            [CommandListMark]
            $smallSeen = 1
            """, "b.ini");

        var docMain = IniParser.Parse("""
            namespace = NightVine\Main
            [Constants]
            global $menu = 0
            [Present]
            if $\NightVine\Roster\smallSeen == 1 && $\TTL\enabled == 1
                ps-t10 = ref Resource\NightVine\Roster\Lut
                Resource\ZZMI\Diffuse = ref ResourceLocalDiff
                run = CommandList\NightVine\Roster\Mark
                run = CommandList\TTL\Draw
            endif
            [ResourceLocalDiff]
            filename = tex\diff.dds
            """, "a.ini");

        var res = NamespaceResolver.ResolveAndFlatten([docRoster, docMain]);
        Assert.Contains("TTL", res.ExternalNamespaceReferences);
        Assert.Contains("ZZMI", res.ExternalNamespaceReferences);

        var formattedMain = IniParser.FormatDocument(res.FlattenedDocuments[1]);
        Assert.DoesNotContain("namespace =", formattedMain);
        Assert.Contains("$ns_NightVine_Roster_smallSeen == 1", formattedMain);
        Assert.Contains("Resource_ns_NightVine_Roster_Lut", formattedMain);
        Assert.Contains("CommandList_ns_NightVine_Roster_Mark", formattedMain);
        Assert.Contains("Resource_ns_NightVine_Main_LocalDiff", formattedMain);
        Assert.Contains(@"$\TTL\enabled == 1", formattedMain);
        Assert.Contains(@"Resource\ZZMI\Diffuse", formattedMain);
        Assert.Contains(@"CommandList\TTL\Draw", formattedMain);

        var formattedRoster = IniParser.FormatDocument(res.FlattenedDocuments[0]);
        Assert.Contains(@"filename = res\NightVine\Lut.dds", formattedRoster);
    }

    [Fact]
    public void HlslSemanticClassifier_ClassifiesObfuscatedShadersStrictlyByBytecodeReflection()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "pb-v4-refl-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            File.WriteAllText(Path.Combine(tmpDir, "s001.hlsl"), """
                Texture2D<float4> tA : register(t100);
                Texture1D<float4> tP : register(t120);
                struct V2P { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
                #ifdef VERTEX_SHADER
                void main(uint id : SV_VertexID, out V2P o) {
                    float2 uv = float2((id << 1) & 2, id & 2);
                    o.pos = float4(uv * 2.0 - 1.0 + tP.Load(int2(87, 0)).xy * 0.001, 0, 1);
                    o.uv = uv;
                }
                #endif
                #ifdef PIXEL_SHADER
                void main(V2P i, out float4 o : SV_Target0) {
                    o = tA.Load(int3(int2(i.uv * 64), 0));
                }
                #endif
                """, new UTF8Encoding(false));

            File.WriteAllText(Path.Combine(tmpDir, "s002.hlsl"), """
                Buffer<uint> b0 : register(t0);
                Buffer<float> b1 : register(t1);
                Texture1D<float4> bP : register(t120);
                RWBuffer<uint> uOut : register(u0);
                [numthreads(64, 1, 1)]
                void main(uint3 dtid : SV_DispatchThreadID) {
                    uint idx = dtid.x;
                    float w = bP.Load(int2(91, 0)).x;
                    uOut[idx] = asuint(asfloat(b0[idx]) + b1[idx] * w);
                }
                """, new UTF8Encoding(false));

            File.WriteAllText(Path.Combine(tmpDir, "s003.hlsl"), """
                Texture2D<float4> tex0 : register(t10);
                Buffer<uint> lut0 : register(t30);
                Texture1D<float4> ini : register(t120);
                struct PSOut {
                    float4 rt0 : SV_Target0;
                    float4 rt1 : SV_Target1;
                    float4 rt2 : SV_Target2;
                    float4 rt3 : SV_Target3;
                    float4 rt4 : SV_Target4;
                };
                PSOut main(float4 pos : SV_Position) {
                    PSOut o;
                    uint flag = lut0.Load(int(pos.x) & 15);
                    float4 c = tex0.Load(int3(int2(pos.xy) & 63, 0)) * (flag > 0 ? ini.Load(int2(10, 0)).x : 1.0);
                    o.rt0 = c; o.rt1 = c; o.rt2 = c; o.rt3 = c; o.rt4 = c;
                    return o;
                }
                """, new UTF8Encoding(false));

            File.WriteAllText(Path.Combine(tmpDir, "s004.hlsl"), """
                cbuffer GameCam : register(b0) { float4x4 vp; };
                RWStructuredBuffer<float4> u0 : register(u0);
                [numthreads(1, 1, 1)]
                void main(uint3 id : SV_DispatchThreadID) {
                    u0[id.x] = vp[0];
                }
                """, new UTF8Encoding(false));

            const string ini = """
                [CustomShader001]
                cs = s002.hlsl
                dispatch = 100, 1, 1

                [CustomShader002]
                vs = s001.hlsl
                ps = s001.hlsl
                o0 = set_viewport bb
                Draw = 4, 0

                [CustomShader028]
                vs = s001.hlsl
                ps = s003.hlsl
                o0 = set_viewport Resource101
                o1 = Resource102
                o2 = Resource103
                o3 = Resource104
                o4 = Resource105
                Draw = 4, 0

                [CustomShader033]
                cs = s004.hlsl
                dispatch = 1, 1, 1
                """;
            File.WriteAllText(Path.Combine(tmpDir, "a.ini"), ini, new UTF8Encoding(false));

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: true);
            var doc = IniParser.Parse(ini, "a.ini");
            var cache = new Dictionary<(string, HlslStageKind), HlslStageReflection>();

            var c1 = HlslSemanticClassifier.TryClassifySection(vfs, doc, doc.Sections[0], cache)!;
            Assert.Equal(HlslSemanticCategory.VertexMorphCompute, c1.Category);
            Assert.True(c1.ReadsIniParamsSlot120);
            Assert.True(c1.Sm6CompileSucceeded, c1.Sm6CompileError);
            Assert.True(c1.Sm6SignedDxil);

            var c2 = HlslSemanticClassifier.TryClassifySection(vfs, doc, doc.Sections[1], cache)!;
            Assert.Equal(HlslSemanticCategory.UiOverlay2D, c2.Category);
            Assert.True(c2.Sm6CompileSucceeded, c2.Sm6CompileError);
            Assert.True(c2.Sm6SignedDxil);

            var c28 = HlslSemanticClassifier.TryClassifySection(vfs, doc, doc.Sections[2], cache)!;
            Assert.Equal(HlslSemanticCategory.SelfContainedOffscreenBake, c28.Category);
            Assert.Contains("5 SV_Target", c28.Reason);
            Assert.True(c28.Sm6CompileSucceeded, c28.Sm6CompileError);
            Assert.True(c28.Sm6SignedDxil);

            var c33 = HlslSemanticClassifier.TryClassifySection(vfs, doc, doc.Sections[3], cache)!;
            Assert.Equal(HlslSemanticCategory.GameCbCoupledEffect, c33.Category);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DxcSm6AndTaintClassifier_HandlesFxSamplerBlocksIncludes_AndTaintsCapturedGameBonePalette()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "pb-v4-dxc-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            File.WriteAllText(Path.Combine(tmpDir, "inc_common.hlsl"), """
                SamplerState LegacyLinearSampler
                {
                    Filter = MIN_MAG_MIP_LINEAR;
                    AddressU = Clamp;
                    AddressV = Clamp;
                };
                """, new UTF8Encoding(false));

            File.WriteAllText(Path.Combine(tmpDir, "bake_fx.hlsl"), """
                #include "inc_common.hlsl"
                Texture2D<float4> srcTex : register(t0);
                RWTexture2D<float4> dstTex : register(u0);
                [numthreads(8, 8, 1)]
                void main(uint3 id : SV_DispatchThreadID) {
                    dstTex[id.xy] = srcTex.SampleLevel(LegacyLinearSampler, float2(id.xy) / 64.0, 0);
                }
                """, new UTF8Encoding(false));

            File.WriteAllText(Path.Combine(tmpDir, "jiggle_bones.hlsl"), """
                struct BoneMat { float4 r0; float4 r1; float4 r2; };
                StructuredBuffer<BoneMat> OrigBones : register(t0);
                RWStructuredBuffer<BoneMat> OutBones : register(u0);
                RWStructuredBuffer<float4> SpringState : register(u1);
                [numthreads(64, 1, 1)]
                void main(uint3 id : SV_DispatchThreadID) {
                    OutBones[id.x] = OrigBones[id.x];
                    SpringState[id.x] = OrigBones[id.x].r0;
                }
                """, new UTF8Encoding(false));

            const string ini = """
                [TextureOverrideBody]
                hash = 12345678
                ResourceOrigBones = copy vs-t0
                run = CustomShaderJiggle
                vs-t0 = ref ResourceOutBones

                [CustomShaderBake]
                ResourceBak0 = ref ps-t0
                cs = bake_fx.hlsl
                cs-t0 = ResourceBaseTex
                cs-u0 = ResourceBakedTex
                dispatch = 8, 8, 1
                ResourceBakedAlias = ref cs-u0
                post ps-t0 = ref ResourceBak0

                [CustomShaderJiggle]
                cs = jiggle_bones.hlsl
                cs-t0 = ResourceOrigBones
                cs-u0 = ResourceOutBones
                cs-u1 = ResourceSpringState
                dispatch = 4, 1, 1
                """;
            File.WriteAllText(Path.Combine(tmpDir, "mod.ini"), ini, new UTF8Encoding(false));

            var rec = V4CorpusAuditService.AuditSinglePackage(tmpDir);
            Assert.True(rec.OpenSucceeded, rec.OpenError);
            Assert.Equal(2, rec.ClassifiedShaders.Count);

            var bake = Assert.Single(rec.ClassifiedShaders, s => s.SectionName == "CustomShaderBake");
            Assert.Equal(HlslSemanticCategory.SelfContainedOffscreenBake, bake.Category);
            Assert.True(bake.Sm6Checked);
            Assert.True(bake.Sm6CompileSucceeded, bake.Sm6CompileError);
            Assert.True(bake.Sm6SignedDxil);

            var jiggle = Assert.Single(rec.ClassifiedShaders, s => s.SectionName == "CustomShaderJiggle");
            Assert.Equal(HlslSemanticCategory.BonePaletteRewriteCompute, jiggle.Category);
            Assert.True(jiggle.Sm6CompileSucceeded, jiggle.Sm6CompileError);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void HlslClassifier_UiOverlay2D_NotPrunedByHighSlotInteropOrCallerTaint()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "pb-v4-ui-taint-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            File.WriteAllText(Path.Combine(tmpDir, "menu_ui.hlsl"), """
                Texture1D<float4> IniParams : register(t120);
                Texture2D<float4> tex : register(t100);
                struct vs2ps { float4 pos : SV_Position0; float2 uv : TEXCOORD1; };
                #ifdef VERTEX_SHADER
                void main(out vs2ps output, uint vertex : SV_VertexID) {
                    output.pos = float4(0, 0, 0, 1);
                    output.uv = float2(0, 0);
                }
                #endif
                #ifdef PIXEL_SHADER
                void main(vs2ps input, out float4 result : SV_Target0) {
                    result = tex.Load(int3(0, 0, 0)) + IniParams.Load(int2(0, 0));
                }
                #endif
                """, new UTF8Encoding(false));

            const string ini = """
                [CommandListRosterHost]
                Resource\Roster\MediumPanel = ref ps-t80
                Resource\Roster\MediumControls = ref ps-t81

                [CommandListMenuMain]
                ResourceBackup100 = reference ps-t100
                ps-t100 = ref ResourceStaticMenu
                run = CustomShaderMenu
                ps-t100 = ResourceBackup100

                [CommandListMenuInterop]
                ps-t100 = ref Resource\Roster\MediumControls
                run = CustomShaderMenu

                [CustomShaderMenu]
                vs = menu_ui.hlsl
                ps = menu_ui.hlsl
                o0 = set_viewport bb
                topology = triangle_strip
                draw = 4, 0
                """;
            File.WriteAllText(Path.Combine(tmpDir, "mod.ini"), ini, new UTF8Encoding(false));

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: true);
            var doc = IniParser.Parse(ini, "mod.ini");
            var flow = HlslSemanticClassifier.CollectPackageFlowContext([doc]);

            Assert.DoesNotContain("ResourceBackup100", flow.TaintedGameResources);
            Assert.DoesNotContain(@"Resource\Roster\MediumPanel", flow.TaintedGameResources);
            Assert.DoesNotContain(@"Resource\Roster\MediumControls", flow.TaintedGameResources);
            Assert.DoesNotContain("CustomShaderMenu", flow.CallerTaintedCustomShaders);

            var sec = doc.Sections.Single(s => s.Name == "CustomShaderMenu");
            var info = HlslSemanticClassifier.TryClassifySection(vfs, doc, sec, verifySm6WithDxc: false, flowContext: flow);
            Assert.NotNull(info);
            Assert.Equal(HlslSemanticCategory.UiOverlay2D, info!.Category);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }
}
