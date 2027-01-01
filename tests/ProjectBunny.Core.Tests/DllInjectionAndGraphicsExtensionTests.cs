using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ProjectBunny.Core.Models;
using ProjectBunny.Core.Services;
using Xunit;

namespace ProjectBunny.Core.Tests;

public sealed class DllInjectionAndGraphicsExtensionTests : IDisposable
{
    private readonly string _tempRoot;

    public DllInjectionAndGraphicsExtensionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"pbmm-ext-tests-{Guid.NewGuid():N}");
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
            // Ignore temp cleanup race.
        }
    }

    private static byte[] BuildMinimalPeBytes(ushort machine, bool isDll)
    {
        var buf = new byte[256];
        buf[0] = (byte)'M';
        buf[1] = (byte)'Z';
        BitConverter.GetBytes(0x80).CopyTo(buf, 0x3C);

        buf[0x80] = (byte)'P';
        buf[0x81] = (byte)'E';
        buf[0x82] = 0;
        buf[0x83] = 0;

        BitConverter.GetBytes(machine).CopyTo(buf, 0x84);
        ushort characteristics = isDll ? (ushort)0x2022 : (ushort)0x0022;
        BitConverter.GetBytes(characteristics).CopyTo(buf, 0x80 + 22);
        return buf;
    }

    [Fact]
    public void ValidatePeFile_Accepts64BitDll_AndRejects32BitExeOrSelfD3d12()
    {
        var gameDir = Path.Combine(_tempRoot, "Game");
        Directory.CreateDirectory(gameDir);

        var valid64Dll = Path.Combine(_tempRoot, "ReShade64.dll");
        File.WriteAllBytes(valid64Dll, BuildMinimalPeBytes(DllInjectionService.ImageFileMachineAmd64, isDll: true));

        var x86Dll = Path.Combine(_tempRoot, "ReShade32.dll");
        File.WriteAllBytes(x86Dll, BuildMinimalPeBytes(DllInjectionService.ImageFileMachineI386, isDll: true));

        var x64Exe = Path.Combine(_tempRoot, "Tool64.exe");
        File.WriteAllBytes(x64Exe, BuildMinimalPeBytes(DllInjectionService.ImageFileMachineAmd64, isDll: false));

        var gameD3d12 = Path.Combine(gameDir, "d3d12.dll");
        File.WriteAllBytes(gameD3d12, BuildMinimalPeBytes(DllInjectionService.ImageFileMachineAmd64, isDll: true));

        var resValid = DllInjectionService.ValidatePeFile(valid64Dll, gameDir);
        Assert.True(resValid.IsValid);
        Assert.True(resValid.Is64Bit);
        Assert.True(resValid.IsDll);

        var resX86 = DllInjectionService.ValidatePeFile(x86Dll, gameDir);
        Assert.False(resX86.IsValid);
        Assert.False(resX86.Is64Bit);

        var resExe = DllInjectionService.ValidatePeFile(x64Exe, gameDir);
        Assert.False(resExe.IsValid);
        Assert.False(resExe.IsDll);

        var resSelf = DllInjectionService.ValidatePeFile(gameD3d12, gameDir);
        Assert.False(resSelf.IsValid);
        Assert.True(resSelf.IsBlockedD3d12);
    }

    [Fact]
    public void D3dxIniParser_SetAndGetExtraLibraries_RoundTripsAndCleansCleanly()
    {
        const string baseIni = """
            [Loader]
            target = ZenlessZoneZero.exe
            [System]
            mcp_enabled = 1
            [Include]
            include = DX12ModManager\mods\test\mod.ini
            """;

        var paths = new[]
        {
            @"C:\Users\Test User\AppData\Local\DX12ModManager\extensions\ReShade64.dll",
            @"D:\Tools\OptiScaler Folder\OptiScaler.dll"
        };

        var updated = D3dxIniParser.SetExtraLibraries(baseIni, paths);
        var parsed = D3dxIniParser.GetExtraLibraries(updated);

        Assert.Equal(2, parsed.Count);
        Assert.Equal(paths[0], parsed[0]);
        Assert.Equal(paths[1], parsed[1]);
        Assert.Contains("allow_extra_swapchain_hooks = 1", updated);
        Assert.Contains("bypass_foreign_private_devices = 1", updated);

        var cleaned = D3dxIniParser.SetExtraLibraries(updated, []);
        Assert.Empty(D3dxIniParser.GetExtraLibraries(cleaned));
        Assert.DoesNotContain("extra_libraries", cleaned);
        Assert.DoesNotContain("allow_extra_swapchain_hooks", cleaned);
        Assert.Contains("mcp_enabled = 1", cleaned);
    }

    [Fact]
    public void BuildInjectionPlan_EnforcesMutexGroupAndSplitsModes()
    {
        var dllA = Path.Combine(_tempRoot, "ConsumerA.dll");
        var dllB = Path.Combine(_tempRoot, "ConsumerB.dll");
        var dllC = Path.Combine(_tempRoot, "CustomOverlay.dll");
        foreach (var p in new[] { dllA, dllB, dllC })
        {
            File.WriteAllBytes(p, BuildMinimalPeBytes(DllInjectionService.ImageFileMachineAmd64, isDll: true));
        }

        var settings = new AppSettings
        {
            EnableExtraDllInjection = true,
            ExtraDllEntries =
            [
                new ExtraDllEntry { DisplayName = "Consumer A", DllPath = dllA, Enabled = true, Order = 0, Mode = DllInjectionMode.RuntimeChain, MutexGroup = "NeuralStack" },
                new ExtraDllEntry { DisplayName = "Consumer B", DllPath = dllB, Enabled = true, Order = 1, Mode = DllInjectionMode.RuntimeChain, MutexGroup = "NeuralStack" },
                new ExtraDllEntry { DisplayName = "Overlay C", DllPath = dllC, Enabled = true, Order = 2, Mode = DllInjectionMode.ExternalRemoteThread }
            ]
        };

        var svc = new DllInjectionService();
        var plan = svc.BuildInjectionPlan(settings);

        Assert.True(plan.MasterEnabled);
        Assert.Single(plan.RuntimeChainEntries);
        Assert.Equal(dllA, plan.RuntimeChainEntries[0].DllPath);
        Assert.Single(plan.ExternalEntries);
        Assert.Equal(dllC, plan.ExternalEntries[0].DllPath);
        Assert.Contains(plan.Warnings, w => w.Contains("NeuralStack", StringComparison.Ordinal));
    }

    [Fact]
    public void GpuCapabilityService_ClassifiesNvidiaAndAmdTiers_AndDetectsHybridMultiGpu()
    {
        var iGpu = GpuCapabilityService.ClassifyAdapter(
            "Intel(R) Iris(R) Xe Graphics",
            GpuCapabilityService.VendorIntel,
            0x46A6,
            128UL * 1024 * 1024,
            isSoftwareAdapter: false);

        var rtx4070 = GpuCapabilityService.ClassifyAdapter(
            "NVIDIA GeForce RTX 4070 Laptop GPU",
            GpuCapabilityService.VendorNvidia,
            0x2860,
            8UL * 1024 * 1024 * 1024,
            isSoftwareAdapter: false,
            driverVersion: "32.0.16.1664");

        var nvReport = GpuCapabilityService.BuildCapabilityReport([iGpu, rtx4070]);
        Assert.True(nvReport.SupportsDlss5);
        Assert.True(nvReport.IsHybridMultiGpu);
        Assert.Equal(GpuArchitectureTier.NvidiaAdaRtx40, nvReport.PrimaryAdapter?.Tier);
        Assert.Equal(GpuCapabilityService.RouteNvidiaOptiScalerF5, nvReport.RecommendedRouteId);
        Assert.Contains(nvReport.Advisories, a => a.Contains("616.64", StringComparison.Ordinal));

        var gtx1660 = GpuCapabilityService.ClassifyAdapter(
            "NVIDIA GeForce GTX 1660 SUPER",
            GpuCapabilityService.VendorNvidia,
            0x21C4,
            6UL * 1024 * 1024 * 1024,
            isSoftwareAdapter: false);
        var legacyReport = GpuCapabilityService.BuildCapabilityReport([gtx1660]);
        Assert.False(legacyReport.SupportsDlss5);

        var rx9070 = GpuCapabilityService.ClassifyAdapter(
            "AMD Radeon RX 9070 XT",
            GpuCapabilityService.VendorAmd,
            0x7550,
            16UL * 1024 * 1024 * 1024,
            isSoftwareAdapter: false);
        var amdReport = GpuCapabilityService.BuildCapabilityReport([rx9070]);
        Assert.True(amdReport.SupportsDlss5);
        Assert.Equal(GpuArchitectureTier.AmdRdna4Rx9000, amdReport.PrimaryAdapter?.Tier);
        Assert.Equal(GpuCapabilityService.RouteAmdNativeAmdnr, amdReport.RecommendedRouteId);
    }

    [Fact]
    public void Dlss5Orchestrator_ActivatesIsolatedRoute_PreservesLicenses_AndLeavesGameRootClean()
    {
        var gameDir = Path.Combine(_tempRoot, "ZZZGame");
        var extRoot = Path.Combine(_tempRoot, "ExtensionsStore");
        Directory.CreateDirectory(gameDir);
        File.WriteAllText(Path.Combine(gameDir, "ZenlessZoneZero.exe"), "stub");
        File.WriteAllText(Path.Combine(gameDir, "d3dx.ini"), "[System]\nmcp_enabled = 1\n");

        // Build a synthetic SFX .exe containing a ZIP archive with ReShade64.dll (verifies SFX extractor too!)
        var sfxPath = Path.Combine(_tempRoot, "ReShade_Setup_Addon.exe");
        using (var ms = new MemoryStream())
        {
            var stubPrefix = new byte[128];
            stubPrefix[0] = (byte)'M';
            stubPrefix[1] = (byte)'Z';
            ms.Write(stubPrefix, 0, stubPrefix.Length);
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = zip.CreateEntry("ReShade64.dll");
                using var es = entry.Open();
                var pe = BuildMinimalPeBytes(DllInjectionService.ImageFileMachineAmd64, isDll: true);
                es.Write(pe, 0, pe.Length);
            }
            File.WriteAllBytes(sfxPath, ms.ToArray());
        }

        // Also build a nested single-folder ZIP simulating OptiScaler-DLSS5-1.3.0-win-x64.zip ("DLSS5-Optimised/OptiScaler.dll" + "DLSS5-Optimised/OptiScaler.ini")
        var nestedOptiZip = Path.Combine(_tempRoot, "OptiScaler-DLSS5-win-x64.zip");
        using (var zfs = new FileStream(nestedOptiZip, FileMode.Create, FileAccess.Write))
        using (var zip = new ZipArchive(zfs, ZipArchiveMode.Create))
        {
            var dllEntry = zip.CreateEntry("DLSS5-Optimised/OptiScaler.dll");
            using (var es = dllEntry.Open())
            {
                var pe = BuildMinimalPeBytes(DllInjectionService.ImageFileMachineAmd64, isDll: true);
                es.Write(pe, 0, pe.Length);
            }
            var iniEntry = zip.CreateEntry("DLSS5-Optimised/OptiScaler.ini");
            using (var isStream = new StreamWriter(iniEntry.Open(), Encoding.UTF8))
            {
                isStream.WriteLine("[Menu]\n; ShortcutKey=auto\n[DlssNr]\n; Enabled=auto");
            }
        }

        var manualDll = Path.Combine(_tempRoot, "UserCustomPlugin.dll");
        File.WriteAllBytes(manualDll, BuildMinimalPeBytes(DllInjectionService.ImageFileMachineAmd64, isDll: true));

        var catalog = new GraphicsExtensionCatalogService(extRoot);
        Assert.True(catalog.ImportLocalPackageArchiveOrDll(GraphicsExtensionCatalogService.PkgReShade64, sfxPath).Success);
        Assert.True(catalog.ImportLocalPackageArchiveOrDll(GraphicsExtensionCatalogService.PkgRedOtterAmd, nestedOptiZip).Success);
        Assert.True(File.Exists(Path.Combine(catalog.LicensesRoot, $"{GraphicsExtensionCatalogService.PkgReShade64}-NOTICE.txt")));

        var settings = new AppSettings
        {
            GameDirectory = gameDir,
            ExtraDllEntries =
            [
                new ExtraDllEntry { Id = "manual-1", DisplayName = "Manual Plugin", DllPath = manualDll, Enabled = true, Order = 0 }
            ]
        };

        var orchestrator = new Dlss5OrchestratorService(catalog);
        var actRes = orchestrator.ActivateRoute(GpuCapabilityService.RouteAmdReshadeOpenNr, settings, gameDir);
        Assert.True(actRes.Success);
        Assert.True(settings.EnableExtraDllInjection);
        Assert.Equal(2, settings.ExtraDllEntries.Count);

        // Verify game directory has ZERO extra PE files dropped into it!
        Assert.Empty(GraphicsHealthCheckService.ScanWildGameRootFiles(gameDir));

        // Verify generated OptiScaler.ini in isolated workspace patched ShortcutKey=45 (Insert) and Libraries.OptiDllPath
        var generatedIni = File.ReadAllText(Path.Combine(catalog.ActiveWorkspaceRoot, "OptiScaler.ini"), Encoding.UTF8);
        Assert.Contains("ShortcutKey=45", generatedIni);
        Assert.Contains($"OptiDllPath={catalog.ActiveWorkspaceRoot}", generatedIni);

        // Deactivate route -> cleans isolated workspace, keeps manual custom DLL!
        var deactRes = orchestrator.DeactivateActiveRoute(settings, gameDir);
        Assert.True(deactRes.Success);
        Assert.Single(settings.ExtraDllEntries);
        Assert.Equal("manual-1", settings.ExtraDllEntries[0].Id);
        Assert.False(Directory.Exists(catalog.ActiveWorkspaceRoot));
    }

    [Fact]
    public void GraphicsHealthCheck_ArchivesAndRestoresWildFiles_AndDetectsBundledCoexistenceRuntime()
    {
        var gameDir = Path.Combine(_tempRoot, "ZZZWildTest");
        var cleanupsDir = Path.Combine(_tempRoot, "Cleanups");
        var extDir = Path.Combine(_tempRoot, "Ext");
        Directory.CreateDirectory(gameDir);
        File.WriteAllText(Path.Combine(gameDir, "ZenlessZoneZero.exe"), "stub");
        File.WriteAllText(Path.Combine(gameDir, "dxgi.dll"), "wild-dxgi");
        File.WriteAllText(Path.Combine(gameDir, "ReShade.ini"), "wild-ini");

        var catalog = new GraphicsExtensionCatalogService(extDir);
        var healthSvc = new GraphicsHealthCheckService(
            catalogService: catalog,
            customCleanupsRoot: cleanupsDir);

        var settings = new AppSettings { GameDirectory = gameDir, ForceD3d12Launch = true };
        var reportBefore = healthSvc.RunHealthCheck(settings);
        Assert.Equal(2, reportBefore.WildGameRootFiles.Count);

        var archiveRes = healthSvc.ArchiveWildGameRootFiles(gameDir);
        Assert.True(archiveRes.Success);
        Assert.Empty(GraphicsHealthCheckService.ScanWildGameRootFiles(gameDir));

        var diagZip = Path.Combine(_tempRoot, "diag.zip");
        var diagRes = healthSvc.ExportDiagnosticBundle(diagZip, settings);
        Assert.True(diagRes.Success);
        Assert.True(File.Exists(diagZip));

        var restoreRes = healthSvc.RestoreLatestArchivedWildFiles(gameDir);
        Assert.True(restoreRes.Success);
        Assert.True(File.Exists(Path.Combine(gameDir, "dxgi.dll")));
        Assert.True(File.Exists(Path.Combine(gameDir, "ReShade.ini")));

        // Verify newly built publish/runtime/d3d12.dll passes coexistence marker inspection if present on dev machine
        var bundledDll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "publish", "runtime", "d3d12.dll"));
        if (File.Exists(bundledDll))
        {
            Assert.True(ProjectBunnyRuntimeService.SupportsExtraLibrariesCoexistenceFile(bundledDll));
        }
    }

    [Fact]
    public void SelectBestReleaseAsset_SkipsSourceAndLinuxArchives_AndPicksWin64Binary()
    {
        var skynizzAssets = new (string Name, string Url)[]
        {
            ("OptiScaler-DLSS5-1.3.0-source.zip", "https://example.com/src.zip"),
            ("OptiScaler-DLSS5-1.3.0-source.zip.sha256", "https://example.com/src.sha256"),
            ("OptiScaler-DLSS5-1.3.0-win-x64.zip", "https://example.com/win64.zip"),
            ("OptiScaler-DLSS5-1.3.0-win-x64.zip.sha256", "https://example.com/win64.sha256")
        };

        var picked = GraphicsExtensionCatalogService.SelectBestReleaseAsset(skynizzAssets);
        Assert.Equal("OptiScaler-DLSS5-1.3.0-win-x64.zip", picked.AssetName);

        var amdnrAssets = new (string Name, string Url)[]
        {
            ("AMDNR-Launcher-0.3.5.144.exe", "https://example.com/launcher.exe"),
            ("AMDNR-Mochi-0.1.1-component.zip", "https://example.com/comp.zip"),
            ("AMDNR-v0.3.5.8.32.zip", "https://example.com/full.zip"),
            ("SHA256SUMS.txt", "https://example.com/sums.txt")
        };

        var pickedAmd = GraphicsExtensionCatalogService.SelectBestReleaseAsset(amdnrAssets);
        Assert.Equal("AMDNR-v0.3.5.8.32.zip", pickedAmd.AssetName);

        var sevenZipAssets = new (string Name, string Url)[]
        {
            ("OptiScalerNR-Launcher-Update-Linux.tar.gz", "https://example.com/linux.tgz"),
            ("OptiScalerNR-Launcher-Update-Windows.zip", "https://example.com/upd.zip"),
            ("RedOtter-Windows-2.4.4.7z", "https://example.com/win.7z")
        };

        var picked7z = GraphicsExtensionCatalogService.SelectBestReleaseAsset(sevenZipAssets);
        Assert.Equal("RedOtter-Windows-2.4.4.7z", picked7z.AssetName);
    }

    private sealed class MockExtensionHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<string> RequestedUrls { get; } = [];

        public MockExtensionHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? string.Empty;
            RequestedUrls.Add(url);
            var resp = _responder(request);
            resp.RequestMessage ??= request;
            return Task.FromResult(resp);
        }
    }

    private byte[] BuildFakeOptiScalerZipBytes()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var dllEntry = zip.CreateEntry("DLSS5-Optimised/OptiScaler.dll");
            using (var es = dllEntry.Open())
            {
                var pe = BuildMinimalPeBytes(DllInjectionService.ImageFileMachineAmd64, isDll: true);
                es.Write(pe, 0, pe.Length);
            }
        }
        return ms.ToArray();
    }

    [Fact]
    public async Task DownloadPackageFromUpstreamAsync_PrefersCnbMirror_AndFallsBackWhenSha256Mismatches()
    {
        var zipBytes = BuildFakeOptiScalerZipBytes();
        var zipSha = Convert.ToHexString(SHA256.HashData(zipBytes));
        const string cnbManifestUrl = "https://cnb.cool/lsCoding666/ProjectBunny-ModManager/-/releases/download/extensions-mirror/extensions-manifest.json";
        const string cnbZipUrl = "https://cnb.cool/lsCoding666/ProjectBunny-ModManager/-/releases/download/extensions-mirror/optiscaler-dlss5--OptiScaler-DLSS5-1.3.0-win-x64.zip";

        // Case 1: CNB manifest + valid SHA-256 -> succeeds via CNB without ever querying api.github.com!
        var extDir1 = Path.Combine(_tempRoot, "CnbHitStore");
        var catalog1 = new GraphicsExtensionCatalogService(extDir1);
        var manifestOkJson = JsonSerializer.Serialize(new CnbExtensionsMirrorManifest
        {
            SchemaVersion = 1,
            SyncedAtUtc = "2026-12-30T05:00:00Z",
            Packages =
            [
                new CnbMirroredPackageEntry
                {
                    PackageId = GraphicsExtensionCatalogService.PkgOptiScalerDlss5,
                    TagName = "v1.3.0",
                    AssetName = "optiscaler-dlss5--OptiScaler-DLSS5-1.3.0-win-x64.zip",
                    SizeBytes = zipBytes.Length,
                    Sha256 = zipSha,
                    DownloadUrl = cnbZipUrl
                }
            ]
        });

        var handler1 = new MockExtensionHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url == cnbManifestUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifestOkJson, Encoding.UTF8, "application/json") };
            }
            if (url == cnbZipUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
            }
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });

        var settings1 = new AppSettings
        {
            ExtensionDownloadSource = AppSettings.ExtensionDownloadSourceCnbFirst,
            ExtensionsCnbManifestUrl = cnbManifestUrl,
            DownloadThreadCount = 1
        };

        var res1 = await catalog1.DownloadPackageFromUpstreamAsync(
            GraphicsExtensionCatalogService.PkgOptiScalerDlss5,
            settings1,
            statusProgress: null,
            customHttpHandler: handler1);

        Assert.True(res1.Success);
        Assert.True(catalog1.IsPackageInstalled(GraphicsExtensionCatalogService.PkgOptiScalerDlss5));
        Assert.DoesNotContain(handler1.RequestedUrls, u => u.Contains("github.com", StringComparison.OrdinalIgnoreCase));

        // Case 2: CNB SHA-256 mismatch -> rejects tampered CNB archive and falls back to GitHub API cleanly!
        var extDir2 = Path.Combine(_tempRoot, "CnbFallbackStore");
        var catalog2 = new GraphicsExtensionCatalogService(extDir2);
        var manifestBadShaJson = manifestOkJson.Replace(zipSha, new string('0', 64));
        const string ghZipUrl = "https://objects.githubusercontent.com/OptiScaler-DLSS5-1.3.0-win-x64.zip";
        const string ghApiJson = """
            {
              "tag_name": "v1.3.0",
              "assets": [
                { "name": "OptiScaler-DLSS5-1.3.0-source.zip", "browser_download_url": "https://objects.githubusercontent.com/src.zip" },
                { "name": "OptiScaler-DLSS5-1.3.0-win-x64.zip", "browser_download_url": "https://objects.githubusercontent.com/OptiScaler-DLSS5-1.3.0-win-x64.zip" }
              ]
            }
            """;

        var handler2 = new MockExtensionHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url == cnbManifestUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifestBadShaJson, Encoding.UTF8, "application/json") };
            }
            if (url == cnbZipUrl || url == ghZipUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
            }
            if (url.StartsWith("https://api.github.com/", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ghApiJson, Encoding.UTF8, "application/json") };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var res2 = await catalog2.DownloadPackageFromUpstreamAsync(
            GraphicsExtensionCatalogService.PkgOptiScalerDlss5,
            settings1,
            statusProgress: null,
            customHttpHandler: handler2);

        Assert.True(res2.Success);
        Assert.Contains(handler2.RequestedUrls, u => u.StartsWith("https://api.github.com/", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(ghZipUrl, handler2.RequestedUrls);
    }

    [Fact]
    public async Task DownloadPackageFromUpstreamAsync_FallsBackToGitHubWebExpandedAssets_WhenCnb404AndApiRateLimited403()
    {
        var zipBytes = BuildFakeOptiScalerZipBytes();
        var extDir = Path.Combine(_tempRoot, "WebFallbackStore");
        var catalog = new GraphicsExtensionCatalogService(extDir);

        var handler = new MockExtensionHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("cnb.cool", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (url.StartsWith("https://api.github.com/", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden); // 60 req/hr rate limit
            }
            if (url == "https://github.com/Skynizz/optiscaler-dlss5/releases/latest")
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html><a href=\"/Skynizz/optiscaler-dlss5/releases/tag/v1.3.0\">v1.3.0</a></html>", Encoding.UTF8, "text/html"),
                    RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://github.com/Skynizz/optiscaler-dlss5/releases/tag/v1.3.0")
                };
                return resp;
            }
            if (url == "https://github.com/Skynizz/optiscaler-dlss5/releases/expanded_assets/v1.3.0")
            {
                const string expandedHtml = """
                    <ul>
                      <li><a href="/Skynizz/optiscaler-dlss5/releases/download/v1.3.0/OptiScaler-DLSS5-1.3.0-source.zip">src</a></li>
                      <li><a href="/Skynizz/optiscaler-dlss5/releases/download/v1.3.0/OptiScaler-DLSS5-1.3.0-win-x64.zip">win64</a></li>
                    </ul>
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(expandedHtml, Encoding.UTF8, "text/html")
                };
            }
            if (url == "https://github.com/Skynizz/optiscaler-dlss5/releases/download/v1.3.0/OptiScaler-DLSS5-1.3.0-win-x64.zip")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var settings = new AppSettings
        {
            ExtensionDownloadSource = AppSettings.ExtensionDownloadSourceCnbFirst,
            DownloadThreadCount = 1
        };

        var res = await catalog.DownloadPackageFromUpstreamAsync(
            GraphicsExtensionCatalogService.PkgOptiScalerDlss5,
            settings,
            statusProgress: null,
            customHttpHandler: handler);

        Assert.True(res.Success);
        Assert.True(catalog.IsPackageInstalled(GraphicsExtensionCatalogService.PkgOptiScalerDlss5));
    }

    [Fact]
    public void Dlss5Orchestrator_ConfiguresChineseFontAndDictionary_AndSupportsLiveToggleOff()
    {
        var extRoot = Path.Combine(_tempRoot, "ZhOverlayStore");
        var gameDir = Path.Combine(_tempRoot, "ZhGame");
        Directory.CreateDirectory(gameDir);
        File.WriteAllText(Path.Combine(gameDir, "d3dx.ini"), "[System]\n");

        var optiZip = Path.Combine(_tempRoot, "opti.zip");
        File.WriteAllBytes(optiZip, BuildFakeOptiScalerZipBytes());

        var fakeNr = Path.Combine(_tempRoot, "nvngx_dlssnr.dll");
        File.WriteAllBytes(fakeNr, BuildMinimalPeBytes(DllInjectionService.ImageFileMachineAmd64, isDll: true));

        var catalog = new GraphicsExtensionCatalogService(extRoot);
        Assert.True(catalog.ImportLocalPackageArchiveOrDll(GraphicsExtensionCatalogService.PkgOptiScalerDlss5, optiZip).Success);
        Assert.True(catalog.ImportUserSuppliedBinary(fakeNr, "nvngx_dlssnr.dll").Success);

        var settings = new AppSettings
        {
            GameDirectory = gameDir,
            EnableExtensionOverlayChinese = true
        };

        var orchestrator = new Dlss5OrchestratorService(catalog);
        Assert.True(orchestrator.ActivateRoute(GpuCapabilityService.RouteNvidiaNativeOptiScaler, settings, gameDir).Success);

        var dictPath = Path.Combine(catalog.ActiveWorkspaceRoot, Dlss5OrchestratorService.OverlayI18nDictionaryFileName);
        Assert.True(File.Exists(dictPath));
        var dictJson = File.ReadAllText(dictPath, Encoding.UTF8);
        Assert.Contains("超分辨率", dictJson);
        Assert.Contains("保存设置", dictJson);

        var iniOn = File.ReadAllText(Path.Combine(catalog.ActiveWorkspaceRoot, "OptiScaler.ini"), Encoding.UTF8);
        if (Dlss5OrchestratorService.ResolveSystemChineseFontPath() is { } sysFont)
        {
            Assert.Contains("UseHQFont=true", iniOn);
            Assert.Contains($"TTFFontPath={sysFont}", iniOn);
            Assert.Contains("FontSize=16.0", iniOn);
        }

        // Live toggle off -> deletes pb_i18n.json and restores TTFFontPath=auto without touching route activation!
        settings.EnableExtensionOverlayChinese = false;
        Assert.True(orchestrator.ApplyOverlayChinesePreferenceToActiveWorkspace(settings).Success);
        Assert.False(File.Exists(dictPath));
        var iniOff = File.ReadAllText(Path.Combine(catalog.ActiveWorkspaceRoot, "OptiScaler.ini"), Encoding.UTF8);
        Assert.Contains("TTFFontPath=auto", iniOff);
        Assert.Contains("FontSize=auto", iniOff);
    }

    [Fact]
    public void PatchOrCreateOptiScalerIni_AdaptsMultiFrameGen_AcrossRtx50_Rtx40_Rtx30_AndAmd()
    {
        var nvRoute = GraphicsExtensionCatalogService.GetBuiltInRoutes()
            .First(r => r.RouteId == GpuCapabilityService.RouteNvidiaNativeOptiScaler);
        var amdRoute = GraphicsExtensionCatalogService.GetBuiltInRoutes()
            .First(r => r.RouteId == GpuCapabilityService.RouteAmdNativeAmdnr);
        var ws = Path.Combine(_tempRoot, "MfgWs");

        // 1. RTX 50 Blackwell: AutoDynamic -> AutoMultiplier=true; 4x/6x -> native DLSSG OverrideInterpolationCount=3/5, no DXGI spoof
        var rtx50Auto = Dlss5OrchestratorService.PatchOrCreateOptiScalerIni(
            string.Empty, nvRoute, ws, multiFrameGen: MultiFrameGenMode.AutoDynamic, gpuTier: GpuArchitectureTier.NvidiaBlackwellRtx50);
        Assert.Contains("AutoMultiplier=true", rtx50Auto);
        Assert.Contains("Dxgi=auto", rtx50Auto);

        var rtx504x = Dlss5OrchestratorService.PatchOrCreateOptiScalerIni(
            string.Empty, nvRoute, ws, multiFrameGen: MultiFrameGenMode.Mfg4x, gpuTier: GpuArchitectureTier.NvidiaBlackwellRtx50);
        Assert.Contains("OverrideInterpolationCount=3", rtx504x);
        Assert.Contains("FGOutput=auto", rtx504x);

        var rtx506x = Dlss5OrchestratorService.PatchOrCreateOptiScalerIni(
            string.Empty, nvRoute, ws, multiFrameGen: MultiFrameGenMode.Mfg6x, gpuTier: GpuArchitectureTier.NvidiaBlackwellRtx50);
        Assert.Contains("OverrideInterpolationCount=5", rtx506x);

        // 2. RTX 40 Ada: 2x stays on native DLSSG; 4x switches to HUD-less Streamline dlssg -> XeFG 4x + in-memory RTX 5080 spoofing (zero HKLM edit!)
        var rtx402x = Dlss5OrchestratorService.PatchOrCreateOptiScalerIni(
            string.Empty, nvRoute, ws, multiFrameGen: MultiFrameGenMode.Mfg2x, gpuTier: GpuArchitectureTier.NvidiaAdaRtx40);
        Assert.Contains("OverrideInterpolationCount=1", rtx402x);
        Assert.Contains("FGOutput=auto", rtx402x);

        var rtx404x = Dlss5OrchestratorService.PatchOrCreateOptiScalerIni(
            string.Empty, nvRoute, ws, multiFrameGen: MultiFrameGenMode.Mfg4x, gpuTier: GpuArchitectureTier.NvidiaAdaRtx40);
        Assert.Contains("Enabled=true", rtx404x);
        Assert.Contains("FGInput=dlssg", rtx404x);
        Assert.Contains("FGOutput=xefg", rtx404x);
        Assert.Contains("InterpolationCount=3", rtx404x);
        Assert.Contains("[MFGUnlock]", rtx404x);
        Assert.Contains("XeFG=true", rtx404x);
        Assert.Contains("RTX40=detect", rtx404x);
        Assert.Contains("Dxgi=true", rtx404x);
        Assert.Contains("SpoofedGPUName=NVIDIA GeForce RTX 5080", rtx404x);
        Assert.Contains("SpoofedDeviceId=0x2c02", rtx404x);

        // Nested OptiScaler/ subfolder (OptiScaler-F5 layout) must be used as OptiDllPath so libxess_fg.dll & libxell.dll load properly
        var nestedWs = Path.Combine(_tempRoot, "NestedOptiWs");
        var nestedOpti = Path.Combine(nestedWs, "OptiScaler");
        Directory.CreateDirectory(nestedOpti);
        var nestedIni = Dlss5OrchestratorService.PatchOrCreateOptiScalerIni(
            string.Empty, nvRoute, nestedWs, multiFrameGen: MultiFrameGenMode.Mfg4x, gpuTier: GpuArchitectureTier.NvidiaAdaRtx40);
        Assert.Contains($"OptiDllPath={nestedOpti}", nestedIni);
        Assert.Contains($"NvngxFeaturePath={nestedWs}", nestedIni);

        // 3. AMDNR native route disables MFG to avoid XeFG + RTX 5080 spoofing hangs and post-cleanup black screens
        var amdAuto = Dlss5OrchestratorService.PatchOrCreateOptiScalerIni(
            string.Empty, amdRoute, ws, multiFrameGen: MultiFrameGenMode.AutoDynamic, gpuTier: GpuArchitectureTier.AmdRdna3Rx7000);
        Assert.Contains("FGInput=auto", amdAuto);
        Assert.Contains("FGOutput=auto", amdAuto);
        Assert.Contains("StreamlineSpoofing=auto", amdAuto);
        Assert.Contains("SpoofedGPUName=auto", amdAuto);
        Assert.Contains("Dxgi=true", amdAuto);
        Assert.Contains("Dx12Upscaler=fsr31", amdAuto);

        // 4. RTX 30 / AMD RedOtter fallback: AutoDynamic selects 3x sweet spot (InterpolationCount=2) via HUD-less XeFG + in-memory spoofing
        var rtx30Auto = Dlss5OrchestratorService.PatchOrCreateOptiScalerIni(
            string.Empty, nvRoute, ws, multiFrameGen: MultiFrameGenMode.AutoDynamic, gpuTier: GpuArchitectureTier.NvidiaAmpereRtx30);
        Assert.Contains("FGInput=dlssg", rtx30Auto);
        Assert.Contains("FGOutput=xefg", rtx30Auto);
        Assert.Contains("InterpolationCount=2", rtx30Auto);
        Assert.Contains("SpoofHAGS=true", rtx30Auto);
    }

    [Fact]
    public void BuildInjectionPlan_CoercesManagedOptiScalerAndAmdnrEntriesFromCbtHookToRuntimeChain()
    {
        var extRoot = Path.Combine(_tempRoot, "AmdnrLockExt");
        var wsDir = Path.Combine(extRoot, "active-route");
        Directory.CreateDirectory(wsDir);
        var optiPath = Path.Combine(wsDir, "OptiScaler.dll");
        File.WriteAllBytes(optiPath, BuildMinimalPeBytes(DllInjectionService.ImageFileMachineAmd64, isDll: true));

        var customPath = Path.Combine(_tempRoot, "CustomTool.dll");
        File.WriteAllBytes(customPath, BuildMinimalPeBytes(DllInjectionService.ImageFileMachineAmd64, isDll: true));

        var amdnrEntry = new ExtraDllEntry
        {
            Id = "managed-amdnr",
            DisplayName = "AMDNR",
            DllPath = optiPath,
            Enabled = true,
            Order = 0,
            Mode = DllInjectionMode.ExternalCbtHook,
            ManagedByExtensionId = GpuCapabilityService.RouteAmdNativeAmdnr
        };
        var customEntry = new ExtraDllEntry
        {
            Id = "custom-cbt",
            DisplayName = "Custom",
            DllPath = customPath,
            Enabled = true,
            Order = 1,
            Mode = DllInjectionMode.ExternalCbtHook
        };

        Assert.True(Dlss5OrchestratorService.IsModeLockedToRuntimeChain(amdnrEntry));
        Assert.False(Dlss5OrchestratorService.IsModeLockedToRuntimeChain(customEntry));

        var settings = new AppSettings
        {
            EnableExtraDllInjection = true,
            ExtraDllEntries = [amdnrEntry, customEntry]
        };

        var plan = new DllInjectionService().BuildInjectionPlan(settings);
        Assert.Single(plan.RuntimeChainEntries);
        Assert.Equal("managed-amdnr", plan.RuntimeChainEntries[0].Id);
        Assert.Equal(DllInjectionMode.RuntimeChain, plan.RuntimeChainEntries[0].Mode);
        Assert.Single(plan.ExternalEntries);
        Assert.Equal("custom-cbt", plan.ExternalEntries[0].Id);
        Assert.Contains(plan.Warnings, w => w.Contains("自动锁定为 d3d12 内链加载"));
    }

    [Fact]
    public void ScanWildGameRootFiles_FlagsDinput8_OnlyWhenPairedWithDlssgSm86()
    {
        var g1 = Path.Combine(_tempRoot, "GameControllerDinput8");
        Directory.CreateDirectory(g1);
        File.WriteAllText(Path.Combine(g1, "dinput8.dll"), "benign-input-hook");
        Assert.Empty(GraphicsHealthCheckService.ScanWildGameRootFiles(g1));

        var g2 = Path.Combine(_tempRoot, "GameWithDlssgSm86");
        Directory.CreateDirectory(g2);
        File.WriteAllText(Path.Combine(g2, "dinput8.dll"), "dlssg-sm86-proxy");
        File.WriteAllText(Path.Combine(g2, "dlssg_sm86.ini"), "[General]\nEnabled=1\n");
        var wild = GraphicsHealthCheckService.ScanWildGameRootFiles(g2);
        Assert.Contains("dlssg_sm86.ini", wild);
        Assert.Contains("dinput8.dll", wild);
    }

    [Fact]
    public void Dlss5Orchestrator_ActivatesOptiScalerF5Route_AndSkipsOptionalReleaseAssets()
    {
        var (pickedName, _) = GraphicsExtensionCatalogService.SelectBestReleaseAsset(
        [
            ("Optional-INT8-Kernels.zip", "https://example.invalid/Optional-INT8-Kernels.zip"),
            ("Optional-Model-Weights.zip", "https://example.invalid/Optional-Model-Weights.zip"),
            ("Optional-Vendor-Neutral-DLSS5-Forwarder.zip", "https://example.invalid/Optional-Vendor-Neutral-DLSS5-Forwarder.zip"),
            ("OptiScaler-F5-Setup.exe", "https://example.invalid/OptiScaler-F5-Setup.exe"),
            ("v0.1.43-Optiscaler-F5.zip", "https://example.invalid/v0.1.43-Optiscaler-F5.zip")
        ]);
        Assert.Equal("v0.1.43-Optiscaler-F5.zip", pickedName);

        var extRoot = Path.Combine(_tempRoot, "ext-f5");
        var gameDir = Path.Combine(_tempRoot, "game-f5");
        Directory.CreateDirectory(gameDir);
        File.WriteAllText(Path.Combine(gameDir, "d3dx.ini"), "[System]\n");

        var catalog = new GraphicsExtensionCatalogService(extRoot);
        var orchestrator = new Dlss5OrchestratorService(catalog);

        var fakeOpti = Path.Combine(_tempRoot, "OptiScaler.dll");
        var fakeNr = Path.Combine(_tempRoot, "nvngx_dlssnr.dll");
        File.WriteAllBytes(fakeOpti, BuildMinimalPeBytes(0x8664, true));
        File.WriteAllBytes(fakeNr, BuildMinimalPeBytes(0x8664, true));

        Assert.True(catalog.ImportLocalPackageArchiveOrDll(GraphicsExtensionCatalogService.PkgOptiScalerF5, fakeOpti).Success);
        Assert.True(catalog.ImportUserSuppliedBinary(fakeNr, "nvngx_dlssnr.dll").Success);

        var settings = new AppSettings { GameDirectory = gameDir };
        var res = orchestrator.ActivateRoute(GpuCapabilityService.RouteNvidiaOptiScalerF5, settings, gameDir);

        Assert.True(res.Success, res.Message);
        Assert.Equal(GpuCapabilityService.RouteNvidiaOptiScalerF5, settings.ActiveGraphicsRouteId);
        Assert.True(File.Exists(Path.Combine(catalog.ActiveWorkspaceRoot, "OptiScaler.dll")));
        Assert.True(File.Exists(Path.Combine(catalog.ActiveWorkspaceRoot, "nvngx_dlssnr.dll")));
        Assert.True(File.Exists(Path.Combine(catalog.ActiveWorkspaceRoot, "OptiScaler.ini")));
        var d3dxIni = File.ReadAllText(Path.Combine(gameDir, "d3dx.ini"));
        Assert.Contains("OptiScaler.dll", d3dxIni);
    }

    [Fact]
    public void ImportLocalPackageArchiveOrDll_ExtractsSfxExeWithRelativeZipOffsets()
    {
        var extRoot = Path.Combine(_tempRoot, "ext-sfx");
        var catalog = new GraphicsExtensionCatalogService(extRoot);

        // Build a valid ZIP in memory, then prepend a fake PE stub (like ReShade_Setup_6.8.0_Addon.exe)
        // so ZIP Central Directory offsets are relative to the embedded PK header, not file offset 0.
        using var zipMs = new MemoryStream();
        using (var za = new System.IO.Compression.ZipArchive(zipMs, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            var e = za.CreateEntry("ReShade64.dll");
            using var s = e.Open();
            var pe = BuildMinimalPeBytes(0x8664, true);
            s.Write(pe, 0, pe.Length);
        }

        var stub = new byte[4096];
        stub[0] = (byte)'M';
        stub[1] = (byte)'Z';
        var sfxPath = Path.Combine(_tempRoot, "ReShade_Setup_6.8.0_Addon.exe");
        using (var outFs = File.Create(sfxPath))
        {
            outFs.Write(stub, 0, stub.Length);
            var zipBytes = zipMs.ToArray();
            outFs.Write(zipBytes, 0, zipBytes.Length);
        }

        var res = catalog.ImportLocalPackageArchiveOrDll(GraphicsExtensionCatalogService.PkgReShade64, sfxPath);
        Assert.True(res.Success, res.Message);
        Assert.True(File.Exists(Path.Combine(catalog.GetPackageDirectory(GraphicsExtensionCatalogService.PkgReShade64), "ReShade64.dll")));
    }

    [Fact]
    public void Dlss5Orchestrator_ActivatesAmdOpenNrReShadeRoute_AndStagesLocalAmdWeights()
    {
        var extRoot = Path.Combine(_tempRoot, "ext-opennr-reshade");
        var gameDir = Path.Combine(_tempRoot, "game-opennr-reshade");
        Directory.CreateDirectory(gameDir);
        File.WriteAllText(Path.Combine(gameDir, "d3dx.ini"), "[System]\n");

        var catalog = new GraphicsExtensionCatalogService(extRoot);
        var rsDir = catalog.GetPackageDirectory(GraphicsExtensionCatalogService.PkgReShade64);
        Directory.CreateDirectory(rsDir);
        File.WriteAllBytes(Path.Combine(rsDir, "ReShade64.dll"), BuildMinimalPeBytes(0x8664, true));

        var openNrDir = catalog.GetPackageDirectory(GraphicsExtensionCatalogService.PkgOpenNrReShade);
        Directory.CreateDirectory(openNrDir);
        File.WriteAllBytes(Path.Combine(openNrDir, "amd-nr.addon64"), BuildMinimalPeBytes(0x8664, true));
        File.WriteAllBytes(Path.Combine(openNrDir, "amd-nr-host64.exe"), BuildMinimalPeBytes(0x8664, false));
        File.WriteAllText(Path.Combine(openNrDir, "AMD_Neural_Feed.fx"), "// test fx");

        // Pre-stage local AMD weights under user-supplied/amd-weights
        var dlssnrWeightsDir = Path.Combine(catalog.AmdWeightsRoot, "dlssnr-amd");
        Directory.CreateDirectory(dlssnrWeightsDir);
        File.WriteAllBytes(Path.Combine(dlssnrWeightsDir, "CC_SILVER_AARDWOLD_OPTIMIZED_INT4.bin"), [1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(catalog.AmdWeightsRoot, "dlssnr_on_amd_weights.bin"), [5, 6, 7, 8]);

        Assert.True(catalog.HasStagedAmdWeights());

        var orchestrator = new Dlss5OrchestratorService(catalog);
        var settings = new AppSettings { GameDirectory = gameDir };
        var res = orchestrator.ActivateRoute(GpuCapabilityService.RouteAmdOpenNrReShade, settings, gameDir);

        Assert.True(res.Success, res.Message);
        Assert.Contains("已自动挂载本机 AMD 模型权重", res.Message);
        Assert.True(File.Exists(Path.Combine(catalog.ActiveWorkspaceRoot, "ReShade64.asi")));
        Assert.True(File.Exists(Path.Combine(catalog.ActiveWorkspaceRoot, "amd-nr.addon64")));
        Assert.True(File.Exists(Path.Combine(catalog.ActiveWorkspaceRoot, "dlssnr_on_amd_weights.bin")));
        Assert.True(File.Exists(Path.Combine(catalog.ActiveWorkspaceRoot, "dlssnr-amd", "CC_SILVER_AARDWOLD_OPTIMIZED_INT4.bin")));

        var presetIni = File.ReadAllText(Path.Combine(catalog.ActiveWorkspaceRoot, "ReShadePreset.ini"));
        Assert.Contains("AMD_Neural_Feed@AMD_Neural_Feed.fx", presetIni);
    }

    [Fact]
    public void Dlss5Orchestrator_ActivatesAmdDlssnrReShadeAndDanielBlncRoutes()
    {
        var extRoot = Path.Combine(_tempRoot, "ext-amd-all");
        var gameDir = Path.Combine(_tempRoot, "game-amd-all");
        Directory.CreateDirectory(gameDir);
        File.WriteAllText(Path.Combine(gameDir, "d3dx.ini"), "[System]\n");

        var catalog = new GraphicsExtensionCatalogService(extRoot);
        var rsDir = catalog.GetPackageDirectory(GraphicsExtensionCatalogService.PkgReShade64);
        Directory.CreateDirectory(rsDir);
        File.WriteAllBytes(Path.Combine(rsDir, "ReShade64.dll"), BuildMinimalPeBytes(0x8664, true));

        var mochiDir = catalog.GetPackageDirectory(GraphicsExtensionCatalogService.PkgDlssnrAmdReShade);
        Directory.CreateDirectory(mochiDir);
        File.WriteAllBytes(Path.Combine(mochiDir, "dlssnr_amd.addon64"), BuildMinimalPeBytes(0x8664, true));

        var openNrDir = catalog.GetPackageDirectory(GraphicsExtensionCatalogService.PkgOpenNrReShade);
        Directory.CreateDirectory(openNrDir);
        File.WriteAllBytes(Path.Combine(openNrDir, "amd-nr.addon64"), BuildMinimalPeBytes(0x8664, true));
        File.WriteAllBytes(Path.Combine(openNrDir, "amd-nr-host64.exe"), BuildMinimalPeBytes(0x8664, false));
        File.WriteAllText(Path.Combine(openNrDir, "AMD_Neural_Feed.fx"), "// fx");

        // User-supplied danielblnc runtime + weights
        Directory.CreateDirectory(catalog.UserSuppliedRoot);
        File.WriteAllBytes(Path.Combine(catalog.UserSuppliedRoot, "dlssnr_amd_pass1.dll"), BuildMinimalPeBytes(0x8664, true));
        Directory.CreateDirectory(catalog.AmdWeightsRoot);
        File.WriteAllBytes(Path.Combine(catalog.AmdWeightsRoot, "dlssnr_on_amd_weights.bin"), [9, 8, 7, 6]);

        var orchestrator = new Dlss5OrchestratorService(catalog);
        var settings = new AppSettings { GameDirectory = gameDir };

        var r1 = orchestrator.ActivateRoute(GpuCapabilityService.RouteAmdDlssnrReShade, settings, gameDir);
        Assert.True(r1.Success, r1.Message);
        Assert.True(File.Exists(Path.Combine(catalog.ActiveWorkspaceRoot, "ReShade64.asi")));
        Assert.True(File.Exists(Path.Combine(catalog.ActiveWorkspaceRoot, "dlssnr_amd.addon64")));

        var r2 = orchestrator.ActivateRoute(GpuCapabilityService.RouteAmdDanielBlnc, settings, gameDir);
        Assert.True(r2.Success, r2.Message);
        Assert.True(File.Exists(Path.Combine(catalog.ActiveWorkspaceRoot, "ReShade64.asi")));
        Assert.True(File.Exists(Path.Combine(catalog.ActiveWorkspaceRoot, "amd-nr.addon64")));
        Assert.True(File.Exists(Path.Combine(catalog.ActiveWorkspaceRoot, "dlssnr_amd_pass1.dll")));
        Assert.True(File.Exists(Path.Combine(catalog.ActiveWorkspaceRoot, "dlssnr_on_amd_weights.bin")));
    }

    [Fact]
    public async Task DownloadPackageFromUpstreamAsync_RenoDxDlss5_ResolvesTagPrefixReleaseArrayAndWebFallback()
    {
        var spec = GraphicsExtensionCatalogService.GetBuiltInPackages()
            .Single(p => p.PackageId == GraphicsExtensionCatalogService.PkgRenoDxDlss5);
        Assert.False(string.IsNullOrWhiteSpace(spec.OfficialReleaseApiOrDownloadUrl));

        // Build a zip containing a valid PE64 renodx-dlss5.addon64
        byte[] zipBytes;
        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = zip.CreateEntry("renodx-dlss5.addon64");
                using var es = entry.Open();
                var pe = BuildMinimalPeBytes(0x8664, isDll: true);
                es.Write(pe, 0, pe.Length);
            }
            zipBytes = ms.ToArray();
        }

        const string assetUrl = "https://github.com/RankFTW/rhi-repo/releases/download/renodx-dlss5-10.8.0/renodx-dlss5_10.8.0.zip";
        const string releasesApiJson = """
            [
              {
                "tag_name": "hdrbridge-v0.4",
                "draft": false,
                "prerelease": false,
                "assets": [
                  { "name": "hdrbridge.addon64", "browser_download_url": "https://github.com/RankFTW/rhi-repo/releases/download/hdrbridge-v0.4/hdrbridge.addon64" }
                ]
              },
              {
                "tag_name": "renodx-dlss-SF-26.1025.0009",
                "draft": false,
                "prerelease": false,
                "assets": [
                  { "name": "renodx-dlss_SF_26.1025.0009.zip", "browser_download_url": "https://github.com/RankFTW/rhi-repo/releases/download/renodx-dlss-SF-26.1025.0009/renodx-dlss_SF_26.1025.0009.zip" }
                ]
              },
              {
                "tag_name": "renodx-dlss5-10.8.0",
                "draft": false,
                "prerelease": false,
                "assets": [
                  { "name": "renodx-dlss5_10.8.0.zip", "browser_download_url": "https://github.com/RankFTW/rhi-repo/releases/download/renodx-dlss5-10.8.0/renodx-dlss5_10.8.0.zip" }
                ]
              }
            ]
            """;

        // Case 1: Official GitHub /releases JSON array filtered by #tag-prefix=renodx-dlss5-
        var catalog1 = new GraphicsExtensionCatalogService(Path.Combine(_tempRoot, "RenoDxApiStore"));
        var handler1 = new MockExtensionHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.StartsWith("https://api.github.com/repos/RankFTW/rhi-repo/releases", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(releasesApiJson, Encoding.UTF8, "application/json")
                };
            }
            if (url == assetUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var settings = new AppSettings
        {
            ExtensionDownloadSource = AppSettings.ExtensionDownloadSourceOfficialDirect,
            DownloadThreadCount = 1
        };

        var res1 = await catalog1.DownloadPackageFromUpstreamAsync(
            GraphicsExtensionCatalogService.PkgRenoDxDlss5,
            settings,
            statusProgress: null,
            customHttpHandler: handler1);

        Assert.True(res1.Success, res1.Message);
        Assert.True(catalog1.IsPackageInstalled(GraphicsExtensionCatalogService.PkgRenoDxDlss5));

        // Case 2: GitHub API 403 rate limit -> web fallback on RankFTW/rhi-repo/releases with tag prefix
        var catalog2 = new GraphicsExtensionCatalogService(Path.Combine(_tempRoot, "RenoDxWebFallbackStore"));
        var handler2 = new MockExtensionHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.StartsWith("https://api.github.com/repos/RankFTW/rhi-repo/releases", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }
            if (url == "https://github.com/RankFTW/rhi-repo/releases")
            {
                const string listHtml = """
                    <a href="/RankFTW/rhi-repo/releases/tag/hdrbridge-v0.4">HDR Bridge</a>
                    <a href="/RankFTW/rhi-repo/releases/tag/renodx-dlss5-10.8.0">RenoDX DLSS5 10.8.0</a>
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(listHtml, Encoding.UTF8, "text/html") };
            }
            if (url == "https://github.com/RankFTW/rhi-repo/releases/expanded_assets/renodx-dlss5-10.8.0")
            {
                const string expHtml = """
                    <a href="/RankFTW/rhi-repo/releases/download/renodx-dlss5-10.8.0/renodx-dlss5_10.8.0.zip">renodx-dlss5_10.8.0.zip</a>
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(expHtml, Encoding.UTF8, "text/html") };
            }
            if (url == assetUrl)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var res2 = await catalog2.DownloadPackageFromUpstreamAsync(
            GraphicsExtensionCatalogService.PkgRenoDxDlss5,
            settings,
            statusProgress: null,
            customHttpHandler: handler2);

        Assert.True(res2.Success, res2.Message);
        Assert.True(catalog2.IsPackageInstalled(GraphicsExtensionCatalogService.PkgRenoDxDlss5));
    }
}
