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
}
