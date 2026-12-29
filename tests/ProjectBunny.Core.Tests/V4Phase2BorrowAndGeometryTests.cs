using System.Buffers.Binary;
using System.Text;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Graph;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class V4Phase2BorrowAndGeometryTests : IDisposable
{
    private readonly string _tempDir;

    public V4Phase2BorrowAndGeometryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "pb-v4-phase2-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { }
        }
    }

    private (V4CompiledPlan Plan, ModSourceVfs Vfs) CreateSyntheticPlan(
        string iniText,
        CharacterProfile profile,
        CharacterSkinProfile skin,
        List<(IbDrawInfo Draw, CharacterPartProfile Part, PartDrawRange Range, VbGroupInfo? VbGroup)> matchedDraws,
        IReadOnlyDictionary<string, byte[]>? extraFiles = null,
        HashSet<string>? ibWrapperSkipHashes = null)
    {
        var iniPath = Path.Combine(_tempDir, "mod.ini");
        File.WriteAllText(iniPath, iniText, new UTF8Encoding(false));
        if (extraFiles is not null)
        {
            foreach (var (rel, bytes) in extraFiles)
            {
                var full = Path.Combine(_tempDir, rel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, bytes);
            }
        }

        var vfs = ModSourceVfs.Open(_tempDir, iniOnly: false);
        var meg = ModExecutionGraph.Build(vfs, _tempDir);
        var semantics = V4SemanticAnalyzer.Analyze(meg);
        var report = new AutoConvertPreflightReport(
            AutoConvertReadiness.Ready,
            _tempDir,
            null,
            matchedDraws.Count,
            matchedDraws.Count,
            0,
            false,
            [],
            [],
            []);
        var legacyMatch = new Dx11MatchedModIr(
            report,
            semantics.Frontend.Inis,
            profile,
            skin,
            matchedDraws,
            [],
            [],
            semantics.Frontend.ShapeKeyPipelines,
            semantics.Frontend.StrippedSectionNames,
            IbWrapperHasUnconditionalSkipHashes: ibWrapperSkipHashes);

        var plan = new V4CompiledPlan
        {
            Graph = meg,
            Semantics = semantics,
            LegacyMatch = legacyMatch,
            SelectedProfile = profile,
            SelectedSkin = skin,
            Report = report
        };

        var secByName = meg.Documents
            .SelectMany(d => d.Sections)
            .GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var (draw, part, range, vg) in matchedDraws)
        {
            var srcSecs = secByName.TryGetValue(draw.SectionName, out var sec) ? new[] { sec } : [];
            plan.DrawPlans.Add(new CompiledDrawPlan
            {
                SourceSections = srcSecs,
                TargetPart = part,
                TargetRange = range,
                VbGroup = vg,
                SourceDraw = draw
            });
        }

        return (plan, vfs);
    }

    private static CharacterPartProfile MakePart(
        string partId,
        string dx12IbHash,
        string t0PosHash,
        List<PartDrawRange> ranges) =>
        new(
            PartId: partId,
            DisplayName: partId,
            Dx12IbHash: dx12IbHash,
            Ranges: ranges,
            PreSkin: new PreSkinSignature(
                CsHash: "cs_" + t0PosHash,
                T0PositionHash: t0PosHash,
                T1BlendHash: "bl_" + t0PosHash,
                PaletteSrvSlot: 2,
                BlendStride: 32,
                ThreadsX: 64,
                BoneCount: 128,
                OriginalVertexCount: 128));

    private static CharacterSkinProfile MakeSkin(params CharacterPartProfile[] parts) =>
        new(
            SkinId: "default",
            DisplayName: "Default",
            Aliases: [],
            GameVersion: "2.0",
            Parts: parts.ToList());

    private static CharacterProfile MakeProfile(CharacterSkinProfile skin) =>
        new(
            Id: "testchar",
            DisplayName: "TestChar",
            Aliases: [],
            Skins: [skin]);

    private static byte[] MakeIndicesU16(params ushort[] indices)
    {
        var bytes = new byte[indices.Length * 2];
        for (var i = 0; i < indices.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2, 2), indices[i]);
        }
        return bytes;
    }

    [Fact]
    public void CrossPartBorrowPass_RelocatesVsCb1WithNestedIf_AndUpdatesProducerLacksIb()
    {
        var ini = """
            [TextureOverride_Producer]
            hash = 11111111
            ResourceProdCB1 = copy vs-cb1
            vb0 = ResourceProdVB0

            [TextureOverride_Consumer]
            hash = 22222222
            ResourceConsCB1 = ref vs-cb1
            ps-t3 = ResourceConsDiff
            ib = ResourceConsOwnIB
            drawindexed = 60, 0, 0
            ib = ResourceBorrowedIB
            vb0 = ResourceProdVB0
            vs-cb1 = ResourceProdCB1
            if $toggle == 1
                drawindexed = 120, 0, 0
            endif
            vs-cb1 = ResourceConsCB1
            """;

        var prodPart = MakePart("Hair", "aaaa1111", "pos_hair", [new PartDrawRange("HairA", 0, 30)]);
        var consPart = MakePart("Body", "bbbb2222", "pos_body", [new PartDrawRange("BodyA", 0, 60)]);
        var skin = MakeSkin(prodPart, consPart);
        var profile = MakeProfile(skin);

        var prodBody = """
            ResourceProdCB1 = copy vs-cb1
            vb0 = ResourceProdVB0
            """;
        var consBody = """
            ResourceConsCB1 = ref vs-cb1
            ps-t3 = ResourceConsDiff
            ib = ResourceConsOwnIB
            drawindexed = 60, 0, 0
            ib = ResourceBorrowedIB
            vb0 = ResourceProdVB0
            vs-cb1 = ResourceProdCB1
            if $toggle == 1
                drawindexed = 120, 0, 0
            endif
            vs-cb1 = ResourceConsCB1
            """;

        var matched = new List<(IbDrawInfo, CharacterPartProfile, PartDrawRange, VbGroupInfo?)>
        {
            (new IbDrawInfo("mod.ini", "TextureOverride_Producer", prodBody, "11111111", 0, 30, null, null), prodPart, prodPart.Ranges[0], null),
            (new IbDrawInfo("mod.ini", "TextureOverride_Consumer", consBody, "22222222", 0, 60, "ResourceConsOwnIB", null), consPart, consPart.Ranges[0], null)
        };

        var (plan, vfs) = CreateSyntheticPlan(ini, profile, skin, matched);
        using var _ = vfs;

        CrossPartBorrowPass.Apply(plan);

        // Consumer must no longer contain the borrowed vs-cb1 block or nested drawindexed = 120.
        var consAfter = plan.LegacyMatch.MatchedDraws[1].Draw.Body;
        Assert.DoesNotContain("ResourceProdCB1", consAfter, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("drawindexed = 120", consAfter, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("drawindexed = 60, 0, 0", consAfter, StringComparison.OrdinalIgnoreCase);

        // Producer lacked its own IB -> keeps `ib = ResourceBorrowedIB` and updates IndexResource.
        var prodAfter = plan.LegacyMatch.MatchedDraws[0].Draw;
        Assert.Equal("ResourceBorrowedIB", prodAfter.IndexResource);
        Assert.Contains("ib = ResourceBorrowedIB", prodAfter.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("if $toggle == 1", prodAfter.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("drawindexed = 120, 0, 0", prodAfter.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ps-t3 = ResourceConsDiff", prodAfter.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("vs-cb1 = ResourceProdCB1", prodAfter.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("vs-cb1 = ResourceConsCB1", prodAfter.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Single(plan.DrawPlans[0].RelocatedBlocks);
        Assert.True(plan.DrawPlans[0].RelocatedBlocks[0].ProducerLacksIb);
    }

    [Fact]
    public void CrossPartBorrowPass_CarriesTextureScopeBinding_AndRestoresProducerScopeForMultipleConsumers()
    {
        var ini = """
            [TextureOverride_Head]
            hash = 11111111
            ResourceHeadCB1 = copy vs-cb1
            ps-t3 = ResourceHeadDiff
            ib = ResourceHeadIB
            drawindexed = 30, 0, 0

            [TextureOverride_Body]
            hash = 22222222
            ResourceBodyCB1 = ref vs-cb1
            ps-t4 = ResourceBodyNorm
            ib = ResourceBodyIB
            drawindexed = 60, 0, 0
            ib = ResourceLegIB
            vb0 = ResourceHeadVB0
            vs-cb1 = ResourceHeadCB1
            drawindexed = 90, 0, 0
            vs-cb1 = ResourceBodyCB1

            [TextureOverride_Arms]
            hash = 33333333
            ResourceArmsCB1 = ref vs-cb1
            ib = ResourceArmsIB
            drawindexed = 24, 0, 0
            ib = ResourceRibbonIB
            vb0 = ResourceHeadVB0
            vs-cb1 = ResourceHeadCB1
            ps-t3 = ResourceRibbonDiff
            drawindexed = 36, 0, 0
            vs-cb1 = ResourceArmsCB1
            """;

        var headPart = MakePart("Head", "aaaa1111", "pos_head", [new PartDrawRange("HeadA", 0, 30)]);
        var bodyPart = MakePart("Body", "bbbb2222", "pos_body", [new PartDrawRange("BodyA", 0, 60)]);
        var armsPart = MakePart("Arms", "cccc3333", "pos_arms", [new PartDrawRange("ArmsA", 0, 24)]);
        var skin = MakeSkin(headPart, bodyPart, armsPart);
        var profile = MakeProfile(skin);

        var headBody = """
            ResourceHeadCB1 = copy vs-cb1
            ps-t3 = ResourceHeadDiff
            ib = ResourceHeadIB
            drawindexed = 30, 0, 0
            """;
        var bodyBody = """
            ResourceBodyCB1 = ref vs-cb1
            ps-t4 = ResourceBodyNorm
            ib = ResourceBodyIB
            drawindexed = 60, 0, 0
            ib = ResourceLegIB
            vb0 = ResourceHeadVB0
            vs-cb1 = ResourceHeadCB1
            drawindexed = 90, 0, 0
            vs-cb1 = ResourceBodyCB1
            """;
        var armsBody = """
            ResourceArmsCB1 = ref vs-cb1
            ib = ResourceArmsIB
            drawindexed = 24, 0, 0
            ib = ResourceRibbonIB
            vb0 = ResourceHeadVB0
            vs-cb1 = ResourceHeadCB1
            ps-t3 = ResourceRibbonDiff
            drawindexed = 36, 0, 0
            vs-cb1 = ResourceArmsCB1
            """;

        var bodySiblings = new List<(string SlotKind, string RawBody, string? Dx11TexHash)>
        {
            ("Diffuse", "hash = dddd4444\nthis = ResourceBodySiblingDiff", "dddd4444")
        };

        var matched = new List<(IbDrawInfo, CharacterPartProfile, PartDrawRange, VbGroupInfo?)>
        {
            (new IbDrawInfo("mod.ini", "TextureOverride_Head", headBody, "11111111", 0, 30, "ResourceHeadIB", null), headPart, headPart.Ranges[0], null),
            (new IbDrawInfo("mod.ini", "TextureOverride_Body", bodyBody, "22222222", 0, 60, "ResourceBodyIB", null, SiblingTextures: bodySiblings), bodyPart, bodyPart.Ranges[0], null),
            (new IbDrawInfo("mod.ini", "TextureOverride_Arms", armsBody, "33333333", 0, 24, "ResourceArmsIB", null), armsPart, armsPart.Ranges[0], null)
        };

        var (plan, vfs) = CreateSyntheticPlan(ini, profile, skin, matched);
        using var _ = vfs;

        CrossPartBorrowPass.Apply(plan);

        var headPlan = plan.DrawPlans[0];
        Assert.Equal(2, headPlan.RelocatedBlocks.Count);

        var bodyScope = headPlan.TextureScopes.FirstOrDefault(s => s.SourcePartId == "Body");
        Assert.NotNull(bodyScope);
        Assert.Contains(bodyScope!.Bindings, b => b.Slot.Equals("ps-t3", StringComparison.OrdinalIgnoreCase) && b.ResourceRef == "ResourceBodySiblingDiff");
        Assert.Contains(bodyScope.Bindings, b => b.Slot.Equals("ps-t4", StringComparison.OrdinalIgnoreCase) && b.ResourceRef == "ResourceBodyNorm");
        Assert.True(bodyScope.RestoreAfterBlock);

        // Producer has its own IB so relocated `ib =` lines are stripped from Head's AST.
        var headAfter = plan.LegacyMatch.MatchedDraws[0].Draw.Body;
        Assert.DoesNotContain("ib = ResourceLegIB", headAfter, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ib = ResourceRibbonIB", headAfter, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ps-t3 = ResourceBodySiblingDiff", headAfter, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ps-t4 = ResourceBodyNorm", headAfter, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ps-t3 = ResourceRibbonDiff", headAfter, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CrossPartBorrowPass_StripsUnbackedSo0AndUnwrapsMirroredGuard_WhilePreservingBackedDynamicBorrow()
    {
        var ini = """
            [TextureOverride_Consumer]
            hash = 22222222
            ib = ResourceBodyIB
            if $hairso == 1 && @ps-t3 && (DRAW_TYPE == 2 || DRAW_TYPE == 4)
                vb0 = ResourceUnbackedSo0
                drawindexed = 12, 0, 0
            endif
            if $keep_else == 1
                vb0 = ResourceUnbackedSo0
                drawindexed = 6, 0, 0
            else
                drawindexed = 18, 0, 0
            endif
            if $rina_dyn == 1
                vb0 = ResourceBackedHairSo0
                drawindexed = 24, 0, 0
            endif

            [TextureOverride_Producer]
            hash = 11111111
            ib = ResourceHairIB
            if $hairso == 1 && @ps-t3 && (DRAW_TYPE == 2 || DRAW_TYPE == 4)
            else
                drawindexed = 48, 0, 0
            endif
            """;

        var hairPart = MakePart("Hair", "aaaa1111", "pos_hair", [new PartDrawRange("HairA", 0, 48)]);
        var bodyPart = MakePart("Body", "bbbb2222", "pos_body", [new PartDrawRange("BodyA", 0, 60)]);
        var unbackedPart = MakePart("Skirt", "cccc3333", "pos_skirt", [new PartDrawRange("SkirtA", 0, 12)]);
        var skin = MakeSkin(hairPart, bodyPart, unbackedPart);
        var profile = MakeProfile(skin);

        var hairVg = new VbGroupInfo("mod.ini", "TO_HairVB", "", "vb_hair", "ResHairPos", "ResHairBlend", null, null, [], [], So0AliasResources: ["ResourceBackedHairSo0"]);
        var bodyVg = new VbGroupInfo("mod.ini", "TO_BodyVB", "", "vb_body", "ResBodyPos", "ResBodyBlend", null, null, [], []);
        var unbackedVg = new VbGroupInfo("mod.ini", "TO_SkirtVB", "", "vb_skirt", null, null, null, null, [], [], So0AliasResources: ["ResourceUnbackedSo0"]);

        var consBody = """
            ib = ResourceBodyIB
            if $hairso == 1 && @ps-t3 && (DRAW_TYPE == 2 || DRAW_TYPE == 4)
                vb0 = ResourceUnbackedSo0
                drawindexed = 12, 0, 0
            endif
            if $keep_else == 1
                vb0 = ResourceUnbackedSo0
                drawindexed = 6, 0, 0
            else
                drawindexed = 18, 0, 0
            endif
            if $rina_dyn == 1
                vb0 = ResourceBackedHairSo0
                drawindexed = 24, 0, 0
            endif
            """;
        var prodBody = """
            ib = ResourceHairIB
            if $hairso == 1 && @ps-t3 && (DRAW_TYPE == 2 || DRAW_TYPE == 4)
            else
                drawindexed = 48, 0, 0
            endif
            """;

        var matched = new List<(IbDrawInfo, CharacterPartProfile, PartDrawRange, VbGroupInfo?)>
        {
            (new IbDrawInfo("mod.ini", "TextureOverride_Consumer", consBody, "22222222", 0, 60, "ResourceBodyIB", null), bodyPart, bodyPart.Ranges[0], bodyVg),
            (new IbDrawInfo("mod.ini", "TextureOverride_Producer", prodBody, "11111111", 0, 48, "ResourceHairIB", null), hairPart, hairPart.Ranges[0], hairVg),
            // Unbacked producer: IsNullIb = true so it has NO emitted PreSkin UAV.
            (new IbDrawInfo("mod.ini", "TextureOverride_Skirt", "", "33333333", 0, 12, null, null, IsNullIb: true), unbackedPart, unbackedPart.Ranges[0], unbackedVg)
        };

        var (plan, vfs) = CreateSyntheticPlan(ini, profile, skin, matched);
        using var _ = vfs;

        CrossPartBorrowPass.Apply(plan);
        GeometryMergePass.Apply(plan);

        var consAfter = plan.LegacyMatch.MatchedDraws[0].Draw.Body;
        Assert.DoesNotContain("drawindexed = 12, 0, 0", consAfter, StringComparison.OrdinalIgnoreCase);
        // if/else chain must be preserved!
        Assert.Contains("if $keep_else == 1", consAfter, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("drawindexed = 18, 0, 0", consAfter, StringComparison.OrdinalIgnoreCase);
        // Backed dynamic borrow (Rina pattern) must remain intact and mark both PreSkins persistent!
        Assert.Contains("vb0 = ResourceBackedHairSo0", consAfter, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("pos_hair", plan.PersistentSkinnedOutPreSkinKeys);
        Assert.Contains("pos_body", plan.PersistentSkinnedOutPreSkinKeys);

        // Mirrored skip guard in Producer must be unwrapped to bare fallback draw.
        var prodAfter = plan.LegacyMatch.MatchedDraws[1].Draw.Body;
        Assert.DoesNotContain("$hairso == 1", prodAfter, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("else", prodAfter, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("drawindexed = 48, 0, 0", prodAfter, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("$hairso == 1 && @ps-t3 && (DRAW_TYPE == 2 || DRAW_TYPE == 4)", plan.StrippedUnmergedSo0Conditions);
    }

    [Fact]
    public void GeometryMergePass_PlansMultiIbDivergeBail_EmptySubpartSkip_AndUncoveredSubpartGuards()
    {
        var ini = """
            [ResourceIbA]
            type = Buffer
            format = DXGI_FORMAT_R16_UINT
            filename = a.ib

            [ResourceIbB]
            type = Buffer
            format = DXGI_FORMAT_R16_UINT
            filename = b.ib

            [ResourceAppendIb]
            type = Buffer
            format = DXGI_FORMAT_R16_UINT
            filename = append.ib

            [TextureOverride_MultiSeq]
            hash = 11111111
            ib = ResourceIbA
            drawindexed = 3, 0, 0
            ib = ResourceIbB
            drawindexed = 3, 0, 0

            [TextureOverride_MultiDiv]
            hash = 22222222
            if $alt == 1
                ib = ResourceIbA
            else
                ib = ResourceIbB
            endif
            drawindexed = 3, 0, 0

            [TextureOverride_MultiDivStd]
            hash = 22222223
            ib = ResourceIbA
            if $alt == 1
                ib = ResourceIbB
            endif
            drawindexed = 3, 0, 0

            [TextureOverride_BodyPrimary]
            hash = 33333333
            ib = ResourceIbA
            drawindexed = 3, 0, 0

            [TextureOverride_EmptyStub]
            hash = 33333333

            [TextureOverride_AppendHair]
            hash = 44444444
            ib = ResourceAppendIb
            drawindexed = 3, 0, 0
            """;

        var seqPart = MakePart("Seq", "11111111", "pos_seq", [new PartDrawRange("SeqA", 0, 3)]);
        var divPart = MakePart("Div", "22222222", "pos_div", [new PartDrawRange("DivA", 0, 3)]);
        var divStdPart = MakePart("DivStd", "22222223", "pos_divstd", [new PartDrawRange("DivStdA", 0, 3)]);
        // Body has covered BodyA (with real IB replacing pos_body), covered empty stub BodyB (Remielle BodyB pattern),
        // and uncovered BodyC -> BodyC must be UncoveredSkip.
        var bodyPart = MakePart("Body", "33333333", "pos_body", [
            new PartDrawRange("BodyA", 0, 30),
            new PartDrawRange("BodyB", 30, 60),
            new PartDrawRange("BodyC", 90, 30)
        ]);
        // Hair has append-only IB (minVertex > 0) -> HairB must be PreserveVanillaSubpart = true.
        var hairPart = MakePart("Hair", "44444444", "pos_hair", [
            new PartDrawRange("HairA", 0, 3),
            new PartDrawRange("HairB", 3, 60)
        ]);
        // Shared Unity post-process quad sharing pos_body -> MUST be skipped from UncoveredSubpartPlans!
        var quadPart = MakePart("PostQuad", "a354e7dd", "pos_body", [new PartDrawRange("QuadA", 0, 6)]);
        // Sibling unmatched tiny 6-index quad sharing pos_body -> MUST be skipped!
        var tinySiblingPart = MakePart("TinySib", "99999999", "pos_body", [new PartDrawRange("TinyA", 0, 6)]);

        var skin = MakeSkin(seqPart, divPart, divStdPart, bodyPart, hairPart, quadPart, tinySiblingPart);
        var profile = MakeProfile(skin);

        var seqVg = new VbGroupInfo("mod.ini", "VB_Seq", "", "vb_seq", "ResP", "ResB", null, null, [], []);
        var divVg = new VbGroupInfo("mod.ini", "VB_Div", "", "vb_div", "ResP", "ResB", null, null, [], []);
        var divStdVg = new VbGroupInfo("mod.ini", "VB_DivStd", "", "vb_divstd", "ResP", "ResB", null, null, [], []);
        var bodyVg = new VbGroupInfo("mod.ini", "VB_Body", "", "vb_body", "ResP", "ResB", null, null, [], []);
        var hairVg = new VbGroupInfo("mod.ini", "VB_Hair", "", "vb_hair", "ResP", "ResB", null, null, [], []);

        var seqBody = "ib = ResourceIbA\ndrawindexed = 3, 0, 0\nib = ResourceIbB\ndrawindexed = 3, 0, 0";
        var divBody = "if $alt == 1\n    ib = ResourceIbA\nelse\n    ib = ResourceIbB\nendif\ndrawindexed = 3, 0, 0";
        var divStdBody = "ib = ResourceIbA\nif $alt == 1\n    ib = ResourceIbB\nendif\ndrawindexed = 3, 0, 0";
        var hairBody = "ib = ResourceAppendIb\ndrawindexed = 3, 0, 0";

        var matched = new List<(IbDrawInfo, CharacterPartProfile, PartDrawRange, VbGroupInfo?)>
        {
            (new IbDrawInfo("mod.ini", "TextureOverride_MultiSeq", seqBody, "11111111", 0, 3, "ResourceIbA", null), seqPart, seqPart.Ranges[0], seqVg),
            (new IbDrawInfo("mod.ini", "TextureOverride_MultiDiv", divBody, "22222222", 0, 3, "ResourceIbA", null), divPart, divPart.Ranges[0], divVg),
            (new IbDrawInfo("mod.ini", "TextureOverride_MultiDivStd", divStdBody, "22222223", 0, 3, "ResourceIbA", null), divStdPart, divStdPart.Ranges[0], divStdVg),
            (new IbDrawInfo("mod.ini", "TextureOverride_BodyPrimary", "ib = ResourceIbA\ndrawindexed = 3, 0, 0", "33333333", 0, 30, "ResourceIbA", null), bodyPart, bodyPart.Ranges[0], bodyVg),
            (new IbDrawInfo("mod.ini", "TextureOverride_EmptyStub", "", "33333333", 30, 60, null, null), bodyPart, bodyPart.Ranges[1], bodyVg),
            (new IbDrawInfo("mod.ini", "TextureOverride_AppendHair", hairBody, "44444444", 0, 3, "ResourceAppendIb", null), hairPart, hairPart.Ranges[0], hairVg)
        };

        var extraFiles = new Dictionary<string, byte[]>
        {
            ["a.ib"] = MakeIndicesU16(0, 1, 2),
            ["b.ib"] = MakeIndicesU16(3, 4, 5),
            ["append.ib"] = MakeIndicesU16(100, 101, 102)
        };

        var (plan, vfs) = CreateSyntheticPlan(ini, profile, skin, matched, extraFiles);
        using var _ = vfs;

        CrossPartBorrowPass.Apply(plan);
        GeometryMergePass.Apply(plan);

        // Sequential multi-IB planned cleanly with 6 total indices and R16 output.
        var seqGeom = plan.DrawPlans[0].GeometryMerge!;
        Assert.NotNull(seqGeom.MultiIbStaticPlan);
        Assert.Equal(6, seqGeom.MultiIbStaticPlan!.TotalIndexCount);
        Assert.Equal("r16_uint", seqGeom.MultiIbStaticPlan.OutputFormat);
        Assert.False(seqGeom.KeepInPlaceMultiIbLayout);

        // Diverging if/else multi-IB (ConditionalGeometryDraw) must keep in-place layout.
        var divGeom = plan.DrawPlans[1].GeometryMerge!;
        Assert.Equal(CompiledDrawKind.ConditionalGeometryDraw, divGeom.DrawKind);
        Assert.Null(divGeom.MultiIbStaticPlan);
        Assert.True(divGeom.KeepInPlaceMultiIbLayout);

        // Diverging if multi-IB on StandardGeometry must invoke TryPlanSequentialMultiIbMergeAst, bail, and keep in-place layout.
        var divStdGeom = plan.DrawPlans[2].GeometryMerge!;
        Assert.Equal(CompiledDrawKind.StandardGeometry, divStdGeom.DrawKind);
        Assert.Null(divStdGeom.MultiIbStaticPlan);
        Assert.True(divStdGeom.KeepInPlaceMultiIbLayout);

        // Replaced PreSkin empty stub (Remielle BodyB pattern) -> ReplacedPreSkinEmptySubpartSkip!
        var emptyGeom = plan.DrawPlans[4].GeometryMerge!;
        Assert.Equal(CompiledDrawKind.ReplacedPreSkinEmptySubpartSkip, emptyGeom.DrawKind);

        // Uncovered subparts:
        // - BodyC -> UncoveredSkip (PreserveVanillaSubpart = false)
        // - HairB -> PreserveVanillaSubpart = true (append-only IB minVertex == 100 > 0)
        // - PostQuad (a354e7dd) and TinySib (unmatched 0,6) MUST NOT appear!
        Assert.Contains(plan.UncoveredSubpartPlans, u => u.Part.PartId == "Body" && u.Range.SubpartName == "BodyC" && !u.PreserveVanillaSubpart);
        Assert.Contains(plan.UncoveredSubpartPlans, u => u.Part.PartId == "Hair" && u.Range.SubpartName == "HairB" && u.PreserveVanillaSubpart);
        Assert.DoesNotContain(plan.UncoveredSubpartPlans, u => u.Part.PartId == "PostQuad");
        Assert.DoesNotContain(plan.UncoveredSubpartPlans, u => u.Part.PartId == "TinySib");
    }

    [Fact]
    public void ResolveVbGroup_NeverBorrowsSingleSameIniVbOwnedByAnotherPart()
    {
        // Reproduces Lindverne Christmas Dress (f1966f): Body replaces VB+IB, while Part3 (horns) only replaces IB
        // to trim triangles from the vanilla Part3 mesh. Step 4 fallback must NOT attach Body's VB to Part3.
        var bodyPart = new CharacterPartProfile(
            "Body", "Body", "d2e39bd7",
            [new PartDrawRange("BodyA", 0, 64986)],
            new PreSkinSignature("0e413398e86f7c2d", "6eba7275", "c5f31d7d", 2, 32, 64),
            ["c0975bbf"],
            ["8688f9f0", "a41c9122", "c59ac6f0"]);
        var part3 = new CharacterPartProfile(
            "Part3", "Part3", "9ff84e67",
            [new PartDrawRange("Part3A", 0, 16581)],
            new PreSkinSignature("0e413398e86f7c2d", "ce8bd5e8", "6930a8a6", 2, 32, 64),
            ["41a44a7a"],
            ["66e6b18b", "3e284fd1"]);
        var skin = new CharacterSkinProfile("default", "Default", ["default"], "3.4.0", [bodyPart, part3], []);

        var bodyVb = new VbGroupInfo(
            "mod.ini",
            "TextureOverrideCuerpoBlend",
            "vb0 = ResPos\nvb2 = ResBlend\nDraw = 100, 0",
            "8688f9f0",
            "ResPos",
            "ResBlend",
            "ResTc",
            null,
            [],
            [new VbVariantPair(null, "ResPos", "ResBlend")],
            "a41c9122",
            null,
            null,
            "c59ac6f0");
        var bodyDraw = new IbDrawInfo("mod.ini", "TextureOverrideCuerpoA", "ib = ResBodyIb\ndrawindexed = 100, 0, 0", "c0975bbf", 0, 64986, "ResBodyIb", null, false, []);
        var hornsDraw = new IbDrawInfo("mod.ini", "TextureOverrideCuernosA", "ib = ResHornsIb\ndrawindexed = 50, 0, 0", "41a44a7a", 0, 16581, "ResHornsIb", null, false, []);

        var bodyResolved = Dx11ProfileMatcher.ResolveVbGroup(bodyDraw, bodyPart, [bodyVb], [], skin);
        var hornsResolved = Dx11ProfileMatcher.ResolveVbGroup(hornsDraw, part3, [bodyVb], [], skin);

        Assert.Same(bodyVb, bodyResolved);
        Assert.Null(hornsResolved);
    }
}
