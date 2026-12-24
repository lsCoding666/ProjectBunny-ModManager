using ProjectBunny.Core.Services.ConverterV4;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class V4GoldenGateServiceTests
{
    [Fact]
    public void CompareSnapshots_DetectsSetTexturesBeforeVsAfterDrawIndexed()
    {
        const string beforeIni = """
            [TextureOverride_Body_BodyADraw]
            hash = 12345678
            ib = Resource_Body_BodyA_Index
            Resource\PB\Diffuse = ref ResourceBodyADiffuse
            run = CommandList\PB\SetTextures
            drawindexed = 120, 0, 0
            """;

        const string afterIni = """
            [TextureOverride_Body_BodyADraw]
            hash = 12345678
            ib = Resource_Body_BodyA_Index
            Resource\PB\Diffuse = ref ResourceBodyADiffuse
            drawindexed = 120, 0, 0
            run = CommandList\PB\SetTextures
            """;

        var basePkg = V4GoldenGateService.ExtractFingerprintFromIniText(beforeIni, id: "test-mod");
        var currPkg = V4GoldenGateService.ExtractFingerprintFromIniText(afterIni, id: "test-mod");

        var baseSnap = new GoldenCorpusSnapshot("1.0", "1.0", "2026-12-24T00:00:00Z", [basePkg]);
        var currSnap = new GoldenCorpusSnapshot("1.0", "1.0", "2026-12-24T00:00:01Z", [currPkg]);

        var diff = V4GoldenGateService.CompareSnapshots(baseSnap, currSnap);

        Assert.False(diff.Passed);
        Assert.Equal(1, diff.RegressionCount);
        var finding = Assert.Single(diff.Regressions);
        Assert.Equal("DRAW_EVENT_STREAM_MISMATCH", finding.Code);
        Assert.Equal("TextureOverride_Body_BodyADraw", finding.SectionKey);
        Assert.Equal(1, finding.FirstDivergingEventIndex);
        Assert.Contains("SetTextures", finding.BaselineEventSummary);
        Assert.Contains("Draw", finding.CurrentEventSummary);
    }

    [Fact]
    public void CrossCommandListInlining_PreservesOrderAndDetectsTextureScopeLeakage()
    {
        const string cleanIni = """
            [TextureOverride_Head_HeadADraw]
            hash = aabbccdd
            ib = Resource_Head_HeadA_Index
            Resource\PB\Diffuse = ref ResourceHeadADiffuse
            run = CommandList\PB\SetTextures
            if $ShowLeg == 1
                run = CommandList_BorrowedLeg
            endif
            drawindexed = 300, 100, 0

            [CommandList_BorrowedLeg]
            Resource\PB\Diffuse = ref ResourceBodyADiffuse
            run = CommandList\PB\SetTextures
            drawindexed = 100, 0, 0
            Resource\PB\Diffuse = ref ResourceHeadADiffuse
            run = CommandList\PB\SetTextures
            """;

        const string leakedIni = """
            [TextureOverride_Head_HeadADraw]
            hash = aabbccdd
            ib = Resource_Head_HeadA_Index
            Resource\PB\Diffuse = ref ResourceHeadADiffuse
            run = CommandList\PB\SetTextures
            if $ShowLeg == 1
                run = CommandList_BorrowedLeg
            endif
            drawindexed = 300, 100, 0

            [CommandList_BorrowedLeg]
            Resource\PB\Diffuse = ref ResourceBodyADiffuse
            run = CommandList\PB\SetTextures
            drawindexed = 100, 0, 0
            """;

        var cleanPkg = V4GoldenGateService.ExtractFingerprintFromIniText(cleanIni, id: "vivian");
        var leakedPkg = V4GoldenGateService.ExtractFingerprintFromIniText(leakedIni, id: "vivian");

        var cleanDraw = Assert.Single(cleanPkg.DrawFingerprints);
        // Host final draw must see clean ResourceHeadADiffuse
        var cleanLastDraw = cleanDraw.Events.Last(e => e.Kind == "Draw");
        Assert.Equal("ResourceHeadADiffuse", cleanLastDraw.ActivePbBindings[@"Resource\PB\Diffuse"]);
        // Borrowed draw inlined from CommandList must carry condition stack and ResourceBodyADiffuse
        var cleanBorrowedDraw = cleanDraw.Events.First(e => e.Kind == "Draw");
        Assert.Equal("IF($ShowLeg == 1)", cleanBorrowedDraw.ConditionPath);
        Assert.Equal("ResourceBodyADiffuse", cleanBorrowedDraw.ActivePbBindings[@"Resource\PB\Diffuse"]);

        var leakedDraw = Assert.Single(leakedPkg.DrawFingerprints);
        var leakedLastDraw = leakedDraw.Events.Last(e => e.Kind == "Draw");
        Assert.Contains("ResourceBodyADiffuse", leakedLastDraw.ActivePbBindings[@"Resource\PB\Diffuse"]);
        Assert.Contains("MAYBE(", leakedLastDraw.ActivePbBindings[@"Resource\PB\Diffuse"]);

        var diff = V4GoldenGateService.CompareSnapshots(
            new GoldenCorpusSnapshot("1.0", "1.0", "2026-12-24T00:00:00Z", [cleanPkg]),
            new GoldenCorpusSnapshot("1.0", "1.0", "2026-12-24T00:00:01Z", [leakedPkg]));

        Assert.False(diff.Passed);
        Assert.Equal("DRAW_EVENT_STREAM_MISMATCH", diff.Regressions[0].Code);
        Assert.Equal("TextureOverride_Head_HeadADraw", diff.Regressions[0].SectionKey);
    }

    [Fact]
    public void CompareSnapshots_PassesForIdenticalSemanticStreamsIgnoringFormatting()
    {
        const string iniA = """
            ; comment line A
            [TextureOverride_Body_BodyADraw]
            hash = 11223344
            ib = Resource_Body_Index
            Resource\PB\Diffuse = ref ResourceBodyDiffuse
            Resource\PB\NormalMap = ref ResourceBodyNormal
            run = CommandList\PB\SetTextures
            drawindexed = 60, 0, 0
            """;

        const string iniB = """
            ; different comment and spacing

            [TextureOverride_Body_BodyADraw]
            hash = 11223344
            ib   =   ref   Resource_Body_Index
            Resource\PB\NormalMap=ref ResourceBodyNormal
            Resource\PB\Diffuse = ref ResourceBodyDiffuse
            run = CommandList\PB\SetTextures
            drawindexed = 60, 0, 0
            """;

        var pkgA = V4GoldenGateService.ExtractFingerprintFromIniText(iniA, id: "same-mod");
        var pkgB = V4GoldenGateService.ExtractFingerprintFromIniText(iniB, id: "same-mod");

        var diff = V4GoldenGateService.CompareSnapshots(
            new GoldenCorpusSnapshot("1.0", "1.0", "2026-12-24T00:00:00Z", [pkgA]),
            new GoldenCorpusSnapshot("1.0", "1.0", "2026-12-24T00:00:01Z", [pkgB]));

        Assert.True(diff.Passed);
        Assert.Equal(0, diff.RegressionCount);
        Assert.Equal(0, diff.WarningCount);
        Assert.Equal(1, diff.ExactMatchCount);
        Assert.Equal(pkgA.DrawFingerprints[0].Sha256, pkgB.DrawFingerprints[0].Sha256);
    }
}
