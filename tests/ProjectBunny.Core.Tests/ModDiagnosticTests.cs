using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ProjectBunny.Core.Services;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class ModDiagnosticTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _gameDir;
    private readonly Dx12ModService _modService;
    private readonly ModDiagnosticService _diagService;

    public ModDiagnosticTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "pbmm-diag-tests-" + Guid.NewGuid().ToString("N"));
        _gameDir = Path.Combine(_tempRoot, "Game");
        Directory.CreateDirectory(_gameDir);
        File.WriteAllText(Path.Combine(_gameDir, "ZenlessZoneZero.exe"), "stub");
        File.WriteAllText(Path.Combine(_gameDir, "d3d12.dll"), "stub");
        File.WriteAllText(Path.Combine(_gameDir, "d3dx.ini"), "[System]\nreserve_direct_draw_slots = 1\n[DX12Gates]\ndescriptor_native_palette_views = 1\n[Include]\n");

        var profileSvc = new CharacterProfileService(userProfilesDirectory: Path.Combine(_tempRoot, "user-profiles"));
        _modService = new Dx12ModService(characterCatalogPath: Path.Combine(_tempRoot, "no-catalog.json"), profileService: profileSvc);
        _diagService = new ModDiagnosticService(_modService, profileSvc);
    }

    [Fact]
    public void Diagnose_DetectsV3Violations()
    {
        var badIni = """
        [Constants]
        global $active = 0
        global $active = 0

        [Resource_Body_SkinnedOut]
        type = RWBuffer
        compute_scope = command_list

        [TextureOverride_PreSkin_BodyA]
        hash = 58dc44f8
        cs_hash = 0e413398e86f7c2d
        match_cs_t0_hash = 58dc44f8
        cs_palette_srv_slot = 2
        handling = skip

        [TextureOverride_PreSkin_BodyB]
        hash = 58dc44f8
        cs_hash = 0e413398e86f7c2d
        match_cs_t0_hash = 58dc44f8
        cs_palette_srv_slot = 2
        """;

        var modDir = Path.Combine(_gameDir, "DX12ModManager", "mods", "bad-v3-mod");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "port_v2.ini"), badIni);
        File.WriteAllText(Path.Combine(modDir, ".package.json"), JsonSerializer.Serialize(new
        {
            name = "Bad V3 Mod",
            entry = "port_v2.ini",
            character = "蕾米埃尔"
        }));

        var report = _diagService.Diagnose(_gameDir, "bad-v3-mod");
        Assert.Contains(report.Findings, f => f.Code == "v3-preskin-skip" && f.Severity == "error");
        Assert.Contains(report.Findings, f => f.Code == "v3-duplicate-preskin" && f.Severity == "error");
        Assert.Contains(report.Findings, f => f.Code == "v3-missing-compute-full-write" && f.Severity == "warning");
        Assert.Contains(report.Findings, f => f.Code == "v3-duplicate-global" && f.Severity == "warning");
        Assert.NotNull(report.MatchedSkin);
        Assert.Equal("remielle", report.MatchedSkin!.CharacterId);
        Assert.Equal("default", report.MatchedSkin.SkinId);
    }

    [Fact]
    public void Explain_EvaluatesNestedConditionsAndResolvesTextures()
    {
        var ini = """
        [Constants]
        global persist $Skirt = 1
        global persist $HairCL = 0

        [Resource_DiffuseA]
        filename = tex\diffuse_a.dds
        [Resource_DiffuseB]
        filename = tex\diffuse_b.dds

        [TextureOverride_PreSkin_Body]
        hash = 58dc44f8
        cs_palette_srv_slot = 2

        [TextureOverride_BodyDraw]
        hash = 8d2e74dd
        match_first_index = 0
        match_index_count = 59094
        handling = skip
        if $HairCL == 0
            ps-t3 = Resource_DiffuseA
        else
            ps-t3 = Resource_DiffuseB
        endif
        if $Skirt == 1
            drawindexed = 1200, 0, 0
        else
            drawindexed = 600, 1200, 0
        endif
        """;

        var zipPath = Path.Combine(_tempRoot, "explain.zip");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddEntry(z, "dx12-mod.json", JsonSerializer.Serialize(new
            {
                format = "project-bunny-dx12",
                id = "explain-mod",
                name = "Explain Test",
                entry = "port_v2.ini",
                character = "蕾米埃尔"
            }));
            AddEntry(z, "port_v2.ini", ini);
            AddEntry(z, "tex/diffuse_a.dds", "DDS ");
            AddEntry(z, "tex/diffuse_b.dds", "DDS ");
        }

        _modService.InstallZip(_gameDir, zipPath, enableAfterInstall: false);

        var exp1 = _diagService.Explain(_gameDir, "explain-mod", new Dictionary<string, double> { ["$Skirt"] = 1, ["$HairCL"] = 0 });
        var sec1 = Assert.Single(exp1.DrawSections);
        Assert.Equal("Body", sec1.PartId);
        Assert.Single(sec1.ActiveDraws);
        Assert.Equal(1200, sec1.ActiveDraws[0].IndexCount);
        Assert.Single(sec1.BoundTextures);
        Assert.Equal(@"tex\diffuse_a.dds", sec1.BoundTextures[0].FilePath);
        Assert.True(sec1.BoundTextures[0].FileExists);
        Assert.Single(sec1.SkippedBranches);

        var exp2 = _diagService.Explain(_gameDir, "explain-mod", new Dictionary<string, double> { ["$Skirt"] = 0, ["$HairCL"] = 1 });
        var sec2 = Assert.Single(exp2.DrawSections);
        Assert.Single(sec2.ActiveDraws);
        Assert.Equal(600, sec2.ActiveDraws[0].IndexCount);
        Assert.Equal(@"tex\diffuse_b.dds", sec2.BoundTextures[0].FilePath);
    }

    [Fact]
    public void PortIniValidator_DetectsDanglingRefsRenderPassDispatchOrphanSkipVarsAndComputeSamplers()
    {
        var modDir = Path.Combine(_gameDir, "DX12ModManager", "mods", "lint-mod");
        Directory.CreateDirectory(Path.Combine(modDir, "shaders"));
        File.WriteAllText(Path.Combine(modDir, "shaders", "bad_cs.hlsl"), """
            Texture2D<float4> Tex : register(t0);
            SamplerState Samp : register(s0);
            RWTexture2D<float4> Out : register(u0);
            [numthreads(8,8,1)]
            void main(uint3 id : SV_DispatchThreadID) {
                Out[id.xy] = Tex.SampleLevel(Samp, float2(0.5, 0.5), 0);
            """);

        var iniPath = Path.Combine(modDir, "port_v2.ini");
        File.WriteAllText(iniPath, """
            [Constants]
            global $declared_var = 0

            [CustomShader_BadCs]
            cs = shaders\bad_cs.hlsl
            dispatch = 8, 8, 1

            [CommandList_IndirectCs]
            if $undeclared_typo == 1
                run = CustomShader_BadCs
                run = CommandList_MissingTarget
            endif

            [Present]
            run = CommandList_IndirectCs

            [TextureOverride_BodyDraw]
            hash = cb5f8553
            match_indexed_draw = 1
            handling = skip
            ps-t3 = Resource_MissingDiffuse
            run = CommandList_IndirectCs
            """);

        var findings = PortIniValidator.Validate(iniPath, strictVariables: true);
        Assert.Contains(findings, f => f.Code == "v3-dangling-resource-ref" && f.Severity == "error");
        Assert.Contains(findings, f => f.Code == "v3-dangling-run-target" && f.Severity == "error");
        Assert.Contains(findings, f => f.Code == "v3-undeclared-variable" && f.Severity == "error");
        Assert.Contains(findings, f => f.Code == "v3-present-compute-dispatch" && f.Severity == "error");
        Assert.Contains(findings, f => f.Code == "v3-draw-compute-dispatch" && f.Severity == "error");
        Assert.Contains(findings, f => f.Code == "v3-skip-missing-draw" && f.Severity == "error");
        Assert.Contains(findings, f => f.Code == "v3-hlsl-unbalanced-braces" && f.Severity == "error");
        Assert.Contains(findings, f => f.Code == "v3-hlsl-compute-sampler" && f.Severity == "error");
    }

    private static void AddEntry(ZipArchive archive, string name, string content)
    {
        var e = archive.CreateEntry(name);
        using var s = e.Open();
        var bytes = Encoding.UTF8.GetBytes(content);
        s.Write(bytes, 0, bytes.Length);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }
}
