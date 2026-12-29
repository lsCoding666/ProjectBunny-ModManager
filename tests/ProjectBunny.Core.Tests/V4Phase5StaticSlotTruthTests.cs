using System.Text.Json;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Emit;
using ProjectBunny.Core.Services.ConverterV4.Graph;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class V4Phase5StaticSlotTruthTests : IDisposable
{
    private readonly string _tempRoot;

    public V4Phase5StaticSlotTruthTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"pb-phase5-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void PbCoreIni_DefinesCensorHint_BypassesHeuristic_ResetsOnExit_AndPreservesMultiPassRouting()
    {
        var gameDir = Path.Combine(_tempRoot, "core-hint");
        Directory.CreateDirectory(gameDir);

        Dx12ModService.EnsureSharedCoreFiles(gameDir);
        var coreIni = File.ReadAllText(Path.Combine(gameDir, Dx12ModService.CoreIniRelativePath));

        Assert.Contains("global $censor_hint = -1", coreIni, StringComparison.OrdinalIgnoreCase);

        var setTexStart = coreIni.IndexOf("[CommandListSetTextures]", StringComparison.OrdinalIgnoreCase);
        var setTexEnd = coreIni.IndexOf("[CustomShaderTTLBlend]", setTexStart, StringComparison.OrdinalIgnoreCase);
        Assert.True(setTexStart >= 0 && setTexEnd > setTexStart);
        var setTex = coreIni[setTexStart..setTexEnd];

        // Multi-pass routing must stay intact.
        Assert.Contains("if ps == 2", setTex, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("elif ps == 4", setTex, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("elif ps == 3", setTex, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ps-t4->format == 53 || ps-t4->format == 54 || ps-t4->format == 56", setTex, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("if $pb_is_color_pass == 0", setTex, StringComparison.OrdinalIgnoreCase);

        // Explicit hint bypass must precede heuristics.
        var hint0Idx = setTex.IndexOf("if $censor_hint == 0", StringComparison.OrdinalIgnoreCase);
        var hint1Idx = setTex.IndexOf("elif $censor_hint == 1", StringComparison.OrdinalIgnoreCase);
        var fmt29Idx = setTex.IndexOf("elif ps-t5->format == 29", StringComparison.OrdinalIgnoreCase);
        var fmt99Idx = setTex.IndexOf("elif ps-t5->format == 99", StringComparison.OrdinalIgnoreCase);
        Assert.True(hint0Idx > 0 && hint1Idx > hint0Idx && fmt29Idx > hint1Idx && fmt99Idx > fmt29Idx);

        // Hint must reset unconditionally after GlowMap = null so it never leaks.
        var glowNullIdx = setTex.LastIndexOf(@"Resource\PB\GlowMap = null", StringComparison.OrdinalIgnoreCase);
        var resetIdx = setTex.LastIndexOf("$censor_hint = -1", StringComparison.OrdinalIgnoreCase);
        Assert.True(glowNullIdx > 0 && resetIdx > glowNullIdx);
    }

    [Fact]
    public void CharacterPartProfile_JsonOmitsNullCensorFields_AndPreservesOnMerge()
    {
        var jsonOpts = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        var legacyJson = """
        {
          "partId": "Body",
          "displayName": "Body",
          "dx12IbHash": "11112222",
          "ranges": [{ "subpartName": "BodyA", "firstIndex": 0, "indexCount": 300 }],
          "textureSlotMap": null
        }
        """;

        var deserialized = JsonSerializer.Deserialize<CharacterPartProfile>(legacyJson, jsonOpts)!;
        Assert.Null(deserialized.HasCensorSlotOffset);
        Assert.Null(deserialized.Dx12SlotLayouts);

        var reserialized = JsonSerializer.Serialize(deserialized, jsonOpts);
        Assert.DoesNotContain("hasCensorSlotOffset", reserialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("dx12SlotLayouts", reserialized, StringComparison.OrdinalIgnoreCase);

        var layouts = new Dictionary<string, TextureSlotLayout>(StringComparer.OrdinalIgnoreCase)
        {
            ["ps-t3"] = new("Diffuse", 71, 2048, 2048, 1),
            ["ps-t5"] = new("Censor", 29, 4, 4, 1)
        };
        var existing = deserialized with { HasCensorSlotOffset = true, Dx12SlotLayouts = layouts };
        var encoded = JsonSerializer.Serialize(existing, jsonOpts);
        Assert.Contains("\"hasCensorSlotOffset\": true", encoded, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"dx12SlotLayouts\"", encoded, StringComparison.OrdinalIgnoreCase);

        // Merge with incoming null must preserve curated values.
        var merged = CharacterProfileService.MergePartPreservingHistory(existing, deserialized);
        Assert.True(merged.HasCensorSlotOffset);
        Assert.NotNull(merged.Dx12SlotLayouts);
        Assert.Equal("Censor", merged.Dx12SlotLayouts!["ps-t5"].Role);
    }

    [Fact]
    public void ExtractFromSkinProbeJson_ClassifiesPsSrvsTruth_HandlesConflictAndMissing_AndPreservesOnSave()
    {
        var probeJson = """
        {
          "schema": "projectbunny.dx12.skin_probe.v1",
          "probe_id": 9,
          "status": { "state": "ready", "native_palette_views": true },
          "preskins": [
            {
              "id": 0, "cs": "0e413398e86f7c2d",
              "srvs": [
                { "slot": 0, "hash": "11111111", "stride": 40, "elements": 100 },
                { "slot": 1, "hash": "22222222", "stride": 32, "elements": 100 },
                { "slot": 2, "hash": "33333333", "stride": 64, "elements": 20 }
              ],
              "inferred": { "position_slot": 0, "blend_slot": 1, "blend_stride": 32, "palette_slot": 2 }
            },
            {
              "id": 1, "cs": "0e413398e86f7c2d",
              "srvs": [
                { "slot": 0, "hash": "44444444", "stride": 40, "elements": 100 },
                { "slot": 1, "hash": "55555555", "stride": 32, "elements": 100 },
                { "slot": 2, "hash": "66666666", "stride": 64, "elements": 20 }
              ],
              "inferred": { "position_slot": 0, "blend_slot": 1, "blend_stride": 32, "palette_slot": 2 }
            },
            {
              "id": 2, "cs": "0e413398e86f7c2d",
              "srvs": [
                { "slot": 0, "hash": "77777777", "stride": 40, "elements": 100 },
                { "slot": 1, "hash": "88888888", "stride": 32, "elements": 100 },
                { "slot": 2, "hash": "99999999", "stride": 64, "elements": 20 }
              ],
              "inferred": { "position_slot": 0, "blend_slot": 1, "blend_stride": 32, "palette_slot": 2 }
            },
            {
              "id": 3, "cs": "0e413398e86f7c2d",
              "srvs": [
                { "slot": 0, "hash": "aaaa1111", "stride": 40, "elements": 100 },
                { "slot": 1, "hash": "bbbb2222", "stride": 32, "elements": 100 },
                { "slot": 2, "hash": "cccc3333", "stride": 64, "elements": 20 }
              ],
              "inferred": { "position_slot": 0, "blend_slot": 1, "blend_stride": 32, "palette_slot": 2 }
            },
            {
              "id": 4, "cs": "0e413398e86f7c2d",
              "srvs": [
                { "slot": 0, "hash": "dddd4444", "stride": 40, "elements": 100 },
                { "slot": 1, "hash": "eeee5555", "stride": 32, "elements": 100 },
                { "slot": 2, "hash": "ffff6666", "stride": 64, "elements": 20 }
              ],
              "inferred": { "position_slot": 0, "blend_slot": 1, "blend_stride": 32, "palette_slot": 2 }
            }
          ],
          "draws": [
            {
              "ib": { "hash": "aa000001" }, "first": 0, "count": 50000, "instances": 1, "ps": "36b2c3c37e57ca47", "preskin_id": 0,
              "ps_srvs": [
                { "slot": 3, "format": 71, "width": 2048, "height": 2048, "array": 1 },
                { "slot": 4, "format": 98, "width": 1024, "height": 1024, "array": 1 },
                { "slot": 5, "format": 29, "width": 4, "height": 4, "array": 1 },
                { "slot": 6, "format": 98, "width": 1024, "height": 1024, "array": 1 },
                { "slot": 7, "format": 98, "width": 1024, "height": 1024, "array": 1 }
              ]
            },
            {
              "ib": { "hash": "aa000002" }, "first": 0, "count": 40000, "instances": 1, "ps": "36b2c3c37e57ca47", "preskin_id": 1,
              "ps_srvs": [
                { "slot": 3, "format": 71, "width": 2048, "height": 2048, "array": 1 },
                { "slot": 4, "format": 98, "width": 1024, "height": 1024, "array": 1 },
                { "slot": 5, "format": 99, "width": 1024, "height": 1024, "array": 1 },
                { "slot": 6, "format": 98, "width": 1024, "height": 1024, "array": 1 },
                { "slot": 7, "format": 98, "width": 1024, "height": 1024, "array": 1 }
              ]
            },
            {
              "ib": { "hash": "aa000003" }, "first": 0, "count": 30000, "instances": 1, "ps": "36b2c3c37e57ca47", "preskin_id": 2,
              "ps_srvs": [
                { "slot": 3, "format": 71, "width": 2048, "height": 2048, "array": 1 },
                { "slot": 4, "format": 98, "width": 1024, "height": 1024, "array": 1 },
                { "slot": 5, "format": 98, "width": 1024, "height": 1024, "array": 1 },
                { "slot": 6, "format": 98, "width": 1024, "height": 1024, "array": 1 }
              ]
            },
            {
              "ib": { "hash": "aa000004" }, "first": 0, "count": 20000, "instances": 1, "ps": "36b2c3c37e57ca47", "preskin_id": 3,
              "ps_srvs": [
                { "slot": 3, "format": 71, "width": 2048, "height": 2048, "array": 1 },
                { "slot": 4, "format": 98, "width": 1024, "height": 1024, "array": 1 },
                { "slot": 5, "format": 29, "width": 4, "height": 4, "array": 1 },
                { "slot": 6, "format": 98, "width": 1024, "height": 1024, "array": 1 }
              ]
            },
            {
              "ib": { "hash": "aa000004" }, "first": 20000, "count": 5000, "instances": 1, "ps": "36b2c3c37e57ca47", "preskin_id": 3,
              "ps_srvs": [
                { "slot": 3, "format": 71, "width": 2048, "height": 2048, "array": 1 },
                { "slot": 4, "format": 98, "width": 1024, "height": 1024, "array": 1 },
                { "slot": 5, "format": 98, "width": 1024, "height": 1024, "array": 1 },
                { "slot": 6, "format": 98, "width": 1024, "height": 1024, "array": 1 }
              ]
            },
            {
              "ib": { "hash": "aa000005" }, "first": 0, "count": 10000, "instances": 1, "ps": "36b2c3c37e57ca47", "preskin_id": 4
            }
          ],
          "shader_layouts": {}
        }
        """;

        var userProfilesDir = Path.Combine(_tempRoot, "profiles");
        var profileService = new CharacterProfileService(userProfilesDirectory: userProfilesDir);
        var extractor = new FrameProfileExtractorService(profileService);

        var result = extractor.ExtractFromSkinProbeJson(probeJson, "phase5-probe.json");

        var fmt29Part = result.Parts.Single(p => p.Dx12IbHash == "aa000001");
        Assert.True(fmt29Part.HasCensorSlotOffset);
        Assert.Equal("Censor", fmt29Part.Dx12SlotLayouts!["ps-t5"].Role);
        Assert.Equal("LightMap", fmt29Part.Dx12SlotLayouts["ps-t6"].Role);

        var fmt99Part = result.Parts.Single(p => p.Dx12IbHash == "aa000002");
        Assert.True(fmt99Part.HasCensorSlotOffset);
        Assert.Equal("Censor", fmt99Part.Dx12SlotLayouts!["ps-t5"].Role);
        Assert.Equal("MaterialMap", fmt99Part.Dx12SlotLayouts["ps-t7"].Role);

        var nonCensorPart = result.Parts.Single(p => p.Dx12IbHash == "aa000003");
        Assert.False(nonCensorPart.HasCensorSlotOffset);
        Assert.Equal("LightMap", nonCensorPart.Dx12SlotLayouts!["ps-t5"].Role);
        Assert.Equal("MaterialMap", nonCensorPart.Dx12SlotLayouts["ps-t6"].Role);

        var conflictPart = result.Parts.Single(p => p.Dx12IbHash == "aa000004");
        Assert.Null(conflictPart.HasCensorSlotOffset);
        Assert.Null(conflictPart.Dx12SlotLayouts);

        var missingPart = result.Parts.Single(p => p.Dx12IbHash == "aa000005");
        Assert.Null(missingPart.HasCensorSlotOffset);
        Assert.Null(missingPart.Dx12SlotLayouts);

        // Save initial truth, then re-merge with incoming null -> preserved in both merge & replace modes.
        extractor.MergeAndSaveCapturedSkin(
            "phase5-char", "Phase5Char", "default", "Default", "3.4.0",
            [fmt29Part.ToPartProfile()],
            outputDirectory: userProfilesDir);

        var nullIncoming = fmt29Part.ToPartProfile() with { HasCensorSlotOffset = null, Dx12SlotLayouts = null };
        var merged = extractor.MergeAndSaveCapturedSkin(
            "phase5-char", "Phase5Char", "default", "Default", "3.4.0",
            [nullIncoming],
            outputDirectory: userProfilesDir,
            replaceExistingParts: false);
        Assert.True(merged.Skins[0].Parts[0].HasCensorSlotOffset);
        Assert.NotNull(merged.Skins[0].Parts[0].Dx12SlotLayouts);

        var replaced = extractor.MergeAndSaveCapturedSkin(
            "phase5-char", "Phase5Char", "default", "Default", "3.4.0",
            [nullIncoming],
            outputDirectory: userProfilesDir,
            replaceExistingParts: true);
        Assert.True(replaced.Skins[0].Parts[0].HasCensorSlotOffset);
        Assert.NotNull(replaced.Skins[0].Parts[0].Dx12SlotLayouts);
    }

    [Fact]
    public void SetTexturesFlushOp_EmitsCensorHintOnlyWhenKnown_AndDedupRespectsHint()
    {
        var printed = LoweredDrawOpPrinter.PrintOps([
            new SetTexturesFlushOp(LoweredDrawPhase.Normal, CensorHint: null),
            new SetTexturesFlushOp(LoweredDrawPhase.Normal, CensorHint: 0),
            new SetTexturesFlushOp(LoweredDrawPhase.Post, CensorHint: 1)
        ]);

        var lines = printed.Split('\n').Select(l => l.Trim()).ToArray();
        Assert.Equal(
            [
                @"run = CommandList\PB\SetTextures",
                @"$\PB\censor_hint = 0",
                @"run = CommandList\PB\SetTextures",
                @"post $\PB\censor_hint = 1",
                @"post run = CommandList\PB\SetTextures"
            ],
            lines);

        var optimized = PresentAndControlFlowPass.OptimizeDrawOps([
            new SetTexturesFlushOp(LoweredDrawPhase.Normal, CensorHint: 0),
            new SetTexturesFlushOp(LoweredDrawPhase.Normal, CensorHint: 0),
            new SetTexturesFlushOp(LoweredDrawPhase.Normal, CensorHint: 1),
            new SetTexturesFlushOp(LoweredDrawPhase.Normal, CensorHint: null)
        ]);
        var flushes = optimized.OfType<SetTexturesFlushOp>().ToList();
        Assert.Equal(3, flushes.Count);
        Assert.Equal(0, flushes[0].CensorHint);
        Assert.Equal(1, flushes[1].CensorHint);
        Assert.Null(flushes[2].CensorHint);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public void DrawLoweringPass_PropagatesPartCensorHintToSetTexturesFlushOp(bool? hasCensor, int? expectedHint)
    {
        var doc = IniParser.Parse(
            """
            [TextureOverrideBody]
            ps-t3 = ResourceBodyDiffuse
            drawindexed = 300, 0, 0
            """,
            "phase5-test.ini");

        var ctx = new DrawLoweringContext(
            Mode: DrawLoweringMode.Draw3D,
            SlotMap: null,
            DrawRemap: null,
            LineDrawRemap: null,
            IbRenameMap: null,
            Vb0RenameMap: null,
            Vb1RenameMap: null,
            Vb2RenameMap: null,
            KnownResourceNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ResourceBodyDiffuse" },
            StrippedSections: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            CopyBlockedResources: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            UiSavedSlotResources: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            PreservedCbPatchResources: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            PbSlotSettingCmdLists: null,
            DrawingCmdLists: null,
            TtlDrawingHelpers: null,
            TtlNeedsCallerMaskHelpers: null,
            ConditionalIbPrependedOps: null,
            AppendDrawAutoAfterConditionalIb: false,
            UseFaceOutlineRouting: false,
            UseSharedCoreFallbackResources: true,
            EnableRabbitFxRouting: false,
            IsTopLevelDrawOverride: true,
            InitialHasPendingPbSlots: false,
            TargetSlotOverride: null,
            ReferencedResources: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            ReferencedCustomShaders: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            HasCensorSlotOffset: hasCensor);

        var ops = DrawLoweringPass.LowerSection(doc.Sections[0].Statements, ctx);
        var flush = Assert.Single(ops.OfType<SetTexturesFlushOp>());
        Assert.Equal(expectedHint, flush.CensorHint);

        var printed = LoweredDrawOpPrinter.PrintOps(ops);
        if (expectedHint is null)
        {
            Assert.DoesNotContain("censor_hint", printed, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            Assert.Contains($@"$\PB\censor_hint = {expectedHint.Value}", printed, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void V4_PrintTextOverlay_AndWengineFx_SynthesizesDdsAndMapsGlowMap()
    {
        var modDir = Path.Combine(_tempRoot, "printtext-mod");
        Directory.CreateDirectory(modDir);

        var ini = """
        [Constants]
        global $active = 0
        global $help = 0

        [Present]
        post $active = 0
        run = CommandListHelpText

        [KeyHelp]
        condition = $active == 1
        key = CTRL ALT 1
        type = cycle
        $help = 0,1

        [CommandListHelpText]
        if $help == 1 && $active == 1
            Resource\ZZMIv1\Text = ref ResourceHelpText
            Resource\ZZMIv1\TextParams = ref ResourceHelpTextParams
            run = CommandList\ZZMIv1\PrintText
        elif $help == 1 && $active == 0
            $help = 0
        endif

        [ResourceHelpText]
        type = buffer
        format = R8_UINT
        filename = HelpText.buf

        [ResourceHelpTextParams]
        type = StructuredBuffer
        array = 1
        data = R32_FLOAT -0.95 +0.91 -0.48 -0.91  0.86 0.86 0.86 1  0.2 0.2 0.2 1  0.02 0.05  1 3  1 1

        [TextureOverrideBodyBlend]
        hash = 8688f9f0
        handling = skip
        vb2 = ResourceBodyBlend
        if DRAW_TYPE == 1
            vb0 = ResourceBodyPos
            draw = 3, 0
            $active = 1
        endif

        [TextureOverrideBodyTexcoord]
        hash = a41c9122
        vb1 = ResourceBodyTex

        [TextureOverrideBodyA]
        hash = c0975bbf
        match_first_index = 0
        ib = ResourceBodyIB
        Resource\ZZMI\Diffuse = ref ResourceBodyDiff
        Resource\ZZMI\WengineFX = ref ResourceBodyWengineFX
        run = CommandList\ZZMI\SetTextures
        drawindexed = 3, 0, 0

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

        [ResourceBodyWengineFX]
        filename = fx.dds
        """;

        File.WriteAllText(Path.Combine(modDir, "mod.ini"), ini);
        File.WriteAllText(Path.Combine(modDir, "HelpText.buf"), ">>> Test Menu <<<\nPress [ F ] to toggle\n");
        File.WriteAllBytes(Path.Combine(modDir, "p.buf"), new byte[3 * 40]);
        File.WriteAllBytes(Path.Combine(modDir, "b.buf"), new byte[3 * 32]);
        File.WriteAllBytes(Path.Combine(modDir, "t.buf"), new byte[3 * 20]);
        File.WriteAllBytes(Path.Combine(modDir, "i.ib"), [0, 0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 0]);
        File.WriteAllBytes(Path.Combine(modDir, "d.dds"), [0x44, 0x44, 0x53, 0x20]);
        File.WriteAllBytes(Path.Combine(modDir, "fx.dds"), [0x44, 0x44, 0x53, 0x20]);

        var outZip = Path.Combine(_tempRoot, "out.zip");
        var profilesDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "profiles"));
        var profileSvc = new CharacterProfileService(
            [profilesDir],
            userProfilesDirectory: Path.Combine(_tempRoot, "u"),
            remoteProfilesDirectory: Path.Combine(_tempRoot, "r"));
        var v4 = new ProjectBunny.Core.Services.ConverterV4.V4ConverterService(profileSvc);
        var res = v4.ConvertToDx12Zip(modDir, outZip, new AutoConvertOptions());

        Assert.True(res.Success, res.Message);
        using var z = System.IO.Compression.ZipFile.OpenRead(outZip);
        Assert.Contains(z.Entries, e => e.FullName.EndsWith("V4_PrintText_0.dds", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(z.Entries, e => e.FullName.EndsWith("generic_draw_2d_dx12.hlsl", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(z.Entries, e => e.FullName.EndsWith("fx.dds", StringComparison.OrdinalIgnoreCase));

        using var sr = new StreamReader(z.GetEntry("port_v2.ini")!.Open());
        var portIni = sr.ReadToEnd();
        Assert.Contains("[CustomShader_V4_PrintText_0]", portIni);
        Assert.Contains("[Resource_V4_PrintText_0]", portIni);
        Assert.Contains(@"Resource\PB\GlowMap = ref ResourceBodyWengineFX", portIni);
    }

    [Fact]
    public void MergeSkinPreservingHistory_PreservesCuratedPartIds_AndShiftsNewCollidingIbToPartN()
    {
        var existing = new CharacterSkinProfile(
            "default",
            "Default",
            ["default"],
            "3.4.0",
            [
                new CharacterPartProfile("Body", "Body", "11111111", [new PartDrawRange("BodyA", 0, 100)]),
                new CharacterPartProfile("Hair", "Hair", "22222222", [new PartDrawRange("HairA", 0, 80)]),
                new CharacterPartProfile("Face", "Face", "33333333", [new PartDrawRange("FaceA", 0, 60)])
            ]);

        // Fresh capture inserts a new combat wing IB ahead of Hair, shifting Hair->Part4 and Face->Part5.
        var updated = new CharacterSkinProfile(
            "default",
            "Default",
            ["default"],
            "3.4.0",
            [
                new CharacterPartProfile("Body", "Body", "11111111", [new PartDrawRange("BodyA", 0, 100)]),
                new CharacterPartProfile("Hair", "Hair", "99999999", [new PartDrawRange("HairA", 0, 90)]),
                new CharacterPartProfile("Part4", "Part4", "22222222", [new PartDrawRange("Part4A", 0, 80)]),
                new CharacterPartProfile("Part5", "Part5", "33333333", [new PartDrawRange("Part5A", 0, 60)])
            ]);

        var merged = CharacterProfileService.MergeSkinPreservingHistory(existing, updated);
        var byIb = merged.Parts.ToDictionary(p => p.Dx12IbHash, StringComparer.OrdinalIgnoreCase);

        Assert.Equal("Hair", byIb["22222222"].PartId);
        Assert.Equal("Face", byIb["33333333"].PartId);
        Assert.StartsWith("Part", byIb["99999999"].PartId, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(4, merged.Parts.Select(p => p.PartId).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void V4_ExternalDeltaTime_AndBodyCSkipLightMap_LowerCleanly()
    {
        var modDir = Path.Combine(_tempRoot, "dt-bodyc-mod");
        Directory.CreateDirectory(modDir);

        var ini = """
        [Constants]
        global $hue = 0

        [Present]
        $hue = $hue + $\Time\DeltaTime * 50
        if $hue > 360
            $hue = 0
        endif

        [TextureOverrideBodyBlend]
        hash = 8688f9f0
        handling = skip
        vb2 = ResourceBodyBlend
        if DRAW_TYPE == 1
            vb0 = ResourceBodyPos
            draw = 3, 0
        endif

        [TextureOverrideBodyTexcoord]
        hash = a41c9122
        vb1 = ResourceBodyTex

        [TextureOverrideBodyC]
        hash = c0975bbf
        match_first_index = 70746
        ib = ResourceBodyIB
        Resource\ZZMI\Diffuse = ref ResourceBodyDiff
        Resource\ZZMI\LightMap = ref ResourceBodyLight
        Resource\ZZMI\MaterialMap = ref ResourceBodyMat
        run = CommandList\ZZMI\SetTextures
        drawindexed = 3, 0, 0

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

        [ResourceBodyLight]
        filename = l.dds

        [ResourceBodyMat]
        filename = m.dds
        """;

        File.WriteAllText(Path.Combine(modDir, "mod.ini"), ini);
        File.WriteAllBytes(Path.Combine(modDir, "p.buf"), new byte[3 * 40]);
        File.WriteAllBytes(Path.Combine(modDir, "b.buf"), new byte[3 * 32]);
        File.WriteAllBytes(Path.Combine(modDir, "t.buf"), new byte[3 * 20]);
        File.WriteAllBytes(Path.Combine(modDir, "i.ib"), [0, 0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 0]);
        File.WriteAllBytes(Path.Combine(modDir, "d.dds"), [0x44, 0x44, 0x53, 0x20]);
        File.WriteAllBytes(Path.Combine(modDir, "l.dds"), [0x44, 0x44, 0x53, 0x20]);
        File.WriteAllBytes(Path.Combine(modDir, "m.dds"), [0x44, 0x44, 0x53, 0x20]);

        var outZip = Path.Combine(_tempRoot, "dt-bodyc-out.zip");
        var profilesDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "profiles"));
        var profileSvc = new CharacterProfileService(
            [profilesDir],
            userProfilesDirectory: Path.Combine(_tempRoot, "u"),
            remoteProfilesDirectory: Path.Combine(_tempRoot, "r"));
        var lind = profileSvc.LoadAllProfiles().First(p => p.Id == "lindverne");
        var bodyC = lind.Skins.First(s => s.SkinId == "default").Parts.First(p => p.PartId == "Body").Ranges.First(r => r.SubpartName == "BodyC");
        Assert.True(bodyC.SkipPbSlots is { Count: > 0 }, $"BodyC.SkipPbSlots is null/empty! profilesDir={profilesDir}");
        var v4 = new ProjectBunny.Core.Services.ConverterV4.V4ConverterService(profileSvc);
        var res = v4.ConvertToDx12Zip(modDir, outZip, new AutoConvertOptions());

        Assert.True(res.Success, res.Message);
        using var z = System.IO.Compression.ZipFile.OpenRead(outZip);
        using var sr = new StreamReader(z.GetEntry("port_v2.ini")!.Open());
        var portIni = sr.ReadToEnd();
        Assert.Contains("[TextureOverride_Body_BodyC_", portIni);
        Assert.DoesNotContain(@"\Time\DeltaTime", portIni, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("$pb_v4_dt", portIni);
        Assert.Contains(@"Resource\PB\Diffuse = ref ResourceBodyDiff", portIni);
        Assert.Contains(@"Resource\PB\MaterialMap = ref ResourceBodyMat", portIni);
        Assert.DoesNotContain(@"Resource\PB\LightMap = ref ResourceBodyLight", portIni);
        Assert.Contains(@"$\PB\skip_lightmap = 1", portIni);
        // Under shared pb_core.ini mode, global outline PS filters (filter_index=2) live in pb_core.ini (SSOT)
        // rather than duplicating into every mod's port_v2.ini.
        Assert.DoesNotContain("hash = 6ca74992200d35ca", portIni);
        var coreGameDir = Path.Combine(_tempRoot, "core-check-1");
        Directory.CreateDirectory(coreGameDir);
        Dx12ModService.EnsureSharedCoreFiles(coreGameDir);
        var coreIni = File.ReadAllText(Path.Combine(coreGameDir, Dx12ModService.CoreIniRelativePath), System.Text.Encoding.UTF8);
        Assert.Contains("hash = 6ca74992200d35ca", coreIni);
        Assert.Contains("hash = 1535d3f1a8b3e11f", coreIni);
        Assert.Contains("hash = fbbfc85f9f7cf461", coreIni);
    }

    [Fact]
    public void V4_EmitsOverworldCharColorAndOutlineShaderFilters_WhenSlotFixColorPredicateUsed()
    {
        var modDir = Path.Combine(_tempRoot, "ow-char-filters");
        Directory.CreateDirectory(modDir);

        const string ini = """
        [TextureOverrideBodyBlend]
        hash = 8688f9f0
        handling = skip
        vb2 = ResourceBodyBlend
        if DRAW_TYPE == 1
            vb0 = ResourceBodyPos
            draw = 3, 0
        endif

        [TextureOverrideBodyTexcoord]
        hash = a41c9122
        vb1 = ResourceBodyTex

        [TextureOverrideBodyC]
        hash = c0975bbf
        match_first_index = 70746
        ib = ResourceBodyIB
        if !$\SlotFix\is_outline_shader
            if $\SlotFix\is_color_shader
                drawindexed = 3, 0, 0
            else
                drawindexed = 3, 0, 0
            endif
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
        """;

        File.WriteAllText(Path.Combine(modDir, "mod.ini"), ini);
        File.WriteAllBytes(Path.Combine(modDir, "p.buf"), new byte[3 * 40]);
        File.WriteAllBytes(Path.Combine(modDir, "b.buf"), new byte[3 * 32]);
        File.WriteAllBytes(Path.Combine(modDir, "t.buf"), new byte[3 * 20]);
        File.WriteAllBytes(Path.Combine(modDir, "i.ib"), [0, 0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 0]);

        var outZip = Path.Combine(_tempRoot, "ow-char-filters-out.zip");
        var profilesDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "profiles"));
        var profileSvc = new CharacterProfileService(
            [profilesDir],
            userProfilesDirectory: Path.Combine(_tempRoot, "u2"),
            remoteProfilesDirectory: Path.Combine(_tempRoot, "r2"));
        var v4 = new ProjectBunny.Core.Services.ConverterV4.V4ConverterService(profileSvc);
        // Standalone mode (no shared pb_core.ini) must emit all 5 CharMainColor + 3 CharOutline filters locally.
        var res = v4.ConvertToDx12Zip(modDir, outZip, new AutoConvertOptions(UseSharedCoreFallbackResources: false));

        Assert.True(res.Success, res.Message);
        using var z = System.IO.Compression.ZipFile.OpenRead(outZip);
        using var sr = new StreamReader(z.GetEntry("port_v2.ini")!.Open());
        var portIni = sr.ReadToEnd();
        Assert.Contains("hash = 36b2c3c37e57ca47", portIni);
        Assert.Contains("hash = bfff786484e2c872", portIni);
        Assert.Contains("hash = 32b7f5e35fa1f857", portIni);
        Assert.Contains("hash = 1c472eb14974c127", portIni);
        Assert.Contains("hash = 76cdc9a0f188b4e0", portIni);
        Assert.Contains("hash = 6ca74992200d35ca", portIni);
        Assert.Contains("hash = 1535d3f1a8b3e11f", portIni);
        Assert.Contains("hash = fbbfc85f9f7cf461", portIni);

        // Shared pb_core.ini mode omits global filter_index 1..2 hashes from port_v2.ini because pb_core.ini owns them.
        var sharedZip = Path.Combine(_tempRoot, "ow-char-filters-shared-out.zip");
        var sharedRes = v4.ConvertToDx12Zip(modDir, sharedZip, new AutoConvertOptions(UseSharedCoreFallbackResources: true));
        Assert.True(sharedRes.Success, sharedRes.Message);
        using var zs = System.IO.Compression.ZipFile.OpenRead(sharedZip);
        using var srs = new StreamReader(zs.GetEntry("port_v2.ini")!.Open());
        var sharedIni = srs.ReadToEnd();
        Assert.DoesNotContain("hash = 36b2c3c37e57ca47", sharedIni);
        Assert.DoesNotContain("hash = 6ca74992200d35ca", sharedIni);
        var coreGameDir = Path.Combine(_tempRoot, "core-check-ow");
        Directory.CreateDirectory(coreGameDir);
        Dx12ModService.EnsureSharedCoreFiles(coreGameDir);
        var coreIni = File.ReadAllText(Path.Combine(coreGameDir, Dx12ModService.CoreIniRelativePath), System.Text.Encoding.UTF8);
        Assert.Contains("hash = 36b2c3c37e57ca47", coreIni);
        Assert.Contains("hash = 6ca74992200d35ca", coreIni);
    }

    [Fact]
    public void V4_SavedRawPsSlotRestore_DoesNotPromoteToPbDiffuse()
    {
        var modDir = Path.Combine(_tempRoot, "saved-raw-ps-slot");
        Directory.CreateDirectory(modDir);

        const string ini = """
        [TextureOverrideHairVLR]
        hash = d26c106c
        override_byte_stride = 40
        override_vertex_count = 3

        [TextureOverrideHairPos]
        hash = ef3b8813
        vb0 = ResourceHairPos
        vb2 = ResourceHairBlend
        handling = skip
        draw = 3, 0

        [TextureOverrideHairTex]
        hash = 11fbb629
        vb1 = ResourceHairTex

        [TextureOverrideHairIB]
        hash = e12e13f8
        match_first_index = 0
        handling = skip
        ib = ResourceHairIB
        run = CommandListRestoreHair
        drawindexed = 3, 0, 0

        [CommandListRestoreHair]
        ResourceSavedT2 = ref ps-t2
        ResourceSavedT3 = ref ps-t3
        ResourceSavedT5 = ref ps-t5
        Resource\ZZMI\GlowMap = ref Resource\ZZMI\EmptyGlowMap
        run = CommandList\ZZMI\SetTextures
        ps-t2 = ref ResourceSavedT2
        ps-t3 = ref ResourceSavedT3
        ps-t5 = ref ResourceSavedT5

        [ResourceSavedT2]
        format = DXGI_FORMAT_R8G8B8A8_UNORM

        [ResourceSavedT3]
        format = DXGI_FORMAT_R8G8B8A8_UNORM

        [ResourceSavedT5]
        format = DXGI_FORMAT_R8G8B8A8_UNORM

        [ResourceHairPos]
        type = Buffer
        stride = 40
        filename = p.buf

        [ResourceHairBlend]
        type = Buffer
        stride = 32
        filename = b.buf

        [ResourceHairTex]
        type = Buffer
        stride = 20
        filename = t.buf

        [ResourceHairIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = i.ib
        """;

        File.WriteAllText(Path.Combine(modDir, "mod.ini"), ini);
        File.WriteAllBytes(Path.Combine(modDir, "p.buf"), new byte[3 * 40]);
        File.WriteAllBytes(Path.Combine(modDir, "b.buf"), new byte[3 * 32]);
        File.WriteAllBytes(Path.Combine(modDir, "t.buf"), new byte[3 * 20]);
        File.WriteAllBytes(Path.Combine(modDir, "i.ib"), [0, 0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 0]);

        var outZip = Path.Combine(_tempRoot, "saved-raw-ps-slot-out.zip");
        var profilesDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "profiles"));
        var profileSvc = new CharacterProfileService(
            [profilesDir],
            userProfilesDirectory: Path.Combine(_tempRoot, "u2"),
            remoteProfilesDirectory: Path.Combine(_tempRoot, "r2"));
        var v4 = new ProjectBunny.Core.Services.ConverterV4.V4ConverterService(profileSvc);
        var res = v4.ConvertToDx12Zip(modDir, outZip, new AutoConvertOptions());

        Assert.True(res.Success, res.Message);
        using var z = System.IO.Compression.ZipFile.OpenRead(outZip);
        using var sr = new StreamReader(z.GetEntry("port_v2.ini")!.Open());
        var portIni = sr.ReadToEnd();
        Assert.True(portIni.Contains("ps-t3 = ref ResourceSavedT3"), portIni);
        Assert.Contains("ps-t5 = ref ResourceSavedT5", portIni);
        Assert.DoesNotContain(@"Resource\PB\Diffuse = ref ResourceSavedT3", portIni);
        Assert.DoesNotContain(@"Resource\PB\LightMap = ref ResourceSavedT5", portIni);
    }

    [Fact]
    public void V4_IbSectionCopyVb0Producer_EmitsPreSkinAndCrossPartBorrow()
    {
        var modDir = Path.Combine(_tempRoot, "ib-copy-vb0-borrow");
        Directory.CreateDirectory(modDir);

        const string ini = """
        [TextureOverrideMiyabiBodyBlend]
        hash = 9a4227c8
        handling = skip
        vb2 = ResourceMiyabiBodyBlend
        if DRAW_TYPE == 1
            vb0 = ResourceMiyabiBodyPosition
            draw = 3, 0
        endif

        [TextureOverrideMiyabiBodyTexcoord]
        hash = 303fb1b6
        vb1 = ResourceMiyabiBodyTexcoord

        [TextureOverrideMiyabiBodyVertexLimitRaise]
        hash = 6201dd9e
        override_vertex_count = 3
        override_byte_stride = 40

        [TextureOverrideMiyabiLegsBlend]
        hash = bc586fd9
        handling = skip
        vb2 = ResourceMiyabiLegsBlend
        if DRAW_TYPE == 1
            vb0 = ResourceMiyabiLegsPosition
            draw = 3, 0
        endif

        [TextureOverrideMiyabiLegsTexcoord]
        hash = fb94d66c
        vb1 = ResourceMiyabiLegsTexcoord

        [TextureOverrideMiyabiLegsVertexLimitRaise]
        hash = 8336ded4
        override_vertex_count = 3
        override_byte_stride = 40

        [TextureOverrideMiyabiBodyIB]
        hash = 981c1a1e
        handling = skip

        [ResourceBodyVB]
        [TextureOverrideMiyabiBodyA]
        hash = 981c1a1e
        match_first_index = 0
        ResourceBodyVB = copy vb0
        ib = ResourceMiyabiBodyAIB
        ;drawindexed = 3, 0, 0

        [TextureOverrideMiyabiLegsIB]
        hash = d8003df3
        handling = skip

        [TextureOverrideMiyabiLegsA]
        hash = d8003df3
        match_first_index = 0
        ib = ResourceMiyabiLegsAIB
        drawindexed = 3, 0, 0
        ib = ResourceMiyabiBodyAIB
        vb0 = ResourceBodyVB
        vb1 = ResourceMiyabiBodyTexcoord
        drawindexed = 3, 0, 0

        [ResourceMiyabiBodyPosition]
        type = Buffer
        stride = 40
        filename = bp.buf

        [ResourceMiyabiBodyBlend]
        type = Buffer
        stride = 32
        filename = bb.buf

        [ResourceMiyabiBodyTexcoord]
        type = Buffer
        stride = 24
        filename = bt.buf

        [ResourceMiyabiBodyAIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = bi.ib

        [ResourceMiyabiLegsPosition]
        type = Buffer
        stride = 40
        filename = lp.buf

        [ResourceMiyabiLegsBlend]
        type = Buffer
        stride = 32
        filename = lb.buf

        [ResourceMiyabiLegsTexcoord]
        type = Buffer
        stride = 20
        filename = lt.buf

        [ResourceMiyabiLegsAIB]
        type = Buffer
        format = DXGI_FORMAT_R32_UINT
        filename = li.ib
        """;

        File.WriteAllText(Path.Combine(modDir, "mod.ini"), ini);
        File.WriteAllBytes(Path.Combine(modDir, "bp.buf"), new byte[3 * 40]);
        File.WriteAllBytes(Path.Combine(modDir, "bb.buf"), new byte[3 * 32]);
        File.WriteAllBytes(Path.Combine(modDir, "bt.buf"), new byte[3 * 24]);
        File.WriteAllBytes(Path.Combine(modDir, "bi.ib"), [0, 0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 0]);
        File.WriteAllBytes(Path.Combine(modDir, "lp.buf"), new byte[3 * 40]);
        File.WriteAllBytes(Path.Combine(modDir, "lb.buf"), new byte[3 * 32]);
        File.WriteAllBytes(Path.Combine(modDir, "lt.buf"), new byte[3 * 20]);
        File.WriteAllBytes(Path.Combine(modDir, "li.ib"), [0, 0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 0]);

        var outZip = Path.Combine(_tempRoot, "ib-copy-vb0-borrow-out.zip");
        var profilesDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "profiles"));
        var profileSvc = new CharacterProfileService(
            [profilesDir],
            userProfilesDirectory: Path.Combine(_tempRoot, "u3"),
            remoteProfilesDirectory: Path.Combine(_tempRoot, "r3"));
        var v4 = new ProjectBunny.Core.Services.ConverterV4.V4ConverterService(profileSvc);
        var res = v4.ConvertToDx12Zip(modDir, outZip, new AutoConvertOptions());

        Assert.True(res.Success, res.Message);
        using var z = System.IO.Compression.ZipFile.OpenRead(outZip);
        using var sr = new StreamReader(z.GetEntry("port_v2.ini")!.Open());
        var portIni = sr.ReadToEnd();
        Assert.Contains("[TextureOverride_PreSkin_Hair]", portIni);
        Assert.Contains("vb0 = Resource_Hair_SkinnedOut", portIni);
    }

    [Fact]
    public void V4_ModDefinedNamespacedZzmiCommandList_IsPreservedInReachabilityClosure()
    {
        var modDir = Path.Combine(_tempRoot, "ns-zzmi-cmdlist");
        Directory.CreateDirectory(modDir);

        const string mainIni = """
        namespace = ZZMI\SheerStockings

        [Constants]
        global $sheerFlag = 0

        [TextureOverrideBodyVLR]
        hash = 84ee898b
        override_byte_stride = 40
        override_vertex_count = 3

        [TextureOverrideBodyPos]
        hash = 72328ad0
        handling = skip
        if DRAW_TYPE == 1
            vb0 = ResourceBodyPos
            vb2 = ResourceBodyBlend
            draw = 3, 0
        endif

        [TextureOverrideBodyTex]
        hash = 03f36789
        vb1 = ResourceBodyTex

        [TextureOverrideBodyIB]
        hash = 31c1e79c
        match_first_index = 0
        handling = skip
        ib = ResourceBodyIB
        run = CommandListApply
        drawindexed = 3, 0, 0

        [CommandListApply]
        $sheerFlag = 1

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
        """;

        File.WriteAllText(Path.Combine(modDir, "main.ini"), mainIni);
        File.WriteAllBytes(Path.Combine(modDir, "p.buf"), new byte[3 * 40]);
        File.WriteAllBytes(Path.Combine(modDir, "b.buf"), new byte[3 * 32]);
        File.WriteAllBytes(Path.Combine(modDir, "t.buf"), new byte[3 * 20]);
        File.WriteAllBytes(Path.Combine(modDir, "i.ib"), [0, 0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 0]);

        var outZip = Path.Combine(_tempRoot, "ns-zzmi-cmdlist-out.zip");
        var profilesDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "profiles"));
        var profileSvc = new CharacterProfileService(
            [profilesDir],
            userProfilesDirectory: Path.Combine(_tempRoot, "u4"),
            remoteProfilesDirectory: Path.Combine(_tempRoot, "r4"));
        var v4 = new ProjectBunny.Core.Services.ConverterV4.V4ConverterService(profileSvc);
        var res = v4.ConvertToDx12Zip(modDir, outZip, new AutoConvertOptions());

        Assert.True(res.Success, res.Message);
        using var z = System.IO.Compression.ZipFile.OpenRead(outZip);
        using var sr = new StreamReader(z.GetEntry("port_v2.ini")!.Open());
        var portIni = sr.ReadToEnd();
        Assert.True(portIni.Contains("[CommandList_ns_ZZMI_SheerStockings_Apply]"), portIni);
    }
}
