using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Emit;
using ProjectBunny.Core.Services.ConverterV4.Graph;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class V4Phase3DrawLoweringAndControlFlowTests
{
    private static IReadOnlyList<IniStmtNode> ParseBody(string body, string sectionName = "TextureOverrideBody")
    {
        var doc = IniParser.Parse($"[{sectionName}]\n{body}\n", "test.ini");
        return Assert.Single(doc.Sections).Statements;
    }

    private static DrawLoweringContext MakeCtx(
        DrawLoweringMode mode = DrawLoweringMode.Draw3D,
        bool useSharedCore = true,
        bool enableRfx = false,
        bool isTopLevel = true,
        bool useFaceOutline = false,
        Dictionary<string, string>? slotMap = null,
        Dictionary<string, string>? ibRename = null,
        Dictionary<string, string>? vb0Rename = null,
        Dictionary<string, string>? vb1Rename = null,
        HashSet<string>? knownResources = null,
        HashSet<string>? copyBlocked = null,
        HashSet<string>? uiSavedSlots = null,
        HashSet<string>? preservedCbPatch = null,
        HashSet<string>? pbSlotSetters = null,
        HashSet<string>? drawingCmdLists = null,
        HashSet<string>? ttlDrawingHelpers = null,
        HashSet<string>? ttlNeedsCallerMaskHelpers = null,
        string? targetSlotOverride = null,
        List<TextureScopeBinding>? scopeRecorder = null)
        => new(
            Mode: mode,
            SlotMap: slotMap,
            DrawRemap: null,
            LineDrawRemap: null,
            IbRenameMap: ibRename,
            Vb0RenameMap: vb0Rename,
            Vb1RenameMap: vb1Rename,
            Vb2RenameMap: null,
            KnownResourceNames: knownResources,
            StrippedSections: null,
            CopyBlockedResources: copyBlocked,
            UiSavedSlotResources: uiSavedSlots,
            PreservedCbPatchResources: preservedCbPatch,
            PbSlotSettingCmdLists: pbSlotSetters,
            DrawingCmdLists: drawingCmdLists,
            TtlDrawingHelpers: ttlDrawingHelpers,
            TtlNeedsCallerMaskHelpers: ttlNeedsCallerMaskHelpers,
            ConditionalIbPrependedOps: null,
            AppendDrawAutoAfterConditionalIb: false,
            UseFaceOutlineRouting: useFaceOutline,
            UseSharedCoreFallbackResources: useSharedCore,
            EnableRabbitFxRouting: enableRfx,
            IsTopLevelDrawOverride: isTopLevel,
            InitialHasPendingPbSlots: false,
            TargetSlotOverride: targetSlotOverride,
            ReferencedResources: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            ReferencedCustomShaders: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            ScopeRecorder: scopeRecorder,
            ScopePrefix: "Test");

    [Fact]
    public void DrawLowering_UnifiesTextureSlots_DropsHighSlots_GuardsAuxSlots_AndNormalizesUiRestore()
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ResourceDiff", "ResourceNorm", "ResourceAux", "ResourceFilterDiff"
        };
        var uiSaved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ResourceSavedUi127"
        };
        var scopes = new List<TextureScopeBinding>();

        const string body = """
            Resource\ZZMI\Diffuse = ref ResourceDiff
            ps-t[FilterBodyADiffuse] = ref ResourceFilterDiff
            ps-t4 = ResourceNorm
            ps-t9 = ResourceAux
            ps-t19 = ResourceDroppedExternal
            ps-t127 = ref ResourceSavedUi127
            this = ResourceShouldBeIgnoredInDraw3D
            drawindexed = 6, 0, 0
            """;

        var ctx = MakeCtx(knownResources: known, uiSavedSlots: uiSaved, scopeRecorder: scopes);
        var ops = DrawLoweringPass.LowerSection(ParseBody(body), ctx);
        var printed = LoweredDrawOpPrinter.PrintOps(ops);

        Assert.Contains(@"Resource\PB\Diffuse = ref ResourceDiff", printed);
        Assert.Contains(@"Resource\PB\Diffuse = ref ResourceFilterDiff", printed);
        Assert.Contains(@"Resource\PB\NormalMap = ref ResourceNorm", printed);
        Assert.Contains("if ps != 2 && ps-t9->width > 0", printed);
        Assert.Contains("ps-t9 = ResourceAux", printed);
        Assert.DoesNotContain("ps-t19", printed);
        Assert.Contains("ps-t127 = null", printed);
        Assert.DoesNotContain("ResourceShouldBeIgnoredInDraw3D", printed);
        Assert.Contains(@"run = CommandList\PB\SetTextures", printed);
        Assert.Contains("drawindexed = 6, 0, 0", printed);
        // SetTextures MUST flush before drawindexed.
        Assert.True(
            printed.IndexOf(@"CommandList\PB\SetTextures", StringComparison.Ordinal)
            < printed.IndexOf("drawindexed = 6, 0, 0", StringComparison.Ordinal));
        Assert.NotEmpty(scopes);
    }

    [Fact]
    public void DrawLowering_PureTexVsSiblingTexture_NullParityMatchesLegacy()
    {
        var pureOps = DrawLoweringPass.LowerSection(
            ParseBody("this = null", "TextureOverridePure"),
            MakeCtx(mode: DrawLoweringMode.PureTexture, useSharedCore: true, targetSlotOverride: "ps-t7"));
        Assert.Equal("ps-t7 = null", LoweredDrawOpPrinter.PrintOps(pureOps));

        var sibOps = DrawLoweringPass.LowerSection(
            ParseBody("this = null", "TextureOverrideSib"),
            MakeCtx(mode: DrawLoweringMode.SiblingTexture, useSharedCore: true, targetSlotOverride: "GlowMap"));
        Assert.Equal(@"Resource\PB\GlowMap = null", LoweredDrawOpPrinter.PrintOps(sibOps));

        var sibDiffuseOps = DrawLoweringPass.LowerSection(
            ParseBody("this = ResourceBodyDiffuse", "TextureOverrideSibDiff"),
            MakeCtx(mode: DrawLoweringMode.SiblingTexture, useSharedCore: true, targetSlotOverride: "Diffuse"));
        Assert.Equal(@"Resource\PB\Diffuse = ref ResourceBodyDiffuse", LoweredDrawOpPrinter.PrintOps(sibDiffuseOps));
    }

    [Fact]
    public void DrawLowering_TtlStateMachine_HandlesBranches_SuppressesMinusOne_AndPropagatesCallerMask()
    {
        var ttlHelpers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CommandListTtlSubDraw" };
        var needsCallerMask = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CommandListTtlSubDraw" };
        var drawingHelpers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CommandListTtlSubDraw" };

        const string body = """
            Resource\TTL\TransparencyTex = ref ResourceSheerMask
            $\TTL\mask_channel = -1
            $\TTL\mask_invert = -1
            $\TTL\alpha = 0.5
            if $opt == 1
                $\TTL\_1 = 12
                $\TTL\_2 = 0
                $\TTL\_3 = 0
                run = CommandList\TTL\Draw
            else
                $\TTL\mask_channel = 1
                run = CommandList\TTL\Draw
            endif
            $\TTL\_1 = 24
            $\TTL\_2 = 12
            $\TTL\_3 = 0
            run = CommandListTtlSubDraw
            """;

        var ctx = MakeCtx(
            ttlDrawingHelpers: ttlHelpers,
            ttlNeedsCallerMaskHelpers: needsCallerMask,
            drawingCmdLists: drawingHelpers);
        var ops = DrawLoweringPass.LowerSection(ParseBody(body), ctx);
        var printed = LoweredDrawOpPrinter.PrintOps(ops);

        Assert.Contains(@"Resource\PB\TTLMaskTex = ref ResourceSheerMask", printed);
        Assert.DoesNotContain(@"$\PB\ttl_mask_channel = -1", printed);
        Assert.DoesNotContain(@"$\PB\ttl_mask_invert = -1", printed);
        Assert.Contains(@"$\PB\ttl_alpha = 0.5", printed);
        Assert.Contains(@"$\PB\ttl_count = 12", printed);
        Assert.Contains(@"run = CommandList\PB\TTLDraw", printed);
        // After `if/else` where branch consumed mask, caller helper receives re-emitted mask & args.
        var helperIdx = printed.IndexOf("run = CommandListTtlSubDraw", StringComparison.Ordinal);
        Assert.True(helperIdx > 0);
        var beforeHelper = printed[..helperIdx];
        Assert.Contains(@"$\PB\ttl_count = 24", beforeHelper);
        Assert.Contains(@"$\PB\ttl_start = 12", beforeHelper);
        Assert.Contains(@"Resource\PB\TTLMaskTex = ref ResourceSheerMask", beforeHelper);
    }

    [Fact]
    public void DrawLowering_RabbitFx_OmitsZeroBase_AndPreservesVb0Vb3MirrorAndCbPatch()
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ResourceFx", "ResourceGlow", "ResourceCbPatch" };
        var vb0Rename = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ResourceBorrowedVB0"] = "Resource_Host_SkinnedOut"
        };
        var preservedCb = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ResourceCbPatch" };

        const string body = """
            Resource\RabbitFX\FXMap = ref ResourceFx
            ps-t17 = ref ResourceGlow
            $\RabbitFX\brightness = 2.0
            run = CommandList\RabbitFX\Run
            vb0 = ResourceBorrowedVB0
            ResourceCbPatch = copy vs-cb1
            vs-cb1 = ResourceCbPatch
            vs-cb2 = ResourceDroppedCb
            drawindexed = 12, 0, 0
            drawindexed = 6, 12, 5
            """;

        var ctx = MakeCtx(
            enableRfx: true,
            knownResources: known,
            vb0Rename: vb0Rename,
            copyBlocked: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ResourceCbPatch" },
            preservedCbPatch: preservedCb);
        var ops = DrawLoweringPass.LowerSection(ParseBody(body), ctx);
        var printed = LoweredDrawOpPrinter.PrintOps(ops);

        Assert.Contains(@"Resource\PB\RFXPendingMask = ref ResourceFx", printed);
        Assert.Contains(@"Resource\PB\RFXPendingGlow = ref ResourceGlow", printed);
        Assert.Contains(@"$\PB\rfx_pending_brightness = 2.0", printed);
        Assert.Contains(@"run = CommandList\PB\RFXRun", printed);
        Assert.Contains("vb0 = Resource_Host_SkinnedOut", printed);
        Assert.Contains("vb3 = Resource_Host_SkinnedOut", printed);
        Assert.Contains("ResourceCbPatch = copy vs-cb1", printed);
        Assert.Contains("vs-cb1 = ResourceCbPatch", printed);
        Assert.DoesNotContain("ResourceDroppedCb", printed);
        Assert.DoesNotContain(@"$\PB\rfx_base = 0", printed);
        Assert.Contains(@"$\PB\rfx_base = 5", printed);
        Assert.Contains(@"run = CommandList\PB\RFXDraw", printed);
    }

    [Fact]
    public void PresentAndControlFlow_ExpandsDnf_RewritesPredicates_AndPeepholeGuardsResourceProps()
    {
        var condAst = IniExprParser.TryParse("(@ps-t9 && DRAW_TYPE == 2) && ($a == 1 || $b == 1)", out var err);
        Assert.Null(err);
        Assert.NotNull(condAst);

        var propCond = new IniBinaryExpr(">", new IniResourcePropExpr("ps-t9", "width"), new IniNumberLiteralExpr(0, "0"));
        var varCond = new IniBinaryExpr("==", new IniIdentifierExpr("$k"), new IniNumberLiteralExpr(1, "1"));

        var inputOps = new List<LoweredDrawOp>
        {
            new IfChainOp([new LoweredIfBranch(null, condAst, [new DrawIndexedOp(6, 0, 0)])]),
            // Adjacent identical pure-var ifs coalesce into one.
            new IfChainOp([new LoweredIfBranch(null, varCond, [new DrawIndexedOp(3, 6, 0)])]),
            new IfChainOp([new LoweredIfBranch(null, varCond, [new DrawIndexedOp(3, 9, 0)])]),
            // Adjacent resource-property (`->`) ifs MUST NOT coalesce!
            new IfChainOp([new LoweredIfBranch(null, propCond, [new DrawIndexedOp(3, 12, 0)])]),
            new IfChainOp([new LoweredIfBranch(null, propCond, [new DrawIndexedOp(3, 15, 0)])]),
            // Redundant back-to-back flushes collapse.
            new SetTexturesFlushOp(),
            new SetTexturesFlushOp(),
            // Empty if block disappears.
            new IfChainOp([new LoweredIfBranch(null, varCond, [])])
        };

        var optimized = PresentAndControlFlowPass.OptimizeDrawOps(inputOps);
        var printed = LoweredDrawOpPrinter.PrintOps(optimized);

        Assert.Contains("ps-t9->width > 0 && $a == 1", printed);
        Assert.Contains("elif ps-t9->width > 0 && $b == 1", printed);
        Assert.DoesNotContain("DRAW_TYPE", printed);
        // Coalesced pure-var ifs merged contiguous draws (3+3 = 6 at start 6).
        Assert.Contains("drawindexed = 6, 6, 0", printed);
        // Resource-property ifs remained separate (exact standalone lines, excluding DNF `if/elif ... && ...`).
        Assert.Equal(2, printed.Split('\n').Count(l => l.Trim() == "if ps-t9->width > 0"));
        // Single SetTextures flush kept.
        Assert.Single(optimized.OfType<SetTexturesFlushOp>());
    }

    [Fact]
    public void PresentAndControlFlow_DebouncesCrossPresentLatches_AndSynthesizesActiveAndGlobals()
    {
        var doc = IniParser.Parse(
            """
            [Present]
            $hb = $attack

            [Present]
            post $attack = 0

            [KeySwap]
            key = k
            type = cycle
            $swap = 0,1
            condition = $dead_active == 1 || $toggle == 2
            """,
            "cross_present.ini");

        var presentSections = doc.Sections.Where(s => s.Kind == IniSectionKind.Present).ToList();
        var (rewritten, addedGlobals, latchCount) = PresentAndControlFlowPass.DebouncePresentLatches(
            presentSections.SelectMany(s => s.Statements).ToList(),
            keyWrittenVars: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            persistVars: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            graceFrames: 8);

        Assert.Equal(1, latchCount);
        Assert.Contains(addedGlobals, g => g.VariableName == "$__pb_latch_hb");
        var ifChain = Assert.IsType<IniIfChainStmt>(rewritten[0]);
        Assert.Equal(3, ifChain.Branches.Count);
        Assert.Equal("$attack != 0", ifChain.Branches[0].ConditionRaw);
        Assert.Equal("$__pb_latch_hb > 0", ifChain.Branches[1].ConditionRaw);

        // Full Apply test with V4CompiledPlan verifying SkinActive guard, $pb_active gating, and globals synthesis.
        var tempDir = Path.Combine(Path.GetTempPath(), "pbmm-p3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var iniText = """
                [Constants]
                global $swap = 0

                [Present]
                $hb = $attack

                [Present]
                post $attack = 0

                [KeySwap]
                key = k
                type = cycle
                $swap = 0,1
                condition = $dead_active == 1 || $undecl_var == 2

                [TextureOverrideBodyPure]
                hash = 11111111
                this = ResourceNewDiff

                [ResourceNewDiff]
                filename = diff.dds
                """;
            File.WriteAllText(Path.Combine(tempDir, "mod.ini"), iniText);
            File.WriteAllBytes(Path.Combine(tempDir, "diff.dds"), [0x44, 0x44, 0x53, 0x20]);

            using var vfs = ModSourceVfs.Open(tempDir, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tempDir);
            var sem = V4SemanticAnalyzer.Analyze(meg);
            var part = new CharacterPartProfile(
                PartId: "Body",
                DisplayName: "Body",
                Dx12IbHash: "aaaaaaaa",
                Ranges: [new PartDrawRange("A", 0, 6)],
                Dx12Vb1Hash: "bbbbbbbb");
            var skin = new CharacterSkinProfile(
                SkinId: "default",
                DisplayName: "Default",
                Aliases: [],
                GameVersion: "2.0",
                Parts: [part]);
            var profile = new CharacterProfile(
                Id: "test_char",
                DisplayName: "TestChar",
                Aliases: [],
                Skins: [skin]);
            var report = new AutoConvertPreflightReport(
                AutoConvertReadiness.Ready, tempDir, null, 0, 0, 1, false, [], [], []);
            var legacyMatch = new Dx11MatchedModIr(
                report,
                sem.Frontend.Inis,
                profile,
                skin,
                [],
                [],
                sem.Frontend.ActiveFlagsToInject,
                sem.Frontend.ShapeKeyPipelines,
                sem.Frontend.StrippedSectionNames);
            var plan = new V4CompiledPlan
            {
                Graph = meg,
                Semantics = sem,
                LegacyMatch = legacyMatch,
                SelectedProfile = profile,
                SelectedSkin = skin,
                Report = report
            };
            plan.PresentSections.AddRange(sem.PresentSections);
            plan.KeySections.AddRange(sem.KeySections);
            plan.MergedConstantsStmts.AddRange(sem.ConstantsSections.SelectMany(s => s.Statements));
            plan.PreSkinPlans.Add(new CompiledPreSkinPlan(part, null, null));
            plan.PureTexPlans.Add(new CompiledPureTexPlan(
                meg.Documents[0].Sections.First(s => s.Name == "TextureOverrideBodyPure"),
                new PureTexOverrideInfo("mod.ini", "TextureOverrideBodyPure", "this = ResourceNewDiff", "11111111"),
                part,
                "Diffuse"));

            DrawLoweringPass.Apply(plan, useSharedCoreFallbackResources: true);
            PresentAndControlFlowPass.Apply(plan, latchGraceFrames: 8);

            Assert.Equal(1, plan.Graph.DebouncedLatchCount);
            Assert.True(plan.PbActiveSynthesized);
            Assert.True(plan.PureTexSkinActiveGuarded);
            Assert.True(plan.PureTexPlans[0].NeedsSkinActiveGuard);
            Assert.True(plan.PureTexPlans[0].AllowDuplicateHash);
            Assert.Contains("$pb_skin_active == 1", LoweredDrawOpPrinter.PrintOps(plan.PureTexPlans[0].Operations!));
            var presentStmts = plan.PresentSections.SelectMany(s => s.Statements).ToList();
            Assert.Contains(presentStmts, s => s is IniAssignmentStmt a
                && a.Phase == IniStmtPhase.Normal
                && a.LeftTarget.Trim() == "$pb_skin_active"
                && a.RightRawValue.Trim() == "$pb_skin_seen");
            Assert.Contains(presentStmts, s => s is IniAssignmentStmt { Phase: IniStmtPhase.Post } a
                && a.LeftTarget.Trim() == "$pb_skin_seen");
            Assert.DoesNotContain(presentStmts, s => s is IniAssignmentStmt { Phase: IniStmtPhase.Post } a
                && a.LeftTarget.Trim() == "$pb_skin_active");
            var keyCond = plan.KeySections[0].Statements
                .OfType<IniAssignmentStmt>()
                .First(a => a.LeftTarget.Equals("condition", StringComparison.OrdinalIgnoreCase))
                .RightRawValue;
            Assert.Contains("$pb_active > 0", keyCond);
            Assert.DoesNotContain("$dead_active", keyCond);

            var globals = plan.MergedConstantsStmts.OfType<IniVarDeclStmt>().Select(g => g.VariableName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.Contains("$pb_active", globals);
            Assert.Contains("$pb_skin_active", globals);
                        Assert.Contains("$pb_skin_seen", globals);
            Assert.Contains("$__pb_latch_hb", globals);
            Assert.Contains("$undecl_var", globals);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void V4ConverterService_ConvertToDx12Zip_PopulatesLoweredPlanLive()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "pbmm-p3-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            const string modIni = """
                [Constants]
                global $swap = 0

                [Present]
                $hb = $pulse
                post $pulse = 0

                [TextureOverride_VB_Body_Blend]
                hash = 3e629c05
                handling = skip
                vb2 = ResourceBodyBlend

                [TextureOverride_VB_Body_Texcoord]
                hash = 7af146a0
                vb1 = ResourceBodyTex

                [TextureOverride_IB_Body_Draw]
                hash = 99999999
                match_first_index = 0
                handling = skip
                ib = ResourceBodyIB
                ps-t3 = ResourceBodyDiff
                drawindexed = 3, 0, 0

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
            File.WriteAllText(Path.Combine(tmpDir, "mod.ini"), modIni);
            File.WriteAllBytes(Path.Combine(tmpDir, "blend.buf"), new byte[96]);
            File.WriteAllBytes(Path.Combine(tmpDir, "tex.buf"), new byte[60]);
            File.WriteAllBytes(Path.Combine(tmpDir, "body.ib"), new byte[12]);
            File.WriteAllBytes(Path.Combine(tmpDir, "diff.dds"), [0x44, 0x44, 0x53, 0x20]);

            var part = new CharacterPartProfile(
                PartId: "Body",
                DisplayName: "Body",
                Dx12IbHash: "aaaaaaaa",
                Ranges: [new PartDrawRange("A", 0, 3)],
                PreSkin: new PreSkinSignature("ffffffff", "cccccccc", "dddddddd"),
                KnownDx11Hashes: ["99999999"],
                KnownDx11VbHashes: ["3e629c05"],
                Dx12Vb1Hash: "bbbbbbbb");
            var skin = new CharacterSkinProfile(
                SkinId: "default",
                DisplayName: "Default",
                Aliases: [],
                GameVersion: "2.0",
                Parts: [part]);
            var profile = new CharacterProfile(
                Id: "test_p3",
                DisplayName: "TestP3",
                Aliases: [],
                Skins: [skin]);

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tmpDir);
            var sem = V4SemanticAnalyzer.Analyze(meg);
            var plan = Dx11ProfileMatcher.MatchFromGraph(
                meg, sem, tmpDir, [profile], "test_p3", "default", null, out _);
            Assert.NotNull(plan);

            CrossPartBorrowPass.Apply(plan);
            GeometryMergePass.Apply(plan);
            DrawLoweringPass.Apply(plan, useSharedCoreFallbackResources: true);
            PresentAndControlFlowPass.Apply(plan);

            Assert.NotEmpty(plan.DrawPlans);
            Assert.NotEmpty(plan.DrawPlans[0].Operations);
            Assert.Contains(@"CommandList\PB\SetTextures", LoweredDrawOpPrinter.PrintOps(plan.DrawPlans[0].Operations));
            Assert.NotEmpty(plan.PresentSections);
            Assert.NotEmpty(plan.MergedConstantsStmts);
            Assert.Equal(1, plan.Graph.DebouncedLatchCount);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void DrawLoweringPass_PostDrawRelocatedTextures_DoNotSuppressHostSiblingTextures()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "pb-v4-p3-vivian-sib-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            const string modIni = """
                [Constants]
                global $active = 0

                [TextureOverrideHeadBlend]
                hash = 11110001
                handling = skip
                vb2 = ResourceHeadBlend
                if DRAW_TYPE == 1
                    vb0 = ResourceHeadPos
                    draw = 3, 0
                endif
                $active = 1

                [TextureOverrideHeadTexcoord]
                hash = 11110002
                vb1 = ResourceHeadTex

                [TextureOverrideBodyBlend]
                hash = 22220001
                handling = skip
                vb2 = ResourceBodyBlend
                if DRAW_TYPE == 1
                    vb0 = ResourceBodyPos
                    draw = 3, 0
                endif
                $active = 1

                [TextureOverrideBodyTexcoord]
                hash = 22220002
                vb1 = ResourceBodyTex

                [TextureOverrideHeadIB]
                hash = c4eb6168
                handling = skip

                [TextureOverrideHeadA]
                hash = c4eb6168
                match_first_index = 0
                ResourceHeadCB1 = copy vs-cb1 unless_null
                ib = ResourceHeadAIB
                ps-t4 = ResourceHeadANormal
                drawindexed = 0, 0, 0
                drawindexed = 3, 0, 0

                [TextureOverrideHeadADiffuse]
                hash = a84d933f
                this = ResourceHeadADiffuse

                [TextureOverrideHeadALightMap]
                hash = 2af66072
                this = ResourceHeadALightMap

                [TextureOverrideHeadAMaterialMap]
                hash = 8e3a20ea
                this = ResourceHeadAMaterialMap

                [TextureOverrideBodyIB]
                hash = cd609d98
                handling = skip

                [TextureOverrideBodyA]
                hash = cd609d98
                match_first_index = 0
                ib = ResourceBodyAIB
                ps-t4 = ResourceBodyANormal
                drawindexed = 3, 0, 0
                ib = ResourceHeadAIB
                ResourceTmpCB1 = ref vs-cb1
                vs-cb1 = ResourceHeadCB1
                drawindexed = 3, 3, 0
                vs-cb1 = ResourceTmpCB1

                [TextureOverrideBodyADiffuse]
                hash = 0635e2dd
                this = ResourceBodyADiffuse

                [TextureOverrideBodyALightMap]
                hash = e21c3a6b
                this = ResourceBodyALightMap

                [TextureOverrideBodyAMaterialMap]
                hash = 81f7d37c
                this = ResourceBodyAMaterialMap

                [ResourceHeadCB1]
                [ResourceTmpCB1]
                [ResourceHeadPos]
                type = Buffer
                stride = 40
                filename = pos.buf
                [ResourceHeadBlend]
                type = Buffer
                stride = 32
                filename = blend.buf
                [ResourceHeadTex]
                type = Buffer
                stride = 20
                filename = tex.buf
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
                [ResourceHeadAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = ib.ib
                [ResourceBodyAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = ib.ib
                [ResourceHeadADiffuse]
                filename = d.dds
                [ResourceHeadANormal]
                filename = d.dds
                [ResourceHeadALightMap]
                filename = d.dds
                [ResourceHeadAMaterialMap]
                filename = d.dds
                [ResourceBodyADiffuse]
                filename = d.dds
                [ResourceBodyANormal]
                filename = d.dds
                [ResourceBodyALightMap]
                filename = d.dds
                [ResourceBodyAMaterialMap]
                filename = d.dds
                """;
            File.WriteAllText(Path.Combine(tmpDir, "mod.ini"), modIni);
            File.WriteAllBytes(Path.Combine(tmpDir, "pos.buf"), new byte[120]);
            File.WriteAllBytes(Path.Combine(tmpDir, "blend.buf"), new byte[96]);
            File.WriteAllBytes(Path.Combine(tmpDir, "tex.buf"), new byte[60]);
            File.WriteAllBytes(Path.Combine(tmpDir, "ib.ib"), new byte[24]);
            File.WriteAllBytes(Path.Combine(tmpDir, "d.dds"), [0x44, 0x44, 0x53, 0x20]);

            var headPart = new CharacterPartProfile(
                PartId: "Body",
                DisplayName: "HeadPart",
                Dx12IbHash: "be6302cd",
                Ranges: [new PartDrawRange("BodyA", 0, 3)],
                PreSkin: new PreSkinSignature("ffff0001", "cccc0001", "dddd0001"),
                KnownDx11Hashes: ["c4eb6168"],
                KnownDx11VbHashes: ["11110001", "11110002"]);
            var bodyPart = new CharacterPartProfile(
                PartId: "Hair",
                DisplayName: "BodyPart",
                Dx12IbHash: "c1500c51",
                Ranges: [new PartDrawRange("HairA", 0, 3)],
                PreSkin: new PreSkinSignature("ffff0002", "cccc0002", "dddd0002"),
                KnownDx11Hashes: ["cd609d98"],
                KnownDx11VbHashes: ["22220001", "22220002"]);
            var skin = new CharacterSkinProfile("default", "Default", [], "3.4.0", [headPart, bodyPart]);
            var profile = new CharacterProfile("vivian_test", "VivianTest", [], [skin]);

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tmpDir);
            var sem = V4SemanticAnalyzer.Analyze(meg);
            var plan = Dx11ProfileMatcher.MatchFromGraph(meg, sem, tmpDir, [profile], "vivian_test", "default", null, out _);
            Assert.NotNull(plan);

            CrossPartBorrowPass.Apply(plan);
            GeometryMergePass.Apply(plan);
            DrawLoweringPass.Apply(plan, useSharedCoreFallbackResources: true);
            PresentAndControlFlowPass.Apply(plan);

            var producerPlan = plan.DrawPlans.Single(d => d.TargetPart.PartId == "Body");
            var printed = LoweredDrawOpPrinter.PrintOps(producerPlan.Operations);

            var headDiffIdx = printed.IndexOf(@"Resource\PB\Diffuse = ref ResourceHeadADiffuse", StringComparison.OrdinalIgnoreCase);
            var headLightIdx = printed.IndexOf(@"Resource\PB\LightMap = ref ResourceHeadALightMap", StringComparison.OrdinalIgnoreCase);
            var headMatIdx = printed.IndexOf(@"Resource\PB\MaterialMap = ref ResourceHeadAMaterialMap", StringComparison.OrdinalIgnoreCase);
            var headOwnDrawIdx = printed.IndexOf("drawindexed = 3, 0, 0", StringComparison.OrdinalIgnoreCase);
            var bodyDiffIdx = printed.IndexOf(@"Resource\PB\Diffuse = ref ResourceBodyADiffuse", StringComparison.OrdinalIgnoreCase);
            var borrowedDrawIdx = printed.IndexOf("drawindexed = 3, 3, 0", StringComparison.OrdinalIgnoreCase);

            Assert.True(headDiffIdx >= 0, "Host SiblingTexture Diffuse must NOT be suppressed by post-draw relocated textures.");
            Assert.True(headLightIdx >= 0, "Host SiblingTexture LightMap must NOT be suppressed by post-draw relocated textures.");
            Assert.True(headMatIdx >= 0, "Host SiblingTexture MaterialMap must NOT be suppressed by post-draw relocated textures.");
            Assert.True(headDiffIdx < headOwnDrawIdx && headLightIdx < headOwnDrawIdx && headMatIdx < headOwnDrawIdx,
                "Host SiblingTextures must be bound before host's own draw.");
            Assert.True(bodyDiffIdx > headOwnDrawIdx && bodyDiffIdx < borrowedDrawIdx,
                "Relocated consumer Diffuse must be bound after host's own draw and before borrowed draw.");
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void DdsChannelSampler_DetectsSwappedLightMapAndMaterialMap_AndDrawLoweringAutoFixes()
    {
        static byte[] BuildRgba8Dds(int width, int height, Func<int, (byte R, byte G, byte B)> pixelFn)
        {
            var buf = new byte[148 + width * height * 4];
            BitConverter.GetBytes(0x20534444u).CopyTo(buf, 0); // "DDS "
            BitConverter.GetBytes(124u).CopyTo(buf, 4);
            BitConverter.GetBytes(0x1007u).CopyTo(buf, 8);
            BitConverter.GetBytes((uint)height).CopyTo(buf, 12);
            BitConverter.GetBytes((uint)width).CopyTo(buf, 16);
            BitConverter.GetBytes(32u).CopyTo(buf, 76);
            BitConverter.GetBytes(0x4u).CopyTo(buf, 80); // DDPF_FOURCC
            BitConverter.GetBytes(0x30315844u).CopyTo(buf, 84); // "DX10"
            BitConverter.GetBytes(28u).CopyTo(buf, 128); // DXGI_FORMAT_R8G8B8A8_UNORM
            BitConverter.GetBytes(3u).CopyTo(buf, 132);
            BitConverter.GetBytes(1u).CopyTo(buf, 140);
            for (var i = 0; i < width * height; i++)
            {
                var (r, g, b) = pixelFn(i);
                var off = 148 + i * 4;
                buf[off] = r;
                buf[off + 1] = g;
                buf[off + 2] = b;
                buf[off + 3] = 255;
            }
            return buf;
        }

        // Authentic ZZZ MaterialMap: flat R≈255, G=92 (hair material ID), low B
        var realMaterialMapDds = BuildRgba8Dds(16, 16, i => (254, 92, 4));
        // Authentic ZZZ LightMap: varying AO R (120..255), low G≈10
        var realLightMapDds = BuildRgba8Dds(16, 16, i => ((byte)(120 + (i % 8) * 18), 10, 4));

        Assert.True(DdsChannelSampler.TrySampleRgbStats(realMaterialMapDds, out var mmStats));
        Assert.True(DdsChannelSampler.TrySampleRgbStats(realLightMapDds, out var lmStats));
        Assert.False(DdsChannelSampler.LooksSwappedLightMapAndMaterialMap(lmStats, mmStats));
        Assert.True(DdsChannelSampler.LooksSwappedLightMapAndMaterialMap(mmStats, lmStats));

        var tmpDir = Path.Combine(Path.GetTempPath(), "pb-v4-p3-swap-lm-mm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            const string modIni = """
                [Constants]
                global $active = 0

                [TextureOverrideHeadBlend]
                hash = 11110001
                handling = skip
                vb2 = ResourceHeadBlend
                if DRAW_TYPE == 1
                    vb0 = ResourceHeadPos
                    draw = 3, 0
                endif
                $active = 1

                [TextureOverrideHeadTexcoord]
                hash = 11110002
                vb1 = ResourceHeadTex

                [TextureOverrideHeadIB]
                hash = c4eb6168
                handling = skip

                [TextureOverrideHeadA]
                hash = c4eb6168
                match_first_index = 0
                ib = ResourceHeadAIB
                drawindexed = 3, 0, 0

                [TextureOverrideHeadAMaterialMap]
                hash = 8e3a20ea
                this = ResourceHeadAMaterialMap

                [TextureOverrideHeadALightMap]
                hash = 2af66072
                this = ResourceHeadALightMap

                [ResourceHeadPos]
                type = Buffer
                stride = 40
                filename = pos.buf
                [ResourceHeadBlend]
                type = Buffer
                stride = 32
                filename = blend.buf
                [ResourceHeadTex]
                type = Buffer
                stride = 20
                filename = tex.buf
                [ResourceHeadAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = ib.ib
                [ResourceHeadALightMap]
                filename = swapped_lm.dds
                [ResourceHeadAMaterialMap]
                filename = swapped_mm.dds
                """;
            File.WriteAllText(Path.Combine(tmpDir, "mod.ini"), modIni);
            File.WriteAllBytes(Path.Combine(tmpDir, "pos.buf"), new byte[120]);
            File.WriteAllBytes(Path.Combine(tmpDir, "blend.buf"), new byte[96]);
            File.WriteAllBytes(Path.Combine(tmpDir, "tex.buf"), new byte[60]);
            File.WriteAllBytes(Path.Combine(tmpDir, "ib.ib"), new byte[12]);
            // Intentionally swapped filenames: LightMap holds MaterialMap bytes and vice versa.
            File.WriteAllBytes(Path.Combine(tmpDir, "swapped_lm.dds"), realMaterialMapDds);
            File.WriteAllBytes(Path.Combine(tmpDir, "swapped_mm.dds"), realLightMapDds);

            // Intentionally include poisoned auto-learned KnownDx11TextureHashes matching the swapped section names,
            // to verify physical DDS channel inspection overrides poisoned local learned-dx11.json entries.
            var part = new CharacterPartProfile(
                PartId: "Body",
                DisplayName: "Body",
                Dx12IbHash: "be6302cd",
                Ranges: [new PartDrawRange("BodyA", 0, 3)],
                PreSkin: new PreSkinSignature("ffff0001", "cccc0001", "dddd0001"),
                KnownDx11Hashes: ["c4eb6168"],
                KnownDx11VbHashes: ["11110001", "11110002"],
                KnownDx11TextureHashes: new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["ps-t5"] = ["2af66072"],
                    ["ps-t6"] = ["8e3a20ea"]
                });
            var skin = new CharacterSkinProfile("default", "Default", [], "3.4.0", [part]);
            var profile = new CharacterProfile("swap_test", "SwapTest", [], [skin]);

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tmpDir);
            var sem = V4SemanticAnalyzer.Analyze(meg);
            var plan = Dx11ProfileMatcher.MatchFromGraph(meg, sem, tmpDir, [profile], "swap_test", "default", null, out _);
            Assert.NotNull(plan);

            CrossPartBorrowPass.Apply(plan);
            GeometryMergePass.Apply(plan);
            DrawLoweringPass.Apply(plan, useSharedCoreFallbackResources: true);

            var printed = LoweredDrawOpPrinter.PrintOps(plan.DrawPlans.Single().Operations);
            Assert.Contains(@"Resource\PB\LightMap = ref ResourceHeadAMaterialMap", printed, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(@"Resource\PB\MaterialMap = ref ResourceHeadALightMap", printed, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(meg.Diagnostics.Entries, d => d.Code == "V4_SWAPPED_LIGHTMAP_MATERIALMAP_AUTOFIXED");

            // Verify sibling IR was normalized in place so CollectLearnedMappings learns the corrected ps-t5/ps-t6 hashes.
            var learned = Dx11ProfileMatcher.CollectLearnedMappings(plan.LegacyMatch);
            var bodyLearned = Assert.Single(learned);
            Assert.NotNull(bodyLearned.Dx11TextureHashes);
            Assert.Contains("8e3a20ea", bodyLearned.Dx11TextureHashes!["ps-t5"]);
            Assert.Contains("2af66072", bodyLearned.Dx11TextureHashes!["ps-t6"]);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }

        // Also verify BC7 Mode 5 block decoding (7-bit RGB endpoints + 8-bit A + channel rotation).
        static byte[] BuildBc7Mode5Dds(int blocksX, int blocksY, Func<int, (int R7, int G7, int B7, int A8, int Rot)> blockFn)
        {
            var totalBlocks = blocksX * blocksY;
            var buf = new byte[148 + totalBlocks * 16];
            BitConverter.GetBytes(0x20534444u).CopyTo(buf, 0);
            BitConverter.GetBytes(124u).CopyTo(buf, 4);
            BitConverter.GetBytes(0x1007u).CopyTo(buf, 8);
            BitConverter.GetBytes((uint)(blocksY * 4)).CopyTo(buf, 12);
            BitConverter.GetBytes((uint)(blocksX * 4)).CopyTo(buf, 16);
            BitConverter.GetBytes(32u).CopyTo(buf, 76);
            BitConverter.GetBytes(0x4u).CopyTo(buf, 80);
            BitConverter.GetBytes(0x30315844u).CopyTo(buf, 84);
            BitConverter.GetBytes(98u).CopyTo(buf, 128); // DXGI_FORMAT_BC7_UNORM
            BitConverter.GetBytes(3u).CopyTo(buf, 132);
            BitConverter.GetBytes(1u).CopyTo(buf, 140);

            for (var bi = 0; bi < totalBlocks; bi++)
            {
                var (r7, g7, b7, a8, rot) = blockFn(bi);
                ulong lo = 0, hi = 0;
                var pos = 0;
                void WriteBits(int val, int count)
                {
                    for (var k = 0; k < count; k++)
                    {
                        if (((val >> k) & 1) != 0)
                        {
                            if (pos < 64) lo |= 1UL << pos;
                            else hi |= 1UL << (pos - 64);
                        }
                        pos++;
                    }
                }
                WriteBits(0b100000, 6); // BC7 Mode 5 (5 zero bits followed by 1)
                WriteBits(rot, 2);
                WriteBits(r7, 7); WriteBits(r7, 7);
                WriteBits(g7, 7); WriteBits(g7, 7);
                WriteBits(b7, 7); WriteBits(b7, 7);
                WriteBits(a8, 8); WriteBits(a8, 8);
                BitConverter.GetBytes(lo).CopyTo(buf, 148 + bi * 16);
                BitConverter.GetBytes(hi).CopyTo(buf, 148 + bi * 16 + 8);
            }
            return buf;
        }

        // BC7 Mode 5 with rotation=1 (swaps R and A): stored A=255 becomes R=255 after rotation!
        var bc7MatMap = BuildBc7Mode5Dds(8, 8, _ => (R7: 127, G7: 46, B7: 2, A8: 255, Rot: 1));
        var bc7LightMap = BuildBc7Mode5Dds(8, 8, i => (R7: 60 + (i % 8) * 9, G7: 6, B7: 2, A8: 255, Rot: 0));
        Assert.True(DdsChannelSampler.TrySampleRgbStats(bc7MatMap, out var bc7MmStats));
        Assert.True(DdsChannelSampler.TrySampleRgbStats(bc7LightMap, out var bc7LmStats));
        Assert.True(bc7MmStats.MeanR >= 254.0 && bc7MmStats.MeanG >= 90.0);
        Assert.True(DdsChannelSampler.LooksSwappedLightMapAndMaterialMap(bc7MmStats, bc7LmStats));
        Assert.False(DdsChannelSampler.LooksSwappedLightMapAndMaterialMap(bc7LmStats, bc7MmStats));
    }

    [Fact]
    public void PresentAndControlFlowPass_UnboxesUndeclaredReadOnlyIfGuards_PreservingDx11SimpleToggleMeshes()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "pb-v4-p3-undeclared-if-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            const string modIni = """
                [Constants]
                global $active1
                global persist $swapkey2 = 1

                [Present]
                post $active1 = 0

                [KeySwap2]
                condition = $active1 == 1
                key = vk_up
                type = cycle
                $swapkey2 = 1,0

                [KeyOrphan]
                condition = $active1 == 1
                key = vk_down
                type = cycle
                $orphan_written = 0,1

                [TextureOverrideBodyPos]
                hash = 155737d9
                vb0 = ResourceBodyPos
                vb2 = ResourceBodyBlend
                handling = skip
                draw = 4, 0
                $active1 = 1

                [TextureOverrideBodyTex]
                hash = 7af146a0
                vb1 = ResourceBodyTex

                [TextureOverrideBodyIB]
                hash = 029c1f5a
                match_first_index = 0
                handling = skip
                ib = ResourceBodyIB
                run = CommandListBodyDraws

                [CommandListBodyDraws]
                drawindexed = 6, 0, 0
                if $swapkey2 == 1
                    drawindexed = 6, 6, 0
                    if $swapkey10 == 1
                        drawindexed = 6, 12, 0
                    endif
                endif
                if $swapkey12 == 1
                    drawindexed = 6, 18, 0
                endif
                if $orphan_written == 1
                    drawindexed = 6, 24, 0
                endif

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

            File.WriteAllText(Path.Combine(tmpDir, "Yixuan.ini"), modIni);
            File.WriteAllBytes(Path.Combine(tmpDir, "pos.buf"), new byte[4 * 40]);
            File.WriteAllBytes(Path.Combine(tmpDir, "blend.buf"), new byte[4 * 32]);
            File.WriteAllBytes(Path.Combine(tmpDir, "tex.buf"), new byte[4 * 20]);
            var ibBytes = new byte[30 * 4];
            File.WriteAllBytes(Path.Combine(tmpDir, "body.ib"), ibBytes);

            var part = new CharacterPartProfile(
                PartId: "Body",
                DisplayName: "Body",
                Dx12IbHash: "904f87bc",
                Ranges: [new PartDrawRange("BodyA", 0, 30)],
                PreSkin: new PreSkinSignature("0e413398e86f7c2d", "70a9eeaf", "2f02e778"),
                KnownDx11Hashes: ["029c1f5a"],
                KnownDx11VbHashes: ["155737d9"],
                Dx12Vb1Hash: "bbbbbbbb");
            var skin = new CharacterSkinProfile(
                SkinId: "default",
                DisplayName: "Default",
                Aliases: [],
                GameVersion: "3.4.0",
                Parts: [part]);
            var profile = new CharacterProfile(
                Id: "yixuan_test",
                DisplayName: "YixuanTest",
                Aliases: [],
                Skins: [skin]);

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tmpDir);
            var sem = V4SemanticAnalyzer.Analyze(meg);
            var plan = Dx11ProfileMatcher.MatchFromGraph(
                meg, sem, tmpDir, [profile], "yixuan_test", "default", null, out _);
            Assert.NotNull(plan);

            CrossPartBorrowPass.Apply(plan);
            GeometryMergePass.Apply(plan);
            DrawLoweringPass.Apply(plan, useSharedCoreFallbackResources: true);
            PresentAndControlFlowPass.Apply(plan);

            var helperPrinted = LoweredDrawOpPrinter.PrintOps(plan.LoweredHelperCommandLists["CommandListBodyDraws"]);
            // Undeclared read-only `$swapkey12` and nested `$swapkey10` guards are unboxed (matching DX11 ZZMI).
            Assert.DoesNotContain("$swapkey12", helperPrinted, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("$swapkey10", helperPrinted, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("drawindexed = 6, 18, 0", helperPrinted);
            Assert.Contains("drawindexed = 6, 12, 0", helperPrinted);
            // Declared `$swapkey2` and key-written `$orphan_written` guards are preserved.
            Assert.Contains("if $swapkey2 == 1", helperPrinted);
            Assert.Contains("if $orphan_written == 1", helperPrinted);

            // Undeclared read-only globals are NOT synthesized as `= 0`, while key-written `$orphan_written` IS.
            var globalNames = plan.MergedConstantsStmts
                .OfType<IniVarDeclStmt>()
                .Where(v => v.IsGlobal)
                .Select(v => v.VariableName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("$swapkey12", globalNames);
            Assert.DoesNotContain("$swapkey10", globalNames);
            Assert.Contains("$orphan_written", globalNames);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }
}
