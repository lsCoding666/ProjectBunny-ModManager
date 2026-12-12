using System.Buffers.Binary;
using ProjectBunny.Core.Services.Converter;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class Dx11ConverterPipelineStageTests
{
    [Fact]
    public void Frontend_FlattenModNamespaces_PreservesLocalVars_LowercasesGlobals_AndSkipsFilePaths()
    {
        var docs = new List<(string IniPath, string BaseDir, string Text)>
        {
            ("Menu/Menu.ini", "Menu", """
            namespace = MasterMod\Menu
            [Constants]
            global $OpenMenu = 1
            global $ColorHue = 0.5

            [CommandListRender]
            local $TmpIdx = 0
            if $OpenMenu == 1
                $TmpIdx = $ColorHue
                ps-t50 = ResourceIcon
            endif

            [ResourceIcon]
            filename = MasterMod\Menu\Icon.dds
            """),
            ("Char/Body.ini", "Char", """
            namespace = MasterMod\Body
            [TextureOverrideBody]
            hash = 12345678
            if $\MasterMod\Menu\openmenu == 1
                run = CommandList\MasterMod\Menu\Render
            endif
            """)
        };

        var flattened = Dx11ModFrontend.FlattenModNamespaces(docs);
        Assert.Equal(2, flattened.Count);

        var menuText = flattened[0].Text;
        var bodyText = flattened[1].Text;

        Assert.DoesNotContain("namespace =", menuText, StringComparison.OrdinalIgnoreCase);
        // Section local variable `$TmpIdx` must NOT be namespace-mangled.
        Assert.Contains("local $TmpIdx = 0", menuText, StringComparison.Ordinal);
        Assert.Contains("$TmpIdx = $ns_mastermod_menu_colorhue", menuText, StringComparison.Ordinal);
        // File paths on `filename =` must never be rewritten even when containing namespace tokens.
        Assert.Contains(@"filename = MasterMod\Menu\Icon.dds", menuText, StringComparison.Ordinal);
        // Cross-namespace mixed-case variable & command list references resolve identically.
        Assert.Contains("$ns_mastermod_menu_openmenu == 1", bodyText, StringComparison.Ordinal);
        Assert.Contains("run = CommandList_ns_MasterMod_Menu_Render", bodyText, StringComparison.Ordinal);
    }

    [Fact]
    public void AssetUpgrader_UpgradeLegacyFaceTexcoord36To48_UnpacksUnormColor_AndSetsEyeAlpha()
    {
        // Build 2 vertices of legacy 36-byte Face Texcoord:
        // Vertex 0 (FaceA skin): COLOR0=(255, 128, 0, 0), UV0..UV2=0, UV3=(0.5f, 0.5f) -> alpha stays 0.0f
        // Vertex 1 (FaceB/C eye): COLOR0=(64, 128, 255, 0), UV0..UV2=0, UV3=(0.25f, 0.75f) -> alpha becomes 1.0f
        var src36 = new byte[72];
        src36[0] = 255;
        src36[1] = 128;
        src36[2] = 0;
        src36[3] = 0;
        BinaryPrimitives.WriteSingleLittleEndian(src36.AsSpan(28, 4), 0.5f);
        BinaryPrimitives.WriteSingleLittleEndian(src36.AsSpan(32, 4), 0.5f);

        src36[36 + 0] = 64;
        src36[36 + 1] = 128;
        src36[36 + 2] = 255;
        src36[36 + 3] = 0;
        BinaryPrimitives.WriteSingleLittleEndian(src36.AsSpan(36 + 28, 4), 0.25f);
        BinaryPrimitives.WriteSingleLittleEndian(src36.AsSpan(36 + 32, 4), 0.75f);

        var dst48 = Dx11AssetUpgrader.UpgradeLegacyFaceTexcoord36To48(src36);
        Assert.Equal(96, dst48.Length);

        // Vertex 0: FaceA keeps COLOR0.a == 0.0f and shifts UV3 to offset 40..47
        Assert.Equal(1.0f, BinaryPrimitives.ReadSingleLittleEndian(dst48.AsSpan(0, 4)), 3);
        Assert.Equal(128f / 255f, BinaryPrimitives.ReadSingleLittleEndian(dst48.AsSpan(4, 4)), 3);
        Assert.Equal(0.0f, BinaryPrimitives.ReadSingleLittleEndian(dst48.AsSpan(12, 4)), 3);
        Assert.Equal(0.5f, BinaryPrimitives.ReadSingleLittleEndian(dst48.AsSpan(40, 4)), 3);
        Assert.Equal(0.5f, BinaryPrimitives.ReadSingleLittleEndian(dst48.AsSpan(44, 4)), 3);

        // Vertex 1: FaceB/FaceC promotes COLOR0.a == 1.0f and shifts UV3 to offset 48 + 40..47
        Assert.Equal(64f / 255f, BinaryPrimitives.ReadSingleLittleEndian(dst48.AsSpan(48 + 0, 4)), 3);
        Assert.Equal(1.0f, BinaryPrimitives.ReadSingleLittleEndian(dst48.AsSpan(48 + 12, 4)), 3);
        Assert.Equal(0.25f, BinaryPrimitives.ReadSingleLittleEndian(dst48.AsSpan(48 + 40, 4)), 3);
        Assert.Equal(0.75f, BinaryPrimitives.ReadSingleLittleEndian(dst48.AsSpan(48 + 44, 4)), 3);
    }

    [Fact]
    public void HlslShim_NormalizeHlslForDx12Dxc_ReplacesComputeSamplersWithZeroSamplerLoadHelper()
    {
        const string fxComputeHlsl = """
        Texture2D<float4> BaseTex : register(t0);
        RWTexture2D<float4> OutTex : register(u0);
        SamplerState LinearSamp : register(s0)
        {
            Filter = MIN_MAG_MIP_LINEAR;
            AddressU = Clamp;
            AddressV = Clamp;
        };

        [numthreads(8, 8, 1)]
        void main(uint3 id : SV_DispatchThreadID)
        {
            float2 uv = float2(id.xy) / 1024.0;
            OutTex[id.xy] = BaseTex.SampleLevel(LinearSamp, uv, 0);
        }
        """;

        var rewritten = HlslDx12Shim.NormalizeHlslForDx12Dxc(fxComputeHlsl, isComputeShader: true);
        Assert.DoesNotContain("SamplerState", rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain(".SampleLevel(", rewritten, StringComparison.Ordinal);
        Assert.Contains("PB_SampleLinearClamp(BaseTex, uv)", rewritten, StringComparison.Ordinal);
        Assert.Contains("tex.Load(int3(", rewritten, StringComparison.Ordinal);
    }

    [Fact]
    public void HlslShim_NormalizeHlslForDx12Dxc_AssignsExplicitSamplerRegistersOn2dUiShader()
    {
        const string fxUiHlsl = """
        SamplerState UiSampler
        {
            Filter = MIN_MAG_MIP_LINEAR;
        };
        """;

        var rewritten = HlslDx12Shim.NormalizeHlslForDx12Dxc(fxUiHlsl, isComputeShader: false);
        Assert.Contains("SamplerState UiSampler : register(s0);", rewritten, StringComparison.Ordinal);
    }

    [Fact]
    public void Emitter_PartitionPresentBodies_MovesPureComputeBlocksToPreSkin_AndKeepsUiInPresent()
    {
        var rawPresent = new List<string>
        {
            """
            if $dirty == 1
                run = CommandListBakeHsl
                $dirty = 0
            endif
            if $menu_open == 1
                run = CommandListDrawMenu
            endif
            if $show_credits == 1
                run = CommandListMissingHelpIni
            endif
            """
        };

        var stripped = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CommandListMissingHelpIni" };
        var shapePipes = new Dictionary<string, ShapeKeyPipeline>(StringComparer.OrdinalIgnoreCase);
        var computeLists = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CommandListBakeHsl" };

        var (presentLines, deferredComputeLines) = V3ScheduleEmitter.PartitionPresentBodies(
            rawPresent, stripped, shapePipes, computeLists);

        Assert.Contains(deferredComputeLines, l => l.Contains("CommandListBakeHsl", StringComparison.Ordinal));
        Assert.DoesNotContain(presentLines, l => l.Contains("CommandListBakeHsl", StringComparison.Ordinal));
        Assert.Contains(presentLines, l => l.Contains("CommandListDrawMenu", StringComparison.Ordinal));
        // Empty `if $show_credits == 1 / endif` shell around stripped external helper must be dropped cleanly.
        Assert.DoesNotContain(presentLines, l => l.Contains("$show_credits", StringComparison.Ordinal));
    }

    [Fact]
    public void Syntax_ContainsTextureBinding_RecognizesZzmiDiffuseAndClassicBindings()
    {
        Assert.True(Dx11IniSyntax.ContainsTextureBinding("Resource\\ZZMI\\Diffuse = ref ResourceFaceADiffuse\nrun = CommandList\\ZZMI\\SetTextures"));
        Assert.True(Dx11IniSyntax.ContainsTextureBinding("this = ResourceBodyDiffuse"));
        Assert.True(Dx11IniSyntax.ContainsTextureBinding("ps-t3 = ResourceHairDiffuse"));
        Assert.False(Dx11IniSyntax.ContainsTextureBinding("handling = skip\ndrawindexed = auto"));
    }

    [Fact]
    public void Emitter_TranslatePureTextureBody_StripsExternalDx11FrameworkCalls()
    {
        var refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ResourceEllenFaceADiffuse" };
        const string rawBody = """
        hash = f6ef8f3a
        Resource\ZZMI\Diffuse = ref ResourceEllenFaceADiffuse
        Resource\ZZMI\WengineFX = ref ResourceMissingFx
        run = CommandList\ZZMI\SetTextures
        run = CommandListSkinTexture
        """;

        var translated = V3ScheduleEmitter.TranslatePureTextureBody(rawBody, null, refs, known);
        Assert.Contains("ps-t3 = ResourceEllenFaceADiffuse", translated, StringComparison.Ordinal);
        Assert.DoesNotContain("CommandList", translated, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("WengineFX", translated, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ResourceEllenFaceADiffuse", refs);
    }

    [Fact]
    public void Frontend_UnwrapExternalModManagerGuards_StripsAglSlotWrappers_AndSynthesizesActiveCondition()
    {
        var docs = new List<(string IniPath, string BaseDir, string Text)>
        {
            ("Robin.ini", "", """
            [Constants]
            global $managed_slot_id = 2
            global persist $r5_Vestido = 1

            [KeyToggleDress]
            condition = $managed_slot_id == $\modmanageragl\group_13\active_slot
            key = 5
            type = cycle
            $r5_Vestido = 0,1

            [TextureOverrideRobinBodyA]
            hash = e7d37ae7
            if $managed_slot_id == $\modmanageragl\group_13\active_slot
                handling = skip
                ib = ResourceRobinBodyAIB
                if $r5_Vestido == 1
                    drawindexed = 120, 0, 0
                endif
            endif
            """)
        };

        var unwrapped = Dx11ModFrontend.UnwrapExternalModManagerGuards(docs, out var injectedActive);
        Assert.True(injectedActive);
        var text = unwrapped[0].Text;
        Assert.DoesNotContain("$managed_slot_id", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("modmanageragl", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("condition = $active == 1", text, StringComparison.Ordinal);
        Assert.Contains("global $active = 0", text, StringComparison.Ordinal);
        Assert.Contains("post $active = 0", text, StringComparison.Ordinal);
        Assert.Contains("if $r5_Vestido == 1", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ProfileMatcher_DetectCharacterHints_DoesNotFalseMatchCosplayTitleWhenIniNamesAnotherAgent()
    {
        var lindverneProfile = new ProjectBunny.Core.Models.CharacterProfile(
            "lindverne",
            "林德薇恩",
            ["Lindverne", "Lindverne Sunbringer"],
            [],
            DisplayNameEn: "Lindverne");
        var docs = new List<ParsedIniDoc>
        {
            new("VivianWearsItBetterLol/Vivian.ini", "VivianWearsItBetterLol", "", [])
        };
        var draws = new List<IbDrawInfo>
        {
            new("VivianWearsItBetterLol/Vivian.ini", "TextureOverrideVivianBodyAIB", "", "cd609d98", 0, null, "ResourceVivianBodyAIB", null)
        };

        var hints = Dx11ProfileMatcher.DetectCharacterHints(
            @"D:\PendingMods\Vivian Banshee\752911-Vivian wears Lindverne's Skin But Better\vivianwearsitbetterlol.zip",
            docs,
            draws,
            [lindverneProfile],
            characterOverride: null);

        Assert.Empty(hints);
    }
}
