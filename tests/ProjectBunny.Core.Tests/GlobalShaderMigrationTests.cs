using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using ProjectBunny.Core.Services.Converter;
using ProjectBunny.Core.Services.ConverterV4;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class GlobalShaderMigrationTests : IDisposable
{
    private readonly string _tempRoot;

    public GlobalShaderMigrationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"pb-global-shader-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup races.
        }
    }

    [Fact]
    public void BundledProfilesAndShaderCatalog_HaveZeroFilterIndexConflictsAndValidHashes()
    {
        var repoProfilesDir = FindRepoProfilesDirectory();
        var catalogPath = Path.Combine(repoProfilesDir, GlobalShaderCatalogService.CatalogFileName);
        Assert.True(File.Exists(catalogPath), $"Missing bundled {catalogPath}");

        var rawJson = File.ReadAllText(catalogPath, Encoding.UTF8);
        Assert.True(
            GlobalShaderCatalogService.TryParseAndValidate(rawJson, out var catalog, out var validation),
            $"shader-catalog.json validation failed: {string.Join("; ", validation.Errors)}");
        Assert.NotNull(catalog);
        Assert.Empty(validation.Warnings);

        var profileSvc = new CharacterProfileService(
            searchDirectories: [repoProfilesDir],
            userProfilesDirectory: Path.Combine(_tempRoot, "local"),
            remoteProfilesDirectory: Path.Combine(_tempRoot, "remote"));
        var allProfiles = profileSvc.LoadAllProfiles();

        Assert.True(allProfiles.Count >= 60, $"Expected bundled character profiles, got {allProfiles.Count}");
        Assert.DoesNotContain(allProfiles, p => p.Id.Equals("shader-catalog", StringComparison.OrdinalIgnoreCase));

        var globalFilters = GlobalShaderCatalogService.BuildGlobalPixelShaderFilters(
            catalog!,
            allProfiles,
            out var conflicts);

        Assert.Empty(conflicts);
        Assert.Contains(globalFilters, f => f.FilterIndex == 1);
        Assert.Contains(globalFilters, f => f.FilterIndex == 2);
        Assert.Contains(globalFilters, f => f.FilterIndex == 3);
        Assert.Contains(globalFilters, f => f.FilterIndex == 4);
    }

    [Fact]
    public void TryParseAndValidate_RejectsConflictingPsFilterIndexAndCrossCategoryCsHash()
    {
        const string badPsConflict = """
        {
          "schemaVersion": 1,
          "gameVersion": "3.5.0",
          "skinningComputeShaders": {
            "4bone": { "current": "0e413398e86f7c2d", "blendStride": 32, "legacy": [] }
          },
          "pixelShaderFilters": {
            "charMainColor": { "filterIndex": 1, "hashes": ["1111222233334444"] },
            "charOutline":   { "filterIndex": 2, "hashes": ["1111222233334444"] }
          }
        }
        """;
        Assert.False(GlobalShaderCatalogService.TryParseAndValidate(badPsConflict, out _, out var v1));
        Assert.Contains(v1.Errors, e => e.Contains("PS 哈希冲突"));

        const string badCsConflict = """
        {
          "schemaVersion": 1,
          "gameVersion": "3.5.0",
          "skinningComputeShaders": {
            "4bone": { "current": "0e413398e86f7c2d", "blendStride": 32, "legacy": ["aaaa1111bbbb2222"] },
            "1bone": { "current": "aaaa1111bbbb2222", "blendStride": 4,  "legacy": [] }
          },
          "pixelShaderFilters": {
            "charOutline": { "filterIndex": 2, "hashes": ["6ca74992200d35ca"] }
          }
        }
        """;
        Assert.False(GlobalShaderCatalogService.TryParseAndValidate(badCsConflict, out _, out var v2));
        Assert.Contains(v2.Errors, e => e.Contains("蒙皮 CS 哈希冲突"));
    }

    [Fact]
    public void EnsureSharedCoreFiles_EmitsGlobalPsFiltersIntoPbCoreIni_AndIsIdempotent()
    {
        var gameDir = Path.Combine(_tempRoot, "game");
        Directory.CreateDirectory(gameDir);

        var localDir = Path.Combine(_tempRoot, "profiles-local");
        var catSvc = new GlobalShaderCatalogService(
            customLocalDirectory: localDir,
            customRemoteDirectory: Path.Combine(_tempRoot, "profiles-remote"),
            customBundledDirectories: []);

        var firstChanged = Dx12ModService.EnsureSharedCoreFiles(gameDir, catSvc);
        Assert.True(firstChanged);

        var coreIniPath = Path.Combine(gameDir, Dx12ModService.CoreIniRelativePath);
        Assert.True(File.Exists(coreIniPath));
        var content1 = File.ReadAllText(coreIniPath, Encoding.UTF8);

        Assert.Contains("[ShaderOverride_PB_PS_1_36b2c3]", content1);
        Assert.Contains("hash = 36b2c3c37e57ca47", content1);
        Assert.Contains("filter_index = 1", content1);
        Assert.Contains("[ShaderOverride_PB_PS_2_6ca749]", content1);
        Assert.Contains("hash = 6ca74992200d35ca", content1);
        Assert.Contains("[ShaderOverride_PB_PS_3_2be893]", content1);
        Assert.Contains("[ShaderOverride_PB_PS_4_cad3db]", content1);

        // Second run with unchanged catalog is strictly idempotent.
        var secondChanged = Dx12ModService.EnsureSharedCoreFiles(gameDir, catSvc);
        Assert.False(secondChanged);

        // Rotating to a new PS hash in local catalog updates pb_core.ini immediately.
        var rotated = GlobalShaderCatalogService.CreateBuiltInDefault() with
        {
            GameVersion = "3.5.0",
            PixelShaderFilters = new Dictionary<string, PixelShaderFilterGroup>(StringComparer.OrdinalIgnoreCase)
            {
                ["charOutline"] = new(2, ["fedcba9876543210"])
            }
        };
        GlobalShaderCatalogService.SaveCatalogAtomic(catSvc.LocalCatalogFilePath, rotated);
        catSvc.InvalidateCache();

        var thirdChanged = Dx12ModService.EnsureSharedCoreFiles(gameDir, catSvc);
        Assert.True(thirdChanged);
        var content2 = File.ReadAllText(coreIniPath, Encoding.UTF8);
        Assert.Contains("[ShaderOverride_PB_PS_2_fedcba]", content2);
        Assert.Contains("hash = fedcba9876543210", content2);
    }

    [Fact]
    public void MigrateInstalledModsGlobalShaderHashes_ReplacesOnlyLegacySkinningCs_PreservesCustomCsAndIsIdempotent()
    {
        var gameDir = Path.Combine(_tempRoot, "game-mig");
        var modsRoot = Path.Combine(gameDir, Dx12ModService.StoreFolder, "mods");
        var modA = Path.Combine(modsRoot, "ellen-mod");
        var modB = Path.Combine(modsRoot, "miyabi-mod");
        var disabledDir = Path.Combine(modA, "disabled");
        Directory.CreateDirectory(modA);
        Directory.CreateDirectory(modB);
        Directory.CreateDirectory(disabledDir);

        var iniA = Path.Combine(modA, "port_v2.ini");
        var iniB = Path.Combine(modB, "port_v2.ini");
        var iniDisabled = Path.Combine(disabledDir, "old.ini");

        File.WriteAllText(iniA,
            "[TextureOverride_PreSkin_Body]\r\n" +
            "hash = 34ffca3c\r\n" +
            "cs_hash = 0e413398e86f7c2d ; 4-bone body\r\n" +
            "\r\n" +
            "[TextureOverride_PreSkin_EyeBrows]\r\n" +
            "hash = 1b0053c4\r\n" +
            "cs_hash = 943a90d03368f560\r\n" +
            "\r\n" +
            "[TextureOverride_CustomSkirt]\r\n" +
            "cs_hash = 777788889999aaaa\r\n",
            new UTF8Encoding(false));

        File.WriteAllText(iniB,
            "[TextureOverride_PreSkin_Body]\n" +
            "cs_hash = dead0000beef1111\n",
            new UTF8Encoding(false));

        File.WriteAllText(iniDisabled,
            "[TextureOverride_PreSkin_Old]\r\n" +
            "cs_hash = 0e413398e86f7c2d\r\n",
            new UTF8Encoding(false));

        var localDir = Path.Combine(_tempRoot, "cat-local");
        var catSvc = new GlobalShaderCatalogService(
            customLocalDirectory: localDir,
            customRemoteDirectory: Path.Combine(_tempRoot, "cat-remote"),
            customBundledDirectories: []);

        var nextCatalog = new GlobalShaderCatalog(
            SchemaVersion: 1,
            GameVersion: "3.5.0",
            UpdatedAt: DateTimeOffset.UtcNow,
            SkinningComputeShaders: new Dictionary<string, SkinningCsCategoryEntry>(StringComparer.OrdinalIgnoreCase)
            {
                ["4bone"] = new("aaaa1111bbbb2222", 32, ["0e413398e86f7c2d", "dead0000beef1111"]),
                ["2bone"] = new("0ddfde86216bfbee", 16, []),
                ["1bone"] = new("cccc3333dddd4444", 4, ["943a90d03368f560"])
            },
            PixelShaderFilters: GlobalShaderCatalogService.CreateBuiltInDefault().PixelShaderFilters);
        GlobalShaderCatalogService.SaveCatalogAtomic(catSvc.LocalCatalogFilePath, nextCatalog);

        var res1 = Dx12ModService.MigrateInstalledModsGlobalShaderHashes(gameDir, catSvc);
        Assert.True(res1.Success);
        Assert.True(res1.CoreIniUpdated);
        Assert.Equal(2, res1.ScannedModCount);
        Assert.Equal(2, res1.UpdatedModCount);
        Assert.Equal(3, res1.TotalCsHashReplacements);

        var updatedA = File.ReadAllText(iniA, Encoding.UTF8);
        Assert.Contains("cs_hash = aaaa1111bbbb2222 ; 4-bone body\r\n", updatedA);
        Assert.Contains("cs_hash = cccc3333dddd4444\r\n", updatedA);
        Assert.Contains("cs_hash = 777788889999aaaa\r\n", updatedA); // Custom CS untouched

        var updatedB = File.ReadAllText(iniB, Encoding.UTF8);
        Assert.Equal("[TextureOverride_PreSkin_Body]\ncs_hash = aaaa1111bbbb2222\n", updatedB); // Preserved LF

        var untouchedDisabled = File.ReadAllText(iniDisabled, Encoding.UTF8);
        Assert.Contains("cs_hash = 0e413398e86f7c2d", untouchedDisabled); // Disabled dir untouched

        // Second run is strictly idempotent.
        var res2 = Dx12ModService.MigrateInstalledModsGlobalShaderHashes(gameDir, catSvc);
        Assert.True(res2.Success);
        Assert.False(res2.CoreIniUpdated);
        Assert.Equal(0, res2.UpdatedModCount);
        Assert.Equal(0, res2.TotalCsHashReplacements);
    }

    [Fact]
    public void V4Converter_SharedCoreModeOmitsGlobalPsFilters_WhileStandaloneIncludesThemAndKeepsCustomFilters()
    {
        var profileDir = Path.Combine(_tempRoot, "v4-profiles");
        Directory.CreateDirectory(profileDir);

        var prof = new CharacterProfile(
            Id: "test-char",
            DisplayName: "测试角色",
            Aliases: ["TestChar"],
            Skins:
            [
                new CharacterSkinProfile(
                    SkinId: "default",
                    DisplayName: "默认皮肤",
                    Aliases: ["default"],
                    GameVersion: "3.4.0",
                    Parts:
                    [
                        new CharacterPartProfile(
                            PartId: "Body",
                            DisplayName: "主体",
                            Dx12IbHash: "aa11bb22",
                            Ranges: [new PartDrawRange("BodyA", 0, 6)],
                            PreSkin: new PreSkinSignature("0e413398e86f7c2d", "11223344", "55667788"),
                            KnownDx11Hashes: ["cc33dd44"],
                            KnownDx11VbHashes: ["99887766"]),
                        new CharacterPartProfile(
                            PartId: "Banner",
                            DisplayName: "旗帜",
                            Dx12IbHash: "ee55ff66",
                            Ranges: [new PartDrawRange("BannerA", 0, 6)],
                            PreSkin: null,
                            KnownDx11Hashes: ["77665544"],
                            KnownDx11TextureHashes: new Dictionary<string, List<string>> { ["ps-t3"] = ["12345678"] },
                            PureTextureFilterIndex: 91)
                    ],
                    ShaderFilters:
                    [
                        new CharacterShaderFilterProfile("ShaderOverride_PS_CharOutline", "6ca74992200d35ca", 2),
                        new CharacterShaderFilterProfile("ShaderOverride_PS_CustomBanner", "43dc43d74fb09647", 91)
                    ])
            ]);

        var profileSvc = new CharacterProfileService(
            searchDirectories: [],
            userProfilesDirectory: profileDir,
            remoteProfilesDirectory: Path.Combine(_tempRoot, "v4-remote"));
        profileSvc.SaveExtractedSkin(prof.Id, prof.DisplayName, prof.Skins[0], prof.Aliases);

        var modDir = Path.Combine(_tempRoot, "dx11-mod");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "mod.ini"), """
            [TextureOverrideBodyIB]
            hash = cc33dd44
            match_first_index = 0
            ib = ResourceBodyIB
            ps-t3 = ResourceBodyDiff
            ps-t4 = ResourceBodyNorm
            drawindexed = auto

            [TextureOverrideBodyVB]
            hash = 99887766
            vb0 = ResourceBodyPos
            vb1 = ResourceBodyTex
            vb2 = ResourceBodyBlend

            [TextureOverrideBannerTex]
            hash = 12345678
            this = ResourceBannerAlt

            [ResourceBodyIB]
            type = Buffer
            format = DXGI_FORMAT_R32_UINT
            filename = body.ib

            [ResourceBodyPos]
            type = Buffer
            stride = 40
            filename = pos.buf

            [ResourceBodyTex]
            type = Buffer
            stride = 20
            filename = tex.buf

            [ResourceBodyBlend]
            type = Buffer
            stride = 32
            filename = blend.buf

            [ResourceBodyDiff]
            filename = diff.dds

            [ResourceBodyNorm]
            filename = norm.dds

            [ResourceBannerAlt]
            filename = banner.dds
            """, new UTF8Encoding(false));

        File.WriteAllBytes(Path.Combine(modDir, "body.ib"), MakeUint32Ib([0, 1, 2, 3, 4, 5]));
        File.WriteAllBytes(Path.Combine(modDir, "pos.buf"), new byte[6 * 40]);
        File.WriteAllBytes(Path.Combine(modDir, "tex.buf"), new byte[6 * 20]);
        File.WriteAllBytes(Path.Combine(modDir, "blend.buf"), new byte[6 * 32]);
        File.WriteAllText(Path.Combine(modDir, "diff.dds"), "DDS ");
        File.WriteAllText(Path.Combine(modDir, "norm.dds"), "DDS ");
        File.WriteAllText(Path.Combine(modDir, "banner.dds"), "DDS ");

        var v4 = new V4ConverterService(profileSvc);

        // Mode A: Shared core mode omits globally covered filter_index 1..4 PS filters, keeps custom fi=91.
        var sharedZip = Path.Combine(_tempRoot, "out-shared.zip");
        var sharedRes = v4.ConvertToDx12Zip(modDir, sharedZip, new AutoConvertOptions(UseSharedCoreFallbackResources: true));
        Assert.True(sharedRes.Success, sharedRes.Message);
        var sharedIni = ReadZipText(sharedZip, "port_v2.ini");
        Assert.DoesNotContain("[ShaderOverride_PS_CharOutline]", sharedIni, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[ShaderOverride_PS_CustomBanner]", sharedIni, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("filter_index = 91", sharedIni, StringComparison.OrdinalIgnoreCase);

        // Mode B: Standalone mode emits full self-contained ShaderOverride_PS_* sections.
        var standaloneZip = Path.Combine(_tempRoot, "out-standalone.zip");
        var standaloneRes = v4.ConvertToDx12Zip(modDir, standaloneZip, new AutoConvertOptions(UseSharedCoreFallbackResources: false));
        Assert.True(standaloneRes.Success, standaloneRes.Message);
        var standaloneIni = ReadZipText(standaloneZip, "port_v2.ini");
        Assert.Contains("[ShaderOverride_PS_CharOutline]", standaloneIni, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[ShaderOverride_PS_CustomBanner]", standaloneIni, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SyncFromSkinProbes_RotatesSkinningCsAndUpdatesProfilesAndIndex()
    {
        var profilesDir = Path.Combine(_tempRoot, "repo-profiles");
        Directory.CreateDirectory(profilesDir);
        var catalogPath = Path.Combine(profilesDir, GlobalShaderCatalogService.CatalogFileName);
        GlobalShaderCatalogService.SaveCatalogAtomic(catalogPath, GlobalShaderCatalogService.CreateBuiltInDefault());

        var sampleProfilePath = Path.Combine(profilesDir, "sample-char.json");
        var sampleProfile = new CharacterProfile(
            "sample-char",
            "样本角色",
            ["Sample"],
            [
                new CharacterSkinProfile(
                    "default",
                    "默认皮肤",
                    ["default"],
                    "3.4.0",
                    [
                        new CharacterPartProfile("Body", "主体", "ea9ad6ca", [new PartDrawRange("BodyA", 0, 100)], new PreSkinSignature("0e413398e86f7c2d", "34ffca3c", "e330b06f", 2, 32)),
                        new CharacterPartProfile("EyeBrows", "眉毛", "1b11d358", [new PartDrawRange("EyeBrowsA", 0, 20)], new PreSkinSignature("943a90d03368f560", "1b0053c4", "fd81e886", 2, 4))
                    ])
            ]);
        File.WriteAllText(sampleProfilePath, JsonSerializer.Serialize(sampleProfile, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        }), new UTF8Encoding(false));

        var probePath = Path.Combine(_tempRoot, "probe-350.json");
        File.WriteAllText(probePath, """
        {
          "preskins": [
            {
              "id": 1,
              "cs": "1111aaaa2222bbbb",
              "inferred": { "position_slot": 0, "blend_slot": 1, "palette_slot": 2, "blend_stride": 32 }
            },
            {
              "id": 2,
              "cs": "3333cccc4444dddd",
              "inferred": { "position_slot": 0, "blend_slot": 1, "palette_slot": 2, "blend_stride": 4 }
            }
          ],
          "draws": [
            { "preskin_id": 1, "ps": "9999eeee8888ffff" },
            { "preskin_id": 2, "ps": "6ca74992200d35ca" }
          ],
          "shader_layouts": {
            "9999eeee8888ffff": {
              "srv_texture2d_slots": [2, 3, 4, 5, 6],
              "bindings": [
                { "class": "SRV", "kind": "Texture2DArray", "reg": 7, "space": 0, "count": 1 }
              ]
            }
          }
        }
        """, new UTF8Encoding(false));

        // 1. Dry-run leaves disk untouched.
        var dry = GlobalShaderCatalogService.SyncFromSkinProbes(
            [probePath],
            catalogPath,
            gameVersion: "3.5.0",
            profilesDirToUpdate: profilesDir,
            dryRun: true);
        Assert.True(dry.Success);
        Assert.Equal(2, dry.CsChangeCount);
        Assert.Equal(1, dry.PsAddCount);
        Assert.Equal(0, dry.UpdatedProfileFiles);

        // 2. Apply updates shader-catalog.json, archives old CS to legacy[], updates sample-char.json & index.json.
        var applied = GlobalShaderCatalogService.SyncFromSkinProbes(
            [probePath],
            catalogPath,
            gameVersion: "3.5.0",
            profilesDirToUpdate: profilesDir,
            dryRun: false);
        Assert.True(applied.Success);
        Assert.Equal(2, applied.CsChangeCount);
        Assert.Equal(1, applied.PsAddCount);
        Assert.Equal(1, applied.UpdatedProfileFiles);

        Assert.True(GlobalShaderCatalogService.TryLoadValidatedFile(catalogPath, out var newCat));
        Assert.NotNull(newCat);
        Assert.Equal("3.5.0", newCat!.GameVersion);
        Assert.Equal("1111aaaa2222bbbb", newCat.SkinningComputeShaders["4bone"].Current);
        Assert.Contains("0e413398e86f7c2d", newCat.SkinningComputeShaders["4bone"].Legacy);
        Assert.Equal("3333cccc4444dddd", newCat.SkinningComputeShaders["1bone"].Current);
        Assert.Contains("943a90d03368f560", newCat.SkinningComputeShaders["1bone"].Legacy);
        Assert.Contains("9999eeee8888ffff", newCat.PixelShaderFilters["charMainColor"].Hashes);

        var updatedProfileJson = File.ReadAllText(sampleProfilePath, Encoding.UTF8);
        Assert.Contains("1111aaaa2222bbbb", updatedProfileJson);
        Assert.Contains("3333cccc4444dddd", updatedProfileJson);
        Assert.Contains("\"gameVersion\": \"3.5.0\"", updatedProfileJson);
        Assert.True(File.Exists(Path.Combine(profilesDir, "index.json")));
    }

    [Fact]
    public void DryRunPrecheck_ElevationMigrateShaders_AndEnsureSharedCoreResources_WorkEndToEndWithoutTouchingCleanDisk()
    {
        var gameDir = Path.Combine(_tempRoot, "game-upgrade");
        var modsRoot = Path.Combine(gameDir, Dx12ModService.StoreFolder, "mods");
        var modDir = Path.Combine(modsRoot, "legacy-ellen");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(gameDir, GameLauncherService.GameExeName), "MZ", Encoding.ASCII);
        File.WriteAllText(Path.Combine(gameDir, "d3d12.dll"), "MZ", Encoding.ASCII);

        // Simulate an older installation whose d3dx.ini lacks pb_core.ini include and whose installed mod has a legacy cs_hash.
        var d3dxIniPath = Path.Combine(gameDir, "d3dx.ini");
        File.WriteAllText(d3dxIniPath, "[Include]\r\ninclude = DX12ModManager\\mods\\legacy-ellen\\port_v2.ini\r\n", new UTF8Encoding(false));

        var modIniPath = Path.Combine(modDir, "port_v2.ini");
        var originalModIni = "[TextureOverride_PreSkin_Body]\r\ncs_hash = 0e413398e86f7c2d\r\n";
        File.WriteAllText(modIniPath, originalModIni, new UTF8Encoding(false));

        var userProfilesDir = Path.Combine(_tempRoot, "upgrade-profiles-local");
        var remoteProfilesDir = Path.Combine(_tempRoot, "upgrade-profiles-remote");
        var catSvc = new GlobalShaderCatalogService(
            customLocalDirectory: userProfilesDir,
            customRemoteDirectory: remoteProfilesDir,
            customBundledDirectories: []);

        var upgradedCatalog = new GlobalShaderCatalog(
            SchemaVersion: 1,
            GameVersion: "3.5.0",
            UpdatedAt: DateTimeOffset.UtcNow,
            SkinningComputeShaders: new Dictionary<string, SkinningCsCategoryEntry>(StringComparer.OrdinalIgnoreCase)
            {
                ["4bone"] = new("beef4444cafe5555", 32, ["0e413398e86f7c2d"]),
                ["2bone"] = new("0ddfde86216bfbee", 16, []),
                ["1bone"] = new("943a90d03368f560", 4, [])
            },
            PixelShaderFilters: GlobalShaderCatalogService.CreateBuiltInDefault().PixelShaderFilters);
        GlobalShaderCatalogService.SaveCatalogAtomic(catSvc.RemoteCatalogFilePath, upgradedCatalog);

        // 1. Read-only dryRun precheck detects pending pb_core.ini + d3dx.ini mount + legacy cs_hash with ZERO disk mutations.
        var coreDir = Path.Combine(gameDir, Dx12ModService.StoreFolder, "core");
        var preview = Dx12ModService.MigrateInstalledModsGlobalShaderHashes(
            gameDir,
            catSvc,
            dryRun: true);
        Assert.True(preview.Success);
        Assert.True(preview.CoreIniUpdated);
        Assert.Equal(1, preview.UpdatedModCount);
        Assert.Equal(1, preview.TotalCsHashReplacements);
        Assert.False(Directory.Exists(coreDir));
        Assert.Equal(originalModIni, File.ReadAllText(modIniPath, Encoding.UTF8));
        Assert.DoesNotContain("pb_core.ini", File.ReadAllText(d3dxIniPath, Encoding.UTF8), StringComparison.OrdinalIgnoreCase);

        // 2. ElevationService "migrate-shaders" worker path applies pb_core.ini, mounts d3dx.ini, and migrates cs_hash using caller profile directories.
        var modSvc = new Dx12ModService(
            profileService: new CharacterProfileService(
                searchDirectories: [],
                userProfilesDirectory: userProfilesDir,
                remoteProfilesDirectory: remoteProfilesDir));
        var workerRes = ElevationService.ExecuteDirectly(modSvc, new WorkerRequest
        {
            Action = "migrate-shaders",
            GameDirectory = gameDir,
            TriggerHotReload = false,
            UserProfilesDirectory = userProfilesDir,
            RemoteProfilesDirectory = remoteProfilesDir
        });
        Assert.True(workerRes.Success, workerRes.Message);
        Assert.True(File.Exists(Path.Combine(coreDir, "pb_core.ini")));
        Assert.Contains("DX12ModManager\\core\\pb_core.ini", File.ReadAllText(d3dxIniPath, Encoding.UTF8), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cs_hash = beef4444cafe5555", File.ReadAllText(modIniPath, Encoding.UTF8), StringComparison.Ordinal);

        // 3. Subsequent dryRun precheck reports zero pending work (so startup never triggers redundant writes or UAC prompts).
        var afterPreview = Dx12ModService.MigrateInstalledModsGlobalShaderHashes(
            gameDir,
            catSvc,
            dryRun: true);
        Assert.True(afterPreview.Success);
        Assert.False(afterPreview.CoreIniUpdated);
        Assert.Equal(0, afterPreview.UpdatedModCount);
        Assert.Equal(0, afterPreview.TotalCsHashReplacements);
    }

    private static string FindRepoProfilesDirectory()
    {
        var probe = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && probe is not null; i++)
        {
            var cand = Path.Combine(probe.FullName, "profiles");
            if (Directory.Exists(cand) && File.Exists(Path.Combine(cand, "index.json")))
            {
                return cand;
            }
            probe = probe.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repo profiles/ directory.");
    }

    private static byte[] MakeUint32Ib(uint[] indices)
    {
        var buf = new byte[indices.Length * 4];
        for (var i = 0; i < indices.Length; i++)
        {
            BitConverter.TryWriteBytes(buf.AsSpan(i * 4, 4), indices[i]);
        }
        return buf;
    }

    private static string ReadZipText(string zipPath, string entryFileName)
    {
        using var z = ZipFile.OpenRead(zipPath);
        var entry = z.Entries.Single(e => e.FullName.EndsWith(entryFileName, StringComparison.OrdinalIgnoreCase));
        using var sr = new StreamReader(entry.Open(), Encoding.UTF8);
        return sr.ReadToEnd();
    }
}
