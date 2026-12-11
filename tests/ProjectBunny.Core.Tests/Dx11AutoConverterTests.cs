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
        Assert.Contains("CheckTextureOverride = ib", portIni);
        Assert.Contains("ps-t3 = ResourceHairDiffuse", portIni);
        Assert.Contains("ps-t4 = ResourceHairNormal", portIni);
        Assert.Contains("$activeMiyabi = 1", portIni);
        Assert.Contains(@"shaders\generic_lbs_skin_dx12.cso", portIni);
        Assert.DoesNotContain(@"CommandList\ZZMI\SetTextures", portIni);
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
        Assert.Contains("ps-t3 = ResourceBodyDiffuse", portIni);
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
        Assert.Contains("if ps != 2", portIni);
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
        _profileSvc.SaveExtractedSkin("wise", "哲", skin);

        // Step 2: Convert a standard named DX11 mod (matches via Tier 3 semantic name, no match_index_count).
        var namedIni = """
        [TextureOverrideWiseBodyBlend]
        hash = 12345678
        vb0 = ResourceWiseBodyPos
        vb2 = ResourceWiseBodyBlend
        [TextureOverrideWiseBodyTexcoord]
        hash = 23456789
        vb1 = ResourceWiseBodyTc
        [TextureOverrideWiseBodyA]
        hash = 9abcdef0
        match_first_index = 0
        ib = ResourceWiseBodyIB
        drawindexed = 6, 0, 0
        [ResourceWiseBodyPos]
        type = Buffer
        stride = 40
        filename = p.buf
        [ResourceWiseBodyBlend]
        type = Buffer
        stride = 32
        filename = b.buf
        [ResourceWiseBodyTc]
        type = Buffer
        stride = 20
        filename = t.buf
        [ResourceWiseBodyIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = i.ib
        """;

        var namedZip = Path.Combine(_tempRoot, "wise-named.zip");
        using (var z = ZipFile.Open(namedZip, ZipArchiveMode.Create))
        {
            AddText(z, "WiseMod/Wise.ini", namedIni);
            AddBytes(z, "WiseMod/p.buf", new byte[12 * 40]);
            AddBytes(z, "WiseMod/b.buf", new byte[12 * 32]);
            AddBytes(z, "WiseMod/t.buf", new byte[12 * 20]);
            AddBytes(z, "WiseMod/i.ib", MakeUint32Ib([0, 1, 2, 3, 4, 5]));
        }

        var res1 = _converter.ConvertToDx12Zip(namedZip, Path.Combine(_tempRoot, "wise-out1.zip"));
        Assert.True(res1.Success, res1.Message);

        // Verify DX11 IB + VB hashes were auto-learned into Wise's profile!
        var updatedSkin = _profileSvc.GetSkin("wise", "default");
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
        Assert.Equal("wise", res2.MatchedSkin?.CharacterId);
        Assert.Equal(0, res2.Diagnostics!.ErrorCount);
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
