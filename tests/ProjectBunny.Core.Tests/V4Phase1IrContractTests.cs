using System.Text;
using System.Text.Json;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4;
using ProjectBunny.Core.Services.ConverterV4.Ast;
using ProjectBunny.Core.Services.ConverterV4.Graph;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class V4Phase1IrContractTests
{
    [Theory]
    [InlineData("$a + $b + $c", "$a + $b + $c")]
    [InlineData("($a + $b) + $c", "$a + $b + $c")]
    [InlineData("$a + ($b + $c)", "$a + ($b + $c)")]
    [InlineData("$a - ($b - $c)", "$a - ($b - $c)")]
    [InlineData("$a - ($b + $c)", "$a - ($b + $c)")]
    [InlineData("($a - $b) - $c", "$a - $b - $c")]
    [InlineData("$a * ($b / $c)", "$a * ($b / $c)")]
    [InlineData("($a / $b) * $c", "$a / $b * $c")]
    [InlineData("$a || $b && $c", "$a || $b && $c")]
    [InlineData("($a || $b) && $c", "($a || $b) && $c")]
    [InlineData("!($a && $b)", "!($a && $b)")]
    [InlineData("!$a", "!$a")]
    [InlineData("-(-$a)", "-(-$a)")]
    [InlineData("@ResourceFoo", "@ResourceFoo")]
    [InlineData("ps-t3->format == 99", "ps-t3->format == 99")]
    [InlineData("sin($x) > 0.5f && ($flag === 0x10 || $y !== 0)", "sin($x) > 0.5f && ($flag === 0x10 || $y !== 0)")]
    public void IniExprPrinter_PrintsMinimalParens_AndRoundTripsWithParser(string input, string expected)
    {
        var ast = IniExprParser.TryParse(input, out var err);
        Assert.Null(err);
        Assert.NotNull(ast);

        var printed = IniExprPrinter.Print(ast!);
        Assert.Equal(expected, printed);

        // Round-trip through IniExprParser to confirm structural equivalence.
        var reparsed = IniExprParser.TryParse(printed, out var err2);
        Assert.Null(err2);
        Assert.NotNull(reparsed);
        Assert.Equal(ast, reparsed);
    }

    [Fact]
    public void IniParser_FormatSection_SupportsPreferConditionAstFlag()
    {
        const string ini = """
            [TextureOverrideTest]
            if ($a == 1) and ($b == 2)
                handling = skip
            endif
            """;

        var doc = IniParser.Parse(ini, "test.ini");
        var sec = Assert.Single(doc.Sections);

        var rawFormatted = IniParser.FormatSection(sec, preferConditionAst: false);
        Assert.Contains("if ($a == 1) and ($b == 2)", rawFormatted);

        var astFormatted = IniParser.FormatSection(sec, preferConditionAst: true);
        Assert.Contains("if $a == 1 && $b == 2", astFormatted);
    }

    [Fact]
    public void V4SemanticAnalyzer_PreservesDuplicatePresentSections_AndNormalizesPassiveFlagProbes()
    {
        var tmpDir = CreateTempDir();
        try
        {
            const string ini = """
                [Constants]
                global $active = 0
                global $probe = 0

                [Present]
                post $active = 0

                [Present]
                post $probe = 0

                [TextureOverridePassiveProbe]
                hash = 11223344
                match_first_index = 0
                match_index_count = 1200
                match_priority = 1
                $probe = 1
                """;

            File.WriteAllText(Path.Combine(tmpDir, "mod.ini"), ini, Encoding.UTF8);
            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tmpDir);

            var semantics = V4SemanticAnalyzer.Analyze(meg);

            Assert.Equal(2, semantics.PresentSections.Count);
            Assert.False(ReferenceEquals(semantics.PresentSections[0], semantics.PresentSections[1]));
            Assert.Single(semantics.NormalizedPassiveFlagProbes);
            Assert.Empty(semantics.Frontend.IbDraws);

            var flagOv = Assert.Single(semantics.Frontend.PureTexOverrides);
            Assert.True(flagOv.IsFlagOnly);
            Assert.True(semantics.PureTexSourceSections.TryGetValue(flagOv, out var srcSec));
            Assert.Contains(srcSec, semantics.NormalizedPassiveFlagProbes);
        }
        finally
        {
            TryDeleteDir(tmpDir);
        }
    }

    [Fact]
    public void V4SemanticAnalyzer_CoalesceSplitSameRangeIbDraws_MergesSourceSectionsProvenance()
    {
        var tmpDir = CreateTempDir();
        try
        {
            const string ini = """
                [TextureOverrideSetup]
                hash = aabbccdd
                match_first_index = 0
                Resource\ZZMI\Diffuse = ref ResourceDiff

                [TextureOverridePrimary]
                hash = aabbccdd
                match_first_index = 0
                ib = ResourceIB
                drawindexed = 6, 0, 0

                [ResourceIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = mesh.ib

                [ResourceDiff]
                filename = diff.dds
                """;

            File.WriteAllText(Path.Combine(tmpDir, "mod.ini"), ini, Encoding.UTF8);
            File.WriteAllBytes(Path.Combine(tmpDir, "mesh.ib"), new byte[24]);
            File.WriteAllBytes(Path.Combine(tmpDir, "diff.dds"), new byte[128]);

            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: false);
            var meg = ModExecutionGraph.Build(vfs, tmpDir);
            var semantics = V4SemanticAnalyzer.Analyze(meg);

            var draw = Assert.Single(semantics.Frontend.IbDraws);
            Assert.True(semantics.IbDrawSourceSections.TryGetValue(draw, out var sources));
            Assert.Equal(2, sources.Count);
            Assert.Contains(sources, s => s.Name == "TextureOverrideSetup");
            Assert.Contains(sources, s => s.Name == "TextureOverridePrimary");
        }
        finally
        {
            TryDeleteDir(tmpDir);
        }
    }

    [Fact]
    public void V4ConverterService_BuildGraphAndMatch_ProducesPopulatedCompiledPlan()
    {
        var tmpDir = CreateTempDir();
        var profileDir = CreateTempDir();
        try
        {
            const string ini = """
                [Constants]
                global $active = 0
                global $toggle = 0

                [Constants]
                global $active = 0
                global $extra = 1

                [Present]
                post $active = 0

                [Present]
                post $extra = 0

                [TextureOverrideBodyPos]
                hash = 12345678
                vb0 = ResourceBodyPos
                vb2 = ResourceBodyBlend
                $active = 1

                [TextureOverrideBodyA]
                hash = 87654321
                match_first_index = 0
                match_index_count = 6
                ib = ResourceBodyAIB
                Resource\ZZMI\Diffuse = ref ResourceBodyDiff
                drawindexed = 6, 0, 0

                [ResourceBodyPos]
                type = Buffer
                stride = 40
                filename = pos.buf

                [ResourceBodyBlend]
                type = Buffer
                stride = 32
                filename = blend.buf

                [ResourceBodyAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = body.ib

                [ResourceBodyDiff]
                filename = body.dds
                """;

            File.WriteAllText(Path.Combine(tmpDir, "mod.ini"), ini, Encoding.UTF8);
            File.WriteAllBytes(Path.Combine(tmpDir, "pos.buf"), new byte[160]);
            File.WriteAllBytes(Path.Combine(tmpDir, "blend.buf"), new byte[128]);
            File.WriteAllBytes(Path.Combine(tmpDir, "body.ib"), new byte[24]);
            File.WriteAllBytes(Path.Combine(tmpDir, "body.dds"), new byte[128]);

            var testProfile = new CharacterProfile(
                Id: "phase1-test-char",
                DisplayName: "Phase1Char",
                Aliases: ["Phase1Char"],
                Skins:
                [
                    new CharacterSkinProfile(
                        SkinId: "default",
                        DisplayName: "Default",
                        Aliases: [],
                        GameVersion: "3.0",
                        Parts:
                        [
                            new CharacterPartProfile(
                                PartId: "Body",
                                DisplayName: "Body",
                                Dx12IbHash: "deadbeef",
                                Ranges:
                                [
                                    new PartDrawRange("BodyA", 0, 6)
                                ],
                                PreSkin: new PreSkinSignature(
                                    CsHash: "11111111",
                                    T0PositionHash: "22222222",
                                    T1BlendHash: "33333333",
                                    BlendStride: 32,
                                    OriginalVertexCount: 4),
                                KnownDx11Hashes: ["87654321"],
                                KnownDx11VbHashes: ["12345678"])
                        ])
                ],
                DisplayNameEn: "Phase1Char");
            File.WriteAllText(
                Path.Combine(profileDir, "phase1-test-char.json"),
                JsonSerializer.Serialize(testProfile, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
                Encoding.UTF8);
            var profileSvc = new CharacterProfileService([profileDir]);

            var svc = new V4ConverterService(profileSvc);
            using var vfs = ModSourceVfs.Open(tmpDir, iniOnly: false);
            var (_, analysis, plan) = svc.BuildGraphAndMatch(vfs, tmpDir, "phase1-test-char", "default");

            Assert.NotNull(plan);
            Assert.Equal("phase1-test-char", plan!.SelectedProfile.Id);
            Assert.Equal("default", plan.SelectedSkin.SkinId);
            Assert.Single(plan.DrawPlans);
            Assert.Single(plan.DrawPlans[0].SourceSections);
            Assert.Equal("TextureOverrideBodyA", plan.DrawPlans[0].SourceSections[0].Name);
            Assert.Single(plan.PreSkinPlans);
            Assert.NotNull(plan.PreSkinPlans[0].SourceVbSection);
            Assert.Equal("TextureOverrideBodyPos", plan.PreSkinPlans[0].SourceVbSection!.Name);
            Assert.Equal(2, plan.PresentSections.Count);
            Assert.Equal(3, plan.MergedConstantsStmts.Count); // $active deduped + $toggle + $extra
            Assert.Contains("ResourceBodyPos", plan.LiveResourceNames);
            Assert.Contains("ResourceBodyAIB", plan.LiveResourceNames);
            Assert.Same(analysis.Report, plan.Report);
        }
        finally
        {
            TryDeleteDir(tmpDir);
            TryDeleteDir(profileDir);
        }
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pb-v4-phase1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
