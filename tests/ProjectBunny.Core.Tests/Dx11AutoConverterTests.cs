using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class Dx11AutoConverterTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly CharacterProfileService _profileSvc;
    private readonly Dx11AutoConverterService _converter;

    public Dx11AutoConverterTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "pbmm-autoconvert-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        _profileSvc = new CharacterProfileService(userProfilesDirectory: Path.Combine(_tempRoot, "user-profiles"));
        _converter = new Dx11AutoConverterService(_profileSvc);
    }

    [Fact]
    public void Convert_StandardZzmiMod_ProducesValidV3PackagePassingDiagnoseAndInstall()
    {
        var ini = """
        [Constants]
        global $activeMiyabi
        global persist $Hair = 0

        [Present]
        post $activeMiyabi = 0

        [KeyHair]
        condition = $activeMiyabi == 1
        key = ]
        type = cycle
        $Hair = 0,1

        [TextureOverrideMiyabiHairBlend]
        hash = 8b2eeb77
        handling = skip
        $activeMiyabi = 1
        if DRAW_TYPE == 2 || DRAW_TYPE == 4
            vb1 = ResourceMiyabiHairTexcoord
            vb2 = ResourceMiyabiHairBlend
            checktextureoverride = ib
        elif DRAW_TYPE == 1
            vb0 = ResourceMiyabiHairPosition
            vb2 = ResourceMiyabiHairBlend
            Draw = 10, 0
        endif

        [TextureOverrideMiyabiHairTexcoord]
        hash = b6530b86
        vb1 = ResourceMiyabiHairTexcoord

        [TextureOverrideMiyabiHairA]
        hash = 4faabaac
        match_first_index = 0
        match_index_count = 15132
        handling = skip
        ib = ResourceMiyabiHairAIB
        Resource\ZZMI\Diffuse = ref ResourceHairDiffuse
        Resource\ZZMI\NormalMap = ref ResourceHairNormal
        run = CommandList\ZZMI\SetTextures
        if $Hair == 0
            drawindexed = 6, 0, 0
        else
            drawindexed = 6, 6, 0
        endif

        [ResourceMiyabiHairPosition]
        type = Buffer
        stride = 40
        filename = HairPosition.buf

        [ResourceMiyabiHairBlend]
        type = Buffer
        stride = 32
        filename = HairBlend.buf

        [ResourceMiyabiHairTexcoord]
        type = Buffer
        stride = 20
        filename = HairTexcoord.buf

        [ResourceMiyabiHairAIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = HairA.ib

        [ResourceHairDiffuse]
        filename = hair_diff.dds

        [ResourceHairNormal]
        filename = hair_norm.dds
        """;

        var dx11Zip = Path.Combine(_tempRoot, "miyabi-dx11.zip");
        using (var z = ZipFile.Open(dx11Zip, ZipArchiveMode.Create))
        {
            AddText(z, "MiyabiMod/Miyabi.ini", ini);
            AddBytes(z, "MiyabiMod/HairPosition.buf", new byte[10 * 40]);
            AddBytes(z, "MiyabiMod/HairBlend.buf", new byte[10 * 32]);
            AddBytes(z, "MiyabiMod/HairTexcoord.buf", new byte[10 * 20]);
            AddBytes(z, "MiyabiMod/HairA.ib", MakeUint32Ib([0, 1, 2, 3, 4, 5, 2, 3, 4, 5, 6, 7]));
            AddText(z, "MiyabiMod/hair_diff.dds", "DDS ");
            AddText(z, "MiyabiMod/hair_norm.dds", "DDS ");
        }

        var preflight = _converter.AnalyzePreflight(dx11Zip);
        Assert.Equal(AutoConvertReadiness.Ready, preflight.Readiness);
        Assert.Equal("hoshimi-miyabi", preflight.MatchedSkin?.CharacterId);
        Assert.Equal("default", preflight.MatchedSkin?.SkinId);

        var outZip = Path.Combine(_tempRoot, "miyabi-dx12-v3.zip");
        var res = _converter.ConvertToDx12Zip(dx11Zip, outZip, new AutoConvertOptions(ModName: "Miyabi Test"));
        Assert.True(res.Success, res.Message);
        Assert.NotNull(res.Diagnostics);
        Assert.Equal(0, res.Diagnostics!.ErrorCount);

        // Verify generated ZIP can be directly installed by Dx12ModService!
        var gameDir = CreateStubGameDir();
        var modSvc = new Dx12ModService(characterCatalogPath: Path.Combine(_tempRoot, "no-cat.json"), profileService: _profileSvc);
        var installRes = modSvc.InstallZip(gameDir, outZip, enableAfterInstall: true);
        Assert.True(installRes.Success, installRes.Message);

        var installedMod = Assert.Single(modSvc.ListMods(gameDir));
        Assert.True(installedMod.IsV3PreSkin);
        Assert.Equal("default", installedMod.SkinId);

        var portIni = File.ReadAllText(Path.Combine(gameDir, installedMod.IncludePath));
        Assert.DoesNotContain("[ShaderRegex_ArmDrawChain]", portIni);
        Assert.Contains(@"Resource\PB\Diffuse = ref ResourceHairDiffuse", portIni);
        Assert.Contains(@"Resource\PB\NormalMap = ref ResourceHairNormal", portIni);
        Assert.Contains(@"run = CommandList\PB\SetTextures", portIni);
        Assert.Contains("$activeMiyabi = 1", portIni);
        Assert.Contains(@"shaders\generic_lbs_skin_dx12.cso", portIni);
        Assert.DoesNotContain(@"CommandList\ZZMI\SetTextures", portIni);

        var pbCoreIni = File.ReadAllText(Path.Combine(gameDir, Dx12ModService.CoreIniRelativePath));
        Assert.Contains("CheckTextureOverride = ib", pbCoreIni);
        Assert.Contains("alias_scope = draw", pbCoreIni);
        Assert.Contains("[CommandListSetTextures]", pbCoreIni);
    }

    [Fact]
    public void Convert_ObfuscatedBelleStyleAndOneBoneEldreda_WorkEndToEnd()
    {
        // 1. Obfuscated Belle mod (no match_index_count, non-HLSL CustomShader blend)
        var belleIni = """
        [Constants]
        global $active
        global persist $j = 0
        [Present]
        post $active = 0
        [TextureOverride3e]
        hash = 987395ef
        handling = skip
        vb2 = Resource2b
        if DRAW_TYPE == 1
        vb0 = Resource2c
        draw = 8, 0
        endif
        $active = 1
        [TextureOverride3f]
        hash = 3e19f179
        vb1 = Resource2d
        [TextureOverride3h]
        hash = feb1c4cd
        match_first_index = 0
        handling = skip
        ib = Resource2e
        Resource\ZZMI\Diffuse = ref Resource2n
        run = CommandList\ZZMI\SetTextures
        drawindexed = 6, 0, 0
        run = CustomShader3i
        [CustomShader3i]
        blend = ADD BLEND_FACTOR INV_BLEND_FACTOR
        drawindexed = 3, 6, 0
        [Resource2c]
        type = Buffer
        stride = 40
        filename = p.buf
        [Resource2b]
        type = Buffer
        stride = 32
        filename = b.buf
        [Resource2d]
        type = Buffer
        stride = 20
        filename = t.buf
        [Resource2e]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = i.ib
        [Resource2n]
        filename = d.dds
        """;

        var belleZip = Path.Combine(_tempRoot, "belle-obf.zip");
        using (var z = ZipFile.Open(belleZip, ZipArchiveMode.Create))
        {
            AddText(z, "Belle/BelleCOS.ini", belleIni);
            AddBytes(z, "Belle/p.buf", new byte[8 * 40]);
            AddBytes(z, "Belle/b.buf", new byte[8 * 32]);
            AddBytes(z, "Belle/t.buf", new byte[8 * 20]);
            AddBytes(z, "Belle/i.ib", MakeUint32Ib([0, 1, 2, 3, 4, 5, 1, 2, 3]));
            AddText(z, "Belle/d.dds", "DDS ");
        }

        var belleOut = Path.Combine(_tempRoot, "belle-v3.zip");
        var belleRes = _converter.ConvertToDx12Zip(belleZip, belleOut);
        Assert.True(belleRes.Success, belleRes.Message);
        Assert.Equal("belle", belleRes.MatchedSkin?.CharacterId);
        Assert.Equal(0, belleRes.Diagnostics!.ErrorCount);

        // 2. Eldreda 1-bone Horns (stride = 4 -> generic_1bone_skin_dx12.cso)
        var eldIni = """
        [TextureOverride_VB_4b55e749_4b55e749_Position]
        hash = d466f803
        vb0 = Resource4b55e749Position
        vb2 = Resource4b55e749Blend
        [TextureOverride_VB_4b55e749_4b55e749_Texcoord]
        hash = 9cdc818e
        vb1 = Resource4b55e749Texcoord
        [TextureOverride_LOD0.4b55e749_4908_0]
        hash = 4b55e749
        match_first_index = 0
        ib = Resource_LOD0.4b55e749_4908_0_Index
        drawindexed = 3, 0, 0
        [Resource4b55e749Position]
        type = Buffer
        stride = 40
        filename = hp.buf
        [Resource4b55e749Blend]
        type = Buffer
        stride = 4
        filename = hb.buf
        [Resource4b55e749Texcoord]
        type = Buffer
        stride = 20
        filename = ht.buf
        [Resource_LOD0.4b55e749_4908_0_Index]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = hi.ib
        """;

        var eldZip = Path.Combine(_tempRoot, "eld-1bone.zip");
        using (var z = ZipFile.Open(eldZip, ZipArchiveMode.Create))
        {
            AddText(z, "Eld/eld.ini", eldIni);
            AddBytes(z, "Eld/hp.buf", new byte[6 * 40]);
            AddBytes(z, "Eld/hb.buf", new byte[6 * 4]);
            AddBytes(z, "Eld/ht.buf", new byte[6 * 20]);
            AddBytes(z, "Eld/hi.ib", MakeUint32Ib([0, 1, 2]));
        }

        var eldOut = Path.Combine(_tempRoot, "eld-1bone-v3.zip");
        var eldRes = _converter.ConvertToDx12Zip(eldZip, eldOut);
        Assert.True(eldRes.Success, eldRes.Message);
        using (var outArchive = ZipFile.OpenRead(eldOut))
        {
            Assert.Contains(outArchive.Entries, e => e.FullName.EndsWith("generic_1bone_skin_dx12.cso", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void Preflight_BlocksCustomHlslShaderAndUnmatchedSkin()
    {
        var hlslIni = """
        [CustomShaderSkirt]
        cs = skirt.hlsl
        dispatch = 1, 1, 1
        [TextureOverrideRemielleBodyA]
        hash = 28e05a59
        match_first_index = 0
        match_index_count = 59094
        """;

        var zipPath = Path.Combine(_tempRoot, "hlsl-mod.zip");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddText(z, "Mod/mod.ini", hlslIni);
        }

        var preflight = _converter.AnalyzePreflight(zipPath);
        Assert.Equal(AutoConvertReadiness.NeedsManualOrAi, preflight.Readiness);
        Assert.True(preflight.HasCustomHlslShader);
        Assert.Contains(preflight.BlockingReasons, r => r.Contains("HLSL", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ConvertToDx12Zip_PropagatesCustomVbFlagsAndSkipsMissingNormalMapResources()
    {
        var dx11Ini = """
        [Constants]
        global $active = 0
        global $face_on = 0
        [Present]
        post $active = 0
        post $face_on = 0
        [TextureOverrideRemielleBodyPosition]
        hash = 58dc44f8
        vb0 = ResourceBodyPos
        vb2 = ResourceBodyBlend
        $active = 1
        $face_on = 1
        [TextureOverrideRemielleBodyTexcoord]
        hash = 11223344
        vb1 = ResourceBodyTex
        [TextureOverrideRemielleBodyA]
        hash = 28e05a59
        match_first_index = 0
        match_index_count = 59094
        if $face_on == 1
            ib = ResourceBodyIB
            Resource\ZZMI\Diffuse = ref ResourceBodyDiffuse
            Resource\ZZMI\NormalMap = ref ResourceBodyMissingNormalMap
            run = CommandList\ZZMI\SetTextures
            drawindexed = 6, 0, 0
        endif
        [ResourceBodyPos]
        type = Buffer
        stride = 40
        filename = p.buf
        [ResourceBodyBlend]
        type = Buffer
        stride = 32
        filename = b.buf
        [ResourceBodyTex]
        type = Buffer
        stride = 20
        filename = t.buf
        [ResourceBodyIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = i.ib
        [ResourceBodyDiffuse]
        filename = d.dds
        """;

        var zipPath = Path.Combine(_tempRoot, "custom-flag.zip");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddText(z, "Mod/mod.ini", dx11Ini);
            AddBytes(z, "Mod/p.buf", new byte[6 * 40]);
            AddBytes(z, "Mod/b.buf", new byte[6 * 32]);
            AddBytes(z, "Mod/t.buf", new byte[6 * 20]);
            AddBytes(z, "Mod/i.ib", MakeUint32Ib([0, 1, 2, 3, 4, 5]));
            AddText(z, "Mod/d.dds", "DDS ");
        }

        var outZip = Path.Combine(_tempRoot, "custom-flag-v3.zip");
        var res = _converter.ConvertToDx12Zip(zipPath, outZip);
        Assert.True(res.Success, res.Message);

        using var outArchive = ZipFile.OpenRead(outZip);
        var portEntry = outArchive.Entries.Single(e => e.FullName.EndsWith("port_v2.ini", StringComparison.OrdinalIgnoreCase));
        using var sr = new StreamReader(portEntry.Open());
        var portIni = sr.ReadToEnd();

        Assert.Contains("$face_on = 1", portIni);
        Assert.Contains("$active = 1", portIni);
        Assert.Contains("type = StructuredBuffer", portIni);
        Assert.Contains("type = RWStructuredBuffer", portIni);
        Assert.Contains("match_indexed_draw = 1", portIni);
        Assert.Contains("vb2 = Resource_", portIni);
        Assert.DoesNotContain("vb0 = ref ", portIni);
        Assert.Contains(@"Resource\PB\Diffuse = ref ResourceBodyDiffuse", portIni);
        Assert.Contains(@"run = CommandList\PB\SetTextures", portIni);
        Assert.DoesNotContain("ResourceBodyMissingNormalMap", portIni);
    }

    [Fact]
    public void ConvertToDx12Zip_TranslatesStandardShapeKeyAndAnimShadersIntoDx12PreSkinPipeline()
    {
        var shapesHlsl = """
        struct VertexAttributes { float3 position; float3 normal; float4 tangent; };
        RWStructuredBuffer<VertexAttributes> rw_buffer : register(u5);
        StructuredBuffer<VertexAttributes> base : register(t50);
        StructuredBuffer<VertexAttributes> shapekey : register(t51);
        Texture1D<float4> IniParams : register(t120);
        #define key IniParams[88].x
        [numthreads(1, 1, 1)]
        void main(uint3 threadID : SV_DispatchThreadID) {
            uint i = threadID.x;
            rw_buffer[i].position += (shapekey[i].position - base[i].position) * key;
        }
        """;

        var animHlsl = """
        struct VertexAttributes { float3 position; float3 normal; float4 tangent; };
        RWStructuredBuffer<VertexAttributes> rw_buffer : register(u5);
        StructuredBuffer<VertexAttributes> base : register(t50);
        StructuredBuffer<VertexAttributes> shapekey : register(t51);
        Texture1D<float4> IniParams : register(t120);
        #define FREQ IniParams[88].x
        [numthreads(1, 1, 1)]
        void main(uint3 threadID : SV_DispatchThreadID) {
            uint i = threadID.x;
            rw_buffer[i].position += (shapekey[i].position - base[i].position) * (0.5*(sin(FREQ*30)+1));
        }
        """;

        var dx11Ini = """
        [Constants]
        global $active = 0
        global persist $Slider = 0.5
        global persist $anim_play = 1
        global persist $AnimSpeed = 0.35
        global $AnimFreq = 0
        global $dt = 0
        global $ts = 0
        [Present]
        $dt = time - $ts
        ResourceBodyPos = copy_desc ResourceBodyPos.B
        run = CustomShaderComputeShapes
        $ts = time
        post $active = 0
        [CustomShaderComputeShapes]
        x88 = $Slider
        cs-t50 = copy ResourceBodyPos.B
        cs-t51 = copy ResourceBodyPos.Key1
        cs = ./res/Shapes.hlsl
        cs-u5 = copy ResourceBodyPos.B
        ResourceBodyPos = ref cs-u5
        Dispatch = 128, 1, 1
        if $anim_play == 1
          run = CustomShaderComputeAnim
        endif
        [CustomShaderComputeAnim]
        $AnimFreq = $AnimFreq + $AnimSpeed * $dt
        x88 = $AnimFreq
        cs-t50 = copy ResourceBodyPos.B
        cs-t51 = copy ResourceBodyPos.Anim1
        cs = ./res/anim.hlsl
        Dispatch = 128, 1, 1
        [TextureOverrideBodyBlend]
        hash = 58dc44f8
        $active = 1
        vb0 = ResourceBodyPos
        vb2 = ResourceBodyBlend
        [TextureOverrideBodyTexcoord]
        hash = 11223344
        vb1 = ResourceBodyTex
        [TextureOverrideBodyA]
        hash = 28e05a59
        match_first_index = 0
        match_index_count = 59094
        ib = ResourceBodyIB
        Resource\ZZMI\Diffuse = ref ResourceBodyDiff
        Resource\ZZMI\StockingMap = ref ResourceBodyStocking
        run = CommandList\ZZMI\SetTextures
        drawindexed = 6, 0, 0
        [ResourceBodyPos]
        [ResourceBodyPos.B]
        type = Buffer
        stride = 40
        filename = p.buf
        [ResourceBodyPos.Key1]
        type = Buffer
        stride = 40
        filename = k1.buf
        [ResourceBodyPos.Anim1]
        type = Buffer
        stride = 40
        filename = a1.buf
        [ResourceBodyBlend]
        type = Buffer
        stride = 32
        filename = b.buf
        [ResourceBodyTex]
        type = Buffer
        stride = 20
        filename = t.buf
        [ResourceBodyIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = i.ib
        [ResourceBodyDiff]
        filename = d.dds
        """;

        var zipPath = Path.Combine(_tempRoot, "shapekey-mod.zip");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddText(z, "Mod/mod.ini", dx11Ini);
            AddText(z, "Mod/res/Shapes.hlsl", shapesHlsl);
            AddText(z, "Mod/res/anim.hlsl", animHlsl);
            AddBytes(z, "Mod/p.buf", new byte[128 * 40]);
            AddBytes(z, "Mod/k1.buf", new byte[128 * 40]);
            AddBytes(z, "Mod/a1.buf", new byte[128 * 40]);
            AddBytes(z, "Mod/b.buf", new byte[128 * 32]);
            AddBytes(z, "Mod/t.buf", new byte[128 * 20]);
            AddBytes(z, "Mod/i.ib", MakeUint32Ib([0, 1, 2, 3, 4, 5]));
            AddText(z, "Mod/d.dds", "DDS ");
        }

        var preflight = _converter.AnalyzePreflight(zipPath);
        Assert.NotEqual(AutoConvertReadiness.NeedsManualOrAi, preflight.Readiness);
        Assert.False(preflight.HasCustomHlslShader);

        var outZip = Path.Combine(_tempRoot, "shapekey-v3.zip");
        var res = _converter.ConvertToDx12Zip(zipPath, outZip);
        Assert.True(res.Success, res.Message);
        Assert.Equal(0, res.Diagnostics!.ErrorCount);

        using var outArchive = ZipFile.OpenRead(outZip);
        Assert.Contains(outArchive.Entries, e => e.FullName.EndsWith("generic_shapekey_init_dx12.cso", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(outArchive.Entries, e => e.FullName.EndsWith("generic_shapekey_add_dx12.cso", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(outArchive.Entries, e => e.FullName.EndsWith("generic_shapekey_anim_dx12.cso", StringComparison.OrdinalIgnoreCase));

        var portEntry = outArchive.Entries.Single(e => e.FullName.EndsWith("port_v2.ini", StringComparison.OrdinalIgnoreCase));
        using var sr = new StreamReader(portEntry.Open());
        var portIni = sr.ReadToEnd();
        Assert.Contains("Resource_Body_MorphPos", portIni);
        Assert.Contains("cs-t0 = Resource_Body_MorphPos", portIni);
        Assert.Contains("generic_shapekey_init_dx12.cso", portIni);
        Assert.Contains("generic_shapekey_add_dx12.cso", portIni);
        Assert.Contains("generic_shapekey_anim_dx12.cso", portIni);
        Assert.Contains("x88 = $Slider", portIni);
        Assert.Contains("$pb_Body_morph_init", portIni);
        Assert.Contains("$pb_Body_prev_1", portIni);
        Assert.Contains("$AnimFreq = $AnimFreq + $AnimSpeed * $dt", portIni);
        Assert.Contains("[ShaderOverride_PS_CharOutline]", portIni);
        Assert.Contains(@"run = CommandList\PB\SetTextures", portIni);
        Assert.DoesNotContain("CustomShaderComputeShapes", portIni);
        Assert.DoesNotContain("copy_desc", portIni);
        Assert.DoesNotContain(@"Resource\ZZMI\", portIni);
    }

    [Fact]
    public void ConvertToDx12Zip_TranslatesInteractive2dMenuAndStripsRabbitFxAndExternalHelpCalls()
    {
        var draw2dHlsl = """
        Texture1D<float4> IniParams : register(t120);
        Texture2D<float4> Tex : register(t100);
        float4 main() : SV_Target0 { return float4(1,1,1,1); }
        """;

        var dx11Ini = """
        [Constants]
        global $active = 0
        global $menu = 0
        global $creditinfo = 0
        global persist $ToggleHat = 1
        [KeyMenu]
        condition = $active == 1
        key = /
        type = cycle
        $menu = 0,1
        [Present]
        post $active = 0
        if $menu == 1
            run = CommandListOutfitMenu
        endif
        if $creditinfo == 0
            run = CommandListCreditInfo
        endif
        [CustomShaderElement]
        vs = ./res/draw_2d.hlsl
        ps = ./res/draw_2d.hlsl
        run = BuiltInCommandListUnbindAllRenderTargets
        blend = ADD SRC_ALPHA INV_SRC_ALPHA
        cull = none
        topology = triangle_strip
        o0 = set_viewport bb
        Draw = 4,0
        [CommandListOutfitMenu]
        ps-t100 = ResourceMenuBG
        x87 = 0.4
        y87 = 0.6
        run = CustomShaderElement
        [CommandListCreditInfo]
        Resource\ShaderFixes\help.ini\Notification = ref ResourceCreditText
        run = CustomShader\ShaderFixes\help.ini\FormatText
        $creditinfo = 1
        [TextureOverrideBodyBlend]
        hash = 58dc44f8
        $active = 1
        vb0 = ResourceBodyPos
        vb2 = ResourceBodyBlend
        [TextureOverrideBodyTexcoord]
        hash = 11223344
        vb1 = ResourceBodyTex
        [TextureOverrideBodyA]
        hash = 28e05a59
        match_first_index = 0
        match_index_count = 59094
        ib = ResourceBodyIB
        Resource\ZZMI\Diffuse = ref ResourceBodyDiff
        Resource\RabbitFX\GlowMap = ref ResourceGlow
        ps-t10 = ResourceExtraFx
        run = CommandList\ZZMI\SetTextures
        run = CommandList\RabbitFX\Run
        drawindexed = 6, 0, 0
        [ResourceBodyPos]
        type = Buffer
        stride = 40
        filename = p.buf
        [ResourceBodyBlend]
        type = Buffer
        stride = 32
        filename = b.buf
        [ResourceBodyTex]
        type = Buffer
        stride = 20
        filename = t.buf
        [ResourceBodyIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = i.ib
        [ResourceBodyDiff]
        filename = d.dds
        [ResourceMenuBG]
        filename = res/Menu.dds
        """;

        var zipPath = Path.Combine(_tempRoot, "menu2d-mod.zip");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddText(z, "Mod/mod.ini", dx11Ini);
            AddText(z, "Mod/res/draw_2d.hlsl", draw2dHlsl);
            AddBytes(z, "Mod/p.buf", new byte[12 * 40]);
            AddBytes(z, "Mod/b.buf", new byte[12 * 32]);
            AddBytes(z, "Mod/t.buf", new byte[12 * 20]);
            AddBytes(z, "Mod/i.ib", MakeUint32Ib([0, 1, 2, 3, 4, 5]));
            AddText(z, "Mod/d.dds", "DDS ");
            AddText(z, "Mod/res/Menu.dds", "DDS ");
        }

        var outZip = Path.Combine(_tempRoot, "menu2d-v3.zip");
        var res = _converter.ConvertToDx12Zip(zipPath, outZip);
        Assert.True(res.Success, res.Message);
        Assert.Equal(0, res.Diagnostics!.ErrorCount);

        using var outArchive = ZipFile.OpenRead(outZip);
        Assert.Contains(outArchive.Entries, e => e.FullName.EndsWith("generic_draw_2d_dx12.hlsl", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(outArchive.Entries, e => e.FullName.Contains("Menu.dds", StringComparison.OrdinalIgnoreCase));

        var portEntry = outArchive.Entries.Single(e => e.FullName.EndsWith("port_v2.ini", StringComparison.OrdinalIgnoreCase));
        using var sr = new StreamReader(portEntry.Open());
        var portIni = sr.ReadToEnd();

        Assert.Contains("[CustomShaderElement]", portIni);
        Assert.Contains(@"vs = shaders\generic_draw_2d_dx12.hlsl", portIni);
        Assert.Contains(@"ps = shaders\generic_draw_2d_dx12.hlsl", portIni);
        Assert.DoesNotContain("BuiltInCommandListUnbindAllRenderTargets", portIni);
        Assert.Contains("[CommandListOutfitMenu]", portIni);
        Assert.Contains("run = CommandListOutfitMenu", portIni);
        Assert.Contains("ps-t100 = ResourceMenuBG", portIni);
        Assert.DoesNotContain("CommandListCreditInfo", portIni);
        Assert.DoesNotContain(@"ShaderFixes\help.ini", portIni);
        Assert.DoesNotContain("RabbitFX", portIni);
        Assert.DoesNotContain("ps-t10 =", portIni);
    }

    [Fact]
    public void ConvertToDx12Zip_MatchesFreshDx12OnlyProfileWithoutKnownDx11HashesOrMatchIndexCount()
    {
        // Save a freshly captured DX12-only profile (no KnownDx11Hashes) for Ju Fufu.
        var skin = new CharacterSkinProfile(
            "default",
            "默认皮肤",
            ["default"],
            "3.4.0",
            [
                new CharacterPartProfile("Body", "主体 (Body)", "0e35abf5", [new PartDrawRange("BodyA", 0, 46143)], new PreSkinSignature("0e413398e86f7c2d", "f1f910b5", "827ba2e5")),
                new CharacterPartProfile("Hair", "头发 (Hair)", "82c7a235", [new PartDrawRange("HairA", 0, 27555)], new PreSkinSignature("0e413398e86f7c2d", "fb5df479", "06cd7c6e")),
                new CharacterPartProfile("Tail", "尾巴 (Tail)", "e090f860", [new PartDrawRange("TailA", 0, 5115)], new PreSkinSignature("0e413398e86f7c2d", "98a036b4", "3c650dea"))
            ]);
        _profileSvc.SaveExtractedSkin("ju-fufu", "橘福福", skin);

        var dx11Ini = """
        [TextureOverrideJuFufuBodyBlend]
        hash = c06c0417
        handling = skip
        if DRAW_TYPE == 2 || DRAW_TYPE == 4
            vb1 = ResourceJuFufuBodyTexcoord
            vb2 = ResourceJuFufuBodyBlend
            checktextureoverride = ib
        elif DRAW_TYPE == 1
            vb0 = ResourceJuFufuBodyPosition
            vb2 = ResourceJuFufuBodyBlend
            Draw = 16, 0
        endif
        [TextureOverrideJuFufuBodyTexcoord]
        hash = 2e086db7
        vb1 = ResourceJuFufuBodyTexcoord
        [TextureOverrideJuFufuBodyA]
        hash = de303163
        match_first_index = 0
        handling = skip
        ib = ResourceJuFufuBodyAIB
        Resource\ZZMI\Diffuse = ref ResourceJuFufuBodyDiff
        run = CommandList\ZZMI\SetTextures
        drawindexed = 6, 0, 0
        [TextureOverrideJuFufuTailBlend]
        hash = c8fa66e3
        handling = skip
        vb0 = ResourceJuFufuTailPosition
        vb1 = ResourceJuFufuTailTexcoord
        vb2 = ResourceJuFufuTailBlend
        [TextureOverrideJuFufuTailA]
        hash = f8ab3141
        match_first_index = 0
        handling = skip
        ib = ResourceJuFufuTailAIB
        Resource\ZZMI\Diffuse = ref ResourceJuFufuTailDiff
        run = CommandList\ZZMI\SetTextures
        drawindexed = 6, 0, 0
        [ResourceJuFufuBodyPosition]
        type = Buffer
        stride = 40
        filename = bp.buf
        [ResourceJuFufuBodyBlend]
        type = Buffer
        stride = 32
        filename = bb.buf
        [ResourceJuFufuBodyTexcoord]
        type = Buffer
        stride = 20
        filename = bt.buf
        [ResourceJuFufuBodyAIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = bi.ib
        [ResourceJuFufuBodyDiff]
        filename = bd.dds
        [ResourceJuFufuTailPosition]
        type = Buffer
        stride = 40
        filename = tp.buf
        [ResourceJuFufuTailBlend]
        type = Buffer
        stride = 32
        filename = tb.buf
        [ResourceJuFufuTailTexcoord]
        type = Buffer
        stride = 20
        filename = tt.buf
        [ResourceJuFufuTailAIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = ti.ib
        [ResourceJuFufuTailDiff]
        filename = td.dds
        """;

        var zipPath = Path.Combine(_tempRoot, "jufufu-test.zip");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddText(z, "JuFufuMod/JuFufu.ini", dx11Ini);
            AddBytes(z, "JuFufuMod/bp.buf", new byte[16 * 40]);
            AddBytes(z, "JuFufuMod/bb.buf", new byte[16 * 32]);
            AddBytes(z, "JuFufuMod/bt.buf", new byte[16 * 20]);
            AddBytes(z, "JuFufuMod/bi.ib", MakeUint32Ib([0, 1, 2, 3, 4, 5]));
            AddText(z, "JuFufuMod/bd.dds", "DDS ");
            AddBytes(z, "JuFufuMod/tp.buf", new byte[16 * 40]);
            AddBytes(z, "JuFufuMod/tb.buf", new byte[16 * 32]);
            AddBytes(z, "JuFufuMod/tt.buf", new byte[16 * 20]);
            AddBytes(z, "JuFufuMod/ti.ib", MakeUint32Ib([0, 1, 2, 3, 4, 5]));
            AddText(z, "JuFufuMod/td.dds", "DDS ");
        }

        var preflight = _converter.AnalyzePreflight(zipPath);
        Assert.Equal(AutoConvertReadiness.Ready, preflight.Readiness);
        Assert.Equal("ju-fufu", preflight.MatchedSkin?.CharacterId);
        Assert.Equal(2, preflight.MatchedMeshCount);

        var outZip = Path.Combine(_tempRoot, "jufufu-v3.zip");
        var res = _converter.ConvertToDx12Zip(zipPath, outZip);
        Assert.True(res.Success, res.Message);
        Assert.Equal(0, res.Diagnostics!.ErrorCount);
    }

    [Fact]
    public void ConvertToDx12Zip_HandlesSplitMultiVariantVbDrawIndexedAutoAndConditionalSkip()
    {
        var dx11Ini = """
        [Constants]
        global $active = 0
        global persist $Hair = 1
        global persist $Tail = 0
        [Present]
        post $active = 0
        [TextureOverrideJufufuHairBlend]
        hash = c9c19a97
        handling = skip
        if $Hair == 0
            vb2 = ResourceHairBlend0
        else if $Hair == 1
            vb2 = ResourceHairBlend1
        else
            vb2 = ResourceHairBlend2
        endif
        if DRAW_TYPE == 1
            if $Hair == 0
                vb0 = ResourceHairPos0
                draw = 8, 0
            else if $Hair == 1
                vb0 = ResourceHairPos1
                draw = 10, 0
            else
                vb0 = ResourceHairPos2
                draw = 12, 0
            endif
        endif
        $active = 1
        [TextureOverrideJufufuHairTexcoord]
        hash = fbca830d
        if $Hair == 0
            vb1 = ResourceHairTc0
        else if $Hair == 1
            vb1 = ResourceHairTc1
        else
            vb1 = ResourceHairTc2
        endif
        endif
        [TextureOverrideJufufuHairIB]
        hash = a4fd9113
        handling = skip
        drawindexed = auto
        [TextureOverrideJufufuHairA]
        hash = a4fd9113
        match_first_index = 0
        run = CommandListSkinTexture
        if $Hair == 0
            ib = ResourceHairIb0
        else if $Hair == 1
            ib = ResourceHairIb1
        else
            ib = ResourceHairIb2
        endif
        endif
        Resource\ZZMI\Diffuse = ref ResourceHairDiff
        run = CommandList\ZZMI\SetTextures
        [TextureOverrideJufufuTail]
        hash = f8ab3141
        if $Tail == 1
            handling = skip
        endif
        [ResourceHairPos0]
        type = Buffer
        stride = 40
        filename = p0.buf
        [ResourceHairPos1]
        type = Buffer
        stride = 40
        filename = p1.buf
        [ResourceHairPos2]
        type = Buffer
        stride = 40
        filename = p2.buf
        [ResourceHairBlend0]
        type = Buffer
        stride = 32
        filename = b0.buf
        [ResourceHairBlend1]
        type = Buffer
        stride = 32
        filename = b1.buf
        [ResourceHairBlend2]
        type = Buffer
        stride = 32
        filename = b2.buf
        [ResourceHairTc0]
        type = Buffer
        stride = 20
        filename = t0.buf
        [ResourceHairTc1]
        type = Buffer
        stride = 20
        filename = t1.buf
        [ResourceHairTc2]
        type = Buffer
        stride = 20
        filename = t2.buf
        [ResourceHairIb0]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = i0.ib
        [ResourceHairIb1]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = i1.ib
        [ResourceHairIb2]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = i2.ib
        [ResourceHairDiff]
        filename = d.dds
        """;

        var zipPath = Path.Combine(_tempRoot, "jufufu-casual-test.zip");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddText(z, "Mod/JuFufu.ini", dx11Ini);
            AddBytes(z, "Mod/p0.buf", new byte[8 * 40]);
            AddBytes(z, "Mod/p1.buf", new byte[10 * 40]);
            AddBytes(z, "Mod/p2.buf", new byte[12 * 40]);
            AddBytes(z, "Mod/b0.buf", new byte[8 * 32]);
            AddBytes(z, "Mod/b1.buf", new byte[10 * 32]);
            AddBytes(z, "Mod/b2.buf", new byte[12 * 32]);
            AddBytes(z, "Mod/t0.buf", new byte[8 * 20]);
            AddBytes(z, "Mod/t1.buf", new byte[10 * 20]);
            AddBytes(z, "Mod/t2.buf", new byte[12 * 20]);
            AddBytes(z, "Mod/i0.ib", MakeUint32Ib([0, 1, 2]));
            AddBytes(z, "Mod/i1.ib", MakeUint32Ib([0, 1, 2, 3, 4, 5]));
            AddBytes(z, "Mod/i2.ib", MakeUint32Ib([0, 1, 2, 3, 4, 5, 6, 7, 8]));
            AddText(z, "Mod/d.dds", "DDS ");
        }

        var outZip = Path.Combine(_tempRoot, "jufufu-casual-v3.zip");
        var res = _converter.ConvertToDx12Zip(zipPath, outZip);
        Assert.True(res.Success, res.Message);
        Assert.Equal(0, res.Diagnostics!.ErrorCount);

        using var outArchive = ZipFile.OpenRead(outZip);
        var portEntry = outArchive.Entries.Single(e => e.FullName.EndsWith("port_v2.ini", StringComparison.OrdinalIgnoreCase));
        using var sr = new StreamReader(portEntry.Open());
        var portIni = sr.ReadToEnd();

        Assert.Contains("CustomShader_Hair_Skin_v1", portIni);
        Assert.Contains("CustomShader_Hair_Skin_v2", portIni);
        Assert.Contains("CustomShader_Hair_Skin_v3", portIni);
        Assert.Contains("$Hair != 0 && $Hair != 1", portIni);
        Assert.Contains("drawindexed = auto", portIni);
        Assert.Contains("if $Tail == 1", portIni);
        Assert.DoesNotContain("CommandListSkinTexture", portIni);
        Assert.DoesNotContain("endif\r\nendif", portIni);
    }

    [Fact]
    public void ConvertToDx12Zip_AutoLearnsDx11HashesSoSubsequentObfuscatedModsMatchViaTier1()
    {
        // Step 1: Fresh DX12-only profile for Wise (no KnownDx11Hashes at all!).
        var skin = new CharacterSkinProfile(
            "default",
            "默认皮肤",
            ["default"],
            "3.4.0",
            [
                new CharacterPartProfile("Body", "主体 (Body)", "11223344", [new PartDrawRange("BodyA", 0, 25000)], new PreSkinSignature("0e413398e86f7c2d", "aaaabbbb", "ccccdddd"))
            ]);
        _profileSvc.SaveExtractedSkin("test-autolearn", "TestAutoLearn", skin);

        // Step 2: Convert a standard named DX11 mod (matches via Tier 3 semantic name, no match_index_count).
        var namedIni = """
        [TextureOverrideTestAutoLearnBodyBlend]
        hash = 12345678
        vb0 = ResourceTestAutoLearnBodyPos
        vb2 = ResourceTestAutoLearnBodyBlend
        [TextureOverrideTestAutoLearnBodyTexcoord]
        hash = 23456789
        vb1 = ResourceTestAutoLearnBodyTc
        [TextureOverrideTestAutoLearnBodyA]
        hash = 9abcdef0
        match_first_index = 0
        ib = ResourceTestAutoLearnBodyIB
        drawindexed = 6, 0, 0
        [ResourceTestAutoLearnBodyPos]
        type = Buffer
        stride = 40
        filename = p.buf
        [ResourceTestAutoLearnBodyBlend]
        type = Buffer
        stride = 32
        filename = b.buf
        [ResourceTestAutoLearnBodyTc]
        type = Buffer
        stride = 20
        filename = t.buf
        [ResourceTestAutoLearnBodyIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = i.ib
        """;

        var namedZip = Path.Combine(_tempRoot, "wise-named.zip");
        using (var z = ZipFile.Open(namedZip, ZipArchiveMode.Create))
        {
            AddText(z, "TestAutoLearnMod/TestAutoLearn.ini", namedIni);
            AddBytes(z, "TestAutoLearnMod/p.buf", new byte[12 * 40]);
            AddBytes(z, "TestAutoLearnMod/b.buf", new byte[12 * 32]);
            AddBytes(z, "TestAutoLearnMod/t.buf", new byte[12 * 20]);
            AddBytes(z, "TestAutoLearnMod/i.ib", MakeUint32Ib([0, 1, 2, 3, 4, 5]));
        }

        var res1 = _converter.ConvertToDx12Zip(namedZip, Path.Combine(_tempRoot, "wise-out1.zip"));
        Assert.True(res1.Success, res1.Message);

        // Verify DX11 IB + VB hashes were auto-learned into Wise's profile!
        var updatedSkin = _profileSvc.GetSkin("test-autolearn", "default");
        Assert.NotNull(updatedSkin);
        var bodyPart = Assert.Single(updatedSkin!.Parts);
        Assert.Contains("9abcdef0", bodyPart.KnownDx11Hashes ?? []);
        Assert.Contains("12345678", bodyPart.KnownDx11VbHashes ?? []);
        Assert.Contains("23456789", bodyPart.KnownDx11VbHashes ?? []);

        // Step 3: Now convert a 100% OBFUSCATED mod (garbage names, no character hint, no match_index_count)!
        var obfIni = """
        [TextureOverride_X1]
        hash = 12345678
        vb0 = ResourceA
        vb2 = ResourceB
        [TextureOverride_X2]
        hash = 23456789
        vb1 = ResourceC
        [TextureOverride_X3]
        hash = 9abcdef0
        match_first_index = 0
        ib = ResourceD
        drawindexed = 6, 0, 0
        [ResourceA]
        type = Buffer
        stride = 40
        filename = p.buf
        [ResourceB]
        type = Buffer
        stride = 32
        filename = b.buf
        [ResourceC]
        type = Buffer
        stride = 20
        filename = t.buf
        [ResourceD]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = i.ib
        """;

        var obfZip = Path.Combine(_tempRoot, "obf-mod.zip");
        using (var z = ZipFile.Open(obfZip, ZipArchiveMode.Create))
        {
            AddText(z, "Mod/x.ini", obfIni);
            AddBytes(z, "Mod/p.buf", new byte[12 * 40]);
            AddBytes(z, "Mod/b.buf", new byte[12 * 32]);
            AddBytes(z, "Mod/t.buf", new byte[12 * 20]);
            AddBytes(z, "Mod/i.ib", MakeUint32Ib([0, 1, 2, 3, 4, 5]));
        }

        var res2 = _converter.ConvertToDx12Zip(obfZip, Path.Combine(_tempRoot, "obf-out.zip"));
        Assert.True(res2.Success, res2.Message);
        Assert.Equal("test-autolearn", res2.MatchedSkin?.CharacterId);
        Assert.Equal(0, res2.Diagnostics!.ErrorCount);
    }

    [Fact]
    public void ConvertToDx12Zip_HandlesGeometricFirstIndexDisambiguationClassicXxmiTexturesNullIbAndCrossPartSo0()
    {
        // Simulate a freshly probed DX12-only profile where the 1-subpart Legs mesh was auto-labeled "Body",
        // and the real 2-subpart Body mesh ({0, 17364}) was auto-labeled "Part3" (no KnownDx11Hashes at all!).
        var skin = new CharacterSkinProfile(
            "default",
            "默认皮肤",
            ["default"],
            "3.4.0",
            [
                new CharacterPartProfile("Body", "主体 (mis-guessed)", "8ad20694", [new PartDrawRange("BodyA", 0, 26007)], new PreSkinSignature("0e413398e86f7c2d", "ef795d3c", "d78207b5")),
                new CharacterPartProfile("Hair", "头发 (Hair)", "34a5d864", [new PartDrawRange("HairA", 0, 18075), new PartDrawRange("HairB", 18075, 3891)], new PreSkinSignature("0e413398e86f7c2d", "805a75e8", "4eefb1c3")),
                new CharacterPartProfile("Part3", "配件 (real Body)", "cb5f8553", [new PartDrawRange("Part3A", 0, 17364), new PartDrawRange("Part3B", 17364, 2946)], new PreSkinSignature("0e413398e86f7c2d", "42b137da", "8cddc4ef")),
                new CharacterPartProfile("Face", "面部 (Face)", "3728223e", [new PartDrawRange("FaceA", 0, 7206)], new PreSkinSignature("0e413398e86f7c2d", "9e54487d", "cf85dd14"))
            ],
            [
                new CharacterShaderFilterProfile("ShaderOverride_PS_CharOutline", "6ca74992200d35ca", 2),
                new CharacterShaderFilterProfile("ShaderOverride_PS_Face", "2be89314d8642787", 3),
                new CharacterShaderFilterProfile("ShaderOverride_PS_FaceOutline", "cad3db915e063bfa", 4)
            ]);
        _profileSvc.SaveExtractedSkin("yuzuha-test", "柚叶测试", skin);

        // Now also register a properly named Legs skin to test cross-part `ref so0` merging (Legs borrowing Body's so0).
        var legsSkin = new CharacterSkinProfile(
            "legs-named",
            "腿部已命名",
            ["legs-named"],
            "3.4.0",
            [
                new CharacterPartProfile("Legs", "腿部 (Legs)", "8ad20694", [new PartDrawRange("LegsA", 0, 26007)], new PreSkinSignature("0e413398e86f7c2d", "ef795d3c", "d78207b5")),
                new CharacterPartProfile("Hair", "头发 (Hair)", "34a5d864", [new PartDrawRange("HairA", 0, 18075), new PartDrawRange("HairB", 18075, 3891)], new PreSkinSignature("0e413398e86f7c2d", "805a75e8", "4eefb1c3")),
                new CharacterPartProfile("Part3", "配件 (real Body)", "cb5f8553", [new PartDrawRange("Part3A", 0, 17364), new PartDrawRange("Part3B", 17364, 2946)], new PreSkinSignature("0e413398e86f7c2d", "42b137da", "8cddc4ef")),
                new CharacterPartProfile("Face", "面部 (Face)", "3728223e", [new PartDrawRange("FaceA", 0, 7206)], new PreSkinSignature("0e413398e86f7c2d", "9e54487d", "cf85dd14"))
            ],
            skin.ShaderFilters);
        _profileSvc.SaveExtractedSkin("yuzuha-test", "柚叶测试", legsSkin);

        var dx11Ini = """
        [Constants]
        global $active
        [Present]
        post $active = 0
        [ResourceBodyVB0]
        type = Buffer
        stride = 40
        [TextureOverrideYZHairBlend]
        hash = 606c88ae
        handling = skip
        vb2 = ResourceYZHairBlend
        if DRAW_TYPE == 1
            vb0 = ResourceYZHairPosition
            draw = 6, 0
        endif
        ps-t4 = ResourceYZNormalMap
        [TextureOverrideYZHairTexcoord]
        hash = dc2821dc
        vb1 = ResourceYZHairTexcoord
        [TextureOverrideYZHairA]
        hash = 7a504287
        match_first_index = 0
        ib = ResourceYZHairAIB
        drawindexed = 3, 0, 0
        [TextureOverrideYZHairADiffuse]
        hash = 521a3242
        this = ResourceYZHairADiffuse
        [TextureOverrideYZHairB]
        hash = 7a504287
        match_first_index = 18075
        ib = ResourceYZHairBIB
        drawindexed = 3, 0, 0
        [TextureOverrideYZlegBlend]
        hash = 6fe5c40e
        handling = skip
        vb2 = ResourceYZlegBlend
        if DRAW_TYPE == 1
            vb0 = ResourceYZlegPosition
            draw = 4, 0
        endif
        [TextureOverrideYZlegTexcoord]
        hash = 882cf302
        vb1 = ResourceYZlegTexcoord
        [TextureOverrideYZlegA]
        hash = 73757570
        match_first_index = 0
        ib = ResourceYZlegAIB
        drawindexed = 3, 0, 0
        ib = ResourceYZbodyAIB
        vb0 = ResourceBodyVB0
        vb1 = ResourceYZbodyTexcoord
        drawindexed = 3, 3, 0
        [TextureOverrideYZbodyBlend]
        hash = 0db66603
        handling = skip
        vb2 = ResourceYZbodyBlend
        if DRAW_TYPE == 1
            vb0 = ResourceYZbodyPosition
            draw = 6, 0
            ResourceBodyVB0 = ref so0
        endif
        ps-t4 = ResourceYZNormalMap
        [TextureOverrideYZbodyTexcoord]
        hash = 688588f1
        vb1 = ResourceYZbodyTexcoord
        [TextureOverrideYZbodyA]
        hash = 5144c409
        match_first_index = 0
        ib = ResourceYZbodyAIB
        drawindexed = 3, 0, 0
        [TextureOverrideYZbodyADiffuse]
        hash = be85f061
        this = ResourceYZbodyADiffuse
        [TextureOverrideYZbodyB]
        hash = 5144c409
        match_first_index = 17364
        ib = null
        [TextureOverrideFaceDiffuse]
        hash = d394bc13
        this = ResourceYZFaceADiffuse
        [ResourceYZHairPosition]
        type = Buffer
        stride = 40
        filename = hp.buf
        [ResourceYZHairBlend]
        type = Buffer
        stride = 32
        filename = hb.buf
        [ResourceYZHairTexcoord]
        type = Buffer
        stride = 20
        filename = ht.buf
        [ResourceYZHairAIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = ha.ib
        [ResourceYZHairBIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = hbi.ib
        [ResourceYZlegPosition]
        type = Buffer
        stride = 40
        filename = lp.buf
        [ResourceYZlegBlend]
        type = Buffer
        stride = 32
        filename = lb.buf
        [ResourceYZlegTexcoord]
        type = Buffer
        stride = 20
        filename = lt.buf
        [ResourceYZlegAIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = la.ib
        [ResourceYZbodyPosition]
        type = Buffer
        stride = 40
        filename = bp.buf
        [ResourceYZbodyBlend]
        type = Buffer
        stride = 32
        filename = bb.buf
        [ResourceYZbodyTexcoord]
        type = Buffer
        stride = 20
        filename = bt.buf
        [ResourceYZbodyAIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = ba.ib
        [ResourceYZHairADiffuse]
        filename = hd.dds
        [ResourceYZbodyADiffuse]
        filename = bd.dds
        [ResourceYZNormalMap]
        filename = n.dds
        [ResourceYZFaceADiffuse]
        filename = fd.dds
        """;

        var zipPath = Path.Combine(_tempRoot, "yuzuha-graffiti-mini.zip");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddText(z, "YZMod/YZ.ini", dx11Ini);
            AddBytes(z, "YZMod/hp.buf", new byte[6 * 40]);
            AddBytes(z, "YZMod/hb.buf", new byte[6 * 32]);
            AddBytes(z, "YZMod/ht.buf", new byte[6 * 20]);
            AddBytes(z, "YZMod/ha.ib", MakeUint32Ib([0, 1, 2]));
            AddBytes(z, "YZMod/hbi.ib", MakeUint32Ib([3, 4, 5]));
            AddBytes(z, "YZMod/lp.buf", new byte[4 * 40]);
            AddBytes(z, "YZMod/lb.buf", new byte[4 * 32]);
            AddBytes(z, "YZMod/lt.buf", new byte[4 * 20]);
            AddBytes(z, "YZMod/la.ib", MakeUint32Ib([0, 1, 2]));
            AddBytes(z, "YZMod/bp.buf", new byte[6 * 40]);
            AddBytes(z, "YZMod/bb.buf", new byte[6 * 32]);
            AddBytes(z, "YZMod/bt.buf", new byte[6 * 20]);
            AddBytes(z, "YZMod/ba.ib", MakeUint32Ib([0, 1, 2, 1, 2, 3]));
            AddText(z, "YZMod/hd.dds", "DDS ");
            AddText(z, "YZMod/bd.dds", "DDS ");
            AddText(z, "YZMod/n.dds", "DDS ");
            AddText(z, "YZMod/fd.dds", "DDS ");
        }

        // Case 1: Even on the mis-labeled `default` skin, YZbody ({0, 17364}) MUST match `cb5f8553` (Part3), NEVER `8ad20694`!
        var pre1 = _converter.AnalyzePreflight(zipPath, characterOverride: "yuzuha-test", skinOverride: "default");
        var bodyAPlan = pre1.MeshPlans.Single(m => m.SourceSection == "TextureOverrideYZbodyA");
        var bodyBPlan = pre1.MeshPlans.Single(m => m.SourceSection == "TextureOverrideYZbodyB");
        Assert.Equal("cb5f8553", bodyAPlan.Dx12IbHash);
        Assert.Equal("cb5f8553", bodyBPlan.Dx12IbHash);
        Assert.Equal(17364, bodyBPlan.MatchFirstIndex);

        // Case 2: Convert against `legs-named` skin and verify all 4 fixes end-to-end!
        var outZip = Path.Combine(_tempRoot, "yuzuha-graffiti-mini-v3.zip");
        var res = _converter.ConvertToDx12Zip(zipPath, outZip, new AutoConvertOptions(CharacterOverride: "yuzuha-test", SkinOverride: "legs-named"));
        Assert.True(res.Success, res.Message);
        Assert.Equal(0, res.Diagnostics!.ErrorCount);

        using var outArchive = ZipFile.OpenRead(outZip);
        var portEntry = outArchive.Entries.Single(e => e.FullName.EndsWith("port_v2.ini", StringComparison.OrdinalIgnoreCase));
        using var sr = new StreamReader(portEntry.Open());
        var portIni = sr.ReadToEnd();

        // 1. Classic XXMI sibling textures + Blend ps-t4 propagated to HairA, HairB, BodyA & Face via dynamic CommandList\PB\SetTextures!
        Assert.Contains(@"Resource\PB\Diffuse = ref ResourceYZHairADiffuse", portIni);
        Assert.Contains(@"Resource\PB\Diffuse = ref ResourceYZbodyADiffuse", portIni);
        Assert.Contains(@"Resource\PB\NormalMap = ref ResourceYZNormalMap", portIni);
        Assert.Contains(@"Resource\PB\Diffuse = ref ResourceYZFaceADiffuse", portIni);
        Assert.Contains(@"run = CommandList\PB\SetTextures", portIni);
        // HairB inherited HairA's diffuse (appears twice: HairA and HairB).
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(portIni, @"Resource\\PB\\Diffuse = ref ResourceYZHairADiffuse").Count);

        // 2. `ib = null` on YZbodyB emitted cleanly as pure skip without drawindexed = auto!
        Assert.Contains("match_first_index = 17364", portIni);
        Assert.DoesNotContain("drawindexed = auto", portIni);

        // 3. Cross-part `ref so0` merged Legs (4 verts) + Part3/Body (6 verts) = 10 verts via generic_concat_vb40_dx12.cso,
        // and contiguous `drawindexed = 3, 0, 0` + `drawindexed = 3, 3, 0` coalesced into a single `drawindexed = 6, 0, 0`!
        Assert.Contains("generic_concat_vb40_dx12.cso", portIni);
        Assert.Contains("array = 10", portIni);
        Assert.Contains("vb0 = Resource_Legs_LegsA_", portIni);
        Assert.Contains("drawindexed = 6, 0, 0", portIni);
        Assert.Contains(outArchive.Entries, e => e.FullName.Equals("shaders/generic_concat_vb40_dx12.cso", StringComparison.OrdinalIgnoreCase));

        // Verify merged IB actually shifted Body's indices [1, 2, 3] by +4 -> [5, 6, 7]!
        var mergedIbEntry = outArchive.Entries.Single(e => e.FullName.Contains("_Merged.ib", StringComparison.OrdinalIgnoreCase));
        using var ibMs = new MemoryStream();
        using (var s = mergedIbEntry.Open()) s.CopyTo(ibMs);
        var ibBytes = ibMs.ToArray();
        Assert.Equal(6 * 2, ibBytes.Length); // 6 r16_uint indices: [0,1,2, 5,6,7]
        Assert.Equal((ushort)0, BinaryPrimitives.ReadUInt16LittleEndian(ibBytes.AsSpan(0, 2)));
        Assert.Equal((ushort)5, BinaryPrimitives.ReadUInt16LittleEndian(ibBytes.AsSpan(6, 2)));
        Assert.Equal((ushort)6, BinaryPrimitives.ReadUInt16LittleEndian(ibBytes.AsSpan(8, 2)));
        Assert.Equal((ushort)7, BinaryPrimitives.ReadUInt16LittleEndian(ibBytes.AsSpan(10, 2)));
    }

    [Fact]
    public void AnalyzePreflight_WarnsOnOutdatedSkeletonAndLegacySharedAtlasTextures()
    {
        var skin = new CharacterSkinProfile(
            "default",
            "默认皮肤",
            ["default"],
            "3.4.0",
            [
                new CharacterPartProfile("Body", "主体 (Body)", "cb5f8553", [new PartDrawRange("BodyA", 0, 17364)], new PreSkinSignature("0e413398e86f7c2d", "42b137da", "8cddc4ef", 2, 32, 64, BoneCount: 106, OriginalVertexCount: 5976), ["5144c409"], ["0db66603", "688588f1"]),
                new CharacterPartProfile("Legs", "腿部 (Legs)", "8ad20694", [new PartDrawRange("LegsA", 0, 26007)], new PreSkinSignature("0e413398e86f7c2d", "ef795d3c", "d78207b5", 2, 32, 64, BoneCount: 102, OriginalVertexCount: 6399), ["73757570"], ["6fe5c40e", "882cf302"]),
                new CharacterPartProfile("Accessory", "阿釜 (Accessory)", "9bddfffd", [new PartDrawRange("AccessoryA", 0, 17010)], new PreSkinSignature("0e413398e86f7c2d", "6b627731", "254d97ed", 2, 32, 64, BoneCount: 88, OriginalVertexCount: 4662), ["81bca595"], ["ba80c02b", "f95d8b57"])
            ]);
        _profileSvc.SaveExtractedSkin("early-warn-char", "预警测试角色", skin);

        // Build Blend buffers:
        // - Body: sparse 36 bones spanning 0..103 out of 106 -> MUST NOT warn!
        // - Legs: sparse bones spanning 0..95 out of 102 -> MUST NOT warn on skeleton, MUST warn on missing legacy XXMI Diffuse!
        // - Accessory: densely packed 51 bones 0..50 vs live 88 -> MUST emit skeleton mismatch warning!
        static byte[] MakeBlend(uint[] boneIds)
        {
            var buf = new byte[boneIds.Length * 32];
            for (var i = 0; i < boneIds.Length; i++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(i * 32, 4), 1.0f);
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(i * 32 + 16, 4), boneIds[i]);
            }
            return buf;
        }

        var bodyBones = Enumerable.Range(0, 35).Select(i => (uint)(i * 3)).Append(103u).ToArray();
        var legsBones = Enumerable.Range(0, 48).Select(i => (uint)(i * 2)).Append(95u).ToArray();
        var accBones = Enumerable.Range(0, 51).Select(i => (uint)i).ToArray();

        var dx11Ini = """
        [TextureOverrideBodyBlend]
        hash = 0db66603
        vb0 = ResourceBodyPos
        vb2 = ResourceBodyBlend
        [TextureOverrideBodyTexcoord]
        hash = 688588f1
        vb1 = ResourceBodyTc
        [TextureOverrideBodyA]
        hash = 5144c409
        match_first_index = 0
        ib = ResourceBodyIB
        drawindexed = 3, 0, 0
        [TextureOverrideBodyADiffuse]
        hash = be85f061
        this = ResourceBodyDiff
        [TextureOverrideLegsBlend]
        hash = 6fe5c40e
        vb0 = ResourceLegsPos
        vb2 = ResourceLegsBlend
        [TextureOverrideLegsTexcoord]
        hash = 882cf302
        vb1 = ResourceLegsTc
        [TextureOverrideLegsA]
        hash = 73757570
        match_first_index = 0
        ib = ResourceLegsIB
        drawindexed = 3, 0, 0
        [TextureOverrideAccBlend]
        hash = ba80c02b
        vb0 = ResourceAccPos
        vb2 = ResourceAccBlend
        [TextureOverrideAccTexcoord]
        hash = f95d8b57
        vb1 = ResourceAccTc
        [TextureOverrideAccA]
        hash = 81bca595
        match_first_index = 0
        ib = ResourceAccIB
        drawindexed = 3, 0, 0
        [ResourceBodyPos]
        type = Buffer
        stride = 40
        filename = bp.buf
        [ResourceBodyBlend]
        type = Buffer
        stride = 32
        filename = body_blend.buf
        [ResourceBodyTc]
        type = Buffer
        stride = 20
        filename = bt.buf
        [ResourceBodyIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = bi.ib
        [ResourceBodyDiff]
        filename = bd.dds
        [ResourceLegsPos]
        type = Buffer
        stride = 40
        filename = lp.buf
        [ResourceLegsBlend]
        type = Buffer
        stride = 32
        filename = legs_blend.buf
        [ResourceLegsTc]
        type = Buffer
        stride = 20
        filename = lt.buf
        [ResourceLegsIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = li.ib
        [ResourceAccPos]
        type = Buffer
        stride = 40
        filename = ap.buf
        [ResourceAccBlend]
        type = Buffer
        stride = 32
        filename = acc_blend.buf
        [ResourceAccTc]
        type = Buffer
        stride = 20
        filename = at.buf
        [ResourceAccIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = ai.ib
        """;

        var zipPath = Path.Combine(_tempRoot, "early-mod-warn.zip");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddText(z, "Mod/Mod.ini", dx11Ini);
            AddBytes(z, "Mod/bp.buf", new byte[bodyBones.Length * 40]);
            AddBytes(z, "Mod/body_blend.buf", MakeBlend(bodyBones));
            AddBytes(z, "Mod/bt.buf", new byte[bodyBones.Length * 20]);
            AddBytes(z, "Mod/bi.ib", MakeUint32Ib([0, 1, 2]));
            AddText(z, "Mod/bd.dds", "DDS ");
            AddBytes(z, "Mod/lp.buf", new byte[legsBones.Length * 40]);
            AddBytes(z, "Mod/legs_blend.buf", MakeBlend(legsBones));
            AddBytes(z, "Mod/lt.buf", new byte[legsBones.Length * 20]);
            AddBytes(z, "Mod/li.ib", MakeUint32Ib([0, 1, 2]));
            AddBytes(z, "Mod/ap.buf", new byte[accBones.Length * 40]);
            AddBytes(z, "Mod/acc_blend.buf", MakeBlend(accBones));
            AddBytes(z, "Mod/at.buf", new byte[accBones.Length * 20]);
            AddBytes(z, "Mod/ai.ib", MakeUint32Ib([0, 1, 2]));
        }

        var preflight = _converter.AnalyzePreflight(zipPath, characterOverride: "early-warn-char");
        Assert.Equal(AutoConvertReadiness.ReadyWithWarnings, preflight.Readiness);
        Assert.Contains(preflight.Warnings, w => w.Contains("骨骼预警") && w.Contains("Accessory") && w.Contains("51") && w.Contains("88"));
        Assert.DoesNotContain(preflight.Warnings, w => w.Contains("骨骼预警") && (w.Contains("Body") || w.Contains("Legs")));
        Assert.Contains(preflight.Warnings, w => w.Contains("贴图预警") && w.Contains("Legs"));
    }

    [Fact]
    public void ConvertToDx12Zip_HandlesCopySo0Vb3AndCompactedGatherMergeForLargeMesh()
    {
        var skin = new CharacterSkinProfile(
            "default",
            "默认皮肤",
            ["default"],
            "3.4.0",
            [
                new CharacterPartProfile("Body", "主体 (Body)", "cb5f8553", [new PartDrawRange("BodyA", 0, 17364)], new PreSkinSignature("0e413398e86f7c2d", "42b137da", "8cddc4ef"), ["5144c409"], ["0db66603", "688588f1"]),
                new CharacterPartProfile("Legs", "腿部 (Legs)", "8ad20694", [new PartDrawRange("LegsA", 0, 26007)], new PreSkinSignature("0e413398e86f7c2d", "ef795d3c", "d78207b5"), ["73757570"], ["6fe5c40e", "882cf302"])
            ]);
        _profileSvc.SaveExtractedSkin("copy-so0-char", "跨部位拷贝测试", skin);

        var dx11Ini = """
        [Constants]
        global $active = 0
        global persist $shenti0 = 1
        [Present]
        post $active = 0
        [ResourceBodyVB]
        type = Buffer
        stride = 40
        [TextureOverrideBodyBlend]
        hash = 0db66603
        handling = skip
        vb2 = ResourceBodyBlend
        if DRAW_TYPE == 1
            vb0 = ResourceBodyPos
            draw = 2000, 0
            ResourceBodyVB = copy so0
        endif
        [TextureOverrideBodyTexcoord]
        hash = 688588f1
        vb1 = ResourceBodyTc
        [TextureOverrideLegsBlend]
        hash = 6fe5c40e
        handling = skip
        vb2 = ResourceLegsBlend
        if DRAW_TYPE == 1
            vb0 = ResourceLegsPos
            draw = 4, 0
        endif
        [TextureOverrideLegsTexcoord]
        hash = 882cf302
        vb1 = ResourceLegsTc
        [TextureOverrideBodyA]
        hash = 5144c409
        match_first_index = 0
        ib = ResourceBodyIB
        drawindexed = 3, 0, 0
        [TextureOverrideLegsA]
        hash = 73757570
        match_first_index = 0
        ib = ResourceLegsIB
        drawindexed = 3, 0, 0
        ib = ResourceBodyIB
        vb0 = ResourceBodyVB
        vb1 = ResourceBodyTc
        vb2 = ResourceBodyBlend
        vb3 = ResourceBodyVB
        if $shenti0 == 1
            drawindexed = 3, 3, 0
        endif
        [ResourceBodyPos]
        type = Buffer
        stride = 40
        filename = bp.buf
        [ResourceBodyBlend]
        type = Buffer
        stride = 32
        filename = bb.buf
        [ResourceBodyTc]
        type = Buffer
        stride = 20
        filename = bt.buf
        [ResourceBodyIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = bi.ib
        [ResourceLegsPos]
        type = Buffer
        stride = 40
        filename = lp.buf
        [ResourceLegsBlend]
        type = Buffer
        stride = 32
        filename = lb.buf
        [ResourceLegsTc]
        type = Buffer
        stride = 20
        filename = lt.buf
        [ResourceLegsIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = li.ib
        """;

        var zipPath = Path.Combine(_tempRoot, "copy-so0-test.zip");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddText(z, "Mod/Mod.ini", dx11Ini);
            AddBytes(z, "Mod/bp.buf", new byte[2000 * 40]);
            AddBytes(z, "Mod/bb.buf", new byte[2000 * 32]);
            AddBytes(z, "Mod/bt.buf", new byte[2000 * 20]);
            // Body draw uses [0,1,2]; Legs borrows indices [1500, 1800, 1999] -> 3 unique verts compacted from 2000!
            AddBytes(z, "Mod/bi.ib", MakeUint32Ib([0, 1, 2, 1500, 1800, 1999]));
            AddBytes(z, "Mod/lp.buf", new byte[4 * 40]);
            AddBytes(z, "Mod/lb.buf", new byte[4 * 32]);
            AddBytes(z, "Mod/lt.buf", new byte[4 * 20]);
            AddBytes(z, "Mod/li.ib", MakeUint32Ib([0, 1, 2]));
        }

        var outZip = Path.Combine(_tempRoot, "copy-so0-out.zip");
        var res = _converter.ConvertToDx12Zip(zipPath, outZip, new AutoConvertOptions(CharacterOverride: "copy-so0-char"));
        Assert.True(res.Success, res.Message);
        Assert.Equal(0, res.Diagnostics!.ErrorCount);

        using var outArchive = ZipFile.OpenRead(outZip);
        var portEntry = outArchive.Entries.Single(e => e.FullName.EndsWith("port_v2.ini", StringComparison.OrdinalIgnoreCase));
        using var sr = new StreamReader(portEntry.Open());
        var portIni = sr.ReadToEnd();

        Assert.Contains("generic_concat_gather_vb40_dx12.cso", portIni);
        Assert.Contains("array = 7", portIni); // 4 Legs verts + 3 compacted Body verts!
        Assert.Contains("vb3 = Resource_Legs_LegsA_2_MergedOut", portIni);
        Assert.DoesNotContain("vb3 = ResourceBodyVB", portIni);
        Assert.Contains(outArchive.Entries, e => e.FullName.Equals("shaders/generic_concat_gather_vb40_dx12.cso", StringComparison.OrdinalIgnoreCase));

        // Verify gather buffer holds [1500, 1800, 1999] and merged IB remapped them to [4, 5, 6]!
        var gatherEntry = outArchive.Entries.Single(e => e.FullName.Contains("_Gather_Body.buf", StringComparison.OrdinalIgnoreCase));
        using var gMs = new MemoryStream();
        using (var gs = gatherEntry.Open()) gs.CopyTo(gMs);
        var gBytes = gMs.ToArray();
        Assert.Equal(3 * 4, gBytes.Length);
        Assert.Equal(1500u, BinaryPrimitives.ReadUInt32LittleEndian(gBytes.AsSpan(0, 4)));
        Assert.Equal(1800u, BinaryPrimitives.ReadUInt32LittleEndian(gBytes.AsSpan(4, 4)));
        Assert.Equal(1999u, BinaryPrimitives.ReadUInt32LittleEndian(gBytes.AsSpan(8, 4)));

        var mergedIbEntry = outArchive.Entries.Single(e => e.FullName.Contains("_Merged.ib", StringComparison.OrdinalIgnoreCase));
        using var ibMs = new MemoryStream();
        using (var ibs = mergedIbEntry.Open()) ibs.CopyTo(ibMs);
        var ibBytes = ibMs.ToArray();
        Assert.Equal(6 * 2, ibBytes.Length);
        Assert.Equal((ushort)4, BinaryPrimitives.ReadUInt16LittleEndian(ibBytes.AsSpan(6, 2)));
        Assert.Equal((ushort)5, BinaryPrimitives.ReadUInt16LittleEndian(ibBytes.AsSpan(8, 2)));
        Assert.Equal((ushort)6, BinaryPrimitives.ReadUInt16LittleEndian(ibBytes.AsSpan(10, 2)));
    }

    [Fact]
    public void Dx11HashBridge_MatchesAnalyticalVlrAndDistributesSharedDx11TextureHashesAcrossParts()
    {
        // 1. Verify exact bit-for-bit 3DMigoto CRC32C VertexLimitRaise formula against all 4 live-probed Yuzuha original vertex counts.
        Assert.Contains("79c257b3", Dx11HashCalculator.ComputeVertexLimitRaiseHashes(4244, 40));
        Assert.Contains("630debc9", Dx11HashCalculator.ComputeVertexLimitRaiseHashes(6170, 40));
        Assert.Contains("93b3c078", Dx11HashCalculator.ComputeVertexLimitRaiseHashes(6399, 40));
        Assert.Contains("2a99e69b", Dx11HashCalculator.ComputeVertexLimitRaiseHashes(5976, 40));

        var vlrX = Dx11HashCalculator.ComputeVertexLimitRaiseHashes(7123, 40)[0];
        var vlrY = Dx11HashCalculator.ComputeVertexLimitRaiseHashes(8456, 40)[0];

        // 2. Simulate a brand-new SkinProbe profile with ZERO KnownDx11Hashes and mis-guessed Part1/Part2 names,
        // relying solely on OriginalVertexCount -> analytical VLR hash + live-probed KnownDx11TextureHashes (`aa11bb22`, `cc33dd44`)!
        var skin = new CharacterSkinProfile(
            "default",
            "默认皮肤",
            ["default"],
            "3.4.0",
            [
                new CharacterPartProfile(
                    "Part1",
                    "部件1 (real Legs)",
                    "8ad20694",
                    [new PartDrawRange("Part1A", 0, 26007)],
                    new PreSkinSignature("0e413398e86f7c2d", "ef795d3c", "d78207b5", OriginalVertexCount: 7123),
                    KnownDx11TextureHashes: new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["ps-t3"] = ["aa11bb22"]
                    }),
                new CharacterPartProfile(
                    "Part2",
                    "部件2 (real Body)",
                    "2411fd46",
                    [new PartDrawRange("Part2A", 0, 17364)],
                    new PreSkinSignature("0e413398e86f7c2d", "42b137da", "8cddc4ef", OriginalVertexCount: 8456),
                    KnownDx11TextureHashes: new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["ps-t3"] = ["aa11bb22"]
                    }),
                new CharacterPartProfile(
                    "Face",
                    "面部 (Face)",
                    "3728223e",
                    [new PartDrawRange("FaceA", 0, 7206)],
                    new PreSkinSignature("0e413398e86f7c2d", "9e54487d", "cf85dd14", OriginalVertexCount: 2601),
                    KnownDx11TextureHashes: new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["ps-t3"] = ["cc33dd44"]
                    })
            ],
            [
                new CharacterShaderFilterProfile("ShaderOverride_PS_CharOutline", "6ca74992200d35ca", 2),
                new CharacterShaderFilterProfile("ShaderOverride_PS_Face", "2be89314d8642787", 3),
                new CharacterShaderFilterProfile("ShaderOverride_PS_FaceOutline", "cad3db915e063bfa", 4)
            ]);
        _profileSvc.SaveExtractedSkin("vlr-bridge-char", "哈希桥测试角色", skin);

        // Unpatched early DX11 INI:
        // - Obfuscated section names (no Body/Legs/Face keywords at all!)
        // - Only declares `aa11bb22` once on Body (`ResourceSharedDiffuse`), omitting Legs' Diffuse completely!
        // - Obfuscated Face texture section `[TextureOverride_Tex_99]` with `hash = cc33dd44`.
        var dx11Ini = $$"""
        [TextureOverride_MeshXVertexLimitRaise]
        hash = {{vlrX}}
        [TextureOverride_MeshXBlend]
        hash = 11223344
        handling = skip
        vb2 = ResourceXBlend
        if DRAW_TYPE == 1
            vb0 = ResourceXPos
            draw = 4, 0
        endif
        [TextureOverride_MeshXTexcoord]
        hash = 22334455
        vb1 = ResourceXTex
        [TextureOverride_MeshXA]
        hash = 33445566
        match_first_index = 0
        ib = ResourceXIB
        drawindexed = 3, 0, 0

        [TextureOverride_MeshYVertexLimitRaise]
        hash = {{vlrY}}
        [TextureOverride_MeshYBlend]
        hash = 44556677
        handling = skip
        vb2 = ResourceYBlend
        if DRAW_TYPE == 1
            vb0 = ResourceYPos
            draw = 4, 0
        endif
        [TextureOverride_MeshYTexcoord]
        hash = 55667788
        vb1 = ResourceYTex
        [TextureOverride_MeshYA]
        hash = 66778899
        match_first_index = 0
        ib = ResourceYIB
        drawindexed = 3, 0, 0
        [TextureOverride_MeshYADiffuse]
        hash = aa11bb22
        this = ResourceSharedDiffuse

        [TextureOverride_Tex_99]
        hash = cc33dd44
        this = ResourceObfFaceDiffuse

        [ResourceXPos]
        type = Buffer
        stride = 40
        filename = xp.buf
        [ResourceXBlend]
        type = Buffer
        stride = 32
        filename = xb.buf
        [ResourceXTex]
        type = Buffer
        stride = 20
        filename = xt.buf
        [ResourceXIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = xi.ib
        [ResourceYPos]
        type = Buffer
        stride = 40
        filename = yp.buf
        [ResourceYBlend]
        type = Buffer
        stride = 32
        filename = yb.buf
        [ResourceYTex]
        type = Buffer
        stride = 20
        filename = yt.buf
        [ResourceYIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = yi.ib
        [ResourceSharedDiffuse]
        filename = shared.dds
        [ResourceObfFaceDiffuse]
        filename = face.dds
        """;

        var zipPath = Path.Combine(_tempRoot, "vlr-bridge-mod.zip");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddText(z, "Mod/mod.ini", dx11Ini);
            AddBytes(z, "Mod/xp.buf", new byte[4 * 40]);
            AddBytes(z, "Mod/xb.buf", new byte[4 * 32]);
            AddBytes(z, "Mod/xt.buf", new byte[4 * 20]);
            AddBytes(z, "Mod/xi.ib", MakeUint32Ib([0, 1, 2]));
            AddBytes(z, "Mod/yp.buf", new byte[4 * 40]);
            AddBytes(z, "Mod/yb.buf", new byte[4 * 32]);
            AddBytes(z, "Mod/yt.buf", new byte[4 * 20]);
            AddBytes(z, "Mod/yi.ib", MakeUint32Ib([0, 1, 2]));
            AddBytes(z, "Mod/shared.dds", [0x44, 0x44, 0x53, 0x20]);
            AddBytes(z, "Mod/face.dds", [0x44, 0x44, 0x53, 0x20]);
        }

        var outZip = Path.Combine(_tempRoot, "vlr-bridge-out.zip");
        // Notice: NO CharacterOverride needed — pure VLR + TextureHash bridge identifies the character & parts!
        var res = _converter.ConvertToDx12Zip(zipPath, outZip);
        Assert.True(res.Success, res.Message);
        Assert.Equal("vlr-bridge-char", res.MatchedSkin?.CharacterId);
        Assert.Equal(0, res.Diagnostics!.ErrorCount);
        // No missing-diffuse warning because KnownDx11TextureHashes auto-distributed ResourceSharedDiffuse onto Part1 (Legs)!
        Assert.DoesNotContain(res.Warnings ?? [], w => w.Contains("早期/旧版 Mod 贴图预警", StringComparison.Ordinal));

        using var outArchive = ZipFile.OpenRead(outZip);
        var portEntry = outArchive.Entries.Single(e => e.FullName.EndsWith("port_v2.ini", StringComparison.OrdinalIgnoreCase));
        using var sr = new StreamReader(portEntry.Open());
        var portIni = sr.ReadToEnd();

        // MeshX (93b3c078) mapped to Part1 (8ad20694) AND auto-received `ps-t3 = ResourceSharedDiffuse`!
        Assert.Contains("[TextureOverride_Part1_Part1A_1Draw]\r\nhash = 8ad20694", portIni.Replace("\n", "\r\n").Replace("\r\r\n", "\r\n"));
        var part1Idx = portIni.IndexOf("[TextureOverride_Part1_Part1A_1Draw]", StringComparison.Ordinal);
        var part2Idx = portIni.IndexOf("[TextureOverride_Part2_Part2A_2Draw]", StringComparison.Ordinal);
        Assert.True(part1Idx >= 0 && part2Idx > part1Idx);
        var part1Section = portIni[part1Idx..part2Idx];
        Assert.Contains(@"Resource\PB\Diffuse = ref ResourceSharedDiffuse", part1Section);
        Assert.Contains(@"run = CommandList\PB\SetTextures", part1Section);

        // Obfuscated Face texture `[TextureOverride_Tex_99]` (`cc33dd44`) mapped to Face (`3728223e`) via dynamic CommandList\PB\SetTextures!
        Assert.Contains("hash = 3728223e", portIni);
        Assert.Contains(@"Resource\PB\Diffuse = ref ResourceObfFaceDiffuse", portIni);
    }

    [Fact]
    public void LiveMorphRetarget_ConvertsTwoStageBlendshapeTransferToNativeCsT0PreSkin()
    {
        var skin = new CharacterSkinProfile(
            "default",
            "默认皮肤",
            ["default"],
            "3.4.0",
            [
                new CharacterPartProfile(
                    "Face",
                    "面部 (Face)",
                    "f1c077d0",
                    [new PartDrawRange("FaceA", 0, 7116)],
                    new PreSkinSignature("0e413398e86f7c2d", "88b60255", "76fbb175"),
                    KnownDx11Hashes: ["7fbbcf0d"])
            ]);
        _profileSvc.SaveExtractedSkin("morph-test-char", "表情重映射角色", skin);

        var dx11Ini = """
        [TextureOverrideFaceBlend]
        hash = 3ba8ce1b
        handling = skip
        if DRAW_TYPE == 2 || DRAW_TYPE == 4
            vb1 = ResourceFaceTexcoord
            vb2 = ResourceFaceBlend
            checktextureoverride = ib
        elif DRAW_TYPE == 1
            if vb0 !== null
                ResourceLRTargetCurrent = copy vb0
                run = CustomShaderLRRecover
                run = CustomShaderLRApply
                vb0 = ResourceLRMorphed
            else
                vb0 = ResourceFacePosition
            endif
            vb2 = ResourceFaceBlend
            Draw = 10, 0
        endif

        [TextureOverrideFaceA]
        hash = 7fbbcf0d
        match_first_index = 0
        match_index_count = 7116
        handling = skip
        ib = ResourceFaceAIB
        Resource\ZZMI\Diffuse = ref ResourceFaceADiffuse
        Resource\ZZMI\LightMap = ref ResourceFaceAMaterialMap
        run = CommandList\ZZMI\SetTextures
        drawindexed = 6, 0, 0

        [ResourceFacePosition]
        type = Buffer
        stride = 40
        filename = FacePosition.buf

        [ResourceFaceBlend]
        type = Buffer
        stride = 32
        filename = FaceBlend.buf

        [ResourceFaceTexcoord]
        type = Buffer
        stride = 48
        filename = FaceTexcoord.buf

        [ResourceFaceAIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = FaceA.ib

        [ResourceFaceADiffuse]
        filename = FaceADiffuse.dds

        [ResourceFaceAMaterialMap]
        filename = FaceAMaterialMap.dds

        [ResourceLRTargetCurrent]

        [ResourceLRTargetNeutral]
        type = StructuredBuffer
        stride = 40
        filename = Morphs/TargetNeutral.buf

        [ResourceLRProbes]
        type = StructuredBuffer
        stride = 12
        filename = Morphs/EyeProbes.buf

        [ResourceLRWeights]
        type = StructuredBuffer
        stride = 4
        filename = Morphs/WeightsZero.buf

        [ResourceLRBasis]
        type = StructuredBuffer
        stride = 40
        filename = FacePosition.buf

        [ResourceLRFaceMorph]
        type = StructuredBuffer
        stride = 40
        filename = Morphs/FaceMorph.buf

        [ResourceLRMorphed]
        type = ByteAddressBuffer
        stride = 40
        filename = FacePosition.buf

        [CustomShaderLRRecover]
        ResourceSaveT50 = ref cs-t50
        cs = Shaders/EyeWeights.hlsl
        cs-t50 = ref ResourceLRTargetCurrent
        cs-t51 = ref ResourceLRTargetNeutral
        cs-t54 = ref ResourceLRProbes
        cs-u6 = ref ResourceLRWeights
        dispatch = 4, 1, 1
        cs-t50 = null
        cs-t50 = ref ResourceSaveT50

        [CustomShaderLRApply]
        cs = Shaders/ApplyMorphs.hlsl
        cs-t52 = ref ResourceLRBasis
        cs-t54 = ref ResourceLRFaceMorph
        cs-t55 = ref ResourceLRWeights
        cs-u0 = ref ResourceLRMorphed
        dispatch = 1, 1, 1
        """;

        var eyeWeightsHlsl = """
        struct Vertex { float3 p; float3 n; float4 t; };
        StructuredBuffer<Vertex> CurrentTarget : register(t50);
        StructuredBuffer<Vertex> RestTarget : register(t51);
        StructuredBuffer<float3> Probes : register(t54);
        RWStructuredBuffer<float> Weights : register(u6);
        [numthreads(64,1,1)]
        void main(uint3 group : SV_GroupID, uint3 thread : SV_GroupThreadID) {
            uint count, stride; RestTarget.GetDimensions(count, stride);
            uint channels, weightStride; Weights.GetDimensions(channels, weightStride);
            if (group.x >= channels) return;
            if (thread.x == 0) Weights[group.x] = CurrentTarget[0].p.x - RestTarget[0].p.x + Probes[0].x;
        }
        """;

        var applyMorphsHlsl = """
        struct Vertex { float3 p; float3 n; float4 t; };
        StructuredBuffer<Vertex> Basis : register(t52);
        StructuredBuffer<Vertex> Corrections : register(t54);
        StructuredBuffer<float> Coefficients : register(t55);
        RWByteAddressBuffer Result : register(u0);
        [numthreads(64,1,1)]
        void main(uint3 id : SV_DispatchThreadID) {
            uint count, stride; Basis.GetDimensions(count, stride);
            if (id.x >= count) return;
            Vertex v = Basis[id.x];
            Result.Store3(id.x * 40, asuint(v.p));
            Result.Store3(id.x * 40 + 12, asuint(v.n));
            Result.Store4(id.x * 40 + 24, asuint(v.t));
        }
        """;

        var srcZip = Path.Combine(_tempRoot, "live-morph-dx11.zip");
        using (var z = ZipFile.Open(srcZip, ZipArchiveMode.Create))
        {
            AddText(z, "Mod/Remielle.ini", dx11Ini);
            AddText(z, "Mod/Shaders/EyeWeights.hlsl", eyeWeightsHlsl);
            AddText(z, "Mod/Shaders/ApplyMorphs.hlsl", applyMorphsHlsl);
            AddBytes(z, "Mod/FacePosition.buf", new byte[10 * 40]);        // 10 basis vertices
            AddBytes(z, "Mod/FaceBlend.buf", new byte[10 * 32]);
            AddBytes(z, "Mod/FaceTexcoord.buf", new byte[10 * 48]);
            AddBytes(z, "Mod/FaceA.ib", MakeUint32Ib([0, 1, 2, 2, 1, 3]));
            AddBytes(z, "Mod/FaceADiffuse.dds", new byte[128]);
            AddBytes(z, "Mod/FaceALightMap.dds", new byte[128]);           // Tests MaterialMap -> LightMap typo resolution!
            AddBytes(z, "Mod/Morphs/TargetNeutral.buf", new byte[8 * 40]); // 8 original rest vertices
            AddBytes(z, "Mod/Morphs/EyeProbes.buf", new byte[4 * 8 * 12]);
            AddBytes(z, "Mod/Morphs/WeightsZero.buf", new byte[4 * 4]);    // 4 morph channels
            AddBytes(z, "Mod/Morphs/FaceMorph.buf", new byte[4 * 10 * 40]);
        }

        var outZip = Path.Combine(_tempRoot, "live-morph-dx12.zip");
        var converter = new Dx11AutoConverterService(_profileSvc);
        var preflight = converter.AnalyzePreflight(srcZip, characterOverride: "morph-test-char");
        Assert.Equal(AutoConvertReadiness.ReadyWithWarnings, preflight.Readiness);
        Assert.False(preflight.HasCustomHlslShader);
        Assert.Empty(preflight.BlockingReasons);

        var res = converter.ConvertToDx12Zip(srcZip, outZip, new AutoConvertOptions(CharacterOverride: "morph-test-char"));

        Assert.True(res.Success, res.Message);
        Assert.Equal(0, res.Diagnostics!.ErrorCount);

        using var outArchive = ZipFile.OpenRead(outZip);
        var portIni = new StreamReader(outArchive.GetEntry("port_v2.ini")!.Open()).ReadToEnd();
        Assert.Contains("compute_native_inputs = cs-t0", portIni);
        Assert.Contains("run = CustomShader_Face_MorphRecover", portIni);
        Assert.Contains("run = CustomShader_Face_MorphApply", portIni);
        Assert.Contains("cs-t0 = Resource_Face_LiveMorphed", portIni);
        Assert.DoesNotContain("vb0 !== null", portIni);
        Assert.Contains("FaceALightMap.dds", portIni);

        var recHlsl = new StreamReader(outArchive.GetEntry("shaders/pb_face_morph_recover_dx12.hlsl")!.Open()).ReadToEnd();
        Assert.Contains("CurrentTarget : register(t0)", recHlsl);
        Assert.DoesNotContain("GetDimensions", recHlsl);
        Assert.Contains("count = 8u; stride = 40u;", recHlsl);
        Assert.Contains("channels = 4u; weightStride = 4u;", recHlsl);
    }

    [Fact]
    public void PureRabbitFxGlowMod_ReportsExplicitRabbitFxBlocker()
    {
        var srcZip = Path.Combine(_tempRoot, "pure-rabbitfx.zip");
        using (var z = ZipFile.Open(srcZip, ZipArchiveMode.Create))
        {
            AddText(z, "GlowEyes.ini", """
            [TextureOverride_EyesIB]
            hash = 2414f4b9
            $\RabbitFX\brightness = 90
            Resource\RabbitFX\Glowmap = ref Resource_Glow
            run = CommandList\RabbitFX\Run
            [Resource_Glow]
            filename = Glow.dds
            """);
            AddBytes(z, "Glow.dds", new byte[128]);
        }

        var converter = new Dx11AutoConverterService(_profileSvc);
        var report = converter.AnalyzePreflight(srcZip);
        Assert.Equal(AutoConvertReadiness.NeedsManualOrAi, report.Readiness);
        Assert.Contains(report.BlockingReasons, b => b.Contains("RabbitFX", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ConvertToDx12Zip_SupportsMultiIniNamespacesPersistentRwTexture2DPresentRelocationPackedShapeKeysAndGsTextFallback()
    {
        var srcZip = Path.Combine(_tempRoot, "multi-ns-rwtex-mod.zip");
        using (var z = ZipFile.Open(srcZip, ZipArchiveMode.Create))
        {
            AddText(z, "Yuzuha/UI_Main.ini", """
            namespace = YuzuhaMain
            [Constants]
            global persist $TanSkin = 1
            global persist $ahegao = 0
            global persist $sk_Big_Breast = 0.5
            global persist $sk_Leg_Fat = 0.25
            global $update_skin = 1
            global $update_shapekey = 1
            global $open = 0
            global $charActive = 0
            [Present]
            if $open == 1 && $charActive == 1
                run = CommandList\YuzuhaUIToggle\DrawPanel
            endif
            if $update_skin == 1
                run = CommandList\Yuzuha\ApplySkinBlend
                $update_skin = 0
            endif
            if $update_shapekey == 1
                run = CommandList\YuzuhaShapekey\ApplyShapeKey
                $update_shapekey = 0
            endif
            post $charActive = 0
            """);

            AddText(z, "Yuzuha/UI_Shader.ini", """
            namespace = YuzuhaUIShader
            [ResourceNumberAtlas]
            filename = UI\NumberAtlas.png
            [ResourceText]
            type = Buffer
            format = R8_UINT
            [ResourceInfoText]
            type = Buffer
            format = R8_UINT
            filename = Text\Info.md
            [CustomShaderDrawNumber]
            vs = Shader\NumberDraw.hlsl
            ps = Shader\NumberDraw.hlsl
            ps-t100 = Resource\YuzuhaUIShader\NumberAtlas
            x88 = 1
            blend = ADD SRC_ALPHA INV_SRC_ALPHA
            cull = none
            topology = triangle_strip
            run = BuiltInCommandListUnbindAllRenderTargets
            o0 = set_viewport bb
            Draw = 4,0
            [CustomShaderFormatText]
            cs = Shader\Text.hlsl
            dispatch = 1, 1, 1
            [CommandListDrawText]
            run = CustomShaderFormatText
            run = CustomShaderDrawText
            [CustomShaderDrawText]
            vs = Shader\Text.hlsl
            gs = Shader\Text.hlsl
            ps = Shader\Text.hlsl
            draw = 64, 0
            """);

            AddText(z, "Yuzuha/UI_Toggle.ini", """
            namespace = YuzuhaUIToggle
            [CommandListDrawPanel]
            local $tmpScale = 1.0
            $tmpScale = $tmpScale * 2.0
            Resource\YuzuhaUIShader\Text = copy Resource\YuzuhaUIShader\InfoText
            run = CommandList\YuzuhaUIShader\DrawText
            run = CustomShader\YuzuhaUIShader\DrawNumber
            """);

            AddText(z, "Yuzuha/Shapekey.ini", """
            namespace = YuzuhaShapekey
            [ResourceYuzuhaUpperBodyPosition]
            type = Buffer
            stride = 40
            filename = BodyPos.buf
            [ResourceSK1]
            type = Buffer
            stride = 40
            filename = SK1.buf
            [ResourceSK2]
            type = Buffer
            stride = 40
            filename = SK2.buf
            [ResourceUpperBody]
            type = Buffer
            stride = 40
            [CommandListApplyShapeKey]
            x100 = $\YuzuhaMain\sk_Big_Breast
            y100 = $\YuzuhaMain\sk_Leg_Fat
            run = CustomShaderUpper
            [CustomShaderUpper]
            cs = Shader\ShapeKey.hlsl
            cs-u5 = copy ResourceYuzuhaUpperBodyPosition
            cs-t50 = copy ResourceYuzuhaUpperBodyPosition
            cs-t51 = copy ResourceSK1
            cs-t52 = copy ResourceSK2
            ResourceUpperBody = ref cs-u5
            dispatch = 1, 1, 1
            """);

            AddText(z, "Yuzuha/Main.ini", """
            namespace = Yuzuha
            [ResourceBody]
            filename = Body.dds
            [ResourceBodyBlended]
            type = Texture2D
            width = 2048
            height = 2048
            format = R8G8B8A8_UNORM
            mode = uav
            [CustomShaderSkinBlend]
            cs = Shader\SkinBlend.hlsl
            dispatch = 256, 256, 1
            [CommandListApplySkinBlend]
            ResourceBodyBlended = copy ResourceBody
            cs-t0 = ResourceBody
            cs-u0 = ResourceBodyBlended
            run = CustomShaderSkinBlend
            post cs-t0 = null
            post cs-u0 = null
            [CommandListDrawUpper]
            if $\YuzuhaMain\TanSkin == 0
                Resource\ZZMI\Diffuse = copy ResourceBody
            else
                Resource\ZZMI\Diffuse = ref ResourceBodyBlended
            endif
            drawindexed = 6, 0, 0
            [CommandListFace]
            Resource\ZZMI\Diffuse = ref ResourceBody
            """);

            AddText(z, "Yuzuha/Yuzuha.ini", """
            [TextureOverrideYuzuhaUpperBodyBlend]
            hash = 0db66603
            handling = skip
            vb2 = ResourceBodyBlend
            if DRAW_TYPE == 1
                vb0 = Resource\YuzuhaShapekey\UpperBody
                draw = 8, 0
            endif
            [TextureOverrideYuzuhaUpperBodyTexcoord]
            hash = 688588f1
            vb1 = ResourceBodyTex
            [TextureOverrideYuzuhaUpperBodyIB]
            hash = 5144c409
            handling = skip
            [TextureOverrideYuzuhaUpperBodyA]
            hash = 5144c409
            match_first_index = 0
            ib = ResourceBodyAIB
            run = CommandList\Yuzuha\DrawUpper
            [ResourceBodyBlend]
            type = Buffer
            stride = 32
            filename = BodyBlend.buf
            [ResourceBodyTex]
            type = Buffer
            stride = 20
            filename = BodyTex.buf
            [ResourceBodyAIB]
            type = Buffer
            format = DXGI_FORMAT_R32_UINT
            filename = BodyA.ib
            """);

            AddText(z, "Yuzuha/Face/YuzhaFace.ini", """
            namespace = YuzhaFace
            [TextureOverrideYuzhaFaceFaceBlend]
            hash = 52400cce
            $\YuzuhaMain\charActive = 1
            if $\YuzuhaMain\ahegao == 1 && $\YuzuhaMain\charActive == 1
                handling = skip
                vb2 = ResourceFaceBlend
                if DRAW_TYPE == 1
                    vb0 = ResourceFacePos
                    draw = 8, 0
                endif
            endif
            [TextureOverrideYuzhaFaceFaceTexcoord]
            hash = 9d0f7ef5
            if $\YuzuhaMain\ahegao == 1 && $\YuzuhaMain\charActive == 1
                vb1 = ResourceFaceTex
            endif
            [TextureOverrideYuzhaFaceFaceIB]
            hash = 507384ea
            if $\YuzuhaMain\ahegao == 1 && $\YuzuhaMain\charActive == 1
                handling = skip
            endif
            [TextureOverrideYuzhaFaceFaceA]
            hash = 507384ea
            match_first_index = 0
            if $\YuzuhaMain\charActive == 1
                run = CommandList\Yuzuha\Face
                if $\YuzuhaMain\ahegao == 1
                    ib = ResourceFaceAIB
                    drawindexed = 6, 0, 0
                endif
            endif
            [ResourceFacePos]
            type = Buffer
            stride = 40
            filename = FacePos.buf
            [ResourceFaceBlend]
            type = Buffer
            stride = 32
            filename = FaceBlend.buf
            [ResourceFaceTex]
            type = Buffer
            stride = 36
            filename = FaceTex.buf
            [ResourceFaceAIB]
            type = Buffer
            format = DXGI_FORMAT_R32_UINT
            filename = FaceA.ib
            """);

            AddText(z, "Yuzuha/Hair/Hair.ini", """
            [TextureOverrideHairHairA]
            hash = 7a504287
            match_first_index = 0
            Resource\ZZMI\Diffuse = ref Resource\Yuzuha\BodyBlended
            """);

            AddText(z, "Yuzuha/Bag/Bag.ini", """
            [TextureOverrideBagBagIB]
            hash = cf3172e4
            handling = skip
            [TextureOverrideBagBagA]
            hash = cf3172e4
            match_first_index = 0
            ib = ResourceBagAIB
            ; drawindexed = 6, 0, 0
            [ResourceBagAIB]
            type = Buffer
            format = DXGI_FORMAT_R32_UINT
            filename = BagA.ib
            """);

            AddText(z, "Yuzuha/Shader/SkinBlend.hlsl", """
            Texture2D<float4> BaseTex : register(t0);
            RWTexture2D<float4> OutputTex : register(u0);
            SamplerState samLinear { Filter = MIN_MAG_MIP_LINEAR; AddressU = Clamp; AddressV = Clamp; };
            [numthreads(8, 8, 1)]
            void main(uint3 id : SV_DispatchThreadID) {
                OutputTex[id.xy] = BaseTex.SampleLevel(samLinear, float2(0.5, 0.5), 0);
            }
            """);

            AddText(z, "Yuzuha/Shader/ShapeKey.hlsl", """
            RWStructuredBuffer<float4> rw_buffer : register(u5);
            Texture1D<float4> IniParams : register(t120);
            [numthreads(64, 1, 1)]
            void main(uint3 id : SV_DispatchThreadID) { }
            """);

            AddText(z, "Yuzuha/Shader/NumberDraw.hlsl", """
            Texture1D<float4> IniParams : register(t120);
            #define VAL IniParams[88].x
            #ifdef VERTEX_SHADER
            void main(out float4 p : SV_Position0, uint v : SV_VertexID) { p = 0; }
            #endif
            #ifdef PIXEL_SHADER
            Texture2D<float4> FontAtlas : register(t100);
            SamplerState LinearSampler { Filter = MIN_MAG_MIP_LINEAR; };
            void main(float4 p : SV_Position0, out float4 r : SV_Target0) { r = FontAtlas.Sample(LinearSampler, 0); }
            #endif
            """);

            AddText(z, "Yuzuha/Shader/Text.hlsl", "// GS text shader");
            AddBytes(z, "Yuzuha/UI/NumberAtlas.png", new byte[64]);
            AddBytes(z, "Yuzuha/Text/Info.md", new byte[16]);
            AddBytes(z, "Yuzuha/Body.dds", new byte[128]);
            AddBytes(z, "Yuzuha/BodyPos.buf", new byte[8 * 40]);
            AddBytes(z, "Yuzuha/SK1.buf", new byte[8 * 40]);
            AddBytes(z, "Yuzuha/SK2.buf", new byte[8 * 40]);
            AddBytes(z, "Yuzuha/BodyBlend.buf", new byte[8 * 32]);
            AddBytes(z, "Yuzuha/BodyTex.buf", new byte[8 * 20]);
            AddBytes(z, "Yuzuha/BodyA.ib", MakeUint32Ib([0, 1, 2, 2, 1, 3]));
            AddBytes(z, "Yuzuha/Face/FacePos.buf", new byte[8 * 40]);
            AddBytes(z, "Yuzuha/Face/FaceBlend.buf", new byte[8 * 32]);
            AddBytes(z, "Yuzuha/Face/FaceTex.buf", new byte[8 * 36]);
            AddBytes(z, "Yuzuha/Face/FaceA.ib", MakeUint32Ib([0, 1, 2, 2, 1, 3]));
            AddBytes(z, "Yuzuha/Bag/BagA.ib", MakeUint32Ib([0, 1, 2, 2, 1, 3]));
        }

        var outZip = Path.Combine(_tempRoot, "multi-ns-rwtex-out.zip");
        var report = _converter.AnalyzePreflight(srcZip);
        Assert.Equal(AutoConvertReadiness.ReadyWithWarnings, report.Readiness);
        Assert.Empty(report.BlockingReasons);

        var res = _converter.ConvertToDx12Zip(srcZip, outZip);
        Assert.True(res.Success, res.Message);
        Assert.Equal(0, res.Diagnostics!.ErrorCount);

        using var outArchive = ZipFile.OpenRead(outZip);
        var portIni = new StreamReader(outArchive.GetEntry("port_v2.ini")!.Open()).ReadToEnd();

        // 1. Namespace flattened & local $tmpScale preserved
        Assert.DoesNotContain("namespace =", portIni);
        Assert.Contains("local $tmpScale = 1.0", portIni);
        Assert.Contains("[Resource_ns_Yuzuha_BodyBlended]", portIni);
        Assert.Contains("type = RWTexture2D", portIni);
        Assert.Contains("mode = uav", portIni);
        Assert.DoesNotContain("= copy Resource", portIni);

        // 2. [Present] keeps 2D UI DrawPanel, while dirty-flagged ApplySkinBlend moved to [CommandList_PreSkin_Body]
        var presentIdx = portIni.IndexOf("[Present]", StringComparison.Ordinal);
        var preSkinBodyIdx = portIni.IndexOf("[CommandList_PreSkin_Body]", StringComparison.Ordinal);
        var applySkinCallIdx = portIni.IndexOf("run = CommandList_ns_Yuzuha_ApplySkinBlend", StringComparison.Ordinal);
        Assert.True(presentIdx >= 0 && preSkinBodyIdx > presentIdx && applySkinCallIdx > preSkinBodyIdx);
        Assert.Contains("run = CommandList_ns_YuzuhaUIToggle_DrawPanel", portIni);
        Assert.DoesNotContain("CustomShader_ns_YuzuhaUIShader_DrawText", portIni);

        // 3. Packed 2-channel ShapeKey translated to native Shape_1 / Shape_2 without drawindexed = auto pollution on UpperBodyA
        Assert.Contains("[CustomShader_Body_Shape_1]", portIni);
        Assert.Contains("[CustomShader_Body_Shape_2]", portIni);
        Assert.DoesNotContain("drawindexed = auto", portIni);

        // 4. Compute CS uses zero-sampler PB_SampleLinearClamp, 2D UI PS uses `: register(s0);`, and 36-byte Face Texcoord upgraded to 48-byte
        var skinHlslEntry = outArchive.Entries.Single(e => e.FullName.Contains("SkinBlend.hlsl", StringComparison.OrdinalIgnoreCase));
        var skinHlsl = new StreamReader(skinHlslEntry.Open()).ReadToEnd();
        Assert.Contains("PB_SampleLinearClamp", skinHlsl);
        Assert.DoesNotContain("SamplerState", skinHlsl);

        var uiHlslEntry = outArchive.Entries.Single(e => e.FullName.Contains("NumberDraw.hlsl", StringComparison.OrdinalIgnoreCase));
        var uiHlsl = new StreamReader(uiHlslEntry.Open()).ReadToEnd();
        Assert.Contains("SamplerState LinearSampler : register(s0);", uiHlsl);

        Assert.Contains("[Resource_Face_Texcoord]\r\ntype = Buffer\r\nstride = 48", portIni.Replace("\n", "\r\n").Replace("\r\r\n", "\r\n"));
    }

    [Fact]
    public void PureTextureRecolorMod_AutoConvertsWithoutAnyMeshBuffersAndLearnsTextureHashes()
    {
        // Step 1: Convert a classic XXMI mod with sibling texture hashes so the profile auto-learns ps-t3 / ps-t5 DX11 texture hashes.
        var teacherZip = Path.Combine(_tempRoot, "yuzuha-teacher.zip");
        using (var z = ZipFile.Open(teacherZip, ZipArchiveMode.Create))
        {
            AddText(z, "Yuzuha.ini", """
                [TextureOverrideYuzuhaHairBlend]
                hash = 606c88ae
                vb0 = ResourceHairPos
                vb2 = ResourceHairBlend
                handling = skip
                draw = 4, 0

                [TextureOverrideYuzuhaHairTexcoord]
                hash = dc2821dc
                vb1 = ResourceHairTex

                [TextureOverrideYuzuhaHairA]
                hash = 7a504287
                match_first_index = 0
                ib = ResourceHairAIB
                drawindexed = 6, 0, 0

                [TextureOverrideYuzuhaHairADiffuse]
                hash = a1b2c3d4
                this = ResourceHairDiff

                [TextureOverrideYuzuhaHairALightMap]
                hash = e5f60718
                this = ResourceHairLight

                [ResourceHairPos]
                type = Buffer
                stride = 40
                filename = HairPos.buf
                [ResourceHairBlend]
                type = Buffer
                stride = 32
                filename = HairBlend.buf
                [ResourceHairTex]
                type = Buffer
                stride = 20
                filename = HairTex.buf
                [ResourceHairAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = HairA.ib
                [ResourceHairDiff]
                filename = HairDiff.dds
                [ResourceHairLight]
                filename = HairLight.dds
                """);
            AddBytes(z, "HairPos.buf", new byte[4 * 40]);
            AddBytes(z, "HairBlend.buf", new byte[4 * 32]);
            AddBytes(z, "HairTex.buf", new byte[4 * 20]);
            AddBytes(z, "HairA.ib", MakeUint32Ib([0, 1, 2, 2, 1, 3]));
            AddBytes(z, "HairDiff.dds", new byte[64]);
            AddBytes(z, "HairLight.dds", new byte[64]);
        }

        var teacherOut = Path.Combine(_tempRoot, "yuzuha-teacher-out.zip");
        var teacherRes = _converter.ConvertToDx12Zip(teacherZip, teacherOut);
        Assert.True(teacherRes.Success, teacherRes.Message);

        // Step 2: Now convert a 100% pure-texture recolor mod with ZERO .buf/.ib files and obfuscated section names!
        var pureTexZip = Path.Combine(_tempRoot, "pure-hair-recolor.zip");
        using (var z = ZipFile.Open(pureTexZip, ZipArchiveMode.Create))
        {
            AddText(z, "recolor.ini", """
                [Constants]
                global persist $tint = 0

                [TextureOverride_ObfTex1]
                hash = a1b2c3d4
                if $tint == 0
                    this = ResourceWhiteHair
                endif

                [TextureOverride_ObfTex2]
                hash = e5f60718
                this = ResourceHairLightRecolor

                [ResourceWhiteHair]
                filename = WhiteHair.dds
                [ResourceHairLightRecolor]
                filename = LightRecolor.dds
                """);
            AddBytes(z, "WhiteHair.dds", new byte[64]);
            AddBytes(z, "LightRecolor.dds", new byte[64]);
        }

        var preflight = _converter.AnalyzePreflight(pureTexZip);
        Assert.Equal(AutoConvertReadiness.Ready, preflight.Readiness);
        Assert.Equal("yuzuha-ukinami", preflight.MatchedSkin!.CharacterId);
        Assert.Equal(2, preflight.PureTextureOverrideCount);

        var pureOut = Path.Combine(_tempRoot, "pure-hair-recolor-out.zip");
        var pureRes = _converter.ConvertToDx12Zip(pureTexZip, pureOut);
        Assert.True(pureRes.Success, pureRes.Message);
        Assert.Equal(0, pureRes.Diagnostics!.ErrorCount);

        using var outArchive = ZipFile.OpenRead(pureOut);
        var portIni = new StreamReader(outArchive.GetEntry("port_v2.ini")!.Open()).ReadToEnd();
        Assert.Contains("hash = 34a5d864", portIni);
        Assert.DoesNotContain("if ps == 3", portIni);
        Assert.Contains(@"Resource\PB\Diffuse = ref ResourceWhiteHair", portIni);
        Assert.Contains(@"Resource\PB\LightMap = ref ResourceHairLightRecolor", portIni);
        Assert.Contains(@"run = CommandList\PB\SetTextures", portIni);
        Assert.Contains("drawindexed = 18075, 0, 0", portIni);
        Assert.Contains("drawindexed = 3891, 18075, 0", portIni);
    }

    [Fact]
    public void ConvertToDx12Zip_SupportsCfgIncludesSynthesizesUndeclaredKeyVarsAndStripsShaderOverrideOnlyHlsl()
    {
        var mainIni = """
        [Include]
        include = switches_test.cfg

        [Constants]
        global $active = 0

        [Present]
        post $active = 0

        [KeyOrphanColor]
        condition = $active == 1
        key = /
        type = cycle
        $orphan_color = 0,1

        [TextureOverrideBodyBlend]
        hash = eff05950
        handling = skip
        vb2 = ResourceBodyBlend
        if DRAW_TYPE == 1
            vb0 = ResourceBodyPos
            draw = 4, 0
            $active = 1
        endif

        [TextureOverrideBodyTexcoord]
        hash = 2abc67fb
        vb1 = ResourceBodyTex

        [TextureOverrideBodyA]
        hash = 12251f42
        match_first_index = 0
        ib = ResourceBodyIB
        Resource\ZZMI\Diffuse = ref ResourceBodyDiff
        run = CommandList\ZZMI\SetTextures
        if $cfg_skirt == 0
            drawindexed = 6, 0, 0
        endif
        if $\TTL\has_pending_layer == 1 && @Resource\TTL\FrontAux
            $active = 1
        endif

        [ShaderOverrideScenePost]
        hash = 7eabecd5696f8d79
        run = CommandListScenePost

        [CommandListScenePost]
        run = CustomShaderUnpackagedPost

        [CustomShaderUnpackagedPost]
        vs = MissingEffects/PostBoost.hlsl
        ps = MissingEffects/PostBoost.hlsl
        draw = 3, 0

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

        [ResourceBodyIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = body.ib

        [ResourceBodyDiff]
        filename = diff.dds
        """;

        var cfgIni = """
        [Constants]
        global persist $cfg_skirt = 0

        [KeyCfgSkirt]
        key = VK_UP
        type = cycle
        $cfg_skirt = 0,1
        """;

        var zipPath = Path.Combine(_tempRoot, "cfg-undeclared-postfx.zip");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddText(z, "Mod/main.ini", mainIni);
            AddText(z, "Mod/switches_test.cfg", cfgIni);
            AddBytes(z, "Mod/pos.buf", new byte[4 * 40]);
            AddBytes(z, "Mod/blend.buf", new byte[4 * 32]);
            AddBytes(z, "Mod/tex.buf", new byte[4 * 20]);
            AddBytes(z, "Mod/body.ib", MakeUint32Ib([0, 1, 2, 2, 1, 3]));
            AddBytes(z, "Mod/diff.dds", new byte[128]);
        }

        var outZip = Path.Combine(_tempRoot, "cfg-undeclared-postfx-dx12.zip");
        var res = _converter.ConvertToDx12Zip(zipPath, outZip);
        Assert.True(res.Success, res.Message);
        Assert.Contains(res.Warnings!, w => w.Contains("CustomShaderUnpackagedPost", StringComparison.OrdinalIgnoreCase));

        using var outArchive = ZipFile.OpenRead(outZip);
        var portIni = new StreamReader(outArchive.GetEntry("port_v2.ini")!.Open()).ReadToEnd();
        Assert.Contains("global persist $cfg_skirt = 0", portIni);
        Assert.Contains("[KeyCfgSkirt]", portIni);
        Assert.Contains("global $orphan_color = 0", portIni);
        Assert.DoesNotContain("CustomShaderUnpackagedPost", portIni);
    }

    [Fact]
    public void ConvertToDx12Zip_DegradesVsT0BonePhysicsCsPreservesTopLevelIbAndPrunesUnmergedSo0Borrows()
    {
        var rinaIni = """
        [Constants]
        global $active = 0
        global persist $skin = 0
        global $hairso = 0
        global $cb3have = 0
        global $jran = 0

        [Present]
        post $active = 0
        post $jran = 0

        [TextureOverrideRinaBodyBlend]
        hash = 17471aea
        handling = skip
        vb2 = ResourceBodyBlend
        if DRAW_TYPE == 1
            vb0 = ResourceBodyPos
            draw = 4, 0
        endif
        $active = 1

        [TextureOverrideRinaBodyTexcoord]
        hash = 4c259bf3
        vb1 = ResourceBodyTex24

        [TextureOverrideRinaBody]
        hash = 2825da1e
        match_first_index = 0
        ib = ResourceBodyIB
        Resource\ZZMI\Diffuse = ref ResourceDiff
        run = CommandList\ZZMI\SetTextures
        if $skin == 0
            drawindexed = 6, 0, 0
            if $hairso == 1 && @ps-t3 && (DRAW_TYPE == 2 || DRAW_TYPE == 4)
                ib = ResourceHairIB
                vb0 = ResourceHairSO0
                vb1 = ResourceHairTex20
                vb2 = ResourceHairBlend
                drawindexed = 6, 0, 0
            endif
        endif

        [TextureOverrideRinaHairBlend]
        hash = fef908be
        handling = skip
        vb2 = ResourceHairBlend
        if DRAW_TYPE == 1
            run = CommandListHairJiggle
            vb0 = ResourceHairPos
            draw = 4, 0
            ResourceHairSO0 = ref so0
            $hairso = 1
        endif
        $active = 1

        [TextureOverrideRinaHairTexcoord]
        hash = 0dda44b1
        vb1 = ResourceHairTex20

        [TextureOverrideRinaHair]
        hash = cdb2cc7d
        match_first_index = 0
        ib = ResourceHairIB
        Resource\ZZMI\Diffuse = ref ResourceDiff
        run = CommandList\ZZMI\SetTextures
        if $skin == 0
            if $hairso == 1 && @ps-t3 && (DRAW_TYPE == 2 || DRAW_TYPE == 4)
            else
                ResourceHairCB3Bak = ref ps-cb3
                if $cb3have == 1
                    ps-cb3 = ResourceBodyCB3
                endif
                drawindexed = 6, 0, 0
                ps-cb3 = ref ResourceHairCB3Bak
            endif
        endif

        [CommandListHairJiggle]
        if $jran == 0
            $jran = 1
            ResourceJiggleOrig = ref vs-t0
            ResourceJiggleOut = copy vs-t0
            run = CustomShaderHairJiggle
        endif
        vs-t0 = ref ResourceJiggleOut unless_null

        [CustomShaderHairJiggle]
        cs = res/jiggle.hlsl
        cs-t0 = ref ResourceJiggleOrig
        cs-u0 = ref ResourceJiggleOut
        dispatch = 1, 1, 1

        [ResourceBodyPos]
        type = Buffer
        stride = 40
        filename = bpos.buf

        [ResourceBodyBlend]
        type = Buffer
        stride = 32
        filename = bblend.buf

        [ResourceBodyTex24]
        type = Buffer
        stride = 24
        filename = btex24.buf

        [ResourceBodyIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = body.ib

        [ResourceHairPos]
        type = Buffer
        stride = 40
        filename = hpos.buf

        [ResourceHairBlend]
        type = Buffer
        stride = 32
        filename = hblend.buf

        [ResourceHairTex20]
        type = Buffer
        stride = 20
        filename = htex20.buf

        [ResourceHairIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = hair.ib

        [ResourceDiff]
        filename = diff.dds

        [ResourceBodyCB3]
        [ResourceHairCB3Bak]
        [ResourceHairSO0]
        stride = 40
        [ResourceJiggleOrig]
        [ResourceJiggleOut]
        """;

        var jiggleHlsl = """
        struct BoneMat { float4 r0; float4 r1; float4 r2; };
        StructuredBuffer<BoneMat> OrigBones : register(t0);
        RWStructuredBuffer<BoneMat> OutBones : register(u0);
        [numthreads(1, 1, 1)]
        void main(uint3 dtid : SV_DispatchThreadID) { OutBones[0] = OrigBones[0]; }
        """;

        var zipPath = Path.Combine(_tempRoot, "bone-jiggle-so0.zip");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddText(z, "Mod/rina.ini", rinaIni);
            AddText(z, "Mod/res/jiggle.hlsl", jiggleHlsl);
            AddBytes(z, "Mod/bpos.buf", new byte[4 * 40]);
            AddBytes(z, "Mod/bblend.buf", new byte[4 * 32]);
            AddBytes(z, "Mod/btex24.buf", new byte[4 * 24]);
            AddBytes(z, "Mod/body.ib", MakeUint32Ib([0, 1, 2, 2, 1, 3]));
            AddBytes(z, "Mod/hpos.buf", new byte[4 * 40]);
            AddBytes(z, "Mod/hblend.buf", new byte[4 * 32]);
            AddBytes(z, "Mod/htex20.buf", new byte[4 * 20]);
            AddBytes(z, "Mod/hair.ib", MakeUint32Ib([0, 2, 1, 1, 2, 3]));
            AddBytes(z, "Mod/diff.dds", new byte[128]);
        }

        var outZip = Path.Combine(_tempRoot, "bone-jiggle-so0-dx12.zip");
        var res = _converter.ConvertToDx12Zip(zipPath, outZip);
        Assert.True(res.Success, res.Message);
        Assert.Contains(res.Warnings!, w => w.Contains("CustomShaderHairJiggle", StringComparison.OrdinalIgnoreCase));

        using var outArchive = ZipFile.OpenRead(outZip);
        var portIni = new StreamReader(outArchive.GetEntry("port_v2.ini")!.Open()).ReadToEnd();
        Assert.DoesNotContain("CustomShaderHairJiggle", portIni);
        Assert.DoesNotContain("ps-cb3", portIni);
        Assert.DoesNotContain("@ps-t3", portIni);
        Assert.DoesNotContain("DRAW_TYPE", portIni);
        var bodySectionIdx = portIni.IndexOf("[TextureOverride_Body_BodyA_", StringComparison.Ordinal);
        Assert.True(bodySectionIdx >= 0, "Expected Body draw section in port_v2.ini");
        var bodySection = portIni[bodySectionIdx..].Split("\n[")[0];
        Assert.Contains("ib = Resource_Body_BodyA_1_v1_Index", bodySection);
        Assert.Contains("ib = Resource_Body_BodyA_1_v2_Index", bodySection);
        Assert.Contains("vb0 = Resource_Hair_SkinnedOut", bodySection);
        Assert.Contains("vb3 = Resource_Hair_SkinnedOut", bodySection);
        Assert.Contains("vb1 = Resource_Hair_Texcoord", bodySection);
        Assert.Contains("vb2 = Resource_Hair_Blend", bodySection);
        Assert.Contains("if $hairso == 1 && ps-t3->width > 0", bodySection);
        var hairSectionIdx = portIni.IndexOf("[TextureOverride_Hair_HairA_", StringComparison.Ordinal);
        Assert.True(hairSectionIdx >= 0, "Expected Hair draw section in port_v2.ini");
        var hairSection = portIni[hairSectionIdx..].Split("\n[")[0];
        Assert.Contains("if $hairso == 1 && ps-t3->width > 0", hairSection);
        Assert.Contains("drawindexed = 6, 0, 0", hairSection);
    }

    [Fact]
    public void ConvertToDx12Zip_CoalescesMultiIniSameRangeSetupAndGeometrySections()
    {
        var texIni = """
        [TextureOverride0Yidhari11A]
        hash = 12251f42
        match_first_index = 0
        $\RabbitFX\brightness = 90
        Resource\RabbitFX\GlowMap = ref ResourceFX
        Resource\ZZMI\Diffuse = ref ResourceDiffuse
        run = CommandList\ZZMI\SetTextures
        run = CommandList\RabbitFX\Run

        [ResourceDiffuse]
        filename = Diffuse.dds

        [ResourceFX]
        filename = FX.dds
        """;

        var meshIni = """
        [Constants]
        global $active = 0

        [Present]
        post $active = 0

        [TextureOverride0Yidhari11Blend]
        hash = eff05950
        handling = skip
        vb2 = ResourceBodyBlend
        if DRAW_TYPE == 1
            vb0 = ResourceBodyPos
            draw = 4, 0
            $active = 1
        endif

        [TextureOverride0Yidhari11Texcoord]
        hash = 2abc67fb
        vb1 = ResourceBodyTex

        [TextureOverride0Yidhari11IB]
        hash = 12251f42
        handling = skip

        [TextureOverride0Yidhari11A]
        hash = 12251f42
        match_first_index = 0
        ib = ResourceBodyIB
        run = CommandList\ZZMI\SetTextures
        drawindexed = 6, 0, 0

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

        [ResourceBodyIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = body.ib
        """;

        var zipPath = Path.Combine(_tempRoot, "multi-ini-split-draw.zip");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddText(z, "Mod/0.ini", texIni);
            AddText(z, "Mod/0Yidhari.ini", meshIni);
            AddBytes(z, "Mod/pos.buf", new byte[4 * 40]);
            AddBytes(z, "Mod/blend.buf", new byte[4 * 32]);
            AddBytes(z, "Mod/tex.buf", new byte[4 * 20]);
            AddBytes(z, "Mod/body.ib", MakeUint32Ib([0, 1, 2, 2, 1, 3]));
            AddBytes(z, "Mod/Diffuse.dds", new byte[128]);
            AddBytes(z, "Mod/FX.dds", new byte[128]);
        }

        var outZip = Path.Combine(_tempRoot, "multi-ini-split-draw-dx12.zip");
        var res = _converter.ConvertToDx12Zip(zipPath, outZip);
        Assert.True(res.Success, res.Message);
        Assert.Equal(1, res.Preflight!.MatchedMeshCount);

        using var outArchive = ZipFile.OpenRead(outZip);
        var portIni = new StreamReader(outArchive.GetEntry("port_v2.ini")!.Open()).ReadToEnd();
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(portIni, @"^\[TextureOverride_Body_BodyA_\d+Draw\]", System.Text.RegularExpressions.RegexOptions.Multiline));
        Assert.Contains(@"Resource\PB\Diffuse = ref ResourceDiffuse", portIni);
        Assert.Contains("ib = Resource_Body_BodyA_1_Index", portIni);
    }

    [Fact]
    public void ConvertToDx12Zip_EmitsConditionalIbAutoDrawAfterBranchTexturesAndHonorsDotted1024SlotCompanion()
    {
        var mergedIni = """
        [Constants]
        global persist $swapvar = 0
        global $active = 0

        [Present]
        post $active = 0

        [TextureOverrideBody1Position]
        hash = 9b17301d
        run = CommandListBody1Position

        [TextureOverrideBody1Texcoord]
        hash = 240d8c83
        run = CommandListBody1Texcoord

        [TextureOverrideBody1IB]
        hash = 7a110804
        run = CommandListBody1IB

        [TextureOverrideBody1]
        hash = 7a110804
        match_first_index = 0
        run = CommandListBody1

        [TextureOverrideBody1MaterialMap]
        hash = dba7d767
        this = ResourceBody1MaterialMap.0

        [TextureOverrideAstraYao.BodyA.LightMap.1024]
        hash = 3f9f0d8a
        this = ResourceBody1MaterialMap.0

        [TextureOverrideBody1LightMap]
        hash = 21d5f5e3
        this = ResourceBody1LightMap.0

        [TextureOverrideAstraYao.BodyA.MaterialMap.1024]
        hash = c4248e2d
        this = ResourceBody1LightMap.0

        [TextureOverrideBody2Position]
        hash = 97cef448
        run = CommandListBody2Position

        [TextureOverrideBody2Texcoord]
        hash = 1433ee78
        run = CommandListBody2Texcoord

        [TextureOverrideBody2IB]
        hash = 92f33156
        run = CommandListBody2IB

        [TextureOverrideBody2]
        hash = 92f33156
        match_first_index = 0
        run = CommandListBody2

        [CommandListBody1Position]
        if $swapvar == 0
            handling = skip
            vb0 = ResourceBody1Pos.0
            vb2 = ResourceBody1Blend.0
            draw = 4, 0
            $active = 1
        endif

        [CommandListBody1Texcoord]
        if $swapvar == 0
            vb1 = ResourceBody1Tex.0
        endif

        [CommandListBody1IB]
        if $swapvar == 0
            handling = skip
            drawindexed = auto
        endif

        [CommandListBody1]
        if $swapvar == 0
            ib = ResourceBody1IB.0
        endif

        [CommandListBody2Position]
        if $swapvar == 0
            handling = skip
            vb0 = ResourceBody2Pos.0
            vb2 = ResourceBody2Blend.0
            draw = 4, 0
        else if $swapvar == 1
            handling = skip
            vb0 = ResourceBody2Pos.1
            vb2 = ResourceBody2Blend.1
            draw = 4, 0
        endif

        [CommandListBody2Texcoord]
        if $swapvar == 0
            vb1 = ResourceBody2Tex.0
        else if $swapvar == 1
            vb1 = ResourceBody2Tex.1
        endif

        [CommandListBody2IB]
        if $swapvar == 0
            handling = skip
            drawindexed = auto
        else if $swapvar == 1
            handling = skip
            drawindexed = auto
        endif

        [CommandListBody2]
        if $swapvar == 0
            ib = ResourceBody2IB.0
            ps-t3 = ResourceBody2Diffuse.0
            ps-t5 = ResourceBody2MaterialMap.0
            ps-t6 = ResourceBody2LightMap.0
        else if $swapvar == 1
            ib = ResourceBody2IB.1
            ps-t3 = ResourceBody2Diffuse.1
            ps-t5 = ResourceBody2MaterialMap.1
            ps-t6 = ResourceBody2LightMap.1
        endif

        [ResourceBody1Pos.0]
        type = Buffer
        stride = 40
        filename = p.buf
        [ResourceBody1Blend.0]
        type = Buffer
        stride = 32
        filename = b.buf
        [ResourceBody1Tex.0]
        type = Buffer
        stride = 20
        filename = t.buf
        [ResourceBody1IB.0]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = ib.buf
        [ResourceBody1MaterialMap.0]
        filename = d.dds
        [ResourceBody1LightMap.0]
        filename = d.dds
        [ResourceBody2Pos.0]
        type = Buffer
        stride = 40
        filename = p.buf
        [ResourceBody2Blend.0]
        type = Buffer
        stride = 32
        filename = b.buf
        [ResourceBody2Tex.0]
        type = Buffer
        stride = 24
        filename = t24.buf
        [ResourceBody2IB.0]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = ib.buf
        [ResourceBody2Diffuse.0]
        filename = d.dds
        [ResourceBody2MaterialMap.0]
        filename = d.dds
        [ResourceBody2LightMap.0]
        filename = d.dds
        [ResourceBody2Pos.1]
        type = Buffer
        stride = 40
        filename = p.buf
        [ResourceBody2Blend.1]
        type = Buffer
        stride = 32
        filename = b.buf
        [ResourceBody2Tex.1]
        type = Buffer
        stride = 24
        filename = t24.buf
        [ResourceBody2IB.1]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = ib.buf
        [ResourceBody2Diffuse.1]
        filename = d.dds
        [ResourceBody2MaterialMap.1]
        filename = d.dds
        [ResourceBody2LightMap.1]
        filename = d.dds
        """;

        var zipPath = Path.Combine(_tempRoot, "astra-conditional-ib.zip");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddText(z, "AstraMod/merged.ini", mergedIni);
            AddBytes(z, "AstraMod/p.buf", new byte[4 * 40]);
            AddBytes(z, "AstraMod/b.buf", new byte[4 * 32]);
            AddBytes(z, "AstraMod/t.buf", new byte[4 * 20]);
            AddBytes(z, "AstraMod/t24.buf", new byte[4 * 24]);
            AddBytes(z, "AstraMod/ib.buf", MakeUint32Ib([0, 1, 2, 2, 1, 3]));
            AddBytes(z, "AstraMod/d.dds", new byte[128]);
        }

        var outZip = Path.Combine(_tempRoot, "astra-conditional-ib-dx12.zip");
        var res = _converter.ConvertToDx12Zip(zipPath, outZip);
        Assert.True(res.Success, res.Message);

        using var outArchive = ZipFile.OpenRead(outZip);
        var portIni = new StreamReader(outArchive.GetEntry("port_v2.ini")!.Open()).ReadToEnd();

        // Body1 adopted the authoritative .1024 companion slot mapping (MaterialMap.0 -> LightMap, LightMap.0 -> MaterialMap).
        Assert.Contains(@"Resource\PB\LightMap = ref ResourceBody1MaterialMap.0", portIni);
        Assert.Contains(@"Resource\PB\MaterialMap = ref ResourceBody1LightMap.0", portIni);

        // LegsA branch 0 binds Diffuse + flushes SetTextures BEFORE drawindexed = auto!
        var legsIdx = portIni.IndexOf("[TextureOverride_Legs_LegsA_2Draw]", StringComparison.Ordinal);
        Assert.True(legsIdx >= 0);
        var legsSec = portIni[legsIdx..];
        var diff0Pos = legsSec.IndexOf(@"Resource\PB\Diffuse = ref ResourceBody2Diffuse.0", StringComparison.Ordinal);
        var setTex0Pos = legsSec.IndexOf(@"run = CommandList\PB\SetTextures", diff0Pos, StringComparison.Ordinal);
        var draw0Pos = legsSec.IndexOf("drawindexed = auto", diff0Pos, StringComparison.Ordinal);
        var branch1Pos = legsSec.IndexOf("else if $swapvar == 1", diff0Pos, StringComparison.Ordinal);
        Assert.True(diff0Pos > 0 && setTex0Pos > diff0Pos && draw0Pos > setTex0Pos && branch1Pos > draw0Pos);
    }

    [Fact]
    public void ConvertToDx12Zip_ClassicThisOverrides_DisambiguatesCrossSlotDuplicateProfileTextureHashes()
    {
        var part = new CharacterPartProfile(
            "Body",
            "主体 (Body)",
            "1729330d",
            [new PartDrawRange("BodyA", 0, 3, 1)],
            new PreSkinSignature("0e413398e86f7c2d", "cee1795c", "15441eb4", 2, 32, 64, BoneCount: 119, OriginalVertexCount: 4),
            KnownDx11Hashes: ["04b53ecd"],
            KnownDx11VbHashes: ["67eafa06", "26f9ba95", "5ea06832"],
            KnownDx11TextureHashes: new Dictionary<string, List<string>>
            {
                ["ps-t3"] = ["a59b14c0"],
                // Polluted cross-slot duplicates: 16aab2ab (ps-t6 1024) in ps-t5 and 716561f0 (ps-t5 1024) in ps-t6.
                ["ps-t5"] = ["716561f0", "d022d32c", "16aab2ab"],
                ["ps-t6"] = ["16aab2ab", "8624e4e4", "716561f0"]
            });
        var profile = new CharacterProfile(
            "test-evelyn-crossslot",
            "测试伊芙琳跨槽位",
            ["EvelynCrossSlot"],
            [new CharacterSkinProfile("default", "默认皮肤", ["default"], "3.4.0", [part])]);
        Directory.CreateDirectory(_profileSvc.UserProfilesDirectory);
        File.WriteAllText(
            Path.Combine(_profileSvc.UserProfilesDirectory, "test-evelyn-crossslot.json"),
            System.Text.Json.JsonSerializer.Serialize(profile));

        var zipPath = Path.Combine(_tempRoot, "evelyn-crossslot.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddText(zip, "Config.ini", """
                [Constants]
                global persist $swapkey1 = 0
                [TextureOverride_VB_Position]
                hash = 67eafa06
                vb0 = ResourcePosition
                [TextureOverride_VB_Texcoord]
                hash = 26f9ba95
                vb1 = ResourceTexcoord
                [TextureOverride_VB_Blend]
                hash = 5ea06832
                vb2 = ResourceBlend
                [TextureOverride_IB_Head]
                hash = 04b53ecd
                match_first_index = 0
                handling = skip
                ib = ResourceHeadIb
                drawindexed = 3, 0, 0
                [TextureOverrideBodyT3]
                hash = a59b14c0
                this = Resource1Diffuse
                [TextureOverrideBodyT5]
                hash = d022d32c
                if $swapkey1 == 0
                this = Resource1LMap
                else
                this = Resource2LightMap
                endif
                [TextureOverrideBodyT5.1024]
                hash = 716561f0
                if $swapkey1 == 0
                this = Resource1LMap
                else
                this = Resource2LightMap
                endif
                [TextureOverrideBodyT6]
                hash = 8624e4e4
                if $swapkey1 == 0
                this = Resource1HMap
                else
                this = Resource2HighLightMap
                endif
                [TextureOverrideBodyT6.1024]
                hash = 16aab2ab
                if $swapkey1 == 0
                this = Resource1HMap
                else
                this = Resource2HighLightMap
                endif
                [ResourcePosition]
                type = Buffer
                stride = 40
                filename = Position.buf
                [ResourceTexcoord]
                type = Buffer
                stride = 20
                filename = Texcoord.buf
                [ResourceBlend]
                type = Buffer
                stride = 32
                filename = Blend.buf
                [ResourceHeadIb]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = Head.ib
                [Resource1Diffuse]
                filename = 1.dds
                [Resource1LMap]
                filename = 1LMap.dds
                [Resource2LightMap]
                filename = 2LightMap.dds
                [Resource1HMap]
                filename = 1HMap.dds
                [Resource2HighLightMap]
                filename = 2HighLightMap.dds
                """);
            AddBytes(zip, "Position.buf", new byte[4 * 40]);
            AddBytes(zip, "Texcoord.buf", new byte[4 * 20]);
            AddBytes(zip, "Blend.buf", new byte[4 * 32]);
            AddBytes(zip, "Head.ib", MakeUint32Ib(new uint[] { 0, 1, 2 }));
            AddBytes(zip, "1.dds", new byte[64]);
            AddBytes(zip, "1LMap.dds", new byte[64]);
            AddBytes(zip, "2LightMap.dds", new byte[64]);
            AddBytes(zip, "1HMap.dds", new byte[64]);
            AddBytes(zip, "2HighLightMap.dds", new byte[64]);
        }

        var outZip = Path.Combine(_tempRoot, "evelyn-crossslot-dx12.zip");
        var res = _converter.ConvertToDx12Zip(zipPath, outZip);
        Assert.True(res.Success, res.Message);

        using var outArchive = ZipFile.OpenRead(outZip);
        var portIni = new StreamReader(outArchive.GetEntry("port_v2.ini")!.Open()).ReadToEnd();
        Assert.Contains(@"Resource\PB\Diffuse = ref Resource1Diffuse", portIni);
        Assert.Contains(@"Resource\PB\LightMap = ref Resource1LMap", portIni);
        Assert.Contains(@"Resource\PB\LightMap = ref Resource2LightMap", portIni);
        Assert.Contains(@"Resource\PB\MaterialMap = ref Resource1HMap", portIni);
        Assert.Contains(@"Resource\PB\MaterialMap = ref Resource2HighLightMap", portIni);
    }

    private string CreateStubGameDir()
    {
        var g = Path.Combine(_tempRoot, "Game-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(g);
        File.WriteAllText(Path.Combine(g, "ZenlessZoneZero.exe"), "stub");
        File.WriteAllText(Path.Combine(g, "d3d12.dll"), "stub");
        File.WriteAllText(Path.Combine(g, "d3dx.ini"), "[System]\nreserve_direct_draw_slots = 1\n[DX12Gates]\ndescriptor_native_palette_views = 1\n[Include]\n");
        return g;
    }

    [Fact]
    public void ConvertToDx12Zip_HandlesIndentedDuplicateCustomShader_HelpIniInTextureOverride_AndSlotFixVar()
    {
        var ini = """
            [Constants]
            global $active = 0
            global $creditinfo = 0

            [TextureOverrideBodyBlend]
            hash = eff05950
            handling = skip
            vb2 = ResourceBodyBlend
            if DRAW_TYPE == 1
                vb0 = ResourceBodyPos
                draw = 4, 0
                $active = 1
            endif
            if $creditinfo == 0 && $active == 1
                pre Resource\ShaderFixes\help.ini\Notification = ResourceCreditInfo
                pre run = CustomShader\ShaderFixes\help.ini\FormatText
                pre $\ShaderFixes\help.ini\notification_timeout = time + 5.0
                $creditinfo = 1
            endif

            [TextureOverrideBodyTexcoord]
            hash = 2abc67fb
            vb1 = ResourceBodyTex

            [TextureOverrideBodyA]
            hash = 12251f42
            match_first_index = 0
            ib = ResourceBodyIB
            Resource\ZZMI\Diffuse = ref ResourceBodyDiff
            run = CommandList\ZZMI\SetTextures
            run = CustomShaderTransparencyDup
            if $\SlotFix\is_color_shader
                run = CustomShaderTransparencyDup
            else
                drawindexed = 6, 0, 0
            endif

             [CustomShaderTransparencyDup]
            Resource\TTL\TransparencyTex = ref ResourceBodyDiff
            $\TTL\mask_channel = 3
            $\TTL\mask_invert = 1
            $\TTL\alpha = 1
            $\TTL\_1 = 6
            $\TTL\_2 = 0
            $\TTL\_3 = 0
            run = CommandList\TTL\Draw

             [CustomShaderTransparencyDup]
            $\TTL\mask_channel = 3
            $\TTL\mask_invert = 1
            $\TTL\alpha = 0.5
            $\TTL\_1 = 6
            $\TTL\_2 = 0
            $\TTL\_3 = 0
            run = CommandList\TTL\Draw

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

            [ResourceBodyIB]
            type = Buffer
            format = DXGI_FORMAT_R32_UINT
            filename = body.ib

            [ResourceBodyDiff]
            filename = diff.dds
            """;

        var zipPath = Path.Combine(_tempRoot, "three-fixes.zip");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddText(z, "test.ini", ini);
            AddBytes(z, "pos.buf", new byte[160]);
            AddBytes(z, "blend.buf", new byte[128]);
            AddBytes(z, "tex.buf", new byte[80]);
            AddBytes(z, "body.ib", MakeUint32Ib([0, 1, 2, 1, 3, 2]));
            AddBytes(z, "diff.dds", new byte[64]);
        }

        var outZip = Path.Combine(_tempRoot, "three-fixes-out.zip");
        var res = _converter.ConvertToDx12Zip(zipPath, outZip);
        Assert.True(res.Success, res.Message);
        Assert.Equal(0, res.Diagnostics!.ErrorCount);

        using var outArchive = ZipFile.OpenRead(outZip);
        var portIni = new StreamReader(outArchive.GetEntry("port_v2.ini")!.Open()).ReadToEnd();
        Assert.DoesNotContain(@"ShaderFixes\help.ini", portIni, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"\SlotFix\", portIni, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[CustomShaderTransparencyDup]", portIni);
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(portIni, @"^\[CustomShaderTransparencyDup\]", System.Text.RegularExpressions.RegexOptions.Multiline).Count);
    }

    [Fact]
    public void ConvertToDx12Zip_PropagatesCallerTtlMaskToMasklessCustomShaderHelpersAfterEarlierTtlDraw()
    {
        const string ini = """
            [Constants]
            global $active = 0
            global persist $Body = 0

            [Present]
            post $active = 0

            [KeySwapBody]
            condition = $active == 1
            key = U
            type = cycle
            $Body = 0,1

            [TextureOverrideBodyBlend]
            hash = 7eb4b9a1
            handling = skip
            vb2 = ResourceBodyBlend
            if DRAW_TYPE == 1
                vb0 = ResourceBodyPos
                draw = 4, 0
                pre $active = 1
            endif

            [TextureOverrideBodyTexcoord]
            hash = 2abc67fb
            vb1 = ResourceBodyTex

            [TextureOverrideBodyA]
            hash = 12251f42
            match_first_index = 0
            ib = ResourceBodyIB
            Resource\ZZMI\Diffuse = ref ResourceBodyDiff
            run = CommandList\ZZMI\SetTextures
            Resource\TTL\TransparencyTex = ResourceBodyDiff
            if $Body == 0
                run = CustomShaderTtlSelf
            endif
            run = CustomShaderTtlSkirt
            run = CustomShaderTtlStockings

            [CustomShaderTtlSelf]
            Resource\TTL\TransparencyTex = ref ResourceBodyDiff
            $\TTL\mask_channel = 3
            $\TTL\mask_invert = 1
            $\TTL\alpha = 1
            $\TTL\_1 = 6
            $\TTL\_2 = 0
            $\TTL\_3 = 0
            run = CommandList\TTL\Draw

            [CustomShaderTtlSkirt]
            $\TTL\mask_channel = 3
            $\TTL\mask_invert = 1
            $\TTL\alpha = 0.9
            $\TTL\_1 = 6
            $\TTL\_2 = 0
            $\TTL\_3 = 0
            run = CommandList\TTL\Draw

            [CustomShaderTtlStockings]
            $\TTL\mask_channel = 3
            $\TTL\mask_invert = 1
            $\TTL\alpha = 0.9
            $\TTL\_1 = 6
            $\TTL\_2 = 0
            $\TTL\_3 = 0
            run = CommandList\TTL\Draw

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

            [ResourceBodyIB]
            type = Buffer
            format = DXGI_FORMAT_R32_UINT
            filename = body.ib

            [ResourceBodyDiff]
            filename = diff.dds
            """;

        var zipPath = Path.Combine(_tempRoot, "ttl-helper-carry.zip");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddText(z, "test.ini", ini);
            AddBytes(z, "pos.buf", new byte[160]);
            AddBytes(z, "blend.buf", new byte[128]);
            AddBytes(z, "tex.buf", new byte[80]);
            AddBytes(z, "body.ib", MakeUint32Ib([0, 1, 2, 1, 3, 2]));
            AddBytes(z, "diff.dds", new byte[64]);
        }

        var outZip = Path.Combine(_tempRoot, "ttl-helper-carry-out.zip");
        var res = _converter.ConvertToDx12Zip(zipPath, outZip);
        Assert.True(res.Success, res.Message);
        Assert.Equal(0, res.Diagnostics!.ErrorCount);

        using var outArchive = ZipFile.OpenRead(outZip);
        var outIni = new StreamReader(outArchive.GetEntry("port_v2.ini")!.Open()).ReadToEnd();
        var compactIni = string.Join("\n", outIni.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()));
        Assert.Contains("Resource\\PB\\TTLMaskTex = ref ResourceBodyDiff\n$\\PB\\ttl_has_mask = 1\nrun = CustomShaderTtlSkirt", compactIni);
        Assert.Contains("Resource\\PB\\TTLMaskTex = ref ResourceBodyDiff\n$\\PB\\ttl_has_mask = 1\nrun = CustomShaderTtlStockings", compactIni);
        Assert.DoesNotContain("$pb_active > 0 && $active == 1", compactIni);
    }

    [Fact]
    public void ConvertToDx12Zip_SkipsEmptyOrDeadTextureSubpartWhenPartPreSkinIsReplaced()
    {
        // Uses bundled Remielle default profile: BodyA (0, 59094) + BodyB (59094, 984) sharing PreSkin t0=58dc44f8.
        const string dx11Ini = """
            [Constants]
            global $active = 0
            [Present]
            post $active = 0
            [TextureOverrideBodyBlend]
            hash = da54a57a
            handling = skip
            if DRAW_TYPE == 2 || DRAW_TYPE == 4
                vb1 = ResourceBodyTex
                vb2 = ResourceBodyBlend
                checktextureoverride = ib
            elif DRAW_TYPE == 1
                vb0 = ResourceBodyPos
                vb2 = ResourceBodyBlend
                draw = 12, 0
                $active = 1
            endif
            [TextureOverrideBodyTexcoord]
            hash = b943ec9e
            vb1 = ResourceBodyTex
            [TextureOverrideBodyA]
            hash = 28e05a59
            match_first_index = 0
            match_index_count = 59094
            handling = skip
            ib = ResourceBodyAIB
            Resource\ZZMI\Diffuse = ref ResourceBodyADiff
            run = CommandList\ZZMI\SetTextures
            drawindexed = 6, 0, 0
            [TextureOverrideBodyB]
            hash = 28e05a59
            match_first_index = 59094
            match_index_count = 984
            Resource\ZZMI\Diffuse = ref ResourceBodyBDiff
            run = CommandList\ZZMI\SetTextures
            [ResourceBodyPos]
            type = Buffer
            stride = 40
            filename = p.buf
            [ResourceBodyBlend]
            type = Buffer
            stride = 32
            filename = b.buf
            [ResourceBodyTex]
            type = Buffer
            stride = 24
            filename = t.buf
            [ResourceBodyAIB]
            type = Buffer
            format = DXGI_FORMAT_R32_UINT
            filename = a.ib
            [ResourceBodyADiff]
            filename = a.dds
            [ResourceBodyBDiff]
            filename = b.dds
            """;

        var zipPath = Path.Combine(_tempRoot, "remielle-bodyb-empty.zip");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddText(z, "Mod/mod.ini", dx11Ini);
            AddBytes(z, "Mod/p.buf", new byte[12 * 40]);
            AddBytes(z, "Mod/b.buf", new byte[12 * 32]);
            AddBytes(z, "Mod/t.buf", new byte[12 * 24]);
            AddBytes(z, "Mod/a.ib", MakeUint32Ib([0, 1, 2, 1, 3, 2]));
            AddBytes(z, "Mod/a.dds", new byte[64]);
            AddBytes(z, "Mod/b.dds", new byte[64]);
        }

        var outZip = Path.Combine(_tempRoot, "remielle-bodyb-empty-v3.zip");
        var res = _converter.ConvertToDx12Zip(zipPath, outZip);
        Assert.True(res.Success, res.Message);
        Assert.Equal(0, res.Diagnostics!.ErrorCount);

        using var outArchive = ZipFile.OpenRead(outZip);
        var outIni = new StreamReader(outArchive.GetEntry("port_v2.ini")!.Open()).ReadToEnd();
        Assert.Contains("[TextureOverride_Body_BodyB_2Draw]", outIni);
        Assert.Contains("match_first_index = 59094", outIni);
        Assert.Contains("match_index_count = 984", outIni);
        Assert.DoesNotContain("drawindexed = 984, 59094, 0", outIni);
        Assert.DoesNotContain("ResourceBodyBDiff", outIni);
    }

    [Fact]
    public void ConvertToDx12Zip_FlushesSetTexturesAfterMultilineZzmiHelperCommandLists()
    {
        var dx11Ini = """
            [Constants]
            global $active = 0
            global persist $tan = 0
            global persist $gloves = 0
            [Present]
            post $active = 0
            [CommandListBodyADiffuse]
            if $tan == 0
                Resource\ZZMI\Diffuse = ref ResourceBodyDark
            else
                Resource\ZZMI\Diffuse = ref ResourceBodyFair
            endif
            [CommandListBodyAWrapper]
            run = CommandListBodyADiffuse
            [TextureOverrideMiyabiLegsBlend]
            hash = bc586fd9
            $active = 1
            handling = skip
            vb2 = ResourceLegsBlend
            if DRAW_TYPE == 1
                vb0 = ResourceLegsPos
                draw = 12, 0
            endif
            [TextureOverrideMiyabiLegsTexcoord]
            hash = fb94d66c
            vb1 = ResourceLegsTex
            [TextureOverrideMiyabiLegsIB]
            hash = d8003df3
            handling = skip
            [TextureOverrideMiyabiLegsA]
            hash = d8003df3
            match_first_index = 0
            ib = ResourceLegsIB
            run = CommandListBodyAWrapper
            run = CommandList\ZZMI\SetTextures
            if $gloves == 0
                drawindexed = 6, 0, 0
            endif
            [ResourceLegsPos]
            type = Buffer
            stride = 40
            filename = p.buf
            [ResourceLegsBlend]
            type = Buffer
            stride = 32
            filename = b.buf
            [ResourceLegsTex]
            type = Buffer
            stride = 20
            filename = t.buf
            [ResourceLegsIB]
            type = Buffer
            format = DXGI_FORMAT_R32_UINT
            filename = a.ib
            [ResourceBodyDark]
            filename = dark.dds
            [ResourceBodyFair]
            filename = fair.dds
            """;

        var zipPath = Path.Combine(_tempRoot, "miyabi-multiline-cmdlist-settex.zip");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddText(z, "Mod/mod.ini", dx11Ini);
            AddBytes(z, "Mod/p.buf", new byte[12 * 40]);
            AddBytes(z, "Mod/b.buf", new byte[12 * 32]);
            AddBytes(z, "Mod/t.buf", new byte[12 * 20]);
            AddBytes(z, "Mod/a.ib", MakeUint32Ib([0, 1, 2, 1, 3, 2]));
            AddBytes(z, "Mod/dark.dds", new byte[64]);
            AddBytes(z, "Mod/fair.dds", new byte[64]);
        }

        var outZip = Path.Combine(_tempRoot, "miyabi-multiline-cmdlist-settex-v3.zip");
        var res = _converter.ConvertToDx12Zip(zipPath, outZip);
        Assert.True(res.Success, res.Message);
        Assert.Equal(0, res.Diagnostics!.ErrorCount);

        using var outArchive = ZipFile.OpenRead(outZip);
        var outIni = new StreamReader(outArchive.GetEntry("port_v2.ini")!.Open()).ReadToEnd();
        var bodyDrawIdx = outIni.IndexOf("[TextureOverride_Body_BodyA_", StringComparison.Ordinal);
        Assert.True(bodyDrawIdx >= 0, "Expected BodyA draw section in port_v2.ini");
        var bodyDrawSection = outIni[bodyDrawIdx..].Split("\n[")[0];
        Assert.Contains("run = CommandListBodyAWrapper", bodyDrawSection);
        Assert.Contains(@"run = CommandList\PB\SetTextures", bodyDrawSection);
    }

    [Fact]
    public void RewriteDx11DrawConditionPredicates_RewritesAtPsTAndDrawTypeInIfConditions()
    {
        var input = """
            [TextureOverride_Body_BodyA_1Draw]
            if $flag == 1 && @ps-t3 && (DRAW_TYPE == 2 || DRAW_TYPE == 4)
                drawindexed = 6, 0, 0
            elif DRAW_TYPE == 1
                drawindexed = 3, 0, 0
            endif
            """;
        var output = ProjectBunny.Core.Services.Converter.V3ScheduleEmitter.RewriteDx11DrawConditionPredicates(input);
        Assert.Contains("if $flag == 1 && ps-t3->width > 0", output);
        Assert.Contains("elif 0", output);
        Assert.DoesNotContain("@ps-t3", output);
        Assert.DoesNotContain("DRAW_TYPE", output);
    }

    private static byte[] MakeUint32Ib(uint[] values)
    {
        var bytes = new byte[values.Length * 4];
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4, 4), values[i]);
        }
        return bytes;
    }

    private static void AddText(ZipArchive z, string name, string content) =>
        AddBytes(z, name, Encoding.UTF8.GetBytes(content));

    private static void AddBytes(ZipArchive z, string name, byte[] data)
    {
        var e = z.CreateEntry(name);
        using var s = e.Open();
        s.Write(data, 0, data.Length);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }
}
