using System.IO.Compression;
using System.Text;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4;
using ProjectBunny.Core.Services.ConverterV4.Reflection;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class V4ZzmiMergedSkeletonTests
{
    [Fact]
    public void GenericBridgeShaders_ExistInBundledDirectory_AndHaveRetailSignedSm6Dxil()
    {
        var shadersDir = FindRepoBundledShadersDirectory();
        var required = new[]
        {
            "generic_dx12_palette_to_merged_skeleton_dx12.cso",
            "generic_merged_skeleton_assemble_dx12.cso",
            "generic_zzms_palette_assemble_dx12.cso",
            "generic_vb40_to_f32_dx12.cso",
            "generic_f32_to_vb40_dx12.cso"
        };

        foreach (var fileName in required)
        {
            var fullPath = Path.Combine(shadersDir, fileName);
            Assert.True(File.Exists(fullPath), $"Missing generic shader: {fullPath}");
            var bytes = File.ReadAllBytes(fullPath);
            Assert.True(DxcCompilerInterop.IsDxilContainer(bytes, out var isSigned), $"{fileName} is not a valid DXIL container.");
            Assert.True(isSigned, $"{fileName} is missing retail DXIL signature.");
        }
    }

    [Fact]
    public void V4_ZzmiMergedSkeleton_CharacterFramework_CustomFloatSkinning_AndDonorOnlyParts_ConvertsWithZeroErrors()
    {
        var profilesDir = FindRepoProfilesDirectory();
        var shadersDir = FindRepoBundledShadersDirectory();
        var tempRoot = Path.Combine(Path.GetTempPath(), "pbmm-v4-zzmi-ms-" + Guid.NewGuid().ToString("N"));
        var srcDir = Path.Combine(tempRoot, "src");
        var outZip = Path.Combine(tempRoot, "out-dx12.zip");
        Directory.CreateDirectory(srcDir);

        try
        {
            var profileSvc = new CharacterProfileService([profilesDir]);
            CharacterProfile? chosenProfile = null;
            CharacterSkinProfile? chosenSkin = null;
            List<CharacterPartProfile>? chosenParts = null;

            foreach (var prof in profileSvc.LoadAllProfiles())
            {
                foreach (var skin in prof.Skins)
                {
                    var candidates = skin.Parts
                        .Where(p => p.PreSkin?.BoneCount >= 5
                                    && p.PreSkin.OriginalVertexCount > 0
                                    && p.KnownDx11Hashes is { Count: > 0 }
                                    && p.KnownDx11VbHashes is { Count: > 0 })
                        .GroupBy(p => p.KnownDx11Hashes![0], StringComparer.OrdinalIgnoreCase)
                        .Select(g => g.First())
                        .ToList();

                    var distinctVbs = candidates
                        .GroupBy(p => p.KnownDx11VbHashes![0], StringComparer.OrdinalIgnoreCase)
                        .Select(g => g.First())
                        .ToList();

                    if (distinctVbs.Count >= 3)
                    {
                        chosenProfile = prof;
                        chosenSkin = skin;
                        chosenParts = distinctVbs;
                        break;
                    }
                }
                if (chosenSkin is not null) break;
            }

            Assert.NotNull(chosenProfile);
            Assert.NotNull(chosenSkin);
            Assert.NotNull(chosenParts);

            var partMain = chosenParts![0];
            var partDonor1 = chosenParts[1];
            var partDonor2 = chosenParts[2];
            var partCondSkip = chosenParts.Count >= 4 ? chosenParts[3] : null;

            var bone0 = partMain.PreSkin!.BoneCount!.Value;
            var bone1 = partDonor1.PreSkin!.BoneCount!.Value;
            var bone2 = partDonor2.PreSkin!.BoneCount!.Value;
            var off0 = 0;
            var off1 = bone0 + 2;
            var off2 = off1 + bone1 + 4;
            var totalSlots = off2 + bone2;
            const int vertCount = 64;

            // Identity bone-0 placeholder Blend.buf (all vertices weight=1.0 on bone 0).
            var blendBytes = new byte[vertCount * 32];
            for (var v = 0; v < vertCount; v++)
            {
                BitConverter.TryWriteBytes(blendBytes.AsSpan(v * 32, 4), 1.0f);
                BitConverter.TryWriteBytes(blendBytes.AsSpan(v * 32 + 16, 4), 0u);
            }

            Directory.CreateDirectory(Path.Combine(srcDir, "Meshes"));
            Directory.CreateDirectory(Path.Combine(srcDir, "Textures"));
            File.WriteAllBytes(Path.Combine(srcDir, "Meshes", "Position.buf"), new byte[vertCount * 40]);
            File.WriteAllBytes(Path.Combine(srcDir, "Meshes", "Blend.buf"), blendBytes);
            File.WriteAllBytes(Path.Combine(srcDir, "Meshes", "TexCoord.buf"), new byte[vertCount * 20]);
            var ibBytes = new byte[12];
            BitConverter.TryWriteBytes(ibBytes.AsSpan(0, 4), 0u);
            BitConverter.TryWriteBytes(ibBytes.AsSpan(4, 4), 1u);
            BitConverter.TryWriteBytes(ibBytes.AsSpan(8, 4), 2u);
            File.WriteAllBytes(Path.Combine(srcDir, "Meshes", "Index.buf"), ibBytes);
            File.WriteAllBytes(Path.Combine(srcDir, "Meshes", "SkinWeights.buf"), new byte[vertCount * 16]);
            File.WriteAllBytes(Path.Combine(srcDir, "Textures", "Diffuse.dds"), CreateMinimalDdsBytes());

            // 1. Solver CS reading MergedSkeleton.Store (96B Entry) and writing 2 RWBuffer<float4> UAVs (bones + state).
            var alignHlsl = $$"""
                struct Joint { row_major float3x3 r; float3 t; };
                struct Entry { Joint current; Joint previous; };
                StructuredBuffer<Entry> poses : register(t0);
                RWBuffer<float4> outBones : register(u0);
                RWBuffer<float4> outState : register(u1);
                Texture1D<float4> IniParams : register(t120);
                [numthreads(64, 1, 1)]
                void main(uint3 tid : SV_DispatchThreadID)
                {
                    uint i = tid.x;
                    if (i >= {{totalSlots}}u) return;
                    Joint j = poses[i].current;
                    if (i == 0u)
                    {
                        outBones[0] = float4(1, 0, 0, 0);
                        outBones[1] = float4(0, 1, 0, 0);
                        outBones[2] = float4(0, 0, 1, 0);
                        outState[0] = IniParams[0];
                    }
                    outBones[4u + i * 2u] = float4(j.r[0], 1.0f);
                    outBones[5u + i * 2u] = float4(j.t, 0.0f);
                }
                """;
            File.WriteAllText(Path.Combine(srcDir, "SolverAlign.hlsl"), alignHlsl, Encoding.UTF8);

            // 2. Custom DQ/vertex skinning CS operating in-place on RWBuffer<float> (10 floats/vertex).
            var skinHlsl = $$"""
                Buffer<float4> palette : register(t0);
                StructuredBuffer<float4> weights : register(t1);
                RWBuffer<float> verts : register(u2);
                [numthreads(64, 1, 1)]
                void main(uint3 tid : SV_DispatchThreadID)
                {
                    uint i = tid.x;
                    if (i >= {{vertCount}}u) return;
                    uint baseIdx = i * 10u;
                    float3 p = float3(verts[baseIdx], verts[baseIdx + 1u], verts[baseIdx + 2u]);
                    p += palette[5].xyz * (weights[i].x + 1.0f);
                    verts[baseIdx] = p.x;
                    verts[baseIdx + 1u] = p.y;
                    verts[baseIdx + 2u] = p.z;
                }
                """;
            File.WriteAllText(Path.Combine(srcDir, "CustomSkin.hlsl"), skinHlsl, Encoding.UTF8);

            var condSkipSection = partCondSkip is null
                ? string.Empty
                : $$"""
                  [TextureOverrideCondMantle]
                  hash = {{partCondSkip.KnownDx11Hashes![0]}}
                  match_first_index = {{partCondSkip.Ranges[0].FirstIndex}}
                  match_index_count = {{partCondSkip.Ranges[0].IndexCount}}
                  if $last_seen == frame_number && vb0->Stride == 40 && vb0->Size == {{partCondSkip.PreSkin!.OriginalVertexCount!.Value * 40}}
                      handling = skip
                  endif
                  """;

            var modIni = $$"""
                [Constants]
                global persist $toggle = 0
                global $last_seen = -1
                global $f_b0 = -1
                global $f_b1 = -1
                global $f_b2 = -1
                global $replayed = -1

                ; Unmatched conditional skip effect hider (must NOT count as UnmatchedMeshCount in strict mode)
                [TextureOverrideUnmatchedEffectFlare]
                hash = deadc0de
                match_index_count = 246
                if $last_seen == frame_number
                    handling = skip
                endif

                [TextureOverrideMainBlend]
                hash = {{partMain.KnownDx11VbHashes![0]}}
                if DRAW_TYPE == 1
                    Resource\Character\Of = ref ResourceBlend
                    handling = skip
                    vb0 = ResourcePos
                    vb2 = ResourceBlend
                    $\MergedSkeleton\offset = {{off0}}
                    $\MergedSkeleton\count = {{bone0}}
                    run = CommandList\MergedSkeleton\Apply
                    if $\Character\skinning && $\Character\replaced
                        vs-t0 = null
                        run = CommandList\Character\Save
                        run = CommandListSetupParams
                        run = CustomShaderSolverAlign
                        run = CommandList\Character\RestoreParams
                        ResourceWorkOut = copy vb0
                        run = CustomShaderCustomSkin
                        run = CommandList\Character\Restore
                        if ResourceWorkOut->Size == {{vertCount * 40}}
                            vb0 = ref ResourceWorkOut
                            if vb0->Stride != 40 || vb0->Size != {{vertCount * 40}}
                                vb0 = ResourcePos
                            endif
                        endif
                        Resource\Game\Palette = ref ResourceInitialBones
                        run = CommandList\Game\UsePalette
                    endif
                    draw = {{vertCount}}, 0
                    if $\Character\skinning && $\Character\replaced && $\Character\shader == 1
                        $f_b0 = frame_number
                        ResourceMainSO = ref so0
                    endif
                elif DRAW_TYPE == 2 || DRAW_TYPE == 4
                    handling = skip
                    vb1 = ResourceTex
                    vb2 = ResourceBlend
                    checktextureoverride = ib
                endif

                [TextureOverrideDonor1Blend]
                hash = {{partDonor1.KnownDx11VbHashes![0]}}
                if DRAW_TYPE == 1
                    Resource\Character\Of = ref ResourceBlend
                    $\MergedSkeleton\offset = {{off1}}
                    $\MergedSkeleton\count = {{bone1}}
                    run = CommandList\MergedSkeleton\Apply
                    if $\Character\skinning && $\Character\shader == 1
                        $f_b1 = frame_number
                        run = CommandListFinishReplay
                    endif
                elif DRAW_TYPE == 2 || DRAW_TYPE == 4
                    handling = skip
                    checktextureoverride = ib
                endif

                [TextureOverrideDonor2Blend]
                hash = {{partDonor2.KnownDx11VbHashes![0]}}
                if DRAW_TYPE == 1
                    Resource\Character\Of = ref ResourceBlend
                    $\MergedSkeleton\offset = {{off2}}
                    $\MergedSkeleton\count = {{bone2}}
                    run = CommandList\MergedSkeleton\Apply
                    if $\Character\skinning && $\Character\shader == 1
                        $f_b2 = frame_number
                        run = CommandListFinishReplay
                    endif
                elif DRAW_TYPE == 2 || DRAW_TYPE == 4
                    handling = skip
                    checktextureoverride = ib
                endif

                [CommandListSetupParams]
                run = CommandList\Character\SaveParams
                x0 = time
                y0 = frame_number

                [CommandListFinishReplay]
                if $f_b0 == frame_number && $f_b1 == frame_number && $f_b2 == frame_number && $replayed != frame_number
                    ResourcePrevSO = ref so0
                    vb0 = ResourcePos
                    vb2 = ResourceBlend
                    run = CustomShaderSolverReplay
                    ResourceWorkOut = copy vb0
                    run = CustomShaderCustomSkinReplay
                    vb0 = ref ResourceWorkOut
                    so0 = ref ResourceMainSO
                    draw = {{vertCount}}, 0
                    $replayed = frame_number
                    so0 = ref ResourcePrevSO
                    ResourcePrevSO = null
                    ResourceMainSO = null
                endif

                [CustomShaderSolverAlign]
                cs = SolverAlign.hlsl
                cs-t0 = ref Resource\MergedSkeleton\.Store
                cs-u0 = ResourceInitialBones
                cs-u1 = ResourceSolverState
                dispatch = {{(totalSlots + 63) / 64}}, 1, 1

                [CustomShaderSolverReplay]
                cs = SolverAlign.hlsl
                cs-t0 = ref Resource\MergedSkeleton\.Store
                cs-u0 = ResourceReplayBones
                cs-u1 = ResourceSolverState
                dispatch = {{(totalSlots + 63) / 64}}, 1, 1

                [CustomShaderCustomSkin]
                cs = CustomSkin.hlsl
                cs-u0 = null
                cs-t0 = ref ResourceInitialBones
                cs-t1 = ref ResourceSkinWeights
                cs-u2 = ref ResourceWorkOut
                dispatch = {{(vertCount + 63) / 64}}, 1, 1

                [CustomShaderCustomSkinReplay]
                cs = CustomSkin.hlsl
                cs-u0 = null
                cs-t0 = ref ResourceReplayBones
                cs-t1 = ref ResourceSkinWeights
                cs-u2 = ref ResourceWorkOut
                dispatch = {{(vertCount + 63) / 64}}, 1, 1

                [ResourceMainSO]
                [ResourcePrevSO]

                [ResourceInitialBones]
                type = RWBuffer
                format = R32G32B32A32_FLOAT
                array = {{4 + totalSlots * 2}}

                [ResourceReplayBones]
                type = RWBuffer
                format = R32G32B32A32_FLOAT
                array = {{4 + totalSlots * 2}}

                [ResourceSolverState]
                type = RWBuffer
                format = R32G32B32A32_FLOAT
                array = 16

                [ResourceWorkOut]
                type = Buffer
                format = R32_FLOAT
                bind_flags = vertex_buffer unordered_access

                [ResourcePos]
                type = Buffer
                stride = 40
                filename = Meshes/Position.buf

                [ResourceBlend]
                type = Buffer
                stride = 32
                filename = Meshes/Blend.buf

                [ResourceTex]
                type = Buffer
                stride = 20
                filename = Meshes/TexCoord.buf

                [ResourceIndex]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = Meshes/Index.buf

                [ResourceSkinWeights]
                type = StructuredBuffer
                stride = 16
                filename = Meshes/SkinWeights.buf

                [ResourceDiffuse]
                filename = Textures/Diffuse.dds

                [TextureOverrideMainIb]
                hash = {{partMain.KnownDx11Hashes![0]}}
                match_first_index = {{partMain.Ranges[0].FirstIndex}}
                match_index_count = {{partMain.Ranges[0].IndexCount}}
                handling = skip
                ib = ResourceIndex
                vb1 = ResourceTex
                vb2 = ResourceBlend
                $last_seen = frame_number
                Resource\ZZMI\Diffuse = ref ResourceDiffuse
                run = CommandList\ZZMI\SetTextures
                drawindexed = 3, 0, 0

                [TextureOverrideDonor1Ib]
                hash = {{partDonor1.KnownDx11Hashes![0]}}
                match_first_index = {{partDonor1.Ranges[0].FirstIndex}}
                match_index_count = {{partDonor1.Ranges[0].IndexCount}}
                handling = skip

                [TextureOverrideDonor2Ib]
                hash = {{partDonor2.KnownDx11Hashes![0]}}
                match_first_index = {{partDonor2.Ranges[0].FirstIndex}}
                match_index_count = {{partDonor2.Ranges[0].IndexCount}}
                handling = skip

                {{condSkipSection}}
                """;
            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), modIni, Encoding.UTF8);

            var converter = new V4ConverterService(profileSvc, shadersDir);
            var res = converter.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(
                    AllowPartialUnmatchedMeshes: false,
                    EnableProfileAutoLearn: false,
                    EngineVersion: ConverterEngineVersion.V4));

            Assert.True(res.Success, res.Message);
            Assert.NotNull(res.Preflight);
            Assert.Equal(0, res.Preflight!.UnmatchedMeshCount);
            Assert.NotNull(res.Diagnostics);
            Assert.Equal(0, res.Diagnostics!.ErrorCount);

            using var zip = ZipFile.OpenRead(outZip);
            Assert.NotNull(zip.GetEntry("shaders/generic_dx12_palette_to_merged_skeleton_dx12.cso"));
            Assert.NotNull(zip.GetEntry("shaders/generic_merged_skeleton_assemble_dx12.cso"));
            Assert.NotNull(zip.GetEntry("shaders/generic_copy_f32_dx12.cso"));
            Assert.NotNull(zip.GetEntry("shaders/generic_f32_to_vb40_dx12.cso"));
            Assert.NotNull(zip.GetEntry("shaders/v4_cs_CustomShaderSolverAlign.cso"));
            Assert.NotNull(zip.GetEntry("shaders/v4_cs_CustomShaderCustomSkin.cso"));
            Assert.Null(zip.GetEntry("shaders/v4_cs_CustomShaderSolverReplay.cso"));
            Assert.Null(zip.GetEntry("shaders/v4_cs_CustomShaderCustomSkinReplay.cso"));

            using var sr = new StreamReader(zip.GetEntry("port_v2.ini")!.Open(), Encoding.UTF8);
            var portIni = sr.ReadToEnd();

            // All 3 parts (1 mesh + 2 donor-only) must have isolated donor rings, local IniParams gather CS, and coherent assemble CS.
            Assert.Contains($"[TextureOverride_PreSkin_{partMain.PartId}]", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"[TextureOverride_PreSkin_{partDonor1.PartId}]", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"[TextureOverride_PreSkin_{partDonor2.PartId}]", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"[Resource_V4_MergedSkeleton_Donor_{partMain.PartId}]", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"[Resource_V4_MergedSkeleton_Donor_{partDonor1.PartId}]", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"[Resource_V4_MergedSkeleton_Donor_{partDonor2.PartId}]", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"[CustomShader_V4_MergedSkeleton_Gather_{partMain.PartId}]", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"[CustomShader_V4_MergedSkeleton_Gather_{partDonor1.PartId}]", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"[CustomShader_V4_MergedSkeleton_Gather_{partDonor2.PartId}]", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[CustomShader_V4_MergedSkeleton_Assemble]", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("compute_ini_params = local", portIni, StringComparison.OrdinalIgnoreCase);

            // Store resource must be stride 96 with totalSlots array count and command_list scope.
            Assert.Contains("[Resource_V4_MergedSkeleton_Store]", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("stride = 96", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"array = {totalSlots}", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("compute_scope = command_list", portIni, StringComparison.OrdinalIgnoreCase);

            // No cache_on_iniparams on dynamic custom skinning shaders, no leftover framework tokens, no handling=skip in PreSkin CommandList.
            Assert.DoesNotContain("cache_on_iniparams", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(@"\Character\", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(@"\MergedSkeleton\", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(@"CommandList\Game\", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("CommandListFinishReplay", portIni, StringComparison.OrdinalIgnoreCase);

            var preSkinCmdStart = portIni.IndexOf($"[CommandList_PreSkin_{partMain.PartId}]", StringComparison.OrdinalIgnoreCase);
            Assert.True(preSkinCmdStart >= 0);
            var nextSecAfterPreSkin = portIni.IndexOf("\n[", preSkinCmdStart + 1, StringComparison.Ordinal);
            var preSkinCmdBody = nextSecAfterPreSkin > preSkinCmdStart
                ? portIni[preSkinCmdStart..nextSecAfterPreSkin]
                : portIni[preSkinCmdStart..];
            Assert.DoesNotContain("handling = skip", preSkinCmdBody, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("$last_seen = frame_number", preSkinCmdBody, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("$v4_ms_cap_0 == 1 && $v4_ms_cap_1 == 1 && $v4_ms_cap_2 == 1", preSkinCmdBody, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("run = CustomShader_V4_MergedSkeleton_Assemble", preSkinCmdBody, StringComparison.OrdinalIgnoreCase);

            if (partCondSkip is not null)
            {
                Assert.DoesNotContain($"vb0->Size == {partCondSkip.PreSkin!.OriginalVertexCount!.Value * 40}", portIni, StringComparison.OrdinalIgnoreCase);
            }

            // Verify Pyrois profile CoreFlare dynamic-VB + PS-gated skip lowering cleanly folds stripped DX11 filter_index guards.
            var pyroisProf = profileSvc.LoadAllProfiles().FirstOrDefault(p => p.Id.Equals("pyrois", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(pyroisProf);
            var coreFlarePart = pyroisProf!.Skins[0].Parts.FirstOrDefault(p => p.PartId.Equals("CoreFlare", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(coreFlarePart);
            Assert.True(coreFlarePart!.MatchViaVb);
            Assert.Equal("1f2ef003b641d6a3", coreFlarePart.Dx12PsHash);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch (IOException) { }
            }
        }
    }

    private static byte[] CreateMinimalDdsBytes()
    {
        var dds = new byte[128 + 16];
        dds[0] = (byte)'D';
        dds[1] = (byte)'D';
        dds[2] = (byte)'S';
        dds[3] = (byte)' ';
        BitConverter.TryWriteBytes(dds.AsSpan(4, 4), 124u);
        BitConverter.TryWriteBytes(dds.AsSpan(8, 4), 0x1007u);
        BitConverter.TryWriteBytes(dds.AsSpan(12, 4), 2u);
        BitConverter.TryWriteBytes(dds.AsSpan(16, 4), 2u);
        BitConverter.TryWriteBytes(dds.AsSpan(76, 4), 32u);
        BitConverter.TryWriteBytes(dds.AsSpan(80, 4), 0x41u);
        BitConverter.TryWriteBytes(dds.AsSpan(88, 4), 32u);
        return dds;
    }

    private static string FindRepoProfilesDirectory()
    {
        foreach (var seed in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrWhiteSpace(seed) || !Directory.Exists(seed)) continue;
            var cur = new DirectoryInfo(seed);
            while (cur is not null)
            {
                var candidate = Path.Combine(cur.FullName, "profiles");
                if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "eldreda.json")))
                {
                    return candidate;
                }
                cur = cur.Parent;
            }
        }
        throw new DirectoryNotFoundException("Could not locate repo profiles/ directory.");
    }

    private static string FindRepoBundledShadersDirectory()
    {
        foreach (var seed in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrWhiteSpace(seed) || !Directory.Exists(seed)) continue;
            var cur = new DirectoryInfo(seed);
            while (cur is not null)
            {
                var candidate = Path.Combine(cur.FullName, "bundled-skills", "port-dx12-mods", "shaders");
                if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "generic_lbs_skin_raw40_dx12.cso")))
                {
                    return candidate;
                }
                cur = cur.Parent;
            }
        }
        throw new DirectoryNotFoundException("Could not locate bundled-skills/port-dx12-mods/shaders directory.");
    }

    [Fact]
    public void SelfContainedZzms_MergedSkeletonV2_AssemblesAnchoredPaletteAndSkinsBodyAndHair()
    {
        var profilesDir = FindRepoProfilesDirectory();
        var shadersDir = FindRepoBundledShadersDirectory();
        var profileSvc = new CharacterProfileService([profilesDir]);
        var robin = profileSvc.LoadAllProfiles()
            .FirstOrDefault(c => c.Id.Equals("robin", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(robin);
        var skin = robin!.Skins[0];
        var bodyPart = skin.Parts.First(p => p.PartId.Equals("Body", StringComparison.OrdinalIgnoreCase));
        var hairPart = skin.Parts.First(p => p.PartId.Equals("Hair", StringComparison.OrdinalIgnoreCase));

        var bodyIb = bodyPart.KnownDx11Hashes![0];
        var bodyVb = bodyPart.KnownDx11VbHashes![0];
        var hairIb = hairPart.KnownDx11Hashes![0];
        var hairVb = hairPart.KnownDx11VbHashes![0];

        var tempRoot = Path.Combine(Path.GetTempPath(), "pb-v4-zzms-" + Guid.NewGuid().ToString("N"));
        var srcDir = Path.Combine(tempRoot, "src");
        var outZip = Path.Combine(tempRoot, "out.zip");
        Directory.CreateDirectory(srcDir);
        try
        {
            // Synthesize 4 vertices for Body (using bone 205 from Hair table=1) and 4 vertices for Hair (local bone 2).
            File.WriteAllBytes(Path.Combine(srcDir, "BodyPos.buf"), new byte[40 * 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyTc.buf"), new byte[24 * 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "BodyA.ib"), new byte[12]);
            var bodyBlend = new byte[32 * 4];
            for (var v = 0; v < 4; v++)
            {
                BitConverter.TryWriteBytes(bodyBlend.AsSpan(v * 32 + 0, 4), 1.0f);
                BitConverter.TryWriteBytes(bodyBlend.AsSpan(v * 32 + 16, 4), v < 2 ? 0u : 205u);
            }
            File.WriteAllBytes(Path.Combine(srcDir, "BodyBlend.buf"), bodyBlend);

            File.WriteAllBytes(Path.Combine(srcDir, "HairPos.buf"), new byte[40 * 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "HairTc.buf"), new byte[20 * 4]);
            File.WriteAllBytes(Path.Combine(srcDir, "HairA.ib"), new byte[12]);
            var hairBlend = new byte[32 * 4];
            for (var v = 0; v < 4; v++)
            {
                BitConverter.TryWriteBytes(hairBlend.AsSpan(v * 32 + 0, 4), 1.0f);
                BitConverter.TryWriteBytes(hairBlend.AsSpan(v * 32 + 16, 4), 2u);
            }
            File.WriteAllBytes(Path.Combine(srcDir, "HairBlend.buf"), hairBlend);

            var modIni = $$"""
                [Constants]
                global $zzms_table = 0

                [TextureOverride_VB_Hair_Blend]
                hash = {{hairVb}}
                handling = skip
                if DRAW_TYPE == 2 || DRAW_TYPE == 4
                    vb1 = ResourceHairTc
                    vb2 = ResourceHairBlend
                    checktextureoverride = ib
                elif DRAW_TYPE == 1 && VERTEX_COUNT == 4
                    run = CommandListZZMS_Skin_hair
                endif

                [TextureOverride_VB_Body_Blend]
                hash = {{bodyVb}}
                handling = skip
                if DRAW_TYPE == 2 || DRAW_TYPE == 4
                    vb1 = ResourceBodyTc
                    vb2 = ResourceBodyBlend
                    checktextureoverride = ib
                elif DRAW_TYPE == 1 && VERTEX_COUNT == 4
                    run = CommandListZZMS_Skin_body
                endif

                [TextureOverride_Hair_A]
                hash = {{hairIb}}
                match_first_index = 0
                ib = ResourceHairAIB
                run = CommandListZZMS_Record
                drawindexed = 3, 0, 0

                [TextureOverride_Body_A]
                hash = {{bodyIb}}
                match_first_index = 0
                ib = ResourceBodyAIB
                run = CommandListZZMS_SkinNow_body
                ResourceZZMS_GameVb0 = ref vb0
                vb0 = ref PoolZZMS_Out_body[$zzms_o0]
                drawindexed = 3, 0, 0
                vb0 = ref ResourceZZMS_GameVb0

                [CommandListZZMS_Skin_body]
                ResourceZZMS_Input = ref vs-t0
                $zzms_table = 0
                run = CommandListZZMS_Import

                [CommandListZZMS_Skin_hair]
                ResourceZZMS_Input = ref vs-t0
                $zzms_table = 1
                run = CommandListZZMS_Import
                vb0 = ResourceHairPos
                vb2 = ResourceHairBlend
                draw = 4, 0

                [CommandListZZMS_Import]
                x0 = $zzms_table

                [CommandListZZMS_Record]
                $zzms_claim = @vb0

                [CommandListZZMS_SkinNow_body]
                $zzms_host0 = @vb0

                [ResourceZZMS_Components]
                type = Buffer
                format = R32G32B32A32_UINT
                data = 0 187 0 1 0 0 0 0 199 66 0 1 5 217 0 0

                [ResourceZZMS_SkinPosition_body]
                type = Buffer
                stride = 40
                filename = BodyPos.buf

                [ResourceZZMS_SkinBlend_body]
                type = Buffer
                stride = 32
                filename = BodyBlend.buf

                [ResourceZZMS_SkinParams_body]
                type = Buffer
                format = R32G32B32A32_UINT
                data = 4 32 65536 16

                [ResourceBodyTc]
                type = Buffer
                stride = 24
                filename = BodyTc.buf

                [ResourceBodyBlend]
                type = Buffer
                stride = 32
                filename = BodyBlend.buf

                [ResourceBodyAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = BodyA.ib

                [ResourceHairPos]
                type = Buffer
                stride = 40
                filename = HairPos.buf

                [ResourceHairTc]
                type = Buffer
                stride = 20
                filename = HairTc.buf

                [ResourceHairBlend]
                type = Buffer
                stride = 32
                filename = HairBlend.buf

                [ResourceHairAIB]
                type = Buffer
                format = DXGI_FORMAT_R32_UINT
                filename = HairA.ib
                """;
            File.WriteAllText(Path.Combine(srcDir, "mod.ini"), modIni, Encoding.UTF8);

            var converter = new V4ConverterService(profileSvc, shadersDir);
            var res = converter.ConvertToDx12Zip(
                srcDir,
                outZip,
                new AutoConvertOptions(
                    AllowPartialUnmatchedMeshes: false,
                    EnableProfileAutoLearn: false,
                    EngineVersion: ConverterEngineVersion.V4));

            Assert.True(res.Success, res.Message);
            Assert.NotNull(res.Diagnostics);
            Assert.Equal(0, res.Diagnostics!.ErrorCount);

            using var zip = ZipFile.OpenRead(outZip);
            Assert.NotNull(zip.GetEntry("shaders/generic_dx12_palette_to_merged_skeleton_dx12.cso"));
            Assert.NotNull(zip.GetEntry("shaders/generic_zzms_palette_assemble_dx12.cso"));
            Assert.NotNull(zip.GetEntry("shaders/generic_lbs_skin_dx12.cso"));

            using var sr = new StreamReader(zip.GetEntry("port_v2.ini")!.Open(), Encoding.UTF8);
            var portIni = sr.ReadToEnd();
            Assert.Contains("[TextureOverride_PreSkin_Body]", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[TextureOverride_PreSkin_Hair]", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[CustomShader_V4_ZZMS_Assemble_Body]", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("cs-t2 = Resource_V4_ZZMS_Palette_Body", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("cs-t8 = ResourceZZMS_Components", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[Resource_V4_ZZMS_Palette_Body]", portIni, StringComparison.OrdinalIgnoreCase);
            var paletteSectionStart = portIni.IndexOf("[Resource_V4_ZZMS_Palette_Body]", StringComparison.OrdinalIgnoreCase);
            var paletteSectionEnd = portIni.IndexOf("\n[", paletteSectionStart + 1, StringComparison.Ordinal);
            var paletteSection = paletteSectionEnd > paletteSectionStart ? portIni[paletteSectionStart..paletteSectionEnd] : portIni[paletteSectionStart..];
            Assert.Contains("compute_scope = command_list", paletteSection, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("compute_full_write = 1", paletteSection, StringComparison.OrdinalIgnoreCase);
            var bodyOutStart = portIni.IndexOf("[Resource_Body_SkinnedOut]", StringComparison.OrdinalIgnoreCase);
            var bodyOutEnd = portIni.IndexOf("\n[", bodyOutStart + 1, StringComparison.Ordinal);
            var bodyOutSection = bodyOutEnd > bodyOutStart ? portIni[bodyOutStart..bodyOutEnd] : portIni[bodyOutStart..];
            Assert.Contains("compute_scope = command_list", bodyOutSection, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("compute_full_write = 1", bodyOutSection, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("CommandListZZMS_SkinNow_body", portIni, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("PoolZZMS_Out_body", portIni, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }
}
