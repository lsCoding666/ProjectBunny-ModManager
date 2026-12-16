using ProjectBunny.Core.Services.Converter;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class ExternalLibraryAdapterTests
{
    [Theory]
    [InlineData(@"CommandList\ZZMI\SetTextures", true)]
    [InlineData(@"CommandList\TTL\Draw", true)]
    [InlineData(@"CommandList\RabbitFX\Run", true)]
    [InlineData(@"CommandList\TexFx\Run", true)]
    [InlineData(@"BuiltInCommandListUnload", true)]
    [InlineData(@"CommandListSkinTexture", true)]
    [InlineData(@"ShapeKeyApply", true)]
    [InlineData(@"CustomShader.ShapeKeyDataGather", true)]
    [InlineData(@"CommandList\Healthbar\RequestUpdate", true)]
    [InlineData(@"CommandListDrawUITitle", false)]
    [InlineData(@"CommandListCustomOutfit", false)]
    public void IsHandledExternalRunTarget_ClassifiesKnownAndUnknownTargets(string target, bool expected)
    {
        Assert.Equal(expected, ExternalLibraryAdapter.IsHandledExternalRunTarget(target));
    }

    [Fact]
    public void TryRewriteZzmiSetTexturesRun_RewritesWhenSharedCoreEnabled_AndPreservesPrefix()
    {
        var matched = ExternalLibraryAdapter.TryRewriteZzmiSetTexturesRun(
            "    post run = CommandList\\ZZMI\\SetTextures",
            useSharedCoreFallbackResources: true,
            out var rewritten);

        Assert.True(matched);
        Assert.Equal(@"    post run = CommandList\PB\SetTextures", rewritten);

        var matchedLegacy = ExternalLibraryAdapter.TryRewriteZzmiSetTexturesRun(
            "run = CommandList\\ZZMI\\SetTextures",
            useSharedCoreFallbackResources: false,
            out var rewrittenLegacy);

        Assert.True(matchedLegacy);
        Assert.Null(rewrittenLegacy);
    }

    [Fact]
    public void ShouldDropExternalStatementLine_PreservesStandardRabbitFxPbrSlots_AndDropsNonPbrExternalCalls()
    {
        var pbrLine = @"Resource\RabbitFX\Diffuse = ref ResourceBodyDiffuse";
        Assert.False(ExternalLibraryAdapter.ShouldDropExternalStatementLine(pbrLine, pbrLine, preserveStandardRabbitFxPbrSlots: true));
        Assert.True(ExternalLibraryAdapter.ShouldDropExternalStatementLine(pbrLine, pbrLine, preserveStandardRabbitFxPbrSlots: false));

        var glowLine = @"Resource\RabbitFX\GlowMap = ref ResourceGlow";
        Assert.True(ExternalLibraryAdapter.ShouldDropExternalStatementLine(glowLine, glowLine, preserveStandardRabbitFxPbrSlots: true));

        var fxVarLine = @"$\RabbitFX\brightness = 1.5";
        Assert.True(ExternalLibraryAdapter.ShouldDropExternalStatementLine(fxVarLine, fxVarLine, preserveStandardRabbitFxPbrSlots: true));

        var texFxLine = @"run = CommandList\TexFx\Run";
        Assert.True(ExternalLibraryAdapter.ShouldDropExternalStatementLine(texFxLine, texFxLine, preserveStandardRabbitFxPbrSlots: true));

        var legacySkLine = @"run = ShapeKeyApply";
        Assert.True(ExternalLibraryAdapter.ShouldDropExternalStatementLine(legacySkLine, legacySkLine, preserveStandardRabbitFxPbrSlots: true));

        var healthbarLine = @"run = CommandList\Healthbar\RequestUpdate";
        Assert.True(ExternalLibraryAdapter.ShouldDropExternalStatementLine(healthbarLine, healthbarLine, preserveStandardRabbitFxPbrSlots: true));
    }

    [Fact]
    public void CollectPreflightWarnings_EmitsDeduplicatedWarningsOnlyForDegradedExternalLibraries()
    {
        var cleanDoc = new ParsedIniDoc(
            "clean.ini",
            "",
            """
            [TextureOverrideBody]
            Resource\ZZMI\Diffuse = ref ResourceBodyDiffuse
            Resource\RabbitFX\NormalMap = ref ResourceBodyNormal
            run = CommandList\ZZMI\SetTextures
            """,
            []);

        Assert.Empty(ExternalLibraryAdapter.CollectPreflightWarnings([cleanDoc]));

        var mixedDoc = new ParsedIniDoc(
            "mixed.ini",
            "",
            """
            [TextureOverrideBody]
            run = CommandList\RabbitFX\Run
            run = CommandList\RabbitFX\Run
            run = CommandList\TexFx\Run
            run = ShapeKeyApply
            if $\Healthbar\Miyabi < 0.5
                $damaged = 1
            endif
            """,
            []);

        var warnings = ExternalLibraryAdapter.CollectPreflightWarnings([mixedDoc]);
        Assert.Equal(4, warnings.Count);
        Assert.Contains(warnings, w => w.Contains("RabbitFX"));
        Assert.Contains(warnings, w => w.Contains("TexFx"));
        Assert.Contains(warnings, w => w.Contains("Shapekeys"));
        Assert.Contains(warnings, w => w.Contains("HP bar"));
    }

    [Fact]
    public void NeutralizeStrippedExternalVarsInExpression_DegradesRabbitFxFilterAndExternalVars()
    {
        Assert.Equal("if 0", ExternalLibraryAdapter.NeutralizeStrippedExternalVarsInExpression(@"if ps == $\RabbitFX\RabbitFXFilter"));
        Assert.Equal("if 1", ExternalLibraryAdapter.NeutralizeStrippedExternalVarsInExpression(@"if ps != $\RabbitFX\RabbitFXFilter"));
        Assert.Equal("    if 0 < 0.5", ExternalLibraryAdapter.NeutralizeStrippedExternalVarsInExpression(@"    if $\Healthbar\Miyabi < 0.5"));
        Assert.Equal("if $swap == 1", ExternalLibraryAdapter.NeutralizeStrippedExternalVarsInExpression("if $swap == 1"));
    }
}
