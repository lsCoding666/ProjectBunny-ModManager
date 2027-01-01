using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ProjectBunny.Core.Models;
using SharpCompress.Archives;
using SharpCompress.Common;

namespace ProjectBunny.Core.Services;

public sealed class GraphicsExtensionCatalogService
{
    public const string ExtensionsFolderName = "extensions";
    public const string PackagesFolderName = "packages";
    public const string UserSuppliedFolderName = "user-supplied";
    public const string ActiveWorkspaceFolderName = "active-route";
    public const string LicensesFolderName = "licenses";

    public const string PkgReShade64 = "reshade-addon-64";
    public const string PkgRenoDxDlss5 = "renodx-dlss5";
    public const string PkgDlss5Feeder = "dlss5-feeder";
    public const string PkgRedOtterAmd = "redotter-dlss5-amd";
    public const string PkgOptiScalerDlss5 = "optiscaler-dlss5";
    public const string PkgOptiScalerF5 = "optiscaler-f5-dlssnr";
    public const string PkgAmdnrOptiScaler = "amdnr-optiscaler";
    public const string PkgOpenNrReShade = "opennr-reshade";
    public const string PkgDlssnrAmdReShade = "dlssnr-amd-reshade";

    private readonly string _extensionsRoot;

    public GraphicsExtensionCatalogService(string? customExtensionsRoot = null)
    {
        _extensionsRoot = !string.IsNullOrWhiteSpace(customExtensionsRoot)
            ? Path.GetFullPath(customExtensionsRoot)
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Dx12ModService.StoreFolder,
                ExtensionsFolderName);
    }

    public string ExtensionsRoot => _extensionsRoot;
    public string PackagesRoot => Path.Combine(_extensionsRoot, PackagesFolderName);
    public string UserSuppliedRoot => Path.Combine(_extensionsRoot, UserSuppliedFolderName);
    public string AmdWeightsRoot => Path.Combine(UserSuppliedRoot, "amd-weights");
    public string ActiveWorkspaceRoot => Path.Combine(_extensionsRoot, ActiveWorkspaceFolderName);
    public string LicensesRoot => Path.Combine(_extensionsRoot, LicensesFolderName);

    public static IReadOnlyList<UpstreamPackageSpec> GetBuiltInPackages() =>
    [
        new(
            PkgReShade64,
            "ReShade (64-bit Add-on Support)",
            "Patrick Mours (crosire)",
            "https://github.com/crosire/reshade",
            "BSD-3-Clause",
            ExtensionLicenseCategory.PermissiveOpenSource,
            "https://reshade.me",
            null,
            "Copyright (C) 2014 Patrick Mours. All rights reserved. Licensed under the BSD 3-Clause License (https://github.com/crosire/reshade/blob/main/LICENSE.md).",
            ["ReShade64.dll"]),

        new(
            PkgRenoDxDlss5,
            "RenoDX DLSS5 Generic (ReShade Add-on)",
            "Yukikaze20170315 & clshortfuse (RenoDX)",
            "https://github.com/Yukikaze20170315/RenoDX-DLSS5-Generic",
            "MIT",
            ExtensionLicenseCategory.PermissiveOpenSource,
            "https://api.github.com/repos/RankFTW/rhi-repo/releases?per_page=50#tag-prefix=renodx-dlss5-",
            null,
            "Copyright (C) 2026 Yukikaze20170315 & RenoDX Contributors. Licensed under the MIT License (https://github.com/Yukikaze20170315/RenoDX-DLSS5-Generic). Prebuilt community releases mirrored from RankFTW/rhi-repo.",
            ["renodx-dlss5.addon64"]),

        new(
            PkgDlss5Feeder,
            "DLSS5-Feeder (ReShade Add-on)",
            "jlrouzies-fr / himomohi",
            "https://github.com/jlrouzies-fr/DLSS5-Feeder",
            "MIT",
            ExtensionLicenseCategory.PermissiveOpenSource,
            "https://api.github.com/repos/jlrouzies-fr/DLSS5-Feeder/releases/latest",
            null,
            "Copyright (c) DLSS5-Feeder contributors. Licensed under the MIT License (https://github.com/jlrouzies-fr/DLSS5-Feeder).",
            ["dlss5-feed.addon64"]),

        new(
            PkgOptiScalerDlss5,
            "OptiScaler-DLSS5 (NVIDIA Neural Rendering Branch)",
            "OptiScaler Contributors / Skynizz / Dagherbou",
            "https://github.com/Skynizz/optiscaler-dlss5",
            "GPL-3.0-only",
            ExtensionLicenseCategory.CopyleftOrNonCommercialAggregate,
            "https://api.github.com/repos/Skynizz/optiscaler-dlss5/releases/latest",
            null,
            "OptiScaler is distributed as an unmodified independent aggregate under GNU General Public License v3.0. Upstream: https://github.com/optiscaler/OptiScaler & https://github.com/Skynizz/optiscaler-dlss5.",
            ["OptiScaler.dll"]),

        new(
            PkgOptiScalerF5,
            "OptiScaler-F5 (DLSS-NR Multi-pass & Chinese UI)",
            "janblade & OptiScaler Contributors",
            "https://github.com/janblade/OptiScaler-F5-DLSSNR-Multipass",
            "GPL-3.0-only",
            ExtensionLicenseCategory.CopyleftOrNonCommercialAggregate,
            "https://api.github.com/repos/janblade/OptiScaler-F5-DLSSNR-Multipass/releases/latest",
            null,
            "OptiScaler-F5 is distributed as an unmodified independent aggregate under GNU General Public License v3.0. Upstream: https://github.com/janblade/OptiScaler-F5-DLSSNR-Multipass.",
            ["OptiScaler.dll"]),

        new(
            PkgAmdnrOptiScaler,
            "AMDNR (AMD Neural Rendering - OptiScaler)",
            "3zwr1 (AMDNR) & lmxxf & OptiScaler Contributors",
            "https://github.com/3zwr1/AMD-NR---OptiScaler",
            "GPL-3.0-only + Section 7 Attribution",
            ExtensionLicenseCategory.CopyleftOrNonCommercialAggregate,
            "https://api.github.com/repos/3zwr1/AMD-NR---OptiScaler/releases/latest",
            null,
            "AMDNR by 3zwr1 - https://github.com/3zwr1/AMD-NR---OptiScaler\nCopyright (c) 2026 3zwr1 (AMDNR). Distributed as an independent aggregate under GNU GPL v3.0 with Section 7 attribution preservation. Upstream network port by lmxxf (Kien, MIT); colour composition maths by RenoDX (clshortfuse, MIT).",
            ["OptiScaler.dll"]),

        new(
            PkgRedOtterAmd,
            "RedOtter / DLSS-5-AMD Modular Suite",
            "TheAutomatic & mochizuki0323 & OpenNeuralRendering",
            "https://github.com/TheAutomatic/dlss-5-amd-project",
            "PolyForm-Noncommercial-1.0.0 + MIT/GPL-3.0 Aggregates",
            ExtensionLicenseCategory.CopyleftOrNonCommercialAggregate,
            "https://api.github.com/repos/TheAutomatic/dlss-5-amd-project/releases/latest",
            null,
            "Required Notice: Copyright (c) 2026 TheAutomatic (https://github.com/TheAutomatic/dlss-5-amd-project)\nRequired Notice: Free for noncommercial use under PolyForm Noncommercial License 1.0.0 (https://polyformproject.org/licenses/noncommercial/1.0.0). Upstream mochizuki0323/DLSSNR-AMD & OpenNeuralRendering/OpenRR under MIT License.",
            ["OptiScaler.dll"]),

        new(
            PkgOpenNrReShade,
            "OpenNR-ReShade (AMD Neural Rendering ReShade Add-on)",
            "cLohan / zmodelerlover (OpenNR)",
            "https://github.com/zmodelerlover/OpenNR-ReShade",
            "MIT",
            ExtensionLicenseCategory.PermissiveOpenSource,
            "https://api.github.com/repos/zmodelerlover/OpenNR-ReShade/releases/latest",
            null,
            "Copyright (c) 2026 cLohan. Licensed under the MIT License (https://github.com/zmodelerlover/OpenNR-ReShade).",
            ["amd-nr.addon64", "amd-nr-host64.exe", "AMD_Neural_Feed.fx"]),

        new(
            PkgDlssnrAmdReShade,
            "DLSSNR-AMD (Mochi Vulkan/ReShade Add-on)",
            "mochizuki0323",
            "https://gitlab.com/mochizuki0323/DLSSNR-AMD",
            "MIT",
            ExtensionLicenseCategory.PermissiveOpenSource,
            "https://gitlab.com/api/v4/projects/mochizuki0323%2FDLSSNR-AMD/releases",
            null,
            "Copyright (c) 2026 mochizuki0323. Licensed under the MIT License (https://gitlab.com/mochizuki0323/DLSSNR-AMD).",
            ["dlssnr_amd.addon64"])
    ];

    public static IReadOnlyList<GraphicsRouteSpec> GetBuiltInRoutes() =>
    [
        new(
            GpuCapabilityService.RouteNvidiaOptiScalerF5,
            "NVIDIA · OptiScaler F5 多遍神经渲染路线 (原生中文)",
            "NVIDIA · OptiScaler F5 Multi-pass DLSS-NR",
            "基于 janblade/OptiScaler-F5-DLSSNR-Multipass，支持多遍神经渲染、人物肤质/画风微调、Fake HDR 与原生中文菜单，与全部 3D Mod 100% 共存。",
            "Uses janblade/OptiScaler-F5-DLSSNR-Multipass with multi-pass neural rendering, skin/look controls, Fake HDR, and native Chinese UI alongside 3D mods.",
            GpuVendor.Nvidia,
            UsesNativeGameHooks: true,
            RecommendedInjectionMode: DllInjectionMode.RuntimeChain,
            RequiredPackageIds: [PkgOptiScalerF5],
            UserSuppliedFileNames: ["nvngx_dlssnr.dll"],
            EntryDllPackageId: PkgOptiScalerF5,
            EntryDllRelativePath: "OptiScaler.dll",
            OverlayHotkeyHint: "Insert"),

        new(
            GpuCapabilityService.RouteNvidiaRenoDxDlss5,
            "NVIDIA · RenoDX DLSS 5 通用神经渲染路线 (MIT)",
            "NVIDIA · RenoDX DLSS 5 Generic (ReShade Add-on)",
            "基于开源 Yukikaze20170315/RenoDX-DLSS5-Generic + ReShade Add-on 直接挂接《绝区零》原生 DLSS 管线，内置简体中文界面与 RenoDX 色彩/色调微调。",
            "Uses open-source Yukikaze20170315/RenoDX-DLSS5-Generic + ReShade Add-on directly hooking native DLSS with built-in Simplified Chinese UI and RenoDX tone controls.",
            GpuVendor.Nvidia,
            UsesNativeGameHooks: true,
            RecommendedInjectionMode: DllInjectionMode.RuntimeChain,
            RequiredPackageIds: [PkgReShade64, PkgRenoDxDlss5],
            UserSuppliedFileNames: ["nvngx_dlssnr.dll"],
            EntryDllPackageId: PkgReShade64,
            EntryDllRelativePath: "ReShade64.dll",
            OverlayHotkeyHint: "Insert"),

        new(
            GpuCapabilityService.RouteNvidiaNativeOptiScaler,
            "NVIDIA · 原生 DX12 管线路线 (OptiScaler-DLSS5)",
            "NVIDIA · Native DX12 Pipeline (OptiScaler-DLSS5)",
            "直接接管《绝区零》DX12 原生超分深度与运动矢量，自动开启 Pre-SR 神经渲染与防闪烁缓存，开销最低、画质最稳。",
            "Hooks Zenless Zone Zero's native DX12 upscaling inputs directly with Pre-SR Neural Rendering and anti-flicker cache enabled.",
            GpuVendor.Nvidia,
            UsesNativeGameHooks: true,
            RecommendedInjectionMode: DllInjectionMode.RuntimeChain,
            RequiredPackageIds: [PkgOptiScalerDlss5],
            UserSuppliedFileNames: ["nvngx_dlssnr.dll"],
            EntryDllPackageId: PkgOptiScalerDlss5,
            EntryDllRelativePath: "OptiScaler.dll",
            OverlayHotkeyHint: "Insert"),

        new(
            GpuCapabilityService.RouteNvidiaReshadeFeeder,
            "NVIDIA · ReShade + Feeder 兼容兜底路线",
            "NVIDIA · ReShade + DLSS5-Feeder Compatibility Route",
            "通过外部支架目录注入 ReShade64 与 DLSS5-Feeder 2.0，使用私有 D3D12 设备合成神经渲染输入，适合原生路径受阻时兜底。",
            "Injects ReShade64 and DLSS5-Feeder 2.0 from an isolated directory using a private D3D12 helper device.",
            GpuVendor.Nvidia,
            UsesNativeGameHooks: false,
            RecommendedInjectionMode: DllInjectionMode.RuntimeChain,
            RequiredPackageIds: [PkgReShade64, PkgDlss5Feeder],
            UserSuppliedFileNames: ["nvngx_dlssnr.dll"],
            EntryDllPackageId: PkgReShade64,
            EntryDllRelativePath: "ReShade64.dll",
            OverlayHotkeyHint: "Insert / Alt+C"),

        new(
            GpuCapabilityService.RouteAmdNativeAmdnr,
            "AMD · AMDNR 原生管线路线 (RDNA 3 / RDNA 4 首选)",
            "AMD · AMDNR Native Pipeline (Recommended for RDNA 3 / RDNA 4)",
            "基于 AMDNR (3zwr1) + fakenvapi 独立聚合包，支持 RDNA 4/3 WMMA 加速与防闪交错，游戏根目录零额外 DLL。",
            "Uses AMDNR by 3zwr1 + fakenvapi as an isolated aggregate with RDNA 4/3 WMMA acceleration and temporal anti-flicker.",
            GpuVendor.Amd,
            UsesNativeGameHooks: true,
            RecommendedInjectionMode: DllInjectionMode.RuntimeChain,
            RequiredPackageIds: [PkgAmdnrOptiScaler],
            UserSuppliedFileNames: [],
            EntryDllPackageId: PkgAmdnrOptiScaler,
            EntryDllRelativePath: "OptiScaler.dll",
            OverlayHotkeyHint: "Home / Insert"),

        new(
            GpuCapabilityService.RouteAmdReshadeOpenNr,
            "AMD · RedOtter / DLSSNR-AMD 兼容路线",
            "AMD · RedOtter / DLSSNR-AMD Compatibility Route",
            "通过隔离目录部署 RedOtter / DLSSNR-AMD 模块化套件，适合兼容兜底或 RDNA 2 / 3 显卡对比测试。",
            "Deploys the RedOtter / DLSSNR-AMD modular suite inside an isolated directory for compatibility and RDNA 2/3 testing.",
            GpuVendor.Amd,
            UsesNativeGameHooks: true,
            RecommendedInjectionMode: DllInjectionMode.RuntimeChain,
            RequiredPackageIds: [PkgRedOtterAmd],
            UserSuppliedFileNames: [],
            EntryDllPackageId: PkgRedOtterAmd,
            EntryDllRelativePath: "OptiScaler.dll",
            OverlayHotkeyHint: "Insert"),

        new(
            GpuCapabilityService.RouteAmdOpenNrReShade,
            "AMD · OpenNR-ReShade 兼容兜底路线 (MIT)",
            "AMD · OpenNR-ReShade Compatibility Fallback (MIT)",
            "基于开源 OpenNR-ReShade (MIT) + ReShade64 隔离注入，适合与原生 OptiScaler 冲突时的兜底方案；自动复用本机权重或从 nvngx_dlssnr.dll 本地提取。",
            "Uses open-source OpenNR-ReShade (MIT) + ReShade64 isolated injection as a fallback when OptiScaler conflicts; auto-reuses local weights or extracts from nvngx_dlssnr.dll.",
            GpuVendor.Amd,
            UsesNativeGameHooks: false,
            RecommendedInjectionMode: DllInjectionMode.RuntimeChain,
            RequiredPackageIds: [PkgReShade64, PkgOpenNrReShade],
            UserSuppliedFileNames: [],
            EntryDllPackageId: PkgReShade64,
            EntryDllRelativePath: "ReShade64.dll",
            OverlayHotkeyHint: "Insert"),

        new(
            GpuCapabilityService.RouteAmdDlssnrReShade,
            "AMD · DLSSNR-AMD (Mochi) ReShade 兜底路线 (MIT)",
            "AMD · DLSSNR-AMD (Mochi) ReShade Fallback (MIT)",
            "基于开源 mochizuki0323/DLSSNR-AMD (MIT) + ReShade64 隔离注入，支持 RX 9000/7000/6000（INT8 实验网络），自动挂载本机 AMD 权重。",
            "Uses open-source mochizuki0323/DLSSNR-AMD (MIT) + ReShade64 isolated injection for RX 9000/7000/6000, auto-mounting local AMD weights.",
            GpuVendor.Amd,
            UsesNativeGameHooks: false,
            RecommendedInjectionMode: DllInjectionMode.RuntimeChain,
            RequiredPackageIds: [PkgReShade64, PkgDlssnrAmdReShade],
            UserSuppliedFileNames: [],
            EntryDllPackageId: PkgReShade64,
            EntryDllRelativePath: "ReShade64.dll",
            OverlayHotkeyHint: "Insert"),

        new(
            GpuCapabilityService.RouteAmdDanielBlnc,
            "AMD · DanielBlnc HIP / NeuralHub 路线 (RX 6000/7000/9000)",
            "AMD · DanielBlnc HIP / NeuralHub Route (RX 6000/7000/9000)",
            "基于 OpenNR-ReShade 隔离注入 + 用户本机 Daniel Blanco 官方运行时（dlssnr_amd_pass1.dll + dlssnr_on_amd_weights.bin），支持 RX 6000/7000/9000；不重打包作者闭源库。",
            "Uses OpenNR-ReShade isolated injection with the user's own official danielblnc runtime (dlssnr_amd_pass1.dll + dlssnr_on_amd_weights.bin) for RX 6000/7000/9000.",
            GpuVendor.Amd,
            UsesNativeGameHooks: false,
            RecommendedInjectionMode: DllInjectionMode.RuntimeChain,
            RequiredPackageIds: [PkgReShade64, PkgOpenNrReShade],
            UserSuppliedFileNames: ["dlssnr_amd_pass1.dll"],
            EntryDllPackageId: PkgReShade64,
            EntryDllRelativePath: "ReShade64.dll",
            OverlayHotkeyHint: "Insert")
    ];

    public string GetPackageDirectory(string packageId) => Path.Combine(PackagesRoot, packageId);

    public bool IsPackageInstalled(string packageId)
    {
        var spec = GetBuiltInPackages().FirstOrDefault(p => p.PackageId.Equals(packageId, StringComparison.OrdinalIgnoreCase));
        if (spec is null)
        {
            return false;
        }

        var dir = GetPackageDirectory(spec.PackageId);
        return Directory.Exists(dir)
            && spec.ExpectedRelativeFiles.All(rel => File.Exists(Path.Combine(dir, rel)));
    }

    public static (string? AssetName, string? DownloadUrl) SelectBestReleaseAsset(
        IEnumerable<(string Name, string Url)> assets)
    {
        (string Name, string Url, int Score)? best = null;

        foreach (var (name, url) in assets)
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            var lower = name.Trim().ToLowerInvariant();

            // Hard-exclude source archives, checksums, scripts, Linux/32-bit builds, and partial updater/component patches.
            if (lower.Contains("-source", StringComparison.Ordinal)
                || lower.Contains("_source", StringComparison.Ordinal)
                || lower.StartsWith("source", StringComparison.Ordinal)
                || lower.Contains("-src", StringComparison.Ordinal)
                || lower.EndsWith(".sha256", StringComparison.Ordinal)
                || lower.EndsWith(".sha1", StringComparison.Ordinal)
                || lower.EndsWith(".md5", StringComparison.Ordinal)
                || lower.EndsWith(".txt", StringComparison.Ordinal)
                || lower.EndsWith(".md", StringComparison.Ordinal)
                || lower.EndsWith(".ps1", StringComparison.Ordinal)
                || lower.EndsWith(".sh", StringComparison.Ordinal)
                || lower.EndsWith(".tar.gz", StringComparison.Ordinal)
                || lower.EndsWith(".tgz", StringComparison.Ordinal)
                || lower.Contains("linux", StringComparison.Ordinal)
                || lower.Contains("i686", StringComparison.Ordinal)
                || lower.Contains("32bit", StringComparison.Ordinal)
                || lower.Contains("-x86.", StringComparison.Ordinal)
                || lower.Contains("_x86.", StringComparison.Ordinal)
                || lower.Contains("launcher-update", StringComparison.Ordinal)
                || lower.StartsWith("amdnr-launcher", StringComparison.Ordinal)
                || lower.StartsWith("optional-", StringComparison.Ordinal)
                || lower.StartsWith("optional_", StringComparison.Ordinal)
                || lower.Contains("-component", StringComparison.Ordinal))
            {
                continue;
            }

            var isZip = lower.EndsWith(".zip", StringComparison.Ordinal);
            var is7z = lower.EndsWith(".7z", StringComparison.Ordinal);
            var isDirectBin = lower.EndsWith(".dll", StringComparison.Ordinal)
                || lower.EndsWith(".addon64", StringComparison.Ordinal)
                || lower.EndsWith(".asi", StringComparison.Ordinal);

            if (!isZip && !is7z && !isDirectBin)
            {
                continue;
            }

            var score = 0;
            if (lower.Contains("win-x64", StringComparison.Ordinal) || lower.Contains("win64", StringComparison.Ordinal))
            {
                score += 60;
            }
            else if (lower.Contains("windows", StringComparison.Ordinal) || lower.Contains("x64", StringComparison.Ordinal))
            {
                score += 45;
            }

            if (isZip) score += 30;
            else if (is7z) score += 25;
            else if (isDirectBin) score += 20;

            if (best is null || score > best.Value.Score)
            {
                best = (name, url, score);
            }
        }

        return best is not null ? (best.Value.Name, best.Value.Url) : (null, null);
    }

    public string? TryResolveProprietaryFile(string fileName, string? gameDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        // 1. User-imported isolated directory
        var userPath = Path.Combine(UserSuppliedRoot, fileName);
        if (File.Exists(userPath))
        {
            return userPath;
        }

        // 2. Game's own legitimate directory (e.g. ZZZ ships official nvngx_dlss.dll)
        if (!string.IsNullOrWhiteSpace(gameDirectory) && Directory.Exists(gameDirectory))
        {
            foreach (var candidate in new[]
                     {
                         Path.Combine(gameDirectory, fileName),
                         Path.Combine(gameDirectory, "DLLs-SideDish", fileName),
                         Path.Combine(gameDirectory, "ZenlessZoneZero_Data", "Plugins", "x86_64", fileName)
                     })
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        // 3. Read-only lookup in local NeuralHub / AMDNR / OpenNR folders (e.g. danielblnc dlssnr_amd_pass1.dll)
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            foreach (var appFolder in new[] { "NeuralHub", "AMDNR", "OpenNR" })
            {
                var foundLocal = SafeFindFile(Path.Combine(localAppData, appFolder), fileName, maxDepth: 4);
                if (!string.IsNullOrWhiteSpace(foundLocal))
                {
                    return foundLocal;
                }
            }
        }

        // 4. Read-only lookup in official NVIDIA NGX ProgramData & System32 DriverStore
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (!string.IsNullOrWhiteSpace(programData))
        {
            var ngxModelsDir = Path.Combine(programData, "NVIDIA", "NGX", "models");
            var foundNgx = SafeFindFile(ngxModelsDir, fileName, maxDepth: 4);
            if (!string.IsNullOrWhiteSpace(foundNgx))
            {
                return foundNgx;
            }
        }

        var sysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
        if (!string.IsNullOrWhiteSpace(sysDir))
        {
            var driverRepo = Path.Combine(sysDir, "DriverStore", "FileRepository");
            if (Directory.Exists(driverRepo))
            {
                try
                {
                    foreach (var nvDir in Directory.EnumerateDirectories(driverRepo, "nv*"))
                    {
                        var candidate = Path.Combine(nvDir, fileName);
                        if (File.Exists(candidate) && DllInjectionService.ValidatePeFile(candidate).IsValid)
                        {
                            return candidate;
                        }
                    }
                }
                catch
                {
                    // Ignore restricted DriverStore subfolders.
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Scans the user's own local Downloads / Desktop folders (on-device only, never bundled or uploaded)
    /// to automatically locate and import a valid 64-bit copy of a required user-supplied runtime DLL
    /// (such as nvngx_dlssnr.dll) so 1-click setup requires zero manual folder hunting when already downloaded.
    /// </summary>
    public string? TryAutoDiscoverAndImportLocalProprietaryFile(
        string fileName,
        GpuArchitectureTier gpuTier = GpuArchitectureTier.Unknown,
        string? gameDirectory = null)
    {
        var existing = TryResolveProprietaryFile(fileName, gameDirectory);
        if (!string.IsNullOrWhiteSpace(existing))
        {
            return existing;
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(userProfile))
        {
            return null;
        }

        var searchRoots = new[]
        {
            Path.Combine(userProfile, "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        }.Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d)).Distinct(StringComparer.OrdinalIgnoreCase);

        var candidates = new List<string>();
        foreach (var root in searchRoots)
        {
            CollectMatchingFilesBounded(root, fileName, maxDepth: 5, maxMatches: 8, candidates);
        }

        var validCandidates = candidates
            .Where(p => DllInjectionService.ValidatePeFile(p).IsValid)
            .ToList();

        if (validCandidates.Count == 0)
        {
            return null;
        }

        // For non-Blackwell RTX 40/30/20 cards, prefer a patched/legacy-compatible build if multiple local copies exist;
        // for RTX 50 (Blackwell), prefer the standard unpatched build.
        var needsLegacyArch = gpuTier is GpuArchitectureTier.NvidiaAdaRtx40
            or GpuArchitectureTier.NvidiaAmpereRtx30
            or GpuArchitectureTier.NvidiaTuringRtx20;

        var chosen = validCandidates
            .OrderByDescending(p =>
            {
                var lower = p.ToLowerInvariant();
                var looksPatched = lower.Contains("patch", StringComparison.Ordinal)
                    || lower.Contains("legacy", StringComparison.Ordinal)
                    || lower.Contains("sm8", StringComparison.Ordinal)
                    || lower.Contains("sm7", StringComparison.Ordinal)
                    || lower.Contains("sf-", StringComparison.Ordinal)
                    || lower.Contains("unlocked", StringComparison.Ordinal);
                return needsLegacyArch == looksPatched ? 1 : 0;
            })
            .ThenByDescending(File.GetLastWriteTimeUtc)
            .First();

        var importRes = ImportUserSuppliedBinary(chosen, fileName);
        return importRes.Success ? Path.Combine(UserSuppliedRoot, fileName) : null;
    }

    public bool HasStagedAmdWeights() =>
        HasAmdWeightFilesInDirectory(AmdWeightsRoot);

    public static bool HasAmdWeightFilesInDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return false;
        }

        if (File.Exists(Path.Combine(directory, "LmxxfNrRuntime.pak"))
            || File.Exists(Path.Combine(directory, "dlssnr_on_amd_weights.bin")))
        {
            return true;
        }

        var dlssnrDir = Path.Combine(directory, "dlssnr-amd");
        if (Directory.Exists(dlssnrDir))
        {
            try
            {
                if (Directory.EnumerateFiles(dlssnrDir, "*.bin", SearchOption.AllDirectories).Any())
                {
                    return true;
                }
            }
            catch
            {
                // Ignore restricted subfolders.
            }
        }

        return false;
    }

    /// <summary>
    /// On-device-only discovery of AMD neural rendering weights (never bundled or downloaded from unofficial mirrors).
    /// Checks staged user-supplied weights first, then common local AMDNR / OpenNR / NeuralHub / Downloads folders.
    /// </summary>
    public string? TryResolveLocalAmdWeightsDirectory(string? gameDirectory = null)
    {
        if (HasStagedAmdWeights())
        {
            return AmdWeightsRoot;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidateRoots = new List<string>();
        if (!string.IsNullOrWhiteSpace(gameDirectory))
        {
            candidateRoots.Add(gameDirectory);
        }
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            candidateRoots.Add(Path.Combine(localAppData, "AMDNR"));
            candidateRoots.Add(Path.Combine(localAppData, "OpenNR"));
            candidateRoots.Add(Path.Combine(localAppData, "NeuralHub"));
        }
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            candidateRoots.Add(Path.Combine(userProfile, "Downloads"));
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!string.IsNullOrWhiteSpace(desktop))
            {
                candidateRoots.Add(desktop);
            }
        }

        foreach (var root in candidateRoots.Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (HasAmdWeightFilesInDirectory(root))
            {
                return root;
            }

            var foundPak = SafeFindFile(root, "LmxxfNrRuntime.pak", maxDepth: 4);
            if (!string.IsNullOrWhiteSpace(foundPak))
            {
                return Path.GetDirectoryName(foundPak);
            }

            var foundDaniel = SafeFindFile(root, "dlssnr_on_amd_weights.bin", maxDepth: 4);
            if (!string.IsNullOrWhiteSpace(foundDaniel))
            {
                return Path.GetDirectoryName(foundDaniel);
            }

            var foundMochi = SafeFindFile(root, "CC_SILVER_AARDWOLD_OPTIMIZED_INT4.bin", maxDepth: 5);
            if (!string.IsNullOrWhiteSpace(foundMochi))
            {
                var binParent = Path.GetDirectoryName(foundMochi);
                if (!string.IsNullOrWhiteSpace(binParent)
                    && Path.GetFileName(binParent).Equals("dlssnr-amd", StringComparison.OrdinalIgnoreCase))
                {
                    return Path.GetDirectoryName(binParent);
                }
                return binParent;
            }
        }

        return null;
    }

    /// <summary>
    /// Runs AMDNR's official local model extractor (model-tools/dlssnr_extract_model.exe) against the user's own
    /// nvngx_dlssnr.dll to generate AMD weights strictly on-device under extensions/user-supplied/amd-weights/dlssnr-amd.
    /// </summary>
    public ModOperationResult TryExtractAmdWeightsFromNvngxDll(
        string nvngxDlssnrPath,
        string? extractorSearchRoot = null,
        int timeoutMs = 120_000)
    {
        if (string.IsNullOrWhiteSpace(nvngxDlssnrPath) || !File.Exists(nvngxDlssnrPath))
        {
            return new ModOperationResult(false, "未找到用于本地提取 AMD 权重的 nvngx_dlssnr.dll。");
        }

        var extractorExe = FindAmdModelExtractorExe(extractorSearchRoot);
        if (string.IsNullOrWhiteSpace(extractorExe))
        {
            return new ModOperationResult(false, "当前已安装组件中未找到 AMDNR 自带的 model-tools\\dlssnr_extract_model.exe。");
        }

        var outDir = Path.Combine(AmdWeightsRoot, "dlssnr-amd");
        Directory.CreateDirectory(outDir);

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = extractorExe,
                WorkingDirectory = Path.GetDirectoryName(extractorExe)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add(nvngxDlssnrPath);
            psi.ArgumentList.Add(outDir);

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return new ModOperationResult(false, "无法启动 dlssnr_extract_model.exe。");
            }

            var stderrTask = proc.StandardError.ReadToEndAsync();
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return new ModOperationResult(false, "本地提取 AMD 模型权重超时（>120 秒）。");
            }

            var stderr = stderrTask.GetAwaiter().GetResult().Trim();
            _ = stdoutTask.GetAwaiter().GetResult();

            var extractedBins = Directory.EnumerateFiles(outDir, "*.bin", SearchOption.AllDirectories).Count();
            if (proc.ExitCode != 0 || extractedBins == 0)
            {
                var detail = string.IsNullOrWhiteSpace(stderr) ? $"退出码 {proc.ExitCode}" : stderr;
                return new ModOperationResult(false, $"本地提取 AMD 权重未完成（{detail}）。");
            }

            return new ModOperationResult(true, $"已使用 AMDNR 内置工具从本机 nvngx_dlssnr.dll 提取 {extractedBins} 份 AMD 模型权重。");
        }
        catch (Exception ex)
        {
            return new ModOperationResult(false, $"调用 dlssnr_extract_model.exe 失败：{ex.Message}");
        }
    }

    public string? FindAmdModelExtractorExe(string? extraSearchRoot = null)
    {
        var roots = new[]
        {
            extraSearchRoot,
            GetPackageDirectory(PkgAmdnrOptiScaler),
            ActiveWorkspaceRoot
        };

        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            var direct = Path.Combine(root, "model-tools", "dlssnr_extract_model.exe");
            if (File.Exists(direct))
            {
                return direct;
            }

            var found = SafeFindFile(root, "dlssnr_extract_model.exe", maxDepth: 3);
            if (!string.IsNullOrWhiteSpace(found))
            {
                return found;
            }
        }

        return null;
    }

    public ModOperationResult ImportUserSuppliedBinary(string sourceFilePath, string? expectedFileName = null)
    {
        var check = DllInjectionService.ValidatePeFile(sourceFilePath);
        if (!check.IsValid)
        {
            return new ModOperationResult(false, $"导入失败：{check.Message}");
        }

        var targetFileName = string.IsNullOrWhiteSpace(expectedFileName)
            ? Path.GetFileName(sourceFilePath)
            : expectedFileName.Trim();

        Directory.CreateDirectory(UserSuppliedRoot);
        var destPath = Path.Combine(UserSuppliedRoot, targetFileName);
        File.Copy(sourceFilePath, destPath, overwrite: true);
        return new ModOperationResult(true, $"已成功校验并导入 64 位运行库：{targetFileName}");
    }

    public ModOperationResult ImportLocalPackageArchiveOrDll(string packageId, string sourceFilePath)
    {
        var spec = GetBuiltInPackages().FirstOrDefault(p => p.PackageId.Equals(packageId, StringComparison.OrdinalIgnoreCase));
        if (spec is null)
        {
            return new ModOperationResult(false, $"未知的组件包标识：{packageId}");
        }

        if (!File.Exists(sourceFilePath))
        {
            return new ModOperationResult(false, $"找不到文件：{sourceFilePath}");
        }

        var pkgDir = GetPackageDirectory(spec.PackageId);
        // Clean any previous partial or source-only extraction first so stale files never accumulate!
        if (Directory.Exists(pkgDir))
        {
            try
            {
                Directory.Delete(pkgDir, recursive: true);
            }
            catch
            {
                // Best-effort clean before extraction.
            }
        }
        Directory.CreateDirectory(pkgDir);

        try
        {
            var ext = Path.GetExtension(sourceFilePath).ToLowerInvariant();
            if (ext is ".dll" or ".addon64" or ".asi")
            {
                var peCheck = DllInjectionService.ValidatePeFile(sourceFilePath);
                if (!peCheck.IsValid)
                {
                    return new ModOperationResult(false, $"组件校验未通过：{peCheck.Message}");
                }

                var targetName = spec.ExpectedRelativeFiles.Count == 1
                    ? spec.ExpectedRelativeFiles[0]
                    : Path.GetFileName(sourceFilePath);
                var dest = Path.Combine(pkgDir, targetName);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(sourceFilePath, dest, overwrite: true);
            }
            else if (ext is ".7z" or ".rar")
            {
                ExtractSharpCompressArchive(sourceFilePath, pkgDir);
                FlattenSingleTopFolderIfNeeded(pkgDir, spec);
            }
            else
            {
                ExtractZipOrSfxArchive(sourceFilePath, pkgDir);
                FlattenSingleTopFolderIfNeeded(pkgDir, spec);
            }

            EnsureExpectedCoreFilesAtRoot(pkgDir, spec);
            WritePackageLicenseNotice(spec, pkgDir);

            if (!IsPackageInstalled(spec.PackageId))
            {
                var missing = string.Join(", ", spec.ExpectedRelativeFiles.Where(f => !File.Exists(Path.Combine(pkgDir, f))));
                return new ModOperationResult(
                    false,
                    $"导入的压缩包内未找到核心二进制（{missing}）。请确认选择的是 Windows 64 位编译发布包而非源码包（Source code）。");
            }

            return new ModOperationResult(true, $"已安装组件「{spec.DisplayName}」并保存开源许可署名声明。");
        }
        catch (Exception ex)
        {
            return new ModOperationResult(false, $"导入组件「{spec.DisplayName}」失败：{ex.Message}");
        }
    }

    public Task<ModOperationResult> DownloadPackageFromUpstreamAsync(
        string packageId,
        AppSettings settings,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default) =>
        DownloadPackageFromUpstreamAsync(packageId, settings, statusProgress, customHttpHandler: null, ct);

    internal async Task<ModOperationResult> DownloadPackageFromUpstreamAsync(
        string packageId,
        AppSettings settings,
        IProgress<string>? statusProgress,
        HttpMessageHandler? customHttpHandler,
        CancellationToken ct = default)
    {
        var spec = GetBuiltInPackages().FirstOrDefault(p => p.PackageId.Equals(packageId, StringComparison.OrdinalIgnoreCase));
        if (spec is null)
        {
            return new ModOperationResult(false, $"未知的组件包标识：{packageId}");
        }

        var tempDir = Path.Combine(Path.GetTempPath(), $"pbmm-ext-dl-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        HttpMessageHandler? ownedHandler = null;
        try
        {
            var handler = customHttpHandler;
            if (handler is null)
            {
                ownedHandler = NetworkProxyHelper.CreateHttpHandler(settings.ResolvedProxyMode, settings.HttpProxy);
                handler = ownedHandler;
            }

            using var client = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromMinutes(5) };
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ProjectBunnyModManager", "3.0"));
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            var preferCnb = settings.ResolvedExtensionDownloadSource == AppSettings.ExtensionDownloadSourceCnbFirst;

            // Tier 1: Try CNB domestic high-speed mirror first (with automatic SHA-256 verification and seamless GitHub fallback)
            if (preferCnb)
            {
                var cnbTry = await TryDownloadViaCnbMirrorAsync(
                    client,
                    spec,
                    settings,
                    tempDir,
                    statusProgress,
                    ct).ConfigureAwait(false);
                if (cnbTry is not null)
                {
                    return cnbTry;
                }
            }

            string? downloadUrl = null;
            string? assetName = null;

            if (spec.PackageId.Equals(PkgReShade64, StringComparison.OrdinalIgnoreCase))
            {
                statusProgress?.Report("正在从 reshade.me 解析最新官方 Add-on 安装包地址...");
                var html = await client.GetStringAsync("https://reshade.me", ct).ConfigureAwait(false);
                var m = Regex.Match(html, @"/downloads/(ReShade_Setup_[^""'\s>]+_Addon\.exe)", RegexOptions.IgnoreCase);
                if (!m.Success)
                {
                    return new ModOperationResult(false, "未能从 reshade.me 解析到 Addon 版下载直链，请打开官网下载后使用本地导入。");
                }
                assetName = m.Groups[1].Value;
                downloadUrl = "https://reshade.me" + m.Value;
            }
            else if (!string.IsNullOrWhiteSpace(spec.OfficialReleaseApiOrDownloadUrl)
                     && spec.OfficialReleaseApiOrDownloadUrl.StartsWith("https://api.github.com/", StringComparison.OrdinalIgnoreCase))
            {
                var (apiRequestUrl, tagPrefix, repoWebUrl) = ParseGitHubReleaseEndpoint(
                    spec.OfficialReleaseApiOrDownloadUrl,
                    spec.UpstreamRepoUrl);
                statusProgress?.Report($"正在查询 GitHub 最新构建版本：{spec.DisplayName}...");
                using var metaResp = await client.GetAsync(apiRequestUrl, ct).ConfigureAwait(false);
                if (metaResp.IsSuccessStatusCode)
                {
                    var json = await metaResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(json);
                    var candidateReleases = SelectCandidateGitHubReleases(doc.RootElement, tagPrefix);
                    foreach (var relEl in candidateReleases)
                    {
                        if (!relEl.TryGetProperty("assets", out var assetsEl) || assetsEl.ValueKind != JsonValueKind.Array)
                        {
                            continue;
                        }

                        var assetTuples = new List<(string Name, string Url)>();
                        foreach (var asset in assetsEl.EnumerateArray())
                        {
                            var name = asset.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                            var url = asset.TryGetProperty("browser_download_url", out var uEl) ? uEl.GetString() : null;
                            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(url))
                            {
                                assetTuples.Add((name!, url!));
                            }
                        }

                        // Multi-asset loose-file GitHub Releases (e.g. OpenNR-ReShade shipping amd-nr.addon64 + amd-nr-host64.exe + AMD_Neural_Feed.fx directly)
                        var multiLooseMatches = MatchAllExpectedLooseAssets(spec, assetTuples);
                        if (multiLooseMatches is not null)
                        {
                            return await DownloadLooseReleaseAssetsAsync(
                                client,
                                spec,
                                multiLooseMatches,
                                settings,
                                statusProgress,
                                ct).ConfigureAwait(false);
                        }

                        (assetName, downloadUrl) = SelectBestReleaseAsset(assetTuples);
                        if (!string.IsNullOrWhiteSpace(downloadUrl) && !string.IsNullOrWhiteSpace(assetName))
                        {
                            break;
                        }
                    }
                }
                else if ((int)metaResp.StatusCode is 403 or 429)
                {
                    // Tier 3: Bypass unauthenticated GitHub REST API 60 req/hr rate limit via web /releases/latest + /releases/expanded_assets/<tag>
                    statusProgress?.Report($"GitHub API 触发匿名频率限制（HTTP {(int)metaResp.StatusCode}），正在通过网页发布页解析直链...");
                    (assetName, downloadUrl) = await TryResolveGitHubReleaseViaWebAsync(client, repoWebUrl, ct, tagPrefix).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(downloadUrl))
                    {
                        return new ModOperationResult(
                            false,
                            $"查询上游 GitHub Release 触发限流（HTTP {(int)metaResp.StatusCode}）且网页回退解析失败，请切换至 CNB 国内加速源、检查代理或使用「本地导入」。");
                    }
                }
                else
                {
                    return new ModOperationResult(
                        false,
                        $"查询上游 GitHub Release 失败（HTTP {(int)metaResp.StatusCode}），请检查网络代理或使用「本地导入」。");
                }
            }
            else if (!string.IsNullOrWhiteSpace(spec.OfficialReleaseApiOrDownloadUrl)
                     && spec.OfficialReleaseApiOrDownloadUrl.StartsWith("https://gitlab.com/api/v4/", StringComparison.OrdinalIgnoreCase))
            {
                statusProgress?.Report($"正在查询 GitLab 最新构建版本：{spec.DisplayName}...");
                using var metaResp = await client.GetAsync(spec.OfficialReleaseApiOrDownloadUrl, ct).ConfigureAwait(false);
                if (!metaResp.IsSuccessStatusCode)
                {
                    return new ModOperationResult(
                        false,
                        $"查询上游 GitLab Release 失败（HTTP {(int)metaResp.StatusCode}），请切换至 CNB 国内加速源、检查代理或使用「本地导入」。");
                }

                var json = await metaResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                {
                    var latest = doc.RootElement[0];
                    if (latest.TryGetProperty("assets", out var assetsObj)
                        && assetsObj.TryGetProperty("links", out var linksEl)
                        && linksEl.ValueKind == JsonValueKind.Array)
                    {
                        var assetTuples = new List<(string Name, string Url)>();
                        foreach (var link in linksEl.EnumerateArray())
                        {
                            var url = link.TryGetProperty("direct_asset_url", out var dEl) ? dEl.GetString() : null;
                            if (string.IsNullOrWhiteSpace(url))
                            {
                                url = link.TryGetProperty("url", out var uEl) ? uEl.GetString() : null;
                            }
                            var name = link.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                            if (!string.IsNullOrWhiteSpace(url))
                            {
                                var leaf = !string.IsNullOrWhiteSpace(name) && name.Contains('.')
                                    ? name!
                                    : Path.GetFileName(new Uri(url!).AbsolutePath);
                                assetTuples.Add((leaf, url!));
                            }
                        }

                        (assetName, downloadUrl) = SelectBestReleaseAsset(assetTuples);
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(downloadUrl) || string.IsNullOrWhiteSpace(assetName))
            {
                if (string.IsNullOrWhiteSpace(spec.OfficialReleaseApiOrDownloadUrl))
                {
                    return new ModOperationResult(
                        false,
                        $"{spec.DisplayName} 上游为源码仓库（暂无官方预编译 Release），请使用「本地导入」选择已编译的 {string.Join(" / ", spec.ExpectedRelativeFiles)}。");
                }
                return new ModOperationResult(
                    false,
                    $"未能在「{spec.DisplayName}」发布页找到 Windows 64 位二进制包，请打开上游仓库手动下载后本地导入。");
            }

            var tempFile = Path.Combine(tempDir, Path.GetFileName(assetName));
            await DownloadWithProgressAsync(
                client,
                downloadUrl,
                tempFile,
                assetName,
                sourceLabel: "GitHub / 官方源",
                settings.ResolvedDownloadThreadCount,
                statusProgress,
                ct).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(spec.ExpectedSha256))
            {
                using var verifyStream = File.OpenRead(tempFile);
                var actualSha = Convert.ToHexString(await SHA256.HashDataAsync(verifyStream, ct).ConfigureAwait(false));
                if (!actualSha.Equals(spec.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return new ModOperationResult(false, $"SHA-256 校验不匹配：预期 {spec.ExpectedSha256}，实际 {actualSha}");
                }
            }

            statusProgress?.Report($"正在解压并校验 {assetName}...");
            return ImportLocalPackageArchiveOrDll(spec.PackageId, tempFile);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var detail = ex.InnerException is not null && !string.Equals(ex.InnerException.Message, ex.Message, StringComparison.Ordinal)
                ? $"{ex.Message} ({ex.InnerException.Message})"
                : ex.Message;
            return new ModOperationResult(false, $"在线拉取「{spec.DisplayName}」失败：{detail}");
        }
        finally
        {
            ownedHandler?.Dispose();
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch
            {
                // Ignore temp cleanup failure.
            }
        }
    }

    private async Task<ModOperationResult?> TryDownloadViaCnbMirrorAsync(
        HttpClient client,
        UpstreamPackageSpec spec,
        AppSettings settings,
        string tempDir,
        IProgress<string>? statusProgress,
        CancellationToken ct)
    {
        try
        {
            var manifestUrl = settings.ResolvedExtensionsCnbManifestUrl;
            statusProgress?.Report($"正在连接 CNB 国内加速镜像（{AppSettings.CnbHost}）：{spec.DisplayName}...");

            using var manifestCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            manifestCts.CancelAfter(TimeSpan.FromSeconds(12));

            using var resp = await client.GetAsync(manifestUrl, manifestCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                statusProgress?.Report($"CNB 镜像清单暂不可用（HTTP {(int)resp.StatusCode}），正在自动回退至 GitHub 官方源...");
                return null;
            }

            var manifestJson = await resp.Content.ReadAsStringAsync(manifestCts.Token).ConfigureAwait(false);
            var manifest = JsonSerializer.Deserialize<CnbExtensionsMirrorManifest>(manifestJson, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            var entry = manifest?.Packages?.FirstOrDefault(p =>
                p.PackageId.Equals(spec.PackageId, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(p.DownloadUrl)
                && !string.IsNullOrWhiteSpace(p.AssetName));

            if (entry is null)
            {
                statusProgress?.Report("CNB 镜像尚未收录该组件包，正在自动回退至 GitHub 官方源...");
                return null;
            }

            var safeFileName = Path.GetFileName(entry.AssetName);
            var tempFile = Path.Combine(tempDir, safeFileName);
            await DownloadWithProgressAsync(
                client,
                entry.DownloadUrl,
                tempFile,
                safeFileName,
                sourceLabel: "CNB 国内加速",
                settings.ResolvedDownloadThreadCount,
                statusProgress,
                ct).ConfigureAwait(false);

            var expectedSha = !string.IsNullOrWhiteSpace(entry.Sha256) ? entry.Sha256 : spec.ExpectedSha256;
            if (!string.IsNullOrWhiteSpace(expectedSha))
            {
                using var verifyStream = File.OpenRead(tempFile);
                var actualSha = Convert.ToHexString(await SHA256.HashDataAsync(verifyStream, ct).ConfigureAwait(false));
                if (!actualSha.Equals(expectedSha.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    statusProgress?.Report("CNB 镜像包 SHA-256 校验未通过，正在回退至 GitHub 官方源...");
                    try { File.Delete(tempFile); } catch { /* ignore */ }
                    return null;
                }
            }

            statusProgress?.Report($"正在解压并校验 {safeFileName}（CNB 国内镜像 {entry.TagName}）...");
            return ImportLocalPackageArchiveOrDll(spec.PackageId, tempFile);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            statusProgress?.Report("CNB 国内镜像连接超时或异常，正在自动回退至 GitHub 官方源...");
            return null;
        }
    }

    private static async Task DownloadWithProgressAsync(
        HttpClient client,
        string downloadUrl,
        string tempFile,
        string assetName,
        string sourceLabel,
        int threadCount,
        IProgress<string>? statusProgress,
        CancellationToken ct)
    {
        var progAdapter = new Progress<ParallelDownloadProgress>(p =>
        {
            var mbDone = p.BytesReceived / (1024d * 1024d);
            var mbSpeed = p.BytesPerSecond / (1024d * 1024d);
            if (p.TotalBytes is > 0)
            {
                var mbTotal = p.TotalBytes.Value / (1024d * 1024d);
                statusProgress?.Report($"[{sourceLabel}] 正在下载 {assetName} ({mbDone:0.1} / {mbTotal:0.1} MB · {mbSpeed:0.1} MB/s)...");
            }
            else
            {
                statusProgress?.Report($"[{sourceLabel}] 正在下载 {assetName} ({mbDone:0.1} MB)...");
            }
        });

        await ParallelHttpDownloader.DownloadToFileAsync(
            client,
            downloadUrl,
            tempFile,
            threadCount: threadCount,
            progress: progAdapter,
            ct: ct).ConfigureAwait(false);
    }

    internal static (string RequestUrl, string? TagPrefix, string RepoWebUrl) ParseGitHubReleaseEndpoint(
        string apiUrl,
        string fallbackUpstreamRepoUrl)
    {
        var requestUrl = apiUrl.Trim();
        string? tagPrefix = null;
        var hashIndex = requestUrl.IndexOf('#');
        if (hashIndex >= 0)
        {
            var fragment = requestUrl[(hashIndex + 1)..];
            requestUrl = requestUrl[..hashIndex];
            const string prefixKey = "tag-prefix=";
            if (fragment.StartsWith(prefixKey, StringComparison.OrdinalIgnoreCase))
            {
                tagPrefix = Uri.UnescapeDataString(fragment[prefixKey.Length..].Trim());
                if (string.IsNullOrWhiteSpace(tagPrefix))
                {
                    tagPrefix = null;
                }
            }
        }

        var repoWebUrl = fallbackUpstreamRepoUrl;
        var m = Regex.Match(requestUrl, @"^https://api\.github\.com/repos/([^/]+/[^/]+)/", RegexOptions.IgnoreCase);
        if (m.Success)
        {
            repoWebUrl = $"https://github.com/{m.Groups[1].Value}";
        }

        return (requestUrl, tagPrefix, repoWebUrl);
    }

    private static List<JsonElement> SelectCandidateGitHubReleases(JsonElement root, string? tagPrefix)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            return [root];
        }

        var stable = new List<JsonElement>();
        var prereleases = new List<JsonElement>();
        if (root.ValueKind != JsonValueKind.Array)
        {
            return stable;
        }

        foreach (var rel in root.EnumerateArray())
        {
            if (rel.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (rel.TryGetProperty("draft", out var draftEl) && draftEl.ValueKind == JsonValueKind.True)
            {
                continue;
            }

            var tagName = rel.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() : null;
            if (!string.IsNullOrWhiteSpace(tagPrefix)
                && (string.IsNullOrWhiteSpace(tagName)
                    || !tagName.StartsWith(tagPrefix, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var isPrerelease = rel.TryGetProperty("prerelease", out var preEl) && preEl.ValueKind == JsonValueKind.True;
            if (isPrerelease)
            {
                prereleases.Add(rel);
            }
            else
            {
                stable.Add(rel);
            }
        }

        stable.AddRange(prereleases);
        return stable;
    }

    internal static async Task<(string? AssetName, string? DownloadUrl)> TryResolveGitHubReleaseViaWebAsync(
        HttpClient client,
        string upstreamRepoUrl,
        CancellationToken ct,
        string? tagPrefix = null)
    {
        if (string.IsNullOrWhiteSpace(upstreamRepoUrl))
        {
            return (null, null);
        }

        var trimmedRepo = upstreamRepoUrl.Trim().TrimEnd('/');
        var pageUrl = string.IsNullOrWhiteSpace(tagPrefix)
            ? $"{trimmedRepo}/releases/latest"
            : $"{trimmedRepo}/releases";

        using var latestReq = new HttpRequestMessage(HttpMethod.Get, pageUrl);
        using var latestResp = await client.SendAsync(latestReq, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        if (!latestResp.IsSuccessStatusCode)
        {
            return (null, null);
        }

        var finalUri = latestResp.RequestMessage?.RequestUri?.ToString() ?? string.Empty;
        var html = await latestResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        string? resolvedTag = null;
        if (string.IsNullOrWhiteSpace(tagPrefix))
        {
            var tagMatch = Regex.Match(finalUri, @"/releases/tag/([^/?#]+)", RegexOptions.IgnoreCase);
            if (!tagMatch.Success)
            {
                tagMatch = Regex.Match(html, @"/releases/tag/([^""'/?#\s>]+)", RegexOptions.IgnoreCase);
            }

            if (tagMatch.Success)
            {
                resolvedTag = Uri.UnescapeDataString(tagMatch.Groups[1].Value);
            }
        }
        else
        {
            foreach (Match m in Regex.Matches(html, @"/releases/tag/([^""'/?#\s>]+)", RegexOptions.IgnoreCase))
            {
                var candidate = Uri.UnescapeDataString(m.Groups[1].Value);
                if (candidate.StartsWith(tagPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    resolvedTag = candidate;
                    break;
                }
            }
        }

        var assetHtml = html;
        if (!string.IsNullOrWhiteSpace(resolvedTag))
        {
            var expandedUrl = $"{trimmedRepo}/releases/expanded_assets/{Uri.EscapeDataString(resolvedTag)}";
            try
            {
                using var expResp = await client.GetAsync(expandedUrl, ct).ConfigureAwait(false);
                if (expResp.IsSuccessStatusCode)
                {
                    var expanded = await expResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    assetHtml = string.IsNullOrWhiteSpace(tagPrefix) ? html + "\n" + expanded : expanded;
                }
            }
            catch
            {
                // Fall back to links already present in release page HTML.
            }
        }
        else if (!string.IsNullOrWhiteSpace(tagPrefix))
        {
            return (null, null);
        }

        var tuples = new List<(string Name, string Url)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Regex.Matches(assetHtml, @"href=[""'](/[^""']+/releases/download/([^""'/?#]+)/([^""'/?#]+))[""']", RegexOptions.IgnoreCase))
        {
            var relUrl = WebUtilityDecodeHref(m.Groups[1].Value);
            var linkTag = Uri.UnescapeDataString(m.Groups[2].Value);
            var assetName = Uri.UnescapeDataString(m.Groups[3].Value);
            if (!string.IsNullOrWhiteSpace(tagPrefix)
                && !linkTag.StartsWith(tagPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var fullUrl = "https://github.com" + relUrl;
            if (seen.Add(fullUrl))
            {
                tuples.Add((assetName, fullUrl));
            }
        }

        return SelectBestReleaseAsset(tuples);
    }

    private static string WebUtilityDecodeHref(string rawHref) =>
        rawHref.Replace("&amp;", "&", StringComparison.Ordinal);

    public void WritePackageLicenseNotice(UpstreamPackageSpec spec, string? targetDir = null)
    {
        var pkgDir = targetDir ?? GetPackageDirectory(spec.PackageId);
        Directory.CreateDirectory(pkgDir);
        Directory.CreateDirectory(LicensesRoot);

        var sb = new StringBuilder();
        sb.AppendLine($"Component: {spec.DisplayName} ({spec.PackageId})");
        sb.AppendLine($"Author / Upstream: {spec.UpstreamAuthor}");
        sb.AppendLine($"Repository: {spec.UpstreamRepoUrl}");
        sb.AppendLine($"License: {spec.LicenseName}");
        sb.AppendLine(new string('-', 72));
        sb.AppendLine(spec.RequiredAttributionNotice);

        var text = sb.ToString();
        var utf8NoBom = new UTF8Encoding(false);
        File.WriteAllText(Path.Combine(pkgDir, "LICENSE-NOTICE.txt"), text, utf8NoBom);
        File.WriteAllText(Path.Combine(LicensesRoot, $"{spec.PackageId}-NOTICE.txt"), text, utf8NoBom);
    }

    public static string GetCombinedThirdPartyNoticesText()
    {
        var sb = new StringBuilder();
        sb.AppendLine("Project Bunny DX12 Mod Manager — 图形增强扩展上游开源组件声明");
        sb.AppendLine("Third-Party Open-Source & Aggregate Component Notices");
        sb.AppendLine(new string('=', 76));
        sb.AppendLine("说明：管理器本体不包含、不静态混编、也不分发任何 NVIDIA/AMD/Intel 专有二进制或闭源二次打包文件。");
        sb.AppendLine("所有外部图形插件均作为独立聚合组件（Independent Aggregate）在隔离支架目录运行，各自受其上游开源许可协议约束：");
        sb.AppendLine();

        foreach (var pkg in GetBuiltInPackages())
        {
            sb.AppendLine($"■ {pkg.DisplayName}");
            sb.AppendLine($"  作者 / 上游: {pkg.UpstreamAuthor}");
            sb.AppendLine($"  项目地址   : {pkg.UpstreamRepoUrl}");
            sb.AppendLine($"  许可协议   : {pkg.LicenseName}");
            sb.AppendLine($"  署名声明   : {pkg.RequiredAttributionNotice}");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static void ExtractSharpCompressArchive(string archivePath, string destinationDir)
    {
        var rootFull = Path.GetFullPath(destinationDir + Path.DirectorySeparatorChar);
        using var archive = ArchiveFactory.OpenArchive(archivePath);
        foreach (var entry in archive.Entries)
        {
            if (entry.IsDirectory || string.IsNullOrWhiteSpace(entry.Key))
            {
                continue;
            }

            var safeRel = entry.Key.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            var fullDest = Path.GetFullPath(Path.Combine(destinationDir, safeRel));
            if (!fullDest.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(fullDest)!);
            entry.WriteToFile(fullDest, new ExtractionOptions { ExtractFullPath = false, Overwrite = true });
        }
    }

    private static void ExtractZipOrSfxArchive(string archivePath, string destinationDir)
    {
        var rootFull = Path.GetFullPath(destinationDir + Path.DirectorySeparatorChar);
        using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var zip = OpenZipOrSfxStream(fs);

        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            var safeRel = entry.FullName.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            var fullDest = Path.GetFullPath(Path.Combine(destinationDir, safeRel));
            if (!fullDest.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(fullDest)!);
            entry.ExtractToFile(fullDest, overwrite: true);
        }
    }

    /// <summary>
    /// Many upstream archives wrap all release files inside a single top-level folder
    /// (e.g. "DLSS5-Optimised/" or "AMDNR-v0.3.5/"). Flattening that wrapper keeps all
    /// companion DLLs (nvngx.dll_dlssnr.dll, LmxxfNrRuntime.dll, OptiScaler.ini, shaders)
    /// side-by-side at the package root!
    /// </summary>
    private static void FlattenSingleTopFolderIfNeeded(string pkgDir, UpstreamPackageSpec spec)
    {
        if (spec.ExpectedRelativeFiles.All(rel => File.Exists(Path.Combine(pkgDir, rel))))
        {
            return;
        }

        for (var depth = 0; depth < 2; depth++)
        {
            var topFiles = Directory.GetFiles(pkgDir);
            var topDirs = Directory.GetDirectories(pkgDir);
            if (topFiles.Length != 0 || topDirs.Length != 1)
            {
                break;
            }

            var singleSub = topDirs[0];
            foreach (var file in Directory.GetFiles(singleSub))
            {
                File.Move(file, Path.Combine(pkgDir, Path.GetFileName(file)), overwrite: true);
            }
            foreach (var subDir in Directory.GetDirectories(singleSub))
            {
                var targetSub = Path.Combine(pkgDir, Path.GetFileName(subDir));
                if (Directory.Exists(targetSub))
                {
                    Directory.Delete(targetSub, recursive: true);
                }
                Directory.Move(subDir, targetSub);
            }
            Directory.Delete(singleSub, recursive: true);

            if (spec.ExpectedRelativeFiles.All(rel => File.Exists(Path.Combine(pkgDir, rel))))
            {
                return;
            }
        }
    }

    private static void EnsureExpectedCoreFilesAtRoot(string pkgDir, UpstreamPackageSpec spec)
    {
        foreach (var expectedRel in spec.ExpectedRelativeFiles)
        {
            var expectedPath = Path.Combine(pkgDir, expectedRel);
            if (File.Exists(expectedPath))
            {
                continue;
            }

            var fileName = Path.GetFileName(expectedRel);
            var nested = Directory.EnumerateFiles(pkgDir, fileName, SearchOption.AllDirectories)
                .OrderBy(p => p.Length)
                .FirstOrDefault();

            if (!string.IsNullOrWhiteSpace(nested))
            {
                var nestedDir = Path.GetDirectoryName(nested)!;
                // Copy sibling runtime files from the binary subfolder to package root so companion DLLs stay paired.
                foreach (var sibling in Directory.GetFiles(nestedDir))
                {
                    var dst = Path.Combine(pkgDir, Path.GetFileName(sibling));
                    if (!File.Exists(dst))
                    {
                        File.Copy(sibling, dst, overwrite: false);
                    }
                }
            }
        }
    }

    private static IReadOnlyList<(string ExpectedRelativePath, string AssetName, string Url)>? MatchAllExpectedLooseAssets(
        UpstreamPackageSpec spec,
        IReadOnlyList<(string Name, string Url)> assets)
    {
        if (spec.ExpectedRelativeFiles.Count <= 1 || assets.Count == 0)
        {
            return null;
        }

        var matched = new List<(string ExpectedRelativePath, string AssetName, string Url)>();
        foreach (var expected in spec.ExpectedRelativeFiles)
        {
            var expectedLeaf = Path.GetFileName(expected);
            var hit = assets.FirstOrDefault(a =>
                Path.GetFileName(a.Name).Equals(expectedLeaf, StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrWhiteSpace(hit.Url))
            {
                return null;
            }
            matched.Add((expected, hit.Name, hit.Url));
        }

        return matched;
    }

    private async Task<ModOperationResult> DownloadLooseReleaseAssetsAsync(
        HttpClient client,
        UpstreamPackageSpec spec,
        IReadOnlyList<(string ExpectedRelativePath, string AssetName, string Url)> matchedAssets,
        AppSettings settings,
        IProgress<string>? statusProgress,
        CancellationToken ct)
    {
        var pkgDir = GetPackageDirectory(spec.PackageId);
        if (Directory.Exists(pkgDir))
        {
            try { Directory.Delete(pkgDir, recursive: true); } catch { }
        }
        Directory.CreateDirectory(pkgDir);

        foreach (var (expectedRel, assetName, url) in matchedAssets)
        {
            var destPath = Path.Combine(pkgDir, expectedRel);
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            await DownloadWithProgressAsync(
                client,
                url,
                destPath,
                assetName,
                sourceLabel: "GitHub / 官方源",
                settings.ResolvedDownloadThreadCount,
                statusProgress,
                ct).ConfigureAwait(false);

            var ext = Path.GetExtension(destPath).ToLowerInvariant();
            if (ext is ".dll" or ".addon64" or ".asi")
            {
                var peCheck = DllInjectionService.ValidatePeFile(destPath);
                if (!peCheck.IsValid)
                {
                    return new ModOperationResult(false, $"下载的组件校验未通过（{assetName}）：{peCheck.Message}");
                }
            }
        }

        WritePackageLicenseNotice(spec, pkgDir);
        if (!IsPackageInstalled(spec.PackageId))
        {
            return new ModOperationResult(false, $"未能完整下载组件「{spec.DisplayName}」所需的全部文件。");
        }

        return new ModOperationResult(true, $"已在线下载并安装组件「{spec.DisplayName}」（共 {matchedAssets.Count} 个核心文件）。");
    }

    private static string? SafeFindFile(string rootDir, string fileName, int maxDepth)
    {
        var list = new List<string>();
        CollectMatchingFilesBounded(rootDir, fileName, maxDepth, maxMatches: 1, list);
        return list.FirstOrDefault();
    }

    private static void CollectMatchingFilesBounded(
        string currentDir,
        string targetFileName,
        int maxDepth,
        int maxMatches,
        List<string> results,
        int currentDepth = 0)
    {
        if (results.Count >= maxMatches || currentDepth > maxDepth || !Directory.Exists(currentDir))
        {
            return;
        }

        try
        {
            var direct = Path.Combine(currentDir, targetFileName);
            if (File.Exists(direct))
            {
                results.Add(direct);
                if (results.Count >= maxMatches)
                {
                    return;
                }
            }

            if (currentDepth == maxDepth)
            {
                return;
            }

            foreach (var sub in Directory.EnumerateDirectories(currentDir))
            {
                var name = Path.GetFileName(sub);
                if (name.StartsWith(".", StringComparison.Ordinal)
                    || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Windows", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                CollectMatchingFilesBounded(sub, targetFileName, maxDepth, maxMatches, results, currentDepth + 1);
                if (results.Count >= maxMatches)
                {
                    return;
                }
            }
        }
        catch
        {
            // Ignore unreadable directories.
        }
    }

    private static ZipArchive OpenZipOrSfxStream(FileStream fs)
    {
        ZipArchive? direct = null;
        try
        {
            direct = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: true);
            // Force Central Directory validation inside the try block:
            // .NET ZipArchive reads EOCD in the ctor and lazily parses CD on .Entries access,
            // so SFX executables (like ReShade_Setup_*_Addon.exe) only throw here when CD offsets are relative to the embedded PK header.
            if (direct.Entries.Count > 0)
            {
                return direct;
            }

            direct.Dispose();
        }
        catch (InvalidDataException)
        {
            direct?.Dispose();
        }

        fs.Position = 0;
        var bytes = new byte[fs.Length];
        fs.ReadExactly(bytes);
        for (var i = 64; i <= bytes.Length - 22; i++)
        {
            if (bytes[i] == 0x50 && bytes[i + 1] == 0x4B && bytes[i + 2] == 0x03 && bytes[i + 3] == 0x04)
            {
                try
                {
                    var slice = new MemoryStream(bytes, i, bytes.Length - i, writable: false);
                    var archive = new ZipArchive(slice, ZipArchiveMode.Read, leaveOpen: false);
                    if (archive.Entries.Count > 0)
                    {
                        return archive;
                    }
                    archive.Dispose();
                }
                catch
                {
                    // Continue scanning next PK signature.
                }
            }
        }

        throw new InvalidDataException("所选文件不是有效的压缩包或自解压安装包。");
    }
}
