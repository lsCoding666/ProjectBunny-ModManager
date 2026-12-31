using System.Buffers.Binary;
using ProjectBunny.Core.Services;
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

    [Fact]
    public void Emitter_TranslateDrawBody_Normalizes2dUiHighSlotSaveRestoreToNull_AndParserExtractsSemicolonHotkey()
    {
        var refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ResourceClickBg", "ResourceClickIcons", "ResourceClickSaved" };
        var uiSaved = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ResourceClickSaved" };

        const string uiCmdBody = """
        ResourceClickSaved = ref ps-t127
        ps-t127 = ResourceClickBg
        run = CustomShaderClickMenu
        ps-t127 = ResourceClickIcons
        run = CustomShaderClickMenu
        ps-t127 = ref ResourceClickSaved
        """;

        var translated = V3ScheduleEmitter.TranslateDrawBody(
            uiCmdBody,
            slotMap: null,
            drawRemap: null,
            referencedResources: refs,
            knownResourceNames: known,
            is3dDrawSection: false,
            uiSavedSlotResources: uiSaved);

        Assert.DoesNotContain("ResourceClickSaved", translated, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ResourceClickSaved", refs);
        Assert.Contains("ps-t127 = ResourceClickBg", translated, StringComparison.Ordinal);
        Assert.Contains("ps-t127 = ResourceClickIcons", translated, StringComparison.Ordinal);
        Assert.Contains("ps-t127 = null", translated, StringComparison.Ordinal);

        const string hotkeyIni = """
        [KeyMenu]
        key = no_ctrl no_shift no_alt /
        type = cycle
        $mc_open = 0,1

        [KeySwapTattoo]
        key = ;
        run = CommandListCycleTattoo
        """;

        var hotkeys = ProjectBunny.Core.Services.D3dxIniParser.ExtractHotkeys(hotkeyIni);
        Assert.Equal(2, hotkeys.Count);
        Assert.Equal("/", hotkeys[0].FormattedKey);
        Assert.Equal(";", hotkeys[1].FormattedKey);
    }

    [Fact]
    public void Frontend_RecognizesCustomLbsSkinningCsVariants_AndTriangleListNoViewCache2dGui()
    {
        const string uiBody = """
            vs = Shader/Gui.hlsl
            ps = Shader/Gui.hlsl
            cull = none
            topology = triangle_list
            o0 = set_viewport no_view_cache bb
            draw = 6, 0
            """;
        Assert.True(HlslDx12Shim.Is2dUiOverlayShader("CustomShaderLindRQGui", uiBody));

        const string cmdBody = """
            cs-t0 = copy vs-t0
            if $shoes == 2
                if $body_shape == 0
                    cs-t1 = copy ResourceRQPosSlimHeels
                else
                    cs-t1 = copy ResourceRQPosCurvyHeels
                endif
            else
                if $body_shape == 0
                    cs-t1 = copy ResourceRQPosSlim
                else
                    cs-t1 = copy ResourceRQPosCurvy
                endif
            endif
            cs-t2 = copy ResourceRQBlend
            cs-u0 = copy ResourceRQPosed
            run = CustomShaderRQCSPose
            """;

        var variants = Dx11ModFrontend.ExtractVbVariants(
            cmdBody,
            posSlotRegex: @"^cs-t1\s*=\s*(?:(?:copy|ref)\s+)?([^\s;]+)",
            blendSlotRegex: @"^cs-t2\s*=\s*(?:(?:copy|ref)\s+)?([^\s;]+)");

        Assert.Equal(4, variants.Count);
        Assert.Contains(variants, v => v.PositionResource == "ResourceRQPosSlimHeels" && v.BlendResource == "ResourceRQBlend");
        Assert.Contains(variants, v => v.PositionResource == "ResourceRQPosCurvyHeels" && v.BlendResource == "ResourceRQBlend");
        Assert.Contains(variants, v => v.PositionResource == "ResourceRQPosSlim" && v.BlendResource == "ResourceRQBlend");
        Assert.Contains(variants, v => v.PositionResource == "ResourceRQPosCurvy" && v.BlendResource == "ResourceRQBlend");
    }

    [Fact]
    public void AssetUpgrader_MergesSequentialMultiIbWithMixedR16AndR32AndBranches()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "pbmm-multiib-test-" + Guid.NewGuid().ToString("N"));
        var meshesDir = Path.Combine(tmpDir, "out");
        Directory.CreateDirectory(tmpDir);
        Directory.CreateDirectory(meshesDir);
        try
        {
            // IB1: R16_UINT with 3 indices [0, 1, 2]
            File.WriteAllBytes(Path.Combine(tmpDir, "ib1.ib"), [0, 0, 1, 0, 2, 0]);
            // IB2: R32_UINT with 3 indices [70000, 70001, 70002]
            var ib2 = new byte[12];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(ib2.AsSpan(0, 4), 70000);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(ib2.AsSpan(4, 4), 70001);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(ib2.AsSpan(8, 4), 70002);
            File.WriteAllBytes(Path.Combine(tmpDir, "ib2.ib"), ib2);
            // IB3: R16_UINT with 3 indices [10, 11, 12]
            File.WriteAllBytes(Path.Combine(tmpDir, "ib3.ib"), [10, 0, 11, 0, 12, 0]);

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: false);
            var resources = new Dictionary<string, (string IniPath, string BaseDir, string OrigName, Dictionary<string, string> Kv)>(StringComparer.OrdinalIgnoreCase)
            {
                ["ResIb1"] = ("mod.ini", "", "ResIb1", new(StringComparer.OrdinalIgnoreCase) { ["filename"] = "ib1.ib", ["format"] = "DXGI_FORMAT_R16_UINT" }),
                ["ResIb2"] = ("mod.ini", "", "ResIb2", new(StringComparer.OrdinalIgnoreCase) { ["filename"] = "ib2.ib", ["format"] = "DXGI_FORMAT_R32_UINT" }),
                ["ResIb3"] = ("mod.ini", "", "ResIb3", new(StringComparer.OrdinalIgnoreCase) { ["filename"] = "ib3.ib", ["format"] = "DXGI_FORMAT_R16_UINT" }),
            };
            const string body = """
                ib = ResIb1
                if $skin == 0
                    ps-t3 = ResTexA
                else
                    ps-t3 = ResTexB
                endif
                drawindexed = 3, 0, 0
                if $shoes == 1
                    ib = ResIb2
                    drawindexed = 3, 0, 0
                else
                    ib = ResIb3
                    drawindexed = auto
                endif
                """;
            var sb = new System.Text.StringBuilder();
            var plan = Dx11AssetUpgrader.TryBuildSequentialMultiIbMerge(
                vfs,
                body,
                "Body",
                "BodyA",
                1,
                ["ResIb1", "ResIb2", "ResIb3"],
                resources,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                meshesDir,
                sb);

            Assert.NotNull(plan);
            Assert.Equal("r32_uint", plan!.MergedFormat);
            Assert.Equal(9, plan.TotalIndexCount);
            Assert.Equal("Resource_Body_BodyA_1_Index", plan.MergedIndexResName);
            Assert.Equal(3, plan.LineDrawRemap.Count);
            Assert.Contains(plan.LineDrawRemap.Values, v => v == (3, 0, 0));
            Assert.Contains(plan.LineDrawRemap.Values, v => v == (3, 3, 0));
            Assert.Contains(plan.LineDrawRemap.Values, v => v == (3, 6, 0));
            var mergedBytes = File.ReadAllBytes(Path.Combine(meshesDir, "Body_BodyA_1.ib"));
            Assert.Equal(36, mergedBytes.Length);
            Assert.Equal(70000u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(mergedBytes.AsSpan(12, 4)));
            Assert.Equal(12u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(mergedBytes.AsSpan(32, 4)));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void ActiveSetRegex_MatchesPrefixedCharacterActiveFlags()
    {
        const string body = """
            $active = 1
            $velina_active = 1
            $other_var = 1
            """;
        var matches = Dx11IniSyntax.ActiveSetRegex.Matches(body).Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(["$active", "$velina_active"], matches);
    }

    [Fact]
    public void V3ScheduleEmitter_EmitsOverworldFaceColorFiltersForFacePureTexture()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "pbmm-owface-" + Guid.NewGuid().ToString("N"));
        var outDir = Path.Combine(tmpDir, "out");
        Directory.CreateDirectory(tmpDir);
        Directory.CreateDirectory(outDir);
        try
        {
            File.WriteAllBytes(Path.Combine(tmpDir, "face.dds"), [0x44, 0x44, 0x53, 0x20]);
            const string ini = """
                [TextureOverrideFace]
                hash = 2414f4b9
                ps-t3 = ResourceFaceDiff
                [ResourceFaceDiff]
                filename = face.dds
                """;
            File.WriteAllText(Path.Combine(tmpDir, "mod.ini"), ini, new System.Text.UTF8Encoding(false));

            var facePart = new ProjectBunny.Core.Models.CharacterPartProfile(
                "Face", "面部", "e6a542e3", [new("FaceA", 0, 7398)], KnownDx11Hashes: ["2414f4b9"]);
            var skin = new ProjectBunny.Core.Models.CharacterSkinProfile(
                "default", "默认皮肤", [], "3.4.0", [facePart],
                ShaderFilters:
                [
                    new("ShaderOverride_PS_Face_2be893", "2be89314d8642787", 3),
                    new("ShaderOverride_PS_FaceOutline", "cad3db915e063bfa", 4)
                ]);
            var profile = new ProjectBunny.Core.Models.CharacterProfile("velina-airgid", "维琳娜·艾嘉德", [], [skin]);

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: false);
            var fe = Dx11ModFrontend.Parse(vfs);
            var matched = Dx11ProfileMatcher.Match(vfs, fe, tmpDir, [profile], "velina-airgid", "default");
            var emitted = V3ScheduleEmitter.EmitPackage(vfs, matched, outDir, outDir, new ProjectBunny.Core.Models.AutoConvertOptions { ModName = "TestMod" });
            var portIni = File.ReadAllText(Path.Combine(outDir, "port_v2.ini"));

            Assert.Contains("hash = b3485ad316a37da4", portIni);
            Assert.Contains("hash = 3725225f05757e50", portIni);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void V3ScheduleEmitter_NormalizesNonAsciiModNameToValidAsciiModId()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "pb_nonascii_id_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            var outDir1 = Path.Combine(tmpDir, "out1");
            var outDir2 = Path.Combine(tmpDir, "out2");
            Directory.CreateDirectory(outDir1);
            Directory.CreateDirectory(outDir2);
            File.WriteAllBytes(Path.Combine(tmpDir, "face.dds"), [0x44, 0x44, 0x53, 0x20]);
            const string ini = """
                [TextureOverrideFace]
                hash = 2414f4b9
                ps-t3 = ResourceFaceDiff
                [ResourceFaceDiff]
                filename = face.dds
                """;
            File.WriteAllText(Path.Combine(tmpDir, "mod.ini"), ini, new System.Text.UTF8Encoding(false));

            var facePart = new ProjectBunny.Core.Models.CharacterPartProfile(
                "Face", "面部", "e6a542e3", [new("FaceA", 0, 7398)], KnownDx11Hashes: ["2414f4b9"]);
            var skin = new ProjectBunny.Core.Models.CharacterSkinProfile(
                "default", "默认皮肤", [], "3.4.0", [facePart]);
            var profile = new ProjectBunny.Core.Models.CharacterProfile("velina-airgid", "维琳娜·艾嘉德", [], [skin]);

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: false);
            var fe = Dx11ModFrontend.Parse(vfs);
            var matched = Dx11ProfileMatcher.Match(vfs, fe, tmpDir, [profile], "velina-airgid", "default");

            var emitted1 = V3ScheduleEmitter.EmitPackage(vfs, matched, outDir1, outDir1, new ProjectBunny.Core.Models.AutoConvertOptions { ModName = "新建压缩" });
            var emitted2 = V3ScheduleEmitter.EmitPackage(vfs, matched, outDir2, outDir2, new ProjectBunny.Core.Models.AutoConvertOptions { ModName = "测试皮肤" });

            Assert.Matches(@"^[a-z0-9][a-z0-9_-]{0,63}$", emitted1.ModId);
            Assert.Matches(@"^[a-z0-9][a-z0-9_-]{0,63}$", emitted2.ModId);
            Assert.NotEqual(emitted1.ModId, emitted2.ModId);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void ModSourceVfs_UnwrapsSingleTopLevelDisabledFolderWhileKeepingNestedDisabledExcluded()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "pb_disabled_wrap_" + Guid.NewGuid().ToString("N"));
        try
        {
            var top = Path.Combine(tmpDir, "disabled-ABC123");
            var nestedDisabled = Path.Combine(top, "disabled_backup");
            Directory.CreateDirectory(top);
            Directory.CreateDirectory(nestedDisabled);
            File.WriteAllText(Path.Combine(top, "MOD.ini"), "[Constants]\n");
            File.WriteAllText(Path.Combine(top, "disabled_old.ini"), "[Constants]\n");
            File.WriteAllText(Path.Combine(nestedDisabled, "backup.ini"), "[Constants]\n");

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: true);
            var active = vfs.ListActiveIniPaths();

            Assert.Single(active);
            Assert.Equal("disabled-ABC123/MOD.ini", active[0]);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void Dx11IniSyntax_ParseSections_StopsAtSlashSlashCommentedSectionHeader()
    {
        const string ini = """
            [TextureOverrideBodyA]
            hash = 02d8a2cb
            ib = ResourceBodyAIB
            //[TextureOverrideHairB]
            hash = 53cdac6c
            ib = ResourceHairBIB
            [ResourceBodyAIB]
            filename = BodyA.ib
            """;

        var sections = Dx11IniSyntax.ParseSections(ini);
        Assert.Equal(2, sections.Count);
        var bodyKv = Dx11IniSyntax.ParseAssignments(sections[0].Body);
        Assert.Equal("02d8a2cb", bodyKv["hash"]);
        Assert.Equal("ResourceBodyAIB", bodyKv["ib"]);
    }

    [Fact]
    public void Dx11AssetUpgrader_InspectBlendBoneRange_HandlesStride8And16WithoutFloatMisread()
    {
        // Stride 16: 2 float weights (0.774f, 0.226f) + 2 uint32 bone indices (12, 35)
        var stride16 = new byte[16 * 2];
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(stride16.AsSpan(0, 4), 0.774f);
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(stride16.AsSpan(4, 4), 0.226f);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(stride16.AsSpan(8, 4), 12);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(stride16.AsSpan(12, 4), 35);
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(stride16.AsSpan(16, 4), 1.0f);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(stride16.AsSpan(24, 4), 7);

        var (max16, distinct16) = Dx11AssetUpgrader.InspectBlendBoneRange(stride16, 16);
        Assert.Equal(35, max16);
        Assert.Equal(3, distinct16);

        // Stride 8: 1 float weight (1.0f) + 1 uint32 bone index (5)
        var stride8 = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(stride8.AsSpan(0, 4), 1.0f);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(stride8.AsSpan(4, 4), 5);

        var (max8, distinct8) = Dx11AssetUpgrader.InspectBlendBoneRange(stride8, 8);
        Assert.Equal(5, max8);
        Assert.Equal(1, distinct8);

        var up16 = Dx11AssetUpgrader.UpgradeCompactBlendTo32(stride16, 16);
        Assert.Equal(64, up16.Length);
        var (upMax16, upDistinct16) = Dx11AssetUpgrader.InspectBlendBoneRange(up16, 32);
        Assert.Equal(35, upMax16);
        Assert.Equal(3, upDistinct16);

        var up8 = Dx11AssetUpgrader.UpgradeCompactBlendTo32(stride8, 8);
        Assert.Equal(32, up8.Length);
        var (upMax8, upDistinct8) = Dx11AssetUpgrader.InspectBlendBoneRange(up8, 32);
        Assert.Equal(5, upMax8);
        Assert.Equal(1, upDistinct8);
    }

    [Fact]
    public void V3ScheduleEmitter_NormalizeIdentifierCasing_FixesResourceAndGlobalVarCaseMismatch()
    {
        const string input = """
            [Constants]
            global persist $Color = 0

            [TextureOverride_Body]
            if $color == 1
                ps-t3 = ResourceBody_ADiffuse_alt
            endif

            [CommandListClick]
            $color = 1 - $color ; keep $color comment untouched

            [ResourceBody_ADiffuse_Alt]
            filename = PortTextures\Body_Alt.dds
            """;

        var output = V3ScheduleEmitter.NormalizeIdentifierCasing(input);
        Assert.Contains("if $Color == 1", output);
        Assert.Contains("ps-t3 = ResourceBody_ADiffuse_Alt", output);
        Assert.Contains("$Color = 1 - $Color ; keep $color comment untouched", output);
    }

    [Fact]
    public void V3ScheduleEmitter_TranslatesRabbitFxStandardPbrSlotsAndDropsNonStandardFx()
    {
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ResourceDiff", "ResourceNorm", "ResourceAtm" };
        const string body = """
            Resource\RabbitFX\Diffuse = ref ResourceDiff
            Resource\RabbitFX\NormalMap = ref ResourceNorm
            Resource\RabbitFX\ATM = ref ResourceAtm
            run = CommandList\RabbitFX\SetTextures
            run = CommandList\RabbitFX\Run
            """;

        var translated = V3ScheduleEmitter.TranslateDrawBody(body, null, null, referenced, knownResourceNames: known);
        Assert.Contains("ps-t3 = ResourceDiff", translated);
        Assert.Contains("ps-t4 = ResourceNorm", translated);
        Assert.DoesNotContain("ResourceAtm", translated);
        Assert.DoesNotContain("RabbitFX", translated);
        Assert.Contains("ResourceDiff", referenced);
        Assert.Contains("ResourceNorm", referenced);
    }

    [Fact]
    public void V3ScheduleEmitter_EmitsExplicitSkipRangesAndPreservesPresentImageResources()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "pb_skip_present_" + Guid.NewGuid().ToString("N"));
        var outDir = Path.Combine(tmpDir, "out");
        Directory.CreateDirectory(outDir);
        try
        {
            File.WriteAllBytes(Path.Combine(tmpDir, "help.png"), [0x89, 0x50, 0x4E, 0x47]);
            File.WriteAllBytes(Path.Combine(tmpDir, "face.dds"), [0x44, 0x44, 0x53, 0x20]);
            const string ini = """
                [Present]
                ps-t100 = ResourceImageToRender

                [TextureOverridePart5]
                hash = 11223344
                handling = skip

                [TextureOverrideFace]
                hash = 2414f4b9
                ps-t3 = ResourceFaceDiff

                [ResourceFaceDiff]
                filename = face.dds

                [ResourceImageToRender]
                filename = help.png
                """;
            File.WriteAllText(Path.Combine(tmpDir, "mod.ini"), ini, new System.Text.UTF8Encoding(false));

            var part5 = new ProjectBunny.Core.Models.CharacterPartProfile(
                "Part5", "部件5", "99746d2a", [new("Part5A", 0, 66), new("Part5B", 66, 3534)], KnownDx11Hashes: ["11223344"]);
            var facePart = new ProjectBunny.Core.Models.CharacterPartProfile(
                "Face", "面部", "da5661ac", [new("FaceA", 0, 8262)], KnownDx11Hashes: ["2414f4b9"]);
            var skin = new ProjectBunny.Core.Models.CharacterSkinProfile(
                "default", "默认皮肤", [], "3.4.0", [part5, facePart]);
            var profile = new ProjectBunny.Core.Models.CharacterProfile("yixuan", "仪玄", [], [skin]);

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: false);
            var fe = Dx11ModFrontend.Parse(vfs);
            var matched = Dx11ProfileMatcher.Match(vfs, fe, tmpDir, [profile], "yixuan", "default");
            V3ScheduleEmitter.EmitPackage(vfs, matched, outDir, outDir, new ProjectBunny.Core.Models.AutoConvertOptions { ModName = "SkipPresentTest" });
            var portIni = File.ReadAllText(Path.Combine(outDir, "port_v2.ini"));

            Assert.Contains("[TextureOverride_Part5_Skip_1_r0]", portIni);
            Assert.Contains("match_first_index = 0", portIni);
            Assert.Contains("match_index_count = 66", portIni);
            Assert.Contains("[TextureOverride_Part5_Skip_1_r1]", portIni);
            Assert.Contains("match_first_index = 66", portIni);
            Assert.Contains("match_index_count = 3534", portIni);
            Assert.Contains("[ResourceImageToRender]", portIni);
            Assert.True(File.Exists(Path.Combine(outDir, "PortTextures", "help.png")));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void Dx11ProfileMatcher_CollectLearnedMappings_BlocksNullIbVbAndSemanticFallbackPureTexPollution()
    {
        var hairRange = new ProjectBunny.Core.Models.PartDrawRange("HairA", 0, 1200);
        var hairPart = new ProjectBunny.Core.Models.CharacterPartProfile(
            "Hair", "头发", "e38f9f18", [hairRange],
            KnownDx11Hashes: ["aabbccdd"],
            KnownDx11VbHashes: ["53954bd7"]);
        var facePart = new ProjectBunny.Core.Models.CharacterPartProfile(
            "Face", "面部", "674c48b6", [new("FaceA", 0, 900)],
            KnownDx11TextureHashes: new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["ps-t3"] = ["93ce2562"]
            });
        var skin = new ProjectBunny.Core.Models.CharacterSkinProfile("default", "默认皮肤", [], "3.4.0", [hairPart, facePart]);
        var profile = new ProjectBunny.Core.Models.CharacterProfile("velina-airgid", "维琳娜", [], [skin]);

        var realDraw = new IbDrawInfo(
            "Velina.ini", "TextureOverrideHairIB", "hash = 11223344\nib = ResourceHairIB", "11223344",
            0, 1200, "ResourceHairIB", null, IsNullIb: false);
        var realVg = new VbGroupInfo(
            "Velina.ini", "TextureOverrideHairPosition", "vb0 = ResourceHairPos", "53954bd7",
            "ResourceHairPos", "ResourceHairBlend", "ResourceHairTex", null, [], []);
        var strayNullIbVbDraw = new IbDrawInfo(
            "Velina.ini", "TextureOverride_VB_5eb66b57_Position", "hash = 53954bd7\nib = null\nvb0 = ResourcePos", "53954bd7",
            0, null, null, null, IsNullIb: true);
        var unverifiedSemanticPureTex = new PureTexOverrideInfo(
            "Velina.ini", "TextureOverrideFaceDiffuse", "hash = dc6853c3\nthis = Resource_hair", "dc6853c3", IsSkipOnly: false);

        var ir = new Dx11MatchedModIr(
            new ProjectBunny.Core.Models.AutoConvertPreflightReport(
                ProjectBunny.Core.Models.AutoConvertReadiness.Ready, "test", null, 2, 0, 1, false, [], [], []),
            [],
            profile,
            skin,
            [(realDraw, hairPart, hairRange, realVg), (strayNullIbVbDraw, hairPart, hairRange, null)],
            [(unverifiedSemanticPureTex, facePart, "ps-t3")],
            [],
            [],
            []);

        var learned = Dx11ProfileMatcher.CollectLearnedMappings(ir);

        // Real 3D mesh IB + VB mapping is learned.
        var hairLearned = Assert.Single(learned);
        Assert.Equal("e38f9f18", hairLearned.Dx12IbHash);
        Assert.Contains("11223344", hairLearned.Dx11IbHashes);
        Assert.DoesNotContain("53954bd7", hairLearned.Dx11IbHashes);
        Assert.NotNull(hairLearned.Dx11VbHashes);
        Assert.Contains("53954bd7", hairLearned.Dx11VbHashes!);

        // Unverified 0-hash semantic fallback pure-texture override (dc6853c3) is NOT learned.
        Assert.DoesNotContain(learned, m => m.Dx12IbHash == "674c48b6");
    }

    [Fact]
    public void ModSourceVfs_FollowsIncludeDirectivesIntoDisabledIni()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "pb_include_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            File.WriteAllText(Path.Combine(tmpDir, "main.ini"), "[Include]\ninclude = DISABLED_res0.ini\n");
            File.WriteAllText(Path.Combine(tmpDir, "DISABLED_res0.ini"), "[TextureOverrideHairA]\nhash = d44a8015\n");
            File.WriteAllText(Path.Combine(tmpDir, "DISABLED_BACKUP_old.ini"), "[TextureOverrideOld]\nhash = 00000000\n");

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: true);
            var active = vfs.ListActiveIniPaths();

            Assert.Contains("main.ini", active);
            Assert.Contains("DISABLED_res0.ini", active);
            Assert.DoesNotContain("DISABLED_BACKUP_old.ini", active);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void Dx11ModFrontend_ResolvesIndirectCommandListVbAndLodSiblingTextures()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "pb_cmdvb_lod_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            const string ini = """
                [CommandList_VB_7f32eeae_Position]
                vb2 = Resource7f32eeaeBlend
                vb0 = Resource7f32eeaePosition
                handling = skip
                draw = 1000, 0

                [CommandList_VB_7f32eeae_Texcoord]
                vb1 = Resource7f32eeaeTexcoord

                [TextureOverride_VB_7f32eeae_Position]
                hash = e4ae41fd
                run = CommandList_VB_7f32eeae_Position

                [TextureOverride_VB_7f32eeae_Texcoord]
                hash = b3c0a13c
                run = CommandList_VB_7f32eeae_Texcoord

                [TextureOverrideBodyA.LOD0]
                hash = 7f32eeae
                match_first_index = 0
                ib = ResourceBodyAIB

                [TextureOverrideBodyALightMap.LOD0]
                hash = f4487235
                this = ResourceBodyALightMap

                [TextureOverrideBodyAMaterialMap.LOD0]
                hash = ff26fb83
                this = ResourceBodyAMaterialMap
                """;
            File.WriteAllText(Path.Combine(tmpDir, "mod.ini"), ini);

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: true);
            var fe = Dx11ModFrontend.Parse(vfs);

            var vg = Assert.Single(fe.VbGroups);
            Assert.Equal("e4ae41fd", vg.Dx11Hash);
            Assert.Equal("Resource7f32eeaePosition", vg.PositionResource);
            Assert.Equal("Resource7f32eeaeBlend", vg.BlendResource);
            Assert.True(fe.TexcoordByHash.ContainsKey("b3c0a13c"));

            var draw = Assert.Single(fe.IbDraws);
            Assert.NotNull(draw.SiblingTextures);
            Assert.Contains(draw.SiblingTextures!, t => t.SlotKind == "LightMap" && t.Dx11TexHash == "f4487235");
            Assert.Contains(draw.SiblingTextures!, t => t.SlotKind == "MaterialMap" && t.Dx11TexHash == "ff26fb83");
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void V3ScheduleEmitter_StripsCrossPartVsCb1SwapIn3dDraw()
    {
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const string body = """
            ResourceBodyCB1 = ref vs-cb1
            vs-cb1 = ResourceLegsCB1
            drawindexed = 100, 0, 0
            vs-cb1 = ResourceBodyCB1
            """;

        var translated = V3ScheduleEmitter.TranslateDrawBody(body, null, null, referenced, is3dDrawSection: true);
        Assert.DoesNotContain("vs-cb1", translated);
        Assert.Contains("drawindexed = 100, 0, 0", translated);
    }

    [Fact]
    public void Dx11ModFrontend_CollidingUnnamespacedInisWithUnicodeSectionNames_IsolateAndResolve()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "pbmm-ns-unicode-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            File.WriteAllText(Path.Combine(tmpDir, "body.ini"), """
                [Constants]
                global $active0
                global persist $swapkey0 = 0
                [KeySwap0]
                condition = $active0 == 1
                key = ctrl up
                type = cycle
                $swapkey0 = 0,1
                [TextureOverride_IB_身体_Component1]
                hash = 7f32eeae
                handling = skip
                ib = Resource_7f32eeae_身体_Component1
                run = CommandList_IB_身体_Component1
                [CommandList_IB_身体_Component1]
                if $swapkey0 == 0
                    drawindexed = 120, 0, 0
                endif
                [Resource_7f32eeae_身体_Component1]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body.ib
                """);
            File.WriteAllText(Path.Combine(tmpDir, "tex.ini"), """
                [Constants]
                global $active0
                global persist $swapkey0 = 0
                [KeySwap0]
                condition = $active0 == 1
                key = alt right
                type = cycle
                $swapkey0 = 0,1
                [TextureOverride_Tex_6631eadc]
                hash = 6631eadc
                if $swapkey0 == 0
                    this = Resource_Tex_A
                endif
                [Resource_Tex_A]
                filename = a.dds
                """);
            File.WriteAllBytes(Path.Combine(tmpDir, "body.ib"), new byte[12]);
            File.WriteAllBytes(Path.Combine(tmpDir, "a.dds"), new byte[16]);

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: true);
            var fe = Dx11ModFrontend.Parse(vfs);

            var draw = Assert.Single(fe.IbDraws);
            Assert.NotNull(draw.IndexResource);
            Assert.Contains("_ns_", draw.IndexResource, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("身体", draw.IndexResource, StringComparison.Ordinal);
            Assert.Contains("run = CommandList_ns_", draw.Body, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("身体", draw.Body, StringComparison.Ordinal);

            var pt = Assert.Single(fe.PureTexOverrides);
            Assert.Contains("$ns_", pt.Body, StringComparison.OrdinalIgnoreCase);
            Assert.NotEqual(
                System.Text.RegularExpressions.Regex.Match(draw.Body, @"\$ns_[a-z0-9_]+_swapkey0").Value,
                System.Text.RegularExpressions.Regex.Match(pt.Body, @"\$ns_[a-z0-9_]+_swapkey0").Value);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void V3ScheduleEmitter_CrlfMergedIniLocalCommandListAndConditionalIb_EmitsPreSkinAndDrawAuto()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "pbmm-crlf-merged-" + Guid.NewGuid().ToString("N"));
        var outDir = Path.Combine(tmpDir, "out");
        Directory.CreateDirectory(tmpDir);
        Directory.CreateDirectory(outDir);
        try
        {
            var crlfIni = string.Join("\r\n", [
                "[Constants]",
                "global persist $swapvar = 0",
                "global $active",
                "[TextureOverrideZhuYuanBodyBlend]",
                "hash = 11112222",
                "vb0 = ResourceBodyPosition",
                "vb2 = ResourceBodyBlend",
                "vb1 = ResourceBodyTexcoord",
                "[TextureOverrideZhuYuanBodyIB]",
                "hash = 6619364f",
                "run = CommandListZhuYuanBodyIB",
                "[TextureOverrideZhuYuanBodyA]",
                "hash = 6619364f",
                "match_first_index = 0",
                "run = CommandListZhuYuanBodyA",
                "[CommandListZhuYuanBodyIB]",
                "if $swapvar == 0",
                "    handling = skip",
                "    drawindexed = auto",
                "else if $swapvar == 1",
                "    handling = skip",
                "    drawindexed = auto",
                "endif",
                "[CommandListZhuYuanBodyA]",
                "if $swapvar == 0",
                "    ib = ResourceBodyAIB.0",
                "else if $swapvar == 1",
                "    ib = ResourceBodyAIB.1",
                "endif",
                "[ResourceBodyPosition]",
                "type = Buffer",
                "stride = 40",
                "filename = pos.buf",
                "[ResourceBodyBlend]",
                "type = Buffer",
                "stride = 32",
                "filename = blend.buf",
                "[ResourceBodyTexcoord]",
                "type = Buffer",
                "stride = 20",
                "filename = tex.buf",
                "[ResourceBodyAIB.0]",
                "type = Buffer",
                "format = DXGI_FORMAT_R32_UINT",
                "filename = a0.ib",
                "[ResourceBodyAIB.1]",
                "type = Buffer",
                "format = DXGI_FORMAT_R32_UINT",
                "filename = a1.ib"
            ]);
            File.WriteAllText(Path.Combine(tmpDir, "merged.ini"), crlfIni);
            File.WriteAllBytes(Path.Combine(tmpDir, "pos.buf"), new byte[40 * 3]);
            File.WriteAllBytes(Path.Combine(tmpDir, "blend.buf"), new byte[32 * 3]);
            File.WriteAllBytes(Path.Combine(tmpDir, "tex.buf"), new byte[20 * 3]);
            File.WriteAllBytes(Path.Combine(tmpDir, "a0.ib"), new byte[12]);
            File.WriteAllBytes(Path.Combine(tmpDir, "a1.ib"), new byte[12]);
            File.WriteAllBytes(Path.Combine(outDir, "generic_lbs_skin_dx12.cso"), new byte[4]);

            var bodyPart = new ProjectBunny.Core.Models.CharacterPartProfile(
                "Body", "身体", "405fce84", [new("BodyA", 0, 36381)],
                PreSkin: new ProjectBunny.Core.Models.PreSkinSignature("aaaa1111", "bbbb2222", "cccc3333", 2, 32, 64),
                KnownDx11Hashes: ["6619364f"],
                KnownDx11VbHashes: ["11112222"]);
            var skin = new ProjectBunny.Core.Models.CharacterSkinProfile("default", "默认皮肤", [], "3.4.0", [bodyPart]);
            var profile = new ProjectBunny.Core.Models.CharacterProfile("zhuyuan-test", "朱鸢测试", [], [skin]);

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: false);
            var fe = Dx11ModFrontend.Parse(vfs);
            var matched = Dx11ProfileMatcher.Match(vfs, fe, tmpDir, [profile], "zhuyuan-test", "default");
            V3ScheduleEmitter.EmitPackage(vfs, matched, outDir, outDir, new ProjectBunny.Core.Models.AutoConvertOptions { ModName = "CrlfMergedTest" });
            var portIni = File.ReadAllText(Path.Combine(outDir, "port_v2.ini"));

            Assert.Contains("[TextureOverride_PreSkin_Body]", portIni);
            var drawSection = Dx11IniSyntax.ParseSections(portIni)
                .Single(s => s.Name.Equals("TextureOverride_Body_BodyA_1Draw", StringComparison.OrdinalIgnoreCase)).Body;
            Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(drawSection, @"drawindexed = auto").Count);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void V3ScheduleEmitter_MultiSlotPureTextureOverrides_CombineAndDeduplicateSlotLines()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "pbmm-puretex-dedup-" + Guid.NewGuid().ToString("N"));
        var outDir = Path.Combine(tmpDir, "out");
        Directory.CreateDirectory(tmpDir);
        Directory.CreateDirectory(outDir);
        try
        {
            File.WriteAllText(Path.Combine(tmpDir, "skin.ini"), """
                [TextureOverrideDiffuse]
                hash = 8212713f
                this = ResourceDiffuse
                [TextureOverrideNormalA]
                hash = 798adba3
                this = ResourceNormal
                [TextureOverrideNormalB]
                hash = 798adba4
                this = ResourceNormal
                [TextureOverrideLight]
                hash = cf8ecb3b
                this = ResourceLight
                [TextureOverrideMat]
                hash = 03df0be9
                this = ResourceMat
                [ResourceDiffuse]
                filename = d.dds
                [ResourceNormal]
                filename = n.dds
                [ResourceLight]
                filename = l.dds
                [ResourceMat]
                filename = m.dds
                """);
            foreach (var f in new[] { "d.dds", "n.dds", "l.dds", "m.dds" })
            {
                File.WriteAllBytes(Path.Combine(tmpDir, f), new byte[16]);
            }

            var texMap = new Dictionary<string, List<string>>
            {
                ["ps-t3"] = ["8212713f"],
                ["ps-t4"] = ["798adba3", "798adba4"],
                ["ps-t5"] = ["cf8ecb3b"],
                ["ps-t6"] = ["03df0be9"]
            };
            var bodyPart = new ProjectBunny.Core.Models.CharacterPartProfile(
                "Body", "身体", "7f6b45d6", [new("BodyA", 0, 66327)],
                KnownDx11TextureHashes: texMap);
            var skin = new ProjectBunny.Core.Models.CharacterSkinProfile("crystal", "水晶灯下", [], "3.4.0", [bodyPart]);
            var profile = new ProjectBunny.Core.Models.CharacterProfile("astra-test", "耀佳音测试", [], [skin]);

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: false);
            var fe = Dx11ModFrontend.Parse(vfs);
            var matched = Dx11ProfileMatcher.Match(vfs, fe, tmpDir, [profile], "astra-test", "crystal");
            V3ScheduleEmitter.EmitPackage(vfs, matched, outDir, outDir, new ProjectBunny.Core.Models.AutoConvertOptions { ModName = "PureTexDedupTest" });
            var portIni = File.ReadAllText(Path.Combine(outDir, "port_v2.ini"));

            Assert.Contains("[TextureOverride_Body_BodyA_1PureTex]", portIni);
            Assert.Contains(@"Resource\PB\Diffuse = ref ResourceDiffuse", portIni);
            Assert.Contains(@"Resource\PB\LightMap = ref ResourceLight", portIni);
            Assert.Contains(@"Resource\PB\MaterialMap = ref ResourceMat", portIni);
            Assert.Contains(@"run = CommandList\PB\SetTextures", portIni);
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(portIni, @"Resource\\PB\\NormalMap = ref ResourceNormal"));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void ProfilesRepository_AllProfilesHaveValidHashesAndDisjointIbVbTextureSets()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? profilesDir = null;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "profiles");
            if (Directory.Exists(candidate) && Directory.EnumerateFiles(candidate, "*.json").Any())
            {
                profilesDir = candidate;
                break;
            }
            dir = dir.Parent;
        }
        Assert.False(string.IsNullOrEmpty(profilesDir), "Could not locate repository profiles/ directory.");

        var hex8 = new System.Text.RegularExpressions.Regex("^[0-9a-f]{8}$");
        var violations = new List<string>();
        var checkedProfileCount = 0;
        foreach (var file in Directory.EnumerateFiles(profilesDir!, "*.json").OrderBy(f => f))
        {
            var profile = System.Text.Json.JsonSerializer.Deserialize<ProjectBunny.Core.Models.CharacterProfile>(
                File.ReadAllText(file),
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (profile?.Skins is null) continue;
            checkedProfileCount++;
            foreach (var skin in profile.Skins)
            {
                foreach (var part in skin.Parts)
                {
                    var ctx = $"{Path.GetFileName(file)}/{skin.SkinId}/{part.PartId}";
                    if (!string.IsNullOrWhiteSpace(part.Dx12IbHash) && !hex8.IsMatch(part.Dx12IbHash.ToLowerInvariant()))
                    {
                        violations.Add($"{ctx}: invalid dx12IbHash '{part.Dx12IbHash}'");
                    }
                    var ibSet = (part.KnownDx11Hashes ?? []).Select(h => h.Trim().ToLowerInvariant()).ToHashSet();
                    var vbSet = (part.KnownDx11VbHashes ?? []).Select(h => h.Trim().ToLowerInvariant()).ToHashSet();
                    var texSet = (part.KnownDx11TextureHashes?.Values.SelectMany(v => v) ?? []).Select(h => h.Trim().ToLowerInvariant()).ToHashSet();

                    foreach (var h in ibSet.Concat(vbSet).Concat(texSet))
                    {
                        if (!hex8.IsMatch(h)) violations.Add($"{ctx}: invalid DX11 hash '{h}'");
                    }
                    foreach (var h in ibSet.Intersect(vbSet))
                    {
                        violations.Add($"{ctx}: hash '{h}' appears in BOTH knownDx11Hashes (IB) and knownDx11VbHashes (VB)");
                    }
                    foreach (var h in ibSet.Intersect(texSet))
                    {
                        violations.Add($"{ctx}: hash '{h}' appears in BOTH knownDx11Hashes (IB) and knownDx11TextureHashes");
                    }
                    foreach (var h in vbSet.Intersect(texSet))
                    {
                        violations.Add($"{ctx}: hash '{h}' appears in BOTH knownDx11VbHashes (VB) and knownDx11TextureHashes");
                    }
                }
            }
        }

        Assert.True(violations.Count == 0, "Profile integrity violations:\n" + string.Join("\n", violations));

        // Single Source of Truth (SSOT): profiles/ is the ONLY tracked profile catalog in the repo.
        // bundled-skills/ must not carry a duplicate profiles/ directory in Git (MSBuild copies profiles/*.json at build time).
        var repoRoot = Directory.GetParent(profilesDir!)!.FullName;
        var bundledProfilesDir = Path.Combine(repoRoot, "bundled-skills", "port-dx12-mods", "references", "profiles");
        Assert.False(Directory.Exists(bundledProfilesDir),
            $"Duplicate profile directory must not exist in repo source (SSOT is profiles/): {bundledProfilesDir}");
    }

    [Fact]
    public void CharacterProfileService_BundledSyncReplacesMatchingSkinsOnlyAndPreservesCustomCharsAndSkins()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "pbmm-bundled-sync-" + Guid.NewGuid().ToString("N"));
        var bundledDir = Path.Combine(tmpDir, "bundled");
        var userDir = Path.Combine(tmpDir, "user");
        Directory.CreateDirectory(bundledDir);
        Directory.CreateDirectory(userDir);
        try
        {
            var jsonOpts = new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
            };

            // Bundled has clean ellen-joe/default (no dirty VB hash in IB list, has new texture hash).
            var bundledEllen = new ProjectBunny.Core.Models.CharacterProfile(
                "ellen-joe", "艾莲", ["Ellen"],
                [
                    new ProjectBunny.Core.Models.CharacterSkinProfile(
                        "default", "默认皮肤", ["OG"], "3.4.0",
                        [
                            new ProjectBunny.Core.Models.CharacterPartProfile(
                                "Body", "主体", "ea9ad6ca", [new("BodyA", 0, 41160)],
                                KnownDx11Hashes: ["e30fae03"],
                                KnownDx11VbHashes: ["cdce1fc2"],
                                KnownDx11TextureHashes: new Dictionary<string, List<string>> { ["ps-t3"] = ["11223344"] })
                        ])
                ]);
            File.WriteAllText(Path.Combine(bundledDir, "ellen-joe.json"), System.Text.Json.JsonSerializer.Serialize(bundledEllen, jsonOpts));

            // User dir has:
            // 1) ellen-joe.json with polluted `default` skin (VB hash cdce1fc2 inside KnownDx11Hashes) PLUS user's custom `my-custom-skin`
            // 2) custom-char.json (user-captured character not in bundled)
            var userEllen = new ProjectBunny.Core.Models.CharacterProfile(
                "ellen-joe", "艾莲", ["Ellen"],
                [
                    new ProjectBunny.Core.Models.CharacterSkinProfile(
                        "default", "默认皮肤", ["OG"], "3.4.0",
                        [
                            new ProjectBunny.Core.Models.CharacterPartProfile(
                                "Body", "主体", "ea9ad6ca", [new("BodyA", 0, 41160)],
                                KnownDx11Hashes: ["e30fae03", "cdce1fc2"],
                                KnownDx11VbHashes: ["cdce1fc2"])
                        ]),
                    new ProjectBunny.Core.Models.CharacterSkinProfile(
                        "my-custom-skin", "玩家自抓皮肤", [], "3.4.0",
                        [
                            new ProjectBunny.Core.Models.CharacterPartProfile(
                                "Body", "主体", "deadbeef", [new("BodyA", 0, 1000)],
                                KnownDx11Hashes: ["abcdef01"])
                        ])
                ]);
            var userCustomChar = new ProjectBunny.Core.Models.CharacterProfile(
                "custom-char", "自抓角色", [],
                [
                    new ProjectBunny.Core.Models.CharacterSkinProfile(
                        "default", "默认皮肤", [], "3.4.0",
                        [
                            new ProjectBunny.Core.Models.CharacterPartProfile(
                                "Body", "主体", "cafebabe", [new("BodyA", 0, 500)])
                        ])
                ]);
            File.WriteAllText(Path.Combine(userDir, "ellen-joe.json"), System.Text.Json.JsonSerializer.Serialize(userEllen, jsonOpts));
            File.WriteAllText(Path.Combine(userDir, "custom-char.json"), System.Text.Json.JsonSerializer.Serialize(userCustomChar, jsonOpts));

            var svc = new ProjectBunny.Core.Services.CharacterProfileService([bundledDir, userDir], userDir);
            var profiles = svc.LoadAllProfiles();

            var ellen = profiles.Single(p => p.Id == "ellen-joe");
            Assert.Equal(2, ellen.Skins.Count);

            var defaultSkin = ellen.Skins.Single(s => s.SkinId == "default");
            var body = defaultSkin.Parts.Single(p => p.PartId == "Body");
            Assert.DoesNotContain("cdce1fc2", body.KnownDx11Hashes ?? []);
            Assert.Contains("cdce1fc2", body.KnownDx11VbHashes ?? []);
            Assert.Contains("11223344", body.KnownDx11TextureHashes?["ps-t3"] ?? []);

            // User's custom skin and custom character must remain completely untouched.
            var customSkin = ellen.Skins.Single(s => s.SkinId == "my-custom-skin");
            Assert.Equal("deadbeef", customSkin.Parts.Single().Dx12IbHash);
            Assert.Contains(profiles, p => p.Id == "custom-char");

            // Layered in-memory merge resolves polluted hashes without mutating userDir on load;
            // explicit SyncBundledSkinsToUserProfiles() still works on demand and writes the revision marker once.
            Assert.False(File.Exists(Path.Combine(userDir, ".bundled-sync-rev")));
            Assert.True(svc.SyncBundledSkinsToUserProfiles() >= 1);
            Assert.True(File.Exists(Path.Combine(userDir, ".bundled-sync-rev")));
            Assert.Equal(0, svc.SyncBundledSkinsToUserProfiles());
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void LegacyFirstIndexMismatch_UsesSubpartLetterTieBreakerInsteadOfCollidingOnRangeZero()
    {
        var skin = new ProjectBunny.Core.Models.CharacterSkinProfile(
            "default", "默认皮肤", ["OG"], "3.4.0",
            [
                new ProjectBunny.Core.Models.CharacterPartProfile(
                    "Hair", "头发", "e38bb4cb",
                    [
                        new("HairA", 0, 16986),
                        new("HairB", 16986, 1572)
                    ],
                    KnownDx11Hashes: ["9268a5af"],
                    KnownDx11VbHashes: ["f739a6d7"])
            ]);

        var drawA = new IbDrawInfo(
            "Jane.ini", "TextureOverrideJaneHairA", "ib = ResourceJaneHairA",
            "9268a5af", 0, null, "ResourceJaneHairA", null);
        var drawB = new IbDrawInfo(
            "Jane.ini", "TextureOverrideJaneHairB", "ib = ResourceJaneHairB",
            "9268a5af", 33780, null, "ResourceJaneHairB", null);

        var siblings = new HashSet<int> { 0, 33780 };
        var vbHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "f739a6d7" };

        var matchA = Dx11ProfileMatcher.MatchDrawToSkin(drawA, skin, isCharacterHinted: true, siblings, vbHashes);
        var matchB = Dx11ProfileMatcher.MatchDrawToSkin(drawB, skin, isCharacterHinted: true, siblings, vbHashes);

        Assert.NotNull(matchA);
        Assert.NotNull(matchB);
        Assert.Equal("HairA", matchA!.Value.Range.SubpartName);
        Assert.Equal("HairB", matchB!.Value.Range.SubpartName);
    }

    [Fact]
    public void DbmtCommentSiblingTextures_AttachToMatchingIbFirstIndexDraw()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "pbmm_dbmt_tex_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            var iniPath = Path.Combine(tmpDir, "Velina.ini");
            var iniContent = """
                [TextureOverride_IB_37d090d7_Body_1]
                hash = 37d090d7
                match_first_index = 0
                ib = Resource_IB_Body1
                drawindexed = auto

                [TextureOverride_IB_37d090d7_Body_2]
                hash = 37d090d7
                match_first_index = 12000
                ib = Resource_IB_Body2
                drawindexed = auto

                [TextureOverride_Tex_Diffuse1]
                hash = 1111aaaa
                ; 37d090d7-12000-0-DiffuseMap
                this = Resource_Diff1

                [TextureOverride_Tex_Diffuse2]
                hash = 2222bbbb
                ; 37d090d7-6000-12000-DiffuseMap
                this = Resource_Diff2

                [Resource_IB_Body1]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body1.ib

                [Resource_IB_Body2]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body2.ib

                [Resource_Diff1]
                filename = diff1.dds

                [Resource_Diff2]
                filename = diff2.dds
                """;
            File.WriteAllText(iniPath, iniContent);

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: false);
            var parsed = Dx11ModFrontend.Parse(vfs);
            var draw1 = parsed.IbDraws.Single(d => d.FirstIndex == 0);
            var draw2 = parsed.IbDraws.Single(d => d.FirstIndex == 12000);

            Assert.NotNull(draw1.SiblingTextures);
            Assert.Contains(draw1.SiblingTextures!, t => t.SlotKind == "Diffuse" && t.RawBody.Contains("Resource_Diff1", StringComparison.Ordinal));
            Assert.NotNull(draw2.SiblingTextures);
            Assert.Contains(draw2.SiblingTextures!, t => t.SlotKind == "Diffuse" && t.RawBody.Contains("Resource_Diff2", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void UpgradeCompactBlendTo32_OneBoneRigidZeroWeight_ForcesUnitWeightOnBoneZero()
    {
        var raw = new byte[16];
        // 2 vertices of 8-byte [0.0f, 1u] rigid blend exported by legacy DX11 plugin
        BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(0, 4), 0.0f);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(4, 4), 1u);
        BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(8, 4), 0.0f);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(12, 4), 1u);

        var upgraded = Dx11AssetUpgrader.UpgradeCompactBlendTo32(raw, 8, liveBoneCount: 1);
        Assert.Equal(64, upgraded.Length);
        for (var i = 0; i < 2; i++)
        {
            var off = i * 32;
            Assert.Equal(1.0f, BinaryPrimitives.ReadSingleLittleEndian(upgraded.AsSpan(off, 4)));
            Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(upgraded.AsSpan(off + 16, 4)));
        }
    }

    [Fact]
    public void UpgradeCompactBlendTo32_NonZeroWeightOutOfBoundsAnd16ByteOob_ClampsAndSanitizesBoneIndices()
    {
        // 8-byte vertex with explicit w0=1.0f and out-of-bounds bone index 3 on a 2-bone palette -> clamped to bone 0
        var raw8 = new byte[8];
        BinaryPrimitives.WriteSingleLittleEndian(raw8.AsSpan(0, 4), 1.0f);
        BinaryPrimitives.WriteUInt32LittleEndian(raw8.AsSpan(4, 4), 3u);
        var up8 = Dx11AssetUpgrader.UpgradeCompactBlendTo32(raw8, 8, liveBoneCount: 2);
        Assert.Equal(1.0f, BinaryPrimitives.ReadSingleLittleEndian(up8.AsSpan(0, 4)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(up8.AsSpan(16, 4)));

        // 16-byte vertex with valid bone 1 (w=0.75) + OOB bone 9 (w=0.25) on a 2-bone palette -> renormalized to bone 1 (w=1.0)
        var raw16 = new byte[16];
        BinaryPrimitives.WriteSingleLittleEndian(raw16.AsSpan(0, 4), 0.75f);
        BinaryPrimitives.WriteSingleLittleEndian(raw16.AsSpan(4, 4), 0.25f);
        BinaryPrimitives.WriteUInt32LittleEndian(raw16.AsSpan(8, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(raw16.AsSpan(12, 4), 9u);
        var up16 = Dx11AssetUpgrader.UpgradeCompactBlendTo32(raw16, 16, liveBoneCount: 2);
        Assert.Equal(1.0f, BinaryPrimitives.ReadSingleLittleEndian(up16.AsSpan(0, 4)), precision: 5);
        Assert.Equal(0.0f, BinaryPrimitives.ReadSingleLittleEndian(up16.AsSpan(4, 4)));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(up16.AsSpan(16, 4)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(up16.AsSpan(20, 4)));
    }

    [Fact]
    public void PbCoreSetTextures_RoutesFaceColorBeforeDepthOutlineAndValidatesCleanly()
    {
        var tempGameDir = Path.Combine(Path.GetTempPath(), "pb-slotfix-core-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempGameDir);
        try
        {
            Dx12ModService.EnsureSharedCoreResources(tempGameDir, mountInD3dxIni: false);
            var coreIniPath = Path.Combine(tempGameDir, Dx12ModService.CoreIniRelativePath);
            var coreText = File.ReadAllText(coreIniPath);

            var ps3Idx = coreText.IndexOf("elif ps == 3", StringComparison.Ordinal);
            var dynFaceIdx = coreText.IndexOf("elif ps-t3->width > 0 && ps-t4->format == 10 && (ps-t4->height == 256 || ps-t4->height == 128)", StringComparison.Ordinal);
            var t5DepthIdx = coreText.IndexOf("(ps-t5->format == 53 || ps-t5->format == 54 || ps-t5->format == 56) && ps-t4->format != 28 && ps-t4->format != 10", StringComparison.Ordinal);

            Assert.True(ps3Idx > 0, "Expected explicit ps == 3 Face Color branch in [CommandListSetTextures].");
            Assert.True(dynFaceIdx > ps3Idx, "Expected dynamic ps-t4->format == 10 Face Color branch right after ps == 3.");
            Assert.True(t5DepthIdx > dynFaceIdx, "Face Color branches must precede ps-t5 R16 depth outline check so Face hair-shadow depth never misroutes Face Diffuse to ps-t2.");

            var findings = PortIniValidator.Validate(coreIniPath, strictVariables: true);
            Assert.DoesNotContain(findings, f => string.Equals(f.Severity, "error", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempGameDir)) Directory.Delete(tempGameDir, recursive: true);
        }
    }

    [Fact]
    public void FrameProfileExtractor_ExtractFromCaptureDirectory_PopulatesBoneCountAndOriginalVertexCount()
    {
        var capDir = Path.Combine(Path.GetTempPath(), "pb-cap-bone-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(capDir);
        try
        {
            var lines = new[]
            {
                "{\"func\":\"BindResource\",\"call_index\":10,\"dispatch_id\":1,\"cs\":\"943a90d03368f560\",\"bind\":\"compute_cbv_srv_uav\",\"kind\":\"SRV\",\"reg\":0,\"hash\":\"94d17b1f\",\"structure_byte_stride\":40,\"dim\":\"BUFFER\",\"num_elements\":1675,\"buffer_view_bytes\":67000}",
                "{\"func\":\"BindResource\",\"call_index\":10,\"dispatch_id\":1,\"cs\":\"943a90d03368f560\",\"bind\":\"compute_cbv_srv_uav\",\"kind\":\"SRV\",\"reg\":1,\"hash\":\"f8a38998\",\"structure_byte_stride\":4,\"dim\":\"BUFFER\",\"num_elements\":1675,\"buffer_view_bytes\":6700}",
                "{\"func\":\"BindResource\",\"call_index\":10,\"dispatch_id\":1,\"cs\":\"943a90d03368f560\",\"bind\":\"compute_cbv_srv_uav\",\"kind\":\"SRV\",\"reg\":2,\"hash\":\"aaaa1111\",\"structure_byte_stride\":48,\"dim\":\"BUFFER\",\"num_elements\":1,\"buffer_view_bytes\":48}",
                "{\"func\":\"BindIA\",\"call_index\":20,\"pso\":\"p1\",\"role\":\"IB\",\"slot\":0,\"hunt_hash\":\"be6e500b\",\"start_index\":0,\"index_count\":4908,\"ps\":\"36b2c3c37e57ca47\",\"producer_cs\":\"-\",\"producer_call_index\":-1}",
                "{\"func\":\"BindIA\",\"call_index\":20,\"pso\":\"p1\",\"role\":\"VB\",\"slot\":0,\"hunt_hash\":\"11112222\",\"start_index\":0,\"index_count\":4908,\"ps\":\"36b2c3c37e57ca47\",\"producer_cs\":\"943a90d03368f560\",\"producer_call_index\":10}",
                "{\"func\":\"DrawIndexedInstanced\",\"call_index\":20,\"pso\":\"p1\",\"instance_count\":1}"
            };
            File.WriteAllLines(Path.Combine(capDir, "log.jsonl"), lines);

            var svc = new FrameProfileExtractorService();
            var res = svc.ExtractFromCaptureDirectory(capDir);
            var part = Assert.Single(res.Parts);
            Assert.NotNull(part.PreSkin);
            Assert.Equal(4, part.PreSkin!.BlendStride);
            Assert.Equal(1, part.PreSkin.BoneCount);
            Assert.Equal(1675, part.PreSkin.OriginalVertexCount);
        }
        finally
        {
            if (Directory.Exists(capDir)) Directory.Delete(capDir, recursive: true);
        }
    }

    [Fact]
    public void SanitizeBlend32OutOfBounds_ClearsDirtyOobSlots_WhilePreservingValidUnitWeights()
    {
        var raw = new byte[64];
        // Vertex 0: valid bone 14 (w=1.0) + dirty OOB bone 120 (w=0.8988) + zero-weight bone 3 + dirty OOB bone 119 (w=0.0)
        BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(0, 4), 1.0f);
        BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(4, 4), 0.8988f);
        BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(8, 4), 0.0f);
        BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(12, 4), 0.0f);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(16, 4), 14u);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(20, 4), 120u);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(24, 4), 3u);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(28, 4), 119u);

        // Vertex 1: valid bone 5 (w=0.6) + OOB bone 120 (w=0.4) -> should renormalize bone 5 to 1.0
        BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(32, 4), 0.6f);
        BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(36, 4), 0.4f);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(48, 4), 5u);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(52, 4), 120u);

        var (sanitized, count) = Dx11AssetUpgrader.SanitizeBlend32OutOfBounds(raw, liveBoneCount: 116);
        Assert.Equal(2, count);

        // Vertex 0
        Assert.Equal(1.0f, BinaryPrimitives.ReadSingleLittleEndian(sanitized.AsSpan(0, 4)));
        Assert.Equal(0.0f, BinaryPrimitives.ReadSingleLittleEndian(sanitized.AsSpan(4, 4)));
        Assert.Equal(14u, BinaryPrimitives.ReadUInt32LittleEndian(sanitized.AsSpan(16, 4)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(sanitized.AsSpan(20, 4)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(sanitized.AsSpan(28, 4)));

        // Vertex 1
        Assert.Equal(1.0f, BinaryPrimitives.ReadSingleLittleEndian(sanitized.AsSpan(32, 4)), precision: 5);
        Assert.Equal(0.0f, BinaryPrimitives.ReadSingleLittleEndian(sanitized.AsSpan(36, 4)));
        Assert.Equal(5u, BinaryPrimitives.ReadUInt32LittleEndian(sanitized.AsSpan(48, 4)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(sanitized.AsSpan(52, 4)));
    }

    [Fact]
    public void InspectBlendOutOfBoundsStats_DistinguishesSevereOobFromDirtyExtraWeights()
    {
        var raw = new byte[96];
        // Vertex 0: healthy in-bounds
        BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(0, 4), 1.0f);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(16, 4), 10u);

        // Vertex 1: dirty extra OOB weight alongside valid unit in-bounds weight (anyOob only, not dominant/pure)
        BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(32, 4), 1.0f);
        BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(36, 4), 0.7f);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(48, 4), 14u);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(52, 4), 95u);

        // Vertex 2: pure OOB vertex (legacy skeleton)
        BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(64, 4), 1.0f);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(80, 4), 102u);

        var (total, anyOob, domOob, pureOob) = Dx11AssetUpgrader.InspectBlendOutOfBoundsStats(raw, 32, liveBoneCount: 69);
        Assert.Equal(3, total);
        Assert.Equal(2, anyOob);
        Assert.Equal(1, domOob);
        Assert.Equal(1, pureOob);
    }

    [Fact]
    public void AttachClassicXxmiSiblingTextures_DottedResolutionSuffix_MatchesParentDraw()
    {
        var draw = new IbDrawInfo(
            SourceIni: "ZhuYuan.ini",
            SectionName: "TextureOverrideZhuYuanExtrasB",
            Body: "ib = ResourceZhuYuanExtrasBIB\ndrawindexed = 1800, 0, 0",
            Dx11Hash: "fcac8411",
            FirstIndex: 204,
            IndexCount: 4113,
            IndexResource: "ResourceZhuYuanExtrasBIB",
            InlineVb1Texcoord: null,
            IsNullIb: false,
            SiblingTextures: []);

        var pureTex = new List<PureTexOverrideInfo>
        {
            new("ZhuYuan.ini", "TextureOverrideZhuYuan.ExtrasB.Diffuse.1024", "this = ResourceZhuYuanShoulderAmmoADiffuse", "222ae5ee", false),
            new("ZhuYuan.ini", "TextureOverrideZhuYuan.ExtrasB.LightMap.1024", "this = ResourceZhuYuanShoulderAmmoALightMap", "790183b4", false),
            new("ZhuYuan.ini", "TextureOverrideZhuYuan.ExtrasB.MaterialMap.1024", "this = ResourceZhuYuanShoulderAmmoAMaterialMap", "84842409", false)
        };

        var attached = Dx11ModFrontend.AttachClassicXxmiSiblingTextures([draw], pureTex);
        Assert.Equal(3, attached);
        Assert.Empty(pureTex);
        Assert.Contains(draw.SiblingTextures!, t => t.SlotKind == "Diffuse");
        Assert.Contains(draw.SiblingTextures!, t => t.SlotKind == "LightMap");
        Assert.Contains(draw.SiblingTextures!, t => t.SlotKind == "MaterialMap");
    }

    [Fact]
    public void LearnDx11HashesFromMatches_SharedDx12IbWithPartId_DoesNotCrossContaminate()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"pb_shared_ib_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var svc = new ProjectBunny.Core.Services.CharacterProfileService([tmpDir], tmpDir);
            var skin = new ProjectBunny.Core.Models.CharacterSkinProfile(
                SkinId: "default",
                DisplayName: "Default",
                Aliases: ["default"],
                GameVersion: "3.4.0",
                Parts:
                [
                    new ProjectBunny.Core.Models.CharacterPartProfile("Part6", "ShoulderAmmo", "eeb384da", [new ProjectBunny.Core.Models.PartDrawRange("Part6A", 0, 2250)], KnownDx11Hashes: ["5e717358"], Dx12Vb1Hash: "62d29930"),
                    new ProjectBunny.Core.Models.CharacterPartProfile("HipAmmo", "HipAmmo", "eeb384da", [new ProjectBunny.Core.Models.PartDrawRange("HipAmmoA", 0, 2250)], KnownDx11Hashes: ["a63028ae"], Dx12Vb1Hash: "0ba17b5e")
                ]);
            svc.SaveExtractedSkin("zhu-yuan", "Zhu Yuan", skin, outputDirectory: tmpDir);

            var added = svc.LearnDx11Mappings(
                "zhu-yuan",
                "default",
                [
                    new ProjectBunny.Core.Models.LearnedPartDx11Mapping("eeb384da", ["11111111"], PartId: "Part6"),
                    new ProjectBunny.Core.Models.LearnedPartDx11Mapping("eeb384da", ["22222222"], PartId: "HipAmmo")
                ],
                tmpDir);

            Assert.Equal(2, added);
            var reloaded = svc.GetProfile("zhu-yuan")!;
            var p6 = reloaded.Skins[0].Parts.Single(p => p.PartId == "Part6");
            var hip = reloaded.Skins[0].Parts.Single(p => p.PartId == "HipAmmo");
            Assert.Contains("11111111", p6.KnownDx11Hashes!);
            Assert.DoesNotContain("22222222", p6.KnownDx11Hashes!);
            Assert.Contains("22222222", hip.KnownDx11Hashes!);
            Assert.DoesNotContain("11111111", hip.KnownDx11Hashes!);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void ExtractSemanticPartFromSection_HandlesUnderscoreAndHyphenSubpartSeparators()
    {
        var bodyA = ProjectBunny.Core.Services.Converter.Dx11ProfileMatcher.ExtractSemanticPartFromSection("TextureOverrideYixuan_Body_A");
        Assert.NotNull(bodyA);
        Assert.Equal("Body", bodyA.Value.CanonicalPart);
        Assert.Equal(0, bodyA.Value.SubpartIndex);

        var hairB = ProjectBunny.Core.Services.Converter.Dx11ProfileMatcher.ExtractSemanticPartFromSection("TextureOverrideYixuan_Hair_B");
        Assert.NotNull(hairB);
        Assert.Equal("Hair", hairB.Value.CanonicalPart);
        Assert.Equal(1, hairB.Value.SubpartIndex);

        var bodyIb = ProjectBunny.Core.Services.Converter.Dx11ProfileMatcher.ExtractSemanticPartFromSection("TextureOverrideYixuan_Body_IB");
        Assert.NotNull(bodyIb);
        Assert.Equal("Body", bodyIb.Value.CanonicalPart);
        Assert.Equal(0, bodyIb.Value.SubpartIndex);

        var faceC = ProjectBunny.Core.Services.Converter.Dx11ProfileMatcher.ExtractSemanticPartFromSection("TextureOverrideYixuan-Face-C");
        Assert.NotNull(faceC);
        Assert.Equal("Face", faceC.Value.CanonicalPart);
        Assert.Equal(2, faceC.Value.SubpartIndex);
    }

    [Fact]
    public void FlattenModNamespaces_IsolatesCollidingResourceSectionsAcrossUnnamespacedInis()
    {
        var docs = new List<(string IniPath, string BaseDir, string Text)>
        {
            ("body/Jian_C1.ini", "body", "[TextureOverrideBody]\nps-t3 = Resource_A1\n[Resource_A1]\nfilename = Texture/A1.dds\n"),
            ("hair/Jian25.ini", "hair", "[TextureOverrideHair]\nps-t3 = Resource_A1\n[Resource_A1]\nfilename = Texture/A1.dds\n")
        };

        var flattened = ProjectBunny.Core.Services.Converter.Dx11ModFrontend.FlattenModNamespaces(docs);
        Assert.Equal(2, flattened.Count);
        Assert.Contains("[Resource_ns_ini0_Jian_C1__A1]", flattened[0].Text);
        Assert.Contains("ps-t3 = Resource_ns_ini0_Jian_C1__A1", flattened[0].Text);
        Assert.Contains("[Resource_ns_ini1_Jian25__A1]", flattened[1].Text);
        Assert.Contains("ps-t3 = Resource_ns_ini1_Jian25__A1", flattened[1].Text);
    }

    [Fact]
    public void ExpandCompoundBooleanIfBlocks_ExpandsParenthesizedMixedBooleanConditionsToDnf()
    {
        var input = """
            if ($socks == 1 || $socks == 2) && ($legs != 3) || ($socks == 1 || $socks == 2) && ($legs == 3 && $top == 5)
            drawindexed = 12159, 117222, 0
            endif
            if $legs != 3 || $legs == 3 && $top == 5
            drawindexed = 4020, 113202, 0
            endif
            """;

        var expanded = ProjectBunny.Core.Services.Converter.V3ScheduleEmitter.ExpandCompoundBooleanIfBlocks(input);
        Assert.DoesNotContain("(", expanded);
        Assert.DoesNotContain(")", expanded);
        Assert.DoesNotContain("||", expanded);
        Assert.Contains("if $socks == 1 && $legs != 3", expanded);
        Assert.Contains("elif $socks == 2 && $legs != 3", expanded);
        Assert.Contains("elif $socks == 1 && $legs == 3 && $top == 5", expanded);
        Assert.Contains("elif $socks == 2 && $legs == 3 && $top == 5", expanded);
        Assert.Contains("if $legs != 3", expanded);
        Assert.Contains("elif $legs == 3 && $top == 5", expanded);
    }

    [Fact]
    public void RelocateCrossPartVsCb1BorrowedDraws_MovesBorrowedDrawsToProducerPart()
    {
        var bodyRange = new ProjectBunny.Core.Models.PartDrawRange("BodyA", 0, 41160);
        var hairRange = new ProjectBunny.Core.Models.PartDrawRange("HairA", 0, 24321);
        var bodyPart = new ProjectBunny.Core.Models.CharacterPartProfile(
            "Body", "Body", "ea9ad6ca", [bodyRange],
            new ProjectBunny.Core.Models.PreSkinSignature("0e413398e86f7c2d", "34ffca3c", "e330b06f"));
        var hairPart = new ProjectBunny.Core.Models.CharacterPartProfile(
            "Hair", "Hair", "bc7bfcba", [hairRange],
            new ProjectBunny.Core.Models.PreSkinSignature("0e413398e86f7c2d", "87e7dae6", "863a9c74"));

        var bodyDraw = new IbDrawInfo(
            "Ellen.ini", "TextureOverrideEllenBodyA",
            """
            ib = ResourceEllenBodyAIB
            drawindexed = 26280, 282414, 0
            ib = ResourceEllenHairAIB
            vb0 = ResourceEllenLegsVB
            vb1 = ResourceEllenHairTexcoord
            vb2 = ResourceEllenHairBlend
            vb3 = ResourceEllenLegsVB
            ResourceEllenBodyCB1 = ref vs-cb1
            vs-cb1 = ResourceEllenLegsCB1
            if $legs == 1
            drawindexed = 29718, 160677, 0
            endif
            vs-cb1 = ResourceEllenBodyCB1
            """,
            "e30fae03", 0, null, "ResourceEllenBodyAIB", null);
        var hairDraw = new IbDrawInfo(
            "Ellen.ini", "TextureOverrideEllenHairA",
            """
            ResourceEllenLegsVB = copy vb0
            ResourceEllenLegsCB1 = copy vs-cb1 unless_null
            ib = ResourceEllenHairAIB
            drawindexed = 10011, 7224, 0
            """,
            "d44a8015", 0, null, "ResourceEllenHairAIB", null);

        var matched = new List<(IbDrawInfo Draw, ProjectBunny.Core.Models.CharacterPartProfile Part, ProjectBunny.Core.Models.PartDrawRange Range, VbGroupInfo? VbGroup)>
        {
            (bodyDraw, bodyPart, bodyRange, null),
            (hairDraw, hairPart, hairRange, null)
        };

        V3ScheduleEmitter.RelocateCrossPartVsCb1BorrowedDraws(matched);

        Assert.Contains("drawindexed = 26280, 282414, 0", matched[0].Draw.Body);
        Assert.DoesNotContain("29718, 160677", matched[0].Draw.Body);
        Assert.DoesNotContain("ResourceEllenHairAIB", matched[0].Draw.Body);
        Assert.DoesNotContain("ResourceEllenLegsVB", matched[0].Draw.Body);
        Assert.Contains("drawindexed = 10011, 7224, 0", matched[1].Draw.Body);
        Assert.Contains("drawindexed = 29718, 160677, 0", matched[1].Draw.Body);
        Assert.DoesNotContain("vs-cb1 = ResourceEllenLegsCB1", matched[1].Draw.Body);
    }

    [Fact]
    public void EnforceCharacterActiveKeyGating_ReusesExistingLiveActiveVarForUngatedKeys()
    {
        const string ini = """
            [Constants]
            global $ns_lind_active = 0
            global $gui_open = 0

            [Present]
            post $ns_lind_active = 0

            [KeyGuiToggle]
            key = no_ctrl no_shift alt H
            type = cycle
            $gui_open = 0,1

            [KeyGuiLMB]
            condition = $gui_open == 1
            key = no_ctrl no_shift no_alt VK_LBUTTON
            type = hold
            $down = 1

            [CommandList_PreSkin_Body]
            $ns_lind_active = 2
            run = CustomShader_Body_Skin
            """;

        var gated = V3ScheduleEmitter.EnforceCharacterActiveKeyGating(ini);
        Assert.DoesNotContain("$pb_active", gated);
        Assert.Contains("[KeyGuiToggle]\ncondition = $ns_lind_active > 0\nkey = no_ctrl no_shift alt H", gated.Replace("\r\n", "\n"));
        Assert.Contains("[KeyGuiLMB]\ncondition = $ns_lind_active > 0 && $gui_open == 1", gated.Replace("\r\n", "\n"));
    }

    [Fact]
    public void EnforceCharacterActiveKeyGating_InjectsPbActiveAndFixesDeadActiveZeroCondition()
    {
        const string ini = """
            [Constants]
            global persist $legs = 1
            global $active

            [Present]
            post $active = 0

            [KeySwapLegs]
            condition = $active == 0
            key = f
            type = cycle
            $legs = 1,3

            [CommandList_PreSkin_Body]
            run = CustomShader_Body_Skin

            [TextureOverride_Body_BodyA_1Draw]
            hash = ea9ad6ca
            handling = skip
            drawindexed = 100, 0, 0
            """;

        var gated = V3ScheduleEmitter.EnforceCharacterActiveKeyGating(ini).Replace("\r\n", "\n");
        Assert.Contains("global $pb_active = 0", gated);
        Assert.Contains("post $pb_active = 0", gated);
        Assert.Contains("[KeySwapLegs]\ncondition = $pb_active > 0", gated);
        Assert.Contains("[CommandList_PreSkin_Body]\n$pb_active = 1", gated);
        Assert.Contains("handling = skip\n$pb_active = 1", gated);
    }

    [Fact]
    public void RedirectPureSo0BorrowedDrawsToProducerPart_RedirectsMiyabiStyleCopySo0BodyDrawToProducerPart()
    {
        var legsRange = new ProjectBunny.Core.Models.PartDrawRange("BodyA", 0, 36957);
        var bodyRange = new ProjectBunny.Core.Models.PartDrawRange("HairA", 0, 26925);
        var legsPart = new ProjectBunny.Core.Models.CharacterPartProfile(
            "Body", "Legs", "73147da4", [legsRange],
            new ProjectBunny.Core.Models.PreSkinSignature("0e413398e86f7c2d", "535e7f7e", "c393b21a"),
            KnownDx11Hashes: ["d8003df3"],
            KnownDx11VbHashes: ["bc586fd9", "fb94d66c"]);
        var bodyPart = new ProjectBunny.Core.Models.CharacterPartProfile(
            "Hair", "Body", "41ce04eb", [bodyRange],
            new ProjectBunny.Core.Models.PreSkinSignature("0e413398e86f7c2d", "f320b4df", "793e73b2"),
            KnownDx11Hashes: ["981c1a1e"],
            KnownDx11VbHashes: ["9a4227c8", "303fb1b6"]);
        var skin = new ProjectBunny.Core.Models.CharacterSkinProfile("default", "default", [], "3.4.0", [legsPart, bodyPart]);

        var legsVg = new VbGroupInfo("Miyabi.ini", "TextureOverrideMiyabiLegsBlend", "", "bc586fd9", "ResLegsPos", "ResLegsBlend", "ResLegsTc", null, [], []);
        var bodyVg = new VbGroupInfo("Miyabi.ini", "TextureOverrideMiyabiBodyBlend", "", "9a4227c8", "ResBodyPos", "ResBodyBlend", null, null, [], [], So0AliasResources: ["ResourceBodyVB"]);
        var legsDraw = new IbDrawInfo("Miyabi.ini", "TextureOverrideMiyabiLegsA", "ib = ResLegsIB\ndrawindexed = 100, 0, 0", "d8003df3", 0, null, "ResLegsIB", null);
        var borrowedBodyDraw = new IbDrawInfo("Miyabi.ini", "TextureOverrideMiyabiLegsA2",
            "ib = ResBodyIB\nvb0 = ResourceBodyVB\nvb1 = ResBodyTc\nvb2 = ResBodyBlend\nvb3 = ResourceBodyVB\ndrawindexed = 200, 0, 0",
            "d8003df3", 0, null, "ResBodyIB", null);

        var matches = new List<(IbDrawInfo Draw, ProjectBunny.Core.Models.CharacterPartProfile Part, ProjectBunny.Core.Models.PartDrawRange Range, VbGroupInfo? VbGroup)>
        {
            (legsDraw, legsPart, legsRange, legsVg),
            (borrowedBodyDraw, legsPart, legsRange, legsVg)
        };
        var tcMap = new Dictionary<string, (string Ini, string Res, string Body)>(StringComparer.OrdinalIgnoreCase)
        {
            ["303fb1b6"] = ("Miyabi.ini", "ResBodyTc", "vb1 = ResBodyTc")
        };

        Dx11ProfileMatcher.RedirectPureSo0BorrowedDrawsToProducerPart(matches, [legsVg, bodyVg], tcMap, skin);

        Assert.Equal("73147da4", matches[0].Part.Dx12IbHash);
        Assert.NotNull(matches[0].Draw.CrossPartBorrowedDraws);
        Assert.Single(matches[0].Draw.CrossPartBorrowedDraws!);
        var borrowed = matches[0].Draw.CrossPartBorrowedDraws![0];
        Assert.Equal("41ce04eb", borrowed.ProducerPart.Dx12IbHash);
        Assert.Equal(26925, borrowed.ProducerRange.IndexCount);
        Assert.DoesNotContain("vb0 =", borrowed.Draw.Body);
        Assert.DoesNotContain("vb3 =", borrowed.Draw.Body);
        Assert.Contains("drawindexed = 200, 0, 0", borrowed.Draw.Body);

        Assert.Equal("41ce04eb", matches[1].Part.Dx12IbHash);
        Assert.True(matches[1].Draw.IsSkipOnlyPreSkinProducer);
        Assert.Equal(26925, matches[1].Range.IndexCount);
        Assert.Equal("ResBodyPos", matches[1].VbGroup?.PositionResource);
        Assert.Equal("ResBodyTc", matches[1].VbGroup?.TexcoordResource);
    }

    [Fact]
    public void BuildFlatNormalMapDdsBytes_ProducesValid4x4Dxt1AndTransitiveSlotCheckWorks()
    {
        var dds = V3ScheduleEmitter.BuildFlatNormalMapDdsBytes();
        Assert.Equal(136, dds.Length);
        Assert.Equal("DDS ", System.Text.Encoding.ASCII.GetString(dds, 0, 4));
        Assert.Equal("DXT1", System.Text.Encoding.ASCII.GetString(dds, 84, 4));

        var callables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["CommandListBodyTex"] = "ps-t3 = ResDiff\nps-t4 = ResNorm"
        };
        Assert.True(V3ScheduleEmitter.HasTransitivePsSlotBinding("run = CommandListBodyTex", "ps-t4", callables, null));
        Assert.False(V3ScheduleEmitter.HasTransitivePsSlotBinding("ps-t3 = ResDiff", "ps-t4", callables, null));
    }

    [Fact]
    public void BuildEmptyGlowMapDdsBytes_ProducesValidPureBlack4x4Dxt1()
    {
        var dds = V3ScheduleEmitter.BuildEmptyGlowMapDdsBytes();
        Assert.Equal(136, dds.Length);
        Assert.Equal("DDS ", System.Text.Encoding.ASCII.GetString(dds, 0, 4));
        Assert.Equal("DXT1", System.Text.Encoding.ASCII.GetString(dds, 84, 4));
        Assert.Equal((ushort)0x0000, BitConverter.ToUInt16(dds, 128));
        Assert.Equal((ushort)0x0000, BitConverter.ToUInt16(dds, 130));
    }

    [Fact]
    public void TranslateDrawBody_MapsZzmiEmptyGlowMapAndFlatNormalMapBuiltins()
    {
        var body = string.Join("\n", [
            @"Resource\ZZMI\Diffuse = ref ResourceCustomDiff",
            @"Resource\ZZMI\NormalMap = ref Resource\ZZMI\FlatNormalMap",
            @"Resource\ZZMI\GlowMap = ref Resource\ZZMI\EmptyGlowMap",
            "drawindexed = auto"
        ]);
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ResourceCustomDiff" };

        var translated = V3ScheduleEmitter.TranslateDrawBody(
            body,
            slotMap: null,
            drawRemap: null,
            referencedResources: referenced,
            knownResourceNames: known,
            is3dDrawSection: true);

        Assert.Contains("ps-t3 = ResourceCustomDiff", translated);
        Assert.Contains("ps-t4 = Resource_PB_FlatNormalMap", translated);
        Assert.Contains("ps-t7 = Resource_PB_EmptyGlowMap", translated);
        Assert.Contains("Resource_PB_FlatNormalMap", referenced);
        Assert.Contains("Resource_PB_EmptyGlowMap", referenced);
    }

    [Fact]
    public void ProfileSkinAliases_ResolveCommunityAndEnglishNames()
    {
        var repoProfiles = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "profiles"));
        var lucyPath = Path.Combine(repoProfiles, "luciana-de-montefio.json");
        Assert.True(File.Exists(lucyPath), $"Expected profile at {lucyPath}");

        var profile = System.Text.Json.JsonSerializer.Deserialize<ProjectBunny.Core.Models.CharacterProfile>(
            File.ReadAllText(lucyPath),
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(profile);

        var defaultSkin = profile!.Skins.FirstOrDefault(s => s.SkinId == "default");
        Assert.NotNull(defaultSkin);
        Assert.Contains("铁腕淑女", defaultSkin!.Aliases);

        var swimsuit = profile.Skins.FirstOrDefault(s => s.SkinId == "公主假日");
        Assert.NotNull(swimsuit);
        Assert.Contains("公主假日", swimsuit!.Aliases);
        Assert.Contains("Swimsuit", swimsuit.Aliases);
        Assert.DoesNotContain("铁腕淑女", swimsuit.Aliases);
    }

    [Fact]
    public void TranslateDrawBody_DegradesTtLibTransparentDrawCallsSafelyWithoutLeakingNamespaceVars()
    {
        var body = string.Join("\n", [
            @"Resource\ZZMI\Diffuse = ref ResourceStockingDiff",
            @"$\TTL\alpha = 0.45",
            @"Resource\TTL\TransparencyTex = ref ResourceStockingMask",
            @"$\TTL\_1 = 12000",
            @"$\TTL\_2 = 600",
            @"$\TTL\_3 = 0",
            @"run = CommandList\TTL\Draw",
            @"if $sheer == 1",
            @"    $\TTL\use_auto_draw = 1",
            @"    run = CommandList\TTL\D",
            @"endif"
        ]);
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ResourceStockingDiff", "ResourceStockingMask" };
        var remap = new Dictionary<(int, int, int), (int, int, int)>
        {
            [(12000, 600, 0)] = (12000, 0, 150)
        };

        Assert.True(Dx11IniSyntax.HasTransitiveDrawCall(body, new Dictionary<string, string>()));
        var collected = Dx11IniSyntax.CollectDrawCalls(body, new Dictionary<string, string>());
        Assert.Contains((12000, 600, 0), collected);

        var translated = V3ScheduleEmitter.TranslateDrawBody(
            body,
            slotMap: null,
            drawRemap: remap,
            referencedResources: referenced,
            knownResourceNames: known,
            is3dDrawSection: true);

        Assert.Contains("ps-t3 = ResourceStockingDiff", translated);
        Assert.Contains("drawindexed = 12000, 0, 150", translated);
        Assert.Contains("drawindexed = auto", translated);
        Assert.DoesNotContain(@"$\TTL\", translated, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"Resource\TTL\", translated, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"CommandList\TTL\", translated, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TranslateDrawBody_RoutesTtLibDrawsToSharedPbCoreLitePipeline()
    {
        var body = string.Join("\n", [
            @"Resource\ZZMI\Diffuse = ref ResourceStockingDiff",
            @"$\TTL\alpha = 0.45 ; sheer",
            @"Resource\TTL\TransparencyTex = ref ResourceStockingMask",
            @"$\TTL\_1 = 12000",
            @"$\TTL\_2 = 600",
            @"$\TTL\_3 = 0",
            @"run = CommandList\TTL\Draw",
            @"if $sheer == 1",
            @"    $\TTL\alpha = $sheer_alpha",
            @"    $\TTL\use_auto_draw = 1",
            @"    run = CommandList\TTL\D",
            @"endif"
        ]);
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ResourceStockingDiff", "ResourceStockingMask" };
        var remap = new Dictionary<(int, int, int), (int, int, int)>
        {
            [(12000, 600, 0)] = (12000, 0, 150)
        };

        var translated = V3ScheduleEmitter.TranslateDrawBody(
            body,
            slotMap: null,
            drawRemap: remap,
            referencedResources: referenced,
            knownResourceNames: known,
            is3dDrawSection: true,
            useSharedCoreFallbackResources: true);

        Assert.Contains(@"Resource\PB\Diffuse = ref ResourceStockingDiff", translated);
        Assert.Contains(@"run = CommandList\PB\SetTextures", translated);
        Assert.Contains(@"$\PB\ttl_alpha = 0.45", translated);
        Assert.Contains(@"$\PB\ttl_alpha = $sheer_alpha", translated);
        Assert.Contains(@"$\PB\ttl_count = 12000", translated);
        Assert.Contains(@"$\PB\ttl_start = 0", translated);
        Assert.Contains(@"$\PB\ttl_base = 150", translated);
        Assert.Contains(@"$\PB\ttl_auto = 0", translated);
        Assert.Contains(@"$\PB\ttl_auto = 1", translated);
        Assert.Contains(@"run = CommandList\PB\TTLDraw", translated);
        Assert.DoesNotContain(@"$\TTL\", translated, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"CommandList\TTL\", translated, StringComparison.OrdinalIgnoreCase);
        Assert.True(Dx11IniSyntax.HasTransitiveDrawCall(translated, new Dictionary<string, string>()));

        var fullIni = string.Join("\r\n", [
            "[Constants]",
            "global $sheer = 1",
            "global $sheer_alpha = 0.35",
            "[ResourceStockingDiff]",
            "filename = diff.dds",
            "[ResourceBodyIB]",
            "filename = body.ib",
            "[TextureOverrideBody]",
            "hash = 11223344",
            "handling = skip",
            "ib = ResourceBodyIB",
            translated
        ]);
        var validation = PortIniValidator.Validate(fullIni, strictVariables: true);
        Assert.DoesNotContain(validation, f => f.Severity.Equals("error", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SharedCoreResources_MountsPbCoreWithoutCreatingManualModCard()
    {
        var tempGame = Path.Combine(Path.GetTempPath(), "pbmm-core-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempGame);
        try
        {
            File.WriteAllText(Path.Combine(tempGame, GameLauncherService.GameExeName), "stub");
            File.WriteAllText(Path.Combine(tempGame, "d3d12.dll"), "stub");
            File.WriteAllText(
                Path.Combine(tempGame, "d3dx.ini"),
                "[System]\r\nreserve_direct_draw_slots = 1\r\n[DX12Gates]\r\ndescriptor_native_palette_views = 1\r\n[Include]\r\n");

            Dx12ModService.EnsureSharedCoreResources(tempGame, mountInD3dxIni: true);

            var coreIni = Path.Combine(tempGame, Dx12ModService.CoreIniRelativePath);
            var flatDds = Path.Combine(tempGame, Dx12ModService.StoreFolder, Dx12ModService.CoreFolderName, "FlatNormalMap.dds");
            var glowDds = Path.Combine(tempGame, Dx12ModService.StoreFolder, Dx12ModService.CoreFolderName, "EmptyGlowMap.dds");
            Assert.True(File.Exists(coreIni));
            Assert.Equal(136, new FileInfo(flatDds).Length);
            Assert.Equal(136, new FileInfo(glowDds).Length);

            var coreText = File.ReadAllText(coreIni);
            Assert.Contains("namespace = PB", coreText);
            Assert.Contains("global $ttl_mask_channel = 0", coreText);
            Assert.Contains("[ResourceFlatNormalMap]", coreText);
            Assert.Contains("[ResourceEmptyGlowMap]", coreText);
            Assert.Contains("[CustomShaderTTLBlend]", coreText);
            Assert.Contains("[CustomShaderTTLCaptureColor]", coreText);
            Assert.Contains("[CustomShaderTTLComposite]", coreText);
            Assert.Contains("[CustomShaderTTLDepthMid]", coreText);
            Assert.Contains("defer = end_render_pass", coreText);
            Assert.Contains("alpha[0] = add zero one", coreText);
            Assert.Contains("write_mask[1] = 0", coreText);
            Assert.Contains("[ResourceCurrentDiffuse]", coreText);
            Assert.Contains("blend[0] = add blend_factor inv_blend_factor", coreText);
            Assert.Contains("blend_factor[0] = $ttl_alpha", coreText);
            Assert.Contains("[CommandListTTLDraw]", coreText);

            var maskShaderA = File.ReadAllText(Path.Combine(tempGame, Dx12ModService.StoreFolder, Dx12ModService.CoreFolderName, "shaders", "pb_ttl_mask_a.hlsl"));
            Assert.Contains("float4 main(float4 uv0 : TEXCOORD0) : SV_Target0", maskShaderA);
            Assert.DoesNotContain("SV_POSITION", maskShaderA);

            var mainText = File.ReadAllText(Path.Combine(tempGame, "d3dx.ini"));
            Assert.Contains(Dx12ModService.CoreIniRelativePath, mainText, StringComparison.OrdinalIgnoreCase);

            var svc = new Dx12ModService(characterCatalogPath: Path.Combine(tempGame, "no-cat.json"));
            Assert.Empty(svc.ListMods(tempGame));
            var health = svc.InspectHealth(tempGame);
            Assert.Equal(0, health.ActiveModCount);
        }
        finally
        {
            try { Directory.Delete(tempGame, recursive: true); } catch { }
        }
    }

    [Fact]
    public void TranslateDrawBody_MapsZzmiBuiltinResourcesToSharedCoreNamespaceAndPassesValidator()
    {
        var body = string.Join("\n", [
            @"Resource\ZZMI\NormalMap = ref Resource\ZZMI\FlatNormalMap",
            @"Resource\ZZMI\GlowMap = ref Resource\ZZMI\EmptyGlowMap"
        ]);
        var sharedRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sharedOut = V3ScheduleEmitter.TranslateDrawBody(
            body,
            slotMap: null,
            drawRemap: null,
            referencedResources: sharedRefs,
            knownResourceNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            is3dDrawSection: true,
            useSharedCoreFallbackResources: true);

        Assert.Contains(@"Resource\PB\NormalMap = ref Resource\PB\FlatNormalMap", sharedOut);
        Assert.Contains(@"Resource\PB\GlowMap = ref Resource\PB\EmptyGlowMap", sharedOut);
        Assert.Contains(@"run = CommandList\PB\SetTextures", sharedOut);

        var localRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var localOut = V3ScheduleEmitter.TranslateDrawBody(
            body,
            slotMap: null,
            drawRemap: null,
            referencedResources: localRefs,
            knownResourceNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            is3dDrawSection: true,
            useSharedCoreFallbackResources: false);

        Assert.Contains("ps-t4 = Resource_PB_FlatNormalMap", localOut);
        Assert.Contains("ps-t7 = Resource_PB_EmptyGlowMap", localOut);

        var tempIni = Path.Combine(Path.GetTempPath(), "pbmm-core-val-" + Guid.NewGuid().ToString("N") + ".ini");
        try
        {
            File.WriteAllText(tempIni, "[TextureOverrideTest]\nhash = deadbeef\n" + sharedOut);
            var findings = PortIniValidator.Validate(tempIni);
            Assert.DoesNotContain(findings, f => f.Code == "v3-dangling-resource-ref");
            Assert.DoesNotContain(findings, f => f.Code == "v3-dangling-run-target");
        }
        finally
        {
            try { File.Delete(tempIni); } catch { }
        }
    }

    [Fact]
    public void AttachSiblingTextures_MultiMaterialIb_DoesNotBlindlyCopyFirstSubpartDiffuseButPropagatesUniqueNormalMap()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "pbmm-matgrp-fe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            const string ini = """
                [TextureOverrideYixuanBodyA]
                hash = aabbccdd
                match_first_index = 0
                ib = ResourceBodyAIB
                run = CommandListSkinTexture

                [TextureOverrideYixuanBodyB]
                hash = aabbccdd
                match_first_index = 1000
                ib = ResourceBodyBIB
                run = CommandListSkinTexture

                [TextureOverrideYixuanBodyC]
                hash = aabbccdd
                match_first_index = 2000
                ib = ResourceBodyCIB
                run = CommandListSkinTexture

                [TextureOverrideYixuanBodyADiffuse]
                hash = 11111111
                this = ResourceBodyADiff

                [TextureOverrideYixuanBodyBDiffuse]
                hash = 22222222
                this = ResourceBodyBDiff

                [TextureOverrideYixuanBodyANormalMap]
                hash = 33333333
                this = ResourceBodyNorm

                [ResourceBodyAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = BodyA.ib

                [ResourceBodyBIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = BodyB.ib

                [ResourceBodyCIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = BodyC.ib

                [ResourceBodyADiff]
                filename = BodyADiff.dds

                [ResourceBodyBDiff]
                filename = BodyBDiff.dds

                [ResourceBodyNorm]
                filename = BodyNorm.dds
                """;
            File.WriteAllText(Path.Combine(tmpDir, "mod.ini"), ini, new System.Text.UTF8Encoding(false));

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: true);
            var fe = Dx11ModFrontend.Parse(vfs);

            var drawA = Assert.Single(fe.IbDraws, d => d.SectionName == "TextureOverrideYixuanBodyA");
            var drawB = Assert.Single(fe.IbDraws, d => d.SectionName == "TextureOverrideYixuanBodyB");
            var drawC = Assert.Single(fe.IbDraws, d => d.SectionName == "TextureOverrideYixuanBodyC");

            Assert.Contains(drawA.SiblingTextures!, t => t.SlotKind == "Diffuse" && t.RawBody.Contains("ResourceBodyADiff"));
            Assert.Contains(drawA.SiblingTextures!, t => t.SlotKind == "NormalMap" && t.RawBody.Contains("ResourceBodyNorm"));

            Assert.Contains(drawB.SiblingTextures!, t => t.SlotKind == "Diffuse" && t.RawBody.Contains("ResourceBodyBDiff"));
            Assert.Contains(drawB.SiblingTextures!, t => t.SlotKind == "NormalMap" && t.RawBody.Contains("ResourceBodyNorm"));

            // BodyC must inherit the single unambiguous NormalMap, but must NOT blindly copy BodyA's Diffuse.
            Assert.Contains(drawC.SiblingTextures!, t => t.SlotKind == "NormalMap" && t.RawBody.Contains("ResourceBodyNorm"));
            Assert.DoesNotContain(drawC.SiblingTextures!, t => t.SlotKind == "Diffuse");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ProfileMatcher_MaterialGroup_DeterministicallyInheritsSharedMaterialToUnannotatedSubpart()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "pbmm-matgrp-pm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            const string ini = """
                [TextureOverrideYixuanBodyA]
                hash = aabbccdd
                match_first_index = 0
                ib = ResourceBodyAIB
                run = CommandListSkinTexture

                [TextureOverrideYixuanBodyB]
                hash = aabbccdd
                match_first_index = 1000
                ib = ResourceBodyBIB
                run = CommandListSkinTexture

                [TextureOverrideYixuanBodyC]
                hash = aabbccdd
                match_first_index = 2000
                ib = ResourceBodyCIB
                run = CommandListSkinTexture

                [TextureOverrideYixuanBodyADiffuse]
                hash = 11111111
                this = ResourceBodyADiff

                [TextureOverrideYixuanBodyBDiffuse]
                hash = 22222222
                this = ResourceBodyBDiff

                [TextureOverrideYixuanBodyANormalMap]
                hash = 33333333
                this = ResourceBodyNorm

                [ResourceBodyAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = BodyA.ib

                [ResourceBodyBIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = BodyB.ib

                [ResourceBodyCIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = BodyC.ib

                [ResourceBodyADiff]
                filename = BodyADiff.dds

                [ResourceBodyBDiff]
                filename = BodyBDiff.dds

                [ResourceBodyNorm]
                filename = BodyNorm.dds
                """;
            File.WriteAllText(Path.Combine(tmpDir, "mod.ini"), ini, new System.Text.UTF8Encoding(false));

            var bodyPart = new ProjectBunny.Core.Models.CharacterPartProfile(
                "Body",
                "身体",
                "deadbeef",
                [
                    new ProjectBunny.Core.Models.PartDrawRange("BodyA", 0, 1000, MaterialGroup: "BodyA"),
                    new ProjectBunny.Core.Models.PartDrawRange("BodyB", 1000, 1000, MaterialGroup: "BodyB"),
                    new ProjectBunny.Core.Models.PartDrawRange("BodyC", 2000, 500, MaterialGroup: "BodyB")
                ],
                KnownDx11Hashes: ["aabbccdd"]);
            var skin = new ProjectBunny.Core.Models.CharacterSkinProfile(
                "ink_shadow", "墨形影踪", [], "3.4.0", [bodyPart]);
            var profile = new ProjectBunny.Core.Models.CharacterProfile("yixuan", "仪玄", [], [skin]);

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: true);
            var fe = Dx11ModFrontend.Parse(vfs);
            var matched = Dx11ProfileMatcher.Match(vfs, fe, tmpDir, [profile], "yixuan", "ink_shadow");

            var matchC = Assert.Single(matched.MatchedDraws, m => m.Range.SubpartName == "BodyC");
            Assert.Contains(matchC.Draw.SiblingTextures!, t => t.SlotKind == "Diffuse" && t.RawBody.Contains("ResourceBodyBDiff"));
            Assert.DoesNotContain(matchC.Draw.SiblingTextures!, t => t.SlotKind == "Diffuse" && t.RawBody.Contains("ResourceBodyADiff"));
            Assert.Contains(matchC.Draw.SiblingTextures!, t => t.SlotKind == "NormalMap" && t.RawBody.Contains("ResourceBodyNorm"));

            // Also verify the unannotated safety net: without MaterialGroup, KnownDx11TextureHashes containing both
            // BodyA (11111111) and BodyB (22222222) must NOT blindly attach BodyADiffuse onto BodyC.
            var unannotatedBody = new ProjectBunny.Core.Models.CharacterPartProfile(
                "Body",
                "身体",
                "deadbeef",
                [
                    new ProjectBunny.Core.Models.PartDrawRange("BodyA", 0, 1000),
                    new ProjectBunny.Core.Models.PartDrawRange("BodyB", 1000, 1000),
                    new ProjectBunny.Core.Models.PartDrawRange("BodyC", 2000, 500)
                ],
                KnownDx11Hashes: ["aabbccdd"],
                KnownDx11TextureHashes: new Dictionary<string, List<string>>
                {
                    ["ps-t3"] = ["11111111", "22222222"],
                    ["ps-t4"] = ["33333333"]
                });
            var unannotatedProfile = new ProjectBunny.Core.Models.CharacterProfile(
                "yixuan", "仪玄", [],
                [new ProjectBunny.Core.Models.CharacterSkinProfile("ink_shadow", "墨形影踪", [], "3.4.0", [unannotatedBody])]);

            var fe2 = Dx11ModFrontend.Parse(vfs);
            var matched2 = Dx11ProfileMatcher.Match(vfs, fe2, tmpDir, [unannotatedProfile], "yixuan", "ink_shadow");
            var matchC2 = Assert.Single(matched2.MatchedDraws, m => m.Range.SubpartName == "BodyC");
            Assert.DoesNotContain(matchC2.Draw.SiblingTextures!, t =>
                (t.SlotKind == "Diffuse" || t.SlotKind == "ps-t3") && t.RawBody.Contains("ResourceBodyADiff"));
            Assert.Contains(matchC2.Draw.SiblingTextures!, t =>
                (t.SlotKind == "NormalMap" || t.SlotKind == "ps-t4") && t.RawBody.Contains("ResourceBodyNorm"));
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void TranslateDrawBody_TtlMaskNormalizationAndCarryOver_MatchesZzmiTtlibSemantics()
    {
        var body = string.Join("\n", [
            @"Resource\TTL\TransparencyTex = Resource_TTLMap_Veil",
            @"$\TTL\mask_channel = 3",
            @"$\TTL\mask_invert = 1",
            @"$\TTL\alpha = 1.0",
            @"$\TTL\v = 1.5",
            @"$\TTL\mask_discard_threshold = 0.98",
            @"$\TTL\enabled = 1",
            @"$\TTL\_1 = 1200",
            @"$\TTL\_2 = 0",
            @"$\TTL\_3 = 0",
            @"run = CommandList\TTL\Draw",
            @"Resource\TTL\TransparencyTex = Resource_TTLMap_Veil",
            @"$\TTL\mask_channel = -1",
            @"$\TTL\_1 = 600",
            @"$\TTL\_2 = 1200",
            @"$\TTL\_3 = 0",
            @"run = CommandList\TTL\Draw"
        ]);
        var refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var translated = V3ScheduleEmitter.TranslateDrawBody(
            body,
            slotMap: null,
            drawRemap: null,
            referencedResources: refs,
            knownResourceNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Resource_TTLMap_Veil" },
            is3dDrawSection: true,
            useSharedCoreFallbackResources: true);

        Assert.Contains("Resource_TTLMap_Veil", refs);
        Assert.Contains(@"Resource\PB\TTLMaskTex = ref Resource_TTLMap_Veil", translated);
        Assert.Contains(@"$\PB\ttl_threshold = 0.98", translated);
        Assert.Contains(@"$\PB\ttl_enabled = 1", translated);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(translated, System.Text.RegularExpressions.Regex.Escape(@"$\PB\ttl_mask_channel = 3")).Count);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Escape(@"$\PB\ttl_mask_invert = 1") is var p ? System.Text.RegularExpressions.Regex.Matches(translated, p).Count : 0);
    }

    [Fact]
    public void V3ScheduleEmitter_RoutesRabbitFxNewAndLegacySlotsAndEmitsSharedCoreShaders()
    {
        var body = string.Join("\n", [
            @"Resource\ZZMI\Diffuse = ref ResourceClothDiff",
            @"run = CommandList\ZZMI\SetTextures",
            @"Resource\RabbitFX\FXMap = ref ResourceLaceMask",
            @"Resource\RabbitFX\Glowmap = ref ResourceSwordGlow",
            @"$\RabbitFX\brightness = 2.5",
            @"$\RabbitFX\interpolate = 1",
            @"$\RabbitFX\H = -90",
            @"$\RabbitFX\S = 20",
            @"$\RabbitFX\V = 50",
            @"run = CommandList\RabbitFX\Run",
            @"drawindexed = 1200, 0, 0",
            @"ps-t17 = ResourceLegacyGlow",
            @"ps-t18 = ResourceLegacyMask",
            @"run = CommandList\RabbitFX\Run",
            @"drawindexed = auto"
        ]);
        var refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var translated = V3ScheduleEmitter.TranslateDrawBody(
            body,
            slotMap: null,
            drawRemap: null,
            referencedResources: refs,
            knownResourceNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "ResourceClothDiff", "ResourceLaceMask", "ResourceSwordGlow", "ResourceLegacyGlow", "ResourceLegacyMask"
            },
            is3dDrawSection: true,
            useSharedCoreFallbackResources: true,
            enableRabbitFxRouting: true);

        Assert.Contains("ResourceLaceMask", refs);
        Assert.Contains("ResourceSwordGlow", refs);
        Assert.Contains("ResourceLegacyGlow", refs);
        Assert.Contains("ResourceLegacyMask", refs);
        Assert.Contains(@"Resource\PB\RFXPendingMask = ref ResourceLaceMask", translated);
        Assert.Contains(@"Resource\PB\RFXPendingGlow = ref ResourceSwordGlow", translated);
        Assert.Contains(@"Resource\PB\RFXPendingGlow = ref ResourceLegacyGlow", translated);
        Assert.Contains(@"Resource\PB\RFXPendingMask = ref ResourceLegacyMask", translated);
        Assert.Contains(@"$\PB\rfx_pending_brightness = 2.5", translated);
        Assert.Contains(@"$\PB\rfx_pending_interpolate = 1", translated);
        Assert.Contains(@"$\PB\rfx_pending_h = -90", translated);
        Assert.Contains(@"$\PB\rfx_pending_s = 20", translated);
        Assert.Contains(@"$\PB\rfx_pending_v = 50", translated);
        Assert.Contains(@"run = CommandList\PB\RFXRun", translated);
        Assert.Contains(@"run = CommandList\PB\RFXDraw", translated);
        Assert.DoesNotContain("RabbitFX", translated);

        var tempGameDir = Path.Combine(Path.GetTempPath(), "pb-rfx-core-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempGameDir);
        try
        {
            Dx12ModService.EnsureSharedCoreResources(tempGameDir, mountInD3dxIni: false);
            var coreDir = Path.Combine(tempGameDir, Dx12ModService.StoreFolder, Dx12ModService.CoreFolderName);
            var coreText = File.ReadAllText(Path.Combine(coreDir, "pb_core.ini"));
            Assert.Contains("[CommandListRFXRun]", coreText);
            Assert.Contains("[CommandListRFXDraw]", coreText);
            Assert.Contains("[CommandListRFXReset]", coreText);
            Assert.Contains("[CustomShaderRFXCutoutDepth]", coreText);
            Assert.Contains("[CustomShaderRFXGlowComposite]", coreText);
            Assert.True(File.Exists(Path.Combine(coreDir, "shaders", "pb_rfx_cutout_depth.hlsl")));
            Assert.True(File.Exists(Path.Combine(coreDir, "shaders", "pb_rfx_glow_capture.hlsl")));
            Assert.True(File.Exists(Path.Combine(coreDir, "shaders", "pb_rfx_glow_composite_ps.hlsl")));
        }
        finally
        {
            Directory.Delete(tempGameDir, recursive: true);
        }
    }

    [Fact]
    public void TranslateDrawBody_FlushesPendingPbSlotsBeforeDrawingCommandList()
    {
        var body = string.Join("\r\n",
        [
            "ib = Resource_Body_Head",
            "ps-t4 = Resource_Body_NormalMap",
            "run = CommandList_IB_Body_Head"
        ]);
        var refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var translated = V3ScheduleEmitter.TranslateDrawBody(
            body,
            slotMap: null,
            drawRemap: null,
            referencedResources: refs,
            knownResourceNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Resource_Body_NormalMap" },
            is3dDrawSection: true,
            useSharedCoreFallbackResources: true,
            drawingCmdLists: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CommandList_IB_Body_Head" },
            initialHasPendingPbSlots: true);

        var setTexIdx = translated.IndexOf(@"run = CommandList\PB\SetTextures", StringComparison.OrdinalIgnoreCase);
        var drawCmdIdx = translated.IndexOf("run = CommandList_IB_Body_Head", StringComparison.OrdinalIgnoreCase);
        Assert.True(setTexIdx >= 0, "Expected CommandList\\PB\\SetTextures to be emitted.");
        Assert.True(drawCmdIdx > setTexIdx, $"Expected SetTextures before CommandList_IB_Body_Head, got:\n{translated}");
        Assert.Equal(setTexIdx, translated.LastIndexOf(@"run = CommandList\PB\SetTextures", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void OptimizeTranslatedDrawBody_MergesContiguousDrawsAndIdenticalSideEffectFreeIfBlocks()
    {
        var body = string.Join("\r\n",
        [
            "if $coat == 99",
            "    ; stripped comments only",
            "endif",
            "if $skirt == 1",
            "    drawindexed = 600, 0, 0",
            "endif",
            "if $skirt == 1",
            "    drawindexed = 300, 600, 0",
            "endif",
            @"$\PB\rfx_count = 1200",
            @"$\PB\rfx_start = 900",
            @"$\PB\rfx_base = 0",
            @"$\PB\rfx_auto = 0",
            @"run = CommandList\PB\RFXDraw",
            @"$\PB\rfx_count = 300",
            @"$\PB\rfx_start = 2100",
            @"run = CommandList\PB\RFXDraw"
        ]);

        var optimized = V3ScheduleEmitter.OptimizeTranslatedDrawBody(body);
        Assert.DoesNotContain("$coat == 99", optimized, StringComparison.OrdinalIgnoreCase);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(optimized, @"if \$skirt == 1", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
        Assert.Contains("drawindexed = 900, 0, 0", optimized);
        Assert.DoesNotContain("drawindexed = 600", optimized);
        Assert.Contains(@"$\PB\rfx_count = 1500", optimized);
        Assert.Contains(@"$\PB\rfx_start = 900", optimized);
        Assert.DoesNotContain(@"$\PB\rfx_base = 0", optimized);
        Assert.DoesNotContain(@"$\PB\rfx_auto = 0", optimized);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(optimized, @"run = CommandList\\PB\\RFXDraw", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
    }

    [Fact]
    public void OptimizeTranslatedDrawBody_PreservesMutatingIfBlocksAndDisjointDraws()
    {
        var body = string.Join("\r\n",
        [
            "if $mode == 1",
            "    $mode = 2",
            "    drawindexed = 300, 0, 0",
            "endif",
            "if $mode == 1",
            "    drawindexed = 300, 300, 0",
            "endif",
            "drawindexed = 300, 900, 0",
            "drawindexed = 300, 1500, 0"
        ]);

        var optimized = V3ScheduleEmitter.OptimizeTranslatedDrawBody(body);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(optimized, @"if \$mode == 1", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Count);
        Assert.Contains("drawindexed = 300, 900, 0", optimized);
        Assert.Contains("drawindexed = 300, 1500, 0", optimized);
    }

    [Fact]
    public void EnforceCharacterActiveKeyGating_ReplacesDeadPositiveActiveConditionsWithPbActive()
    {
        const string ini = """
            [Constants]
            global $active = 0
            global persist $Body = 0

            [Present]
            post $active = 0

            [KeySwapEars]
            condition = $active == 1
            key = 0
            type = cycle
            $Body = 0,1

            [KeySwapWithSubCond]
            condition = $active == 1 && $menu == 0
            key = 8
            type = cycle
            $Body = 0,1

            [KeyBareActive]
            condition = $active
            key = 9
            type = cycle
            $Body = 0,1

            [CommandList_PreSkin_Body]
            run = CustomShader_Body_Skin

            [TextureOverride_Body_BodyA_1Draw]
            hash = 484dc6ff
            handling = skip
            drawindexed = 100, 0, 0
            """;

        var gated = V3ScheduleEmitter.EnforceCharacterActiveKeyGating(ini).Replace("\r\n", "\n");
        Assert.Contains("[KeySwapEars]\ncondition = $pb_active > 0\nkey = 0", gated);
        Assert.Contains("[KeySwapWithSubCond]\ncondition = $pb_active > 0 && $menu == 0\nkey = 8", gated);
        Assert.Contains("[KeyBareActive]\ncondition = $pb_active > 0\nkey = 9", gated);
        Assert.DoesNotContain("$pb_active > 0 && $active", gated);
    }

    [Fact]
    public void TranslateDrawBody_ReEmitsPersistentTtlMaskAcrossMultipleDrawsAndHelpers()
    {
        var body = string.Join("\n", [
            @"Resource\TTL\TransparencyTex = ResourceBodyDiff",
            @"if $Ears == 0",
            @"    run = CustomShaderTtlSelf",
            @"endif",
            @"if $Body == 0",
            @"    run = CustomShaderTtlSkirt",
            @"    run = CustomShaderTtlStockings",
            @"endif",
            @"$\TTL\mask_channel = 3",
            @"$\TTL\mask_invert = 1",
            @"$\TTL\_1 = 600",
            @"$\TTL\_2 = 0",
            @"$\TTL\_3 = 0",
            @"run = CommandList\TTL\Draw",
            @"$\TTL\mask_channel = 3",
            @"$\TTL\mask_invert = 1",
            @"$\TTL\_1 = 300",
            @"$\TTL\_2 = 600",
            @"$\TTL\_3 = 0",
            @"run = CommandList\TTL\Draw"
        ]);
        var refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var translated = V3ScheduleEmitter.TranslateDrawBody(
            body,
            slotMap: null,
            drawRemap: null,
            referencedResources: refs,
            knownResourceNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ResourceBodyDiff" },
            is3dDrawSection: true,
            useSharedCoreFallbackResources: true,
            ttlDrawingHelpers: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "CustomShaderTtlSelf", "CustomShaderTtlSkirt", "CustomShaderTtlStockings"
            },
            ttlNeedsCallerMaskHelpers: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "CustomShaderTtlSkirt", "CustomShaderTtlStockings"
            }).Replace("\r\n", "\n");

        Assert.Contains("Resource\\PB\\TTLMaskTex = ref ResourceBodyDiff\n    $\\PB\\ttl_has_mask = 1\n    run = CustomShaderTtlSkirt", translated);
        Assert.Contains("Resource\\PB\\TTLMaskTex = ref ResourceBodyDiff\n    $\\PB\\ttl_has_mask = 1\n    run = CustomShaderTtlStockings", translated);
        // Initial assignment + Skirt + Stockings + 2 direct TTL draws = 5 mask bindings
        Assert.Equal(5, System.Text.RegularExpressions.Regex.Matches(translated, System.Text.RegularExpressions.Regex.Escape(@"Resource\PB\TTLMaskTex = ref ResourceBodyDiff")).Count);
    }

    [Fact]
    public void TranslateDrawBody_PromotesOrphanedTopLevelElifAndDropsMalformedDrawAndSeparators()
    {
        var body = string.Join("\n", [
            "Hands-------------------------------------------------------------------------------------",
            " elif $DecorHand == 0",
            "drawindexed = 300, 0, 0",
            " elif $DecorHand == 1",
            "drawindexed = 600, 300, 0",
            "endif",
            "drawindexed = , , 0"
        ]);
        var refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var translated = V3ScheduleEmitter.TranslateDrawBody(
            body,
            slotMap: null,
            drawRemap: null,
            referencedResources: refs,
            is3dDrawSection: true,
            useSharedCoreFallbackResources: true);
        var sanitized = Dx11IniSyntax.SanitizeUnbalancedControlFlow(translated).Replace("\r\n", "\n");

        Assert.Contains("if $DecorHand == 0", sanitized);
        Assert.Contains("elif $DecorHand == 1", sanitized);
        Assert.Contains("endif", sanitized);
        Assert.DoesNotContain("Hands---", sanitized);
        Assert.DoesNotContain("drawindexed = , , 0", sanitized);
    }

    [Fact]
    public void TranslateDrawBody_PreservesDeclaredAuxiliaryPsSlots8To15WithWidthGuardAndDropsHighFxSlots()
    {
        var body = string.Join("\n", [
            "if $hb == 0",
            "    ps-t9 = ResourceGlowMap",
            "elif $hb == 1",
            "    ps-t13 = ResourceGlowMap",
            "endif",
            "ps-t11 = ResourceNullTexture",
            "ps-t10 = ResourceUndeclaredExtra",
            "ps-t19 = ResourceGlowMap"
        ]);
        var refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var translated = V3ScheduleEmitter.TranslateDrawBody(
            body,
            slotMap: null,
            drawRemap: null,
            referencedResources: refs,
            knownResourceNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "ResourceGlowMap",
                "ResourceNullTexture"
            },
            is3dDrawSection: true,
            useSharedCoreFallbackResources: true).Replace("\r\n", "\n");

        Assert.Contains("if ps != 2 && ps-t9->width > 0\n        ps-t9 = ResourceGlowMap\n    endif", translated);
        Assert.Contains("if ps != 2 && ps-t13->width > 0\n        ps-t13 = ResourceGlowMap\n    endif", translated);
        Assert.Contains("if ps != 2 && ps-t11->width > 0\n    ps-t11 = ResourceNullTexture\nendif", translated);
        Assert.DoesNotContain("ps-t10 =", translated);
        Assert.DoesNotContain("ps-t19 =", translated);
        Assert.Contains("ResourceGlowMap", refs);
        Assert.Contains("ResourceNullTexture", refs);
    }

    [Fact]
    public void DebouncePresentFrameLatches_AddsGraceWindowForPulseLatchesWithoutTouchingKeyOrPersistVars()
    {
        var presentLines = new List<string>
        {
            "post $active = 0",
            "$hb = $attack",
            "$attack = 0",
            "$hb_geo = $attack_geo",
            "$hb_other = $persist_flag",
            "$attack_geo = 0",
            "$persist_flag = 0",
            "$key_mirror = $key_var",
            "$key_var = 0"
        };
        var keyWritten = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "$key_var" };
        var persistVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "$persist_flag", "$hb", "$hb_geo" };
        var extraConstants = new List<string>();
        var seenGlobals = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "$hb", "$attack", "$hb_geo", "$attack_geo" };

        var debounced = V3ScheduleEmitter.DebouncePresentFrameLatches(
            presentLines,
            keyWritten,
            persistVars,
            extraConstants,
            seenGlobals,
            graceFrames: 8);
        var joined = string.Join("\n", debounced);

        Assert.Contains("global $__pb_latch_hb = 0", extraConstants);
        Assert.Contains("global $__pb_latch_hb_geo = 0", extraConstants);
        Assert.Equal(2, extraConstants.Count);
        Assert.Contains("if $attack != 0\n    $hb = $attack\n    $__pb_latch_hb = 8\nelif $__pb_latch_hb > 0\n    $__pb_latch_hb = $__pb_latch_hb - 1\nelse\n    $hb = 0\nendif", joined);
        Assert.Contains("if $attack_geo != 0\n    $hb_geo = $attack_geo\n    $__pb_latch_hb_geo = 8", joined);
        Assert.Contains("$hb_other = $persist_flag", joined);
        Assert.Contains("$key_mirror = $key_var", joined);
        Assert.Contains("$attack = 0", joined);
        Assert.Contains("$attack_geo = 0", joined);
    }

    [Fact]
    public void SanitizeCallerBlendCustomShader_StripsSrcAlphaBlendAndPreservesBlendFactor()
    {
        var unsafeBody = string.Join("\n", [
            "blend = ADD SRC_ALPHA INV_SRC_ALPHA",
            "alpha[0] = ADD SRC_ALPHA INV_SRC_ALPHA",
            "if $Body == 0",
            "    drawindexed = 3432, 156567, 0",
            "endif"
        ]);
        var sanitizedUnsafe = V3ScheduleEmitter.SanitizeCallerBlendCustomShader(unsafeBody).Replace("\r\n", "\n");
        Assert.Contains("; [PB] stripped unsafe caller-PSO SRC_ALPHA blend", sanitizedUnsafe);
        Assert.DoesNotContain("\nblend = ADD SRC_ALPHA", "\n" + sanitizedUnsafe);
        Assert.DoesNotContain("\nalpha[0] = ADD SRC_ALPHA", "\n" + sanitizedUnsafe);
        Assert.Contains("drawindexed = 3432, 156567, 0", sanitizedUnsafe);

        var safeBlendFactorBody = string.Join("\n", [
            "blend = ADD BLEND_FACTOR INV_BLEND_FACTOR",
            "blend_factor[0] = 0.65",
            "blend_factor[1] = 0.65",
            "blend_factor[2] = 0.65",
            "blend_factor[3] = 1",
            "drawindexed = 1200, 0, 0"
        ]);
        var sanitizedSafe = V3ScheduleEmitter.SanitizeCallerBlendCustomShader(safeBlendFactorBody);
        Assert.Contains("scope = caller", sanitizedSafe);
        Assert.Contains("blend[0] = ADD BLEND_FACTOR INV_BLEND_FACTOR", sanitizedSafe);
        Assert.Contains("alpha[0] = ADD BLEND_FACTOR INV_BLEND_FACTOR", sanitizedSafe);
        Assert.Contains("blend[1] = disable", sanitizedSafe);
        Assert.Contains("blend[2] = disable", sanitizedSafe);
        Assert.Contains("blend[3] = disable", sanitizedSafe);
        Assert.Contains("blend_factor[0] = 0.65", sanitizedSafe);
        Assert.Contains("drawindexed = 1200, 0, 0", sanitizedSafe);
    }
}
