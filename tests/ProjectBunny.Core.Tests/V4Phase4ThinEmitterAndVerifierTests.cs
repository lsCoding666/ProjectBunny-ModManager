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
}
