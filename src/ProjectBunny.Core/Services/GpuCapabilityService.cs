using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using ProjectBunny.Core.Models;

namespace ProjectBunny.Core.Services;

public sealed class GpuCapabilityService
{
    public const uint VendorNvidia = 0x10DE;
    public const uint VendorAmd = 0x1002;
    public const uint VendorIntel = 0x8086;
    public const uint VendorMicrosoftBasic = 0x1414;

    public const string RouteNvidiaNativeOptiScaler = "nvidia-native-optiscaler-dlss5";
    public const string RouteNvidiaOptiScalerF5 = "nvidia-optiscaler-f5-dlssnr";
    public const string RouteNvidiaRenoDxDlss5 = "nvidia-renodx-dlss5";
    public const string RouteNvidiaReshadeFeeder = "nvidia-reshade-feeder-dlss5";
    public const string RouteAmdNativeAmdnr = "amd-native-amdnr-optiscaler";
    public const string RouteAmdReshadeOpenNr = "amd-reshade-opennr";
    public const string RouteAmdOpenNrReShade = "amd-opennr-reshade";
    public const string RouteAmdDlssnrReShade = "amd-dlssnr-reshade";
    public const string RouteAmdDanielBlnc = "amd-danielblnc-hip";

    private const uint DxgiAdapterFlagSoftware = 2;
    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);

    private static readonly Guid IidIdxgiFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(in Guid riid, out IntPtr ppFactory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Delegate(IntPtr factory, uint adapterIndex, out IntPtr ppAdapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1Delegate(IntPtr adapter, out DxgiAdapterDesc1 desc);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public int AdapterLuidLow;
        public int AdapterLuidHigh;
        public uint Flags;
    }

    public GpuCapabilityReport DetectSystemCapabilities()
    {
        var driverVersions = ReadRegistryDisplayDriverVersions();
        var rawAdapters = EnumerateDxgiAdapters(driverVersions);
        return BuildCapabilityReport(rawAdapters);
    }

    public static DetectedGpuAdapter ClassifyAdapter(
        string? rawName,
        uint vendorId,
        uint deviceId,
        ulong dedicatedVramBytes,
        bool isSoftwareAdapter,
        string? driverVersion = null)
    {
        var name = (rawName ?? string.Empty).Trim();
        var upper = name.ToUpperInvariant();

        var vendor = vendorId switch
        {
            VendorNvidia => GpuVendor.Nvidia,
            VendorAmd => GpuVendor.Amd,
            VendorIntel => GpuVendor.Intel,
            _ when upper.Contains("NVIDIA", StringComparison.Ordinal) || upper.Contains("GEFORCE", StringComparison.Ordinal) => GpuVendor.Nvidia,
            _ when upper.Contains("AMD", StringComparison.Ordinal) || upper.Contains("RADEON", StringComparison.Ordinal) => GpuVendor.Amd,
            _ when upper.Contains("INTEL", StringComparison.Ordinal) => GpuVendor.Intel,
            _ => GpuVendor.Unknown
        };

        var tier = vendor switch
        {
            GpuVendor.Nvidia => ClassifyNvidiaTier(upper, deviceId),
            GpuVendor.Amd => ClassifyAmdTier(upper, deviceId, dedicatedVramBytes),
            GpuVendor.Intel => ClassifyIntelTier(upper, dedicatedVramBytes),
            _ => GpuArchitectureTier.Unknown
        };

        return new DetectedGpuAdapter(
            string.IsNullOrEmpty(name) ? $"GPU (0x{vendorId:X4}:0x{deviceId:X4})" : name,
            vendorId,
            deviceId,
            dedicatedVramBytes,
            isSoftwareAdapter || vendorId == VendorMicrosoftBasic,
            driverVersion,
            vendor,
            tier);
    }

    public static GpuCapabilityReport BuildCapabilityReport(IReadOnlyList<DetectedGpuAdapter> adapters)
    {
        var hardware = adapters
            .Where(a => !a.IsSoftwareAdapter)
            .OrderByDescending(GetDiscretePriorityScore)
            .ThenByDescending(a => a.DedicatedVideoMemoryBytes)
            .ToList();

        if (hardware.Count == 0)
        {
            return new GpuCapabilityReport(
                PrimaryAdapter: adapters.FirstOrDefault(),
                AllAdapters: adapters,
                IsHybridMultiGpu: false,
                SupportsDlss5: false,
                RecommendedRouteId: string.Empty,
                SummaryZh: "未能通过 DXGI 识别到可用硬件显卡。",
                SummaryEn: "No hardware GPU adapter was detected via DXGI.",
                Advisories: ["请确认显卡驱动已正常安装。"]);
        }

        var primary = hardware[0];
        var hasIntegrated = hardware.Any(a =>
            a.Tier == GpuArchitectureTier.IntelIntegrated
            || (a.Vendor == GpuVendor.Amd && a.DedicatedVideoMemoryBytes < 2UL * 1024 * 1024 * 1024));
        var hasDiscrete = hardware.Any(a => a.DedicatedVideoMemoryBytes >= 4UL * 1024 * 1024 * 1024);
        var isHybrid = hardware.Count >= 2 && hasIntegrated && hasDiscrete;

        var advisories = new List<string>();
        if (isHybrid)
        {
            advisories.Add("检测到双显卡（核显 + 独显）环境：请在「Windows 设置 → 系统 → 屏幕 → 图形」中将 ZenlessZoneZero.exe 显式指定为「高性能独显」，否则图形钩子可能挂到核显导致不生效。");
        }

        var (supports, routeId, zh, en) = EvaluatePrimarySupport(primary, advisories);
        return new GpuCapabilityReport(
            primary,
            adapters,
            isHybrid,
            supports,
            routeId,
            zh,
            en,
            advisories);
    }

    private static (bool Supports, string RouteId, string SummaryZh, string SummaryEn) EvaluatePrimarySupport(
        DetectedGpuAdapter gpu,
        List<string> advisories)
    {
        if (gpu.Vendor == GpuVendor.Nvidia)
        {
            CheckNvidiaDriverAdvisory(gpu.DriverVersion, advisories);
        }

        switch (gpu.Tier)
        {
            case GpuArchitectureTier.NvidiaBlackwellRtx50:
                return (
                    true,
                    RouteNvidiaOptiScalerF5,
                    $"已识别 {gpu.Name}（Blackwell / sm_120，{gpu.DedicatedVramGiB} GB）— 原生支持 DLSS 5 神经渲染，推荐走 OptiScaler F5 多遍神经渲染路线。",
                    $"Detected {gpu.Name} (Blackwell / sm_120, {gpu.DedicatedVramGiB} GB) — native DLSS 5 support; OptiScaler F5 Multi-pass route recommended.");

            case GpuArchitectureTier.NvidiaAdaRtx40:
                advisories.Add("RTX 40 系（Ada / sm_89）具备原生 FP8 硬件加速，但运行 DLSS 5 NR 需在本地导入兼容 sm_89 的神经渲染运行库。");
                return (
                    true,
                    RouteNvidiaOptiScalerF5,
                    $"已识别 {gpu.Name}（Ada Lovelace / sm_89，{gpu.DedicatedVramGiB} GB）— 支持 FP8 神经渲染，推荐走 OptiScaler F5 多遍神经渲染路线（需导入 sm_89 适配运行库）。",
                    $"Detected {gpu.Name} (Ada / sm_89, {gpu.DedicatedVramGiB} GB) — native FP8 available; OptiScaler F5 Multi-pass route recommended (requires user-supplied sm_89 NR runtime).");

            case GpuArchitectureTier.NvidiaAmpereRtx30:
                advisories.Add("RTX 30 系（Ampere / sm_86）无原生 FP8，采用 FP16 计算模拟，建议在插件面板适当调低 NR 分辨率比例以兼顾帧率。");
                return (
                    true,
                    RouteNvidiaOptiScalerF5,
                    $"已识别 {gpu.Name}（Ampere / sm_86，{gpu.DedicatedVramGiB} GB）— 受限支持（FP16 模拟，需导入 sm_86 适配运行库）。",
                    $"Detected {gpu.Name} (Ampere / sm_86, {gpu.DedicatedVramGiB} GB) — supported via FP16 fallback (requires user-supplied sm_86 NR runtime).");

            case GpuArchitectureTier.NvidiaTuringRtx20:
                advisories.Add("RTX 20 系（Turing / sm_75）张量算力有限且无 FP8，开启神经渲染帧率开销较大，仅建议高配型号体验。");
                return (
                    true,
                    RouteNvidiaOptiScalerF5,
                    $"已识别 {gpu.Name}（Turing / sm_75，{gpu.DedicatedVramGiB} GB）— 受限支持（速度较慢，需导入 sm_75 适配运行库）。",
                    $"Detected {gpu.Name} (Turing / sm_75, {gpu.DedicatedVramGiB} GB) — limited support (high GPU cost; requires user-supplied sm_75 NR runtime).");

            case GpuArchitectureTier.NvidiaLegacyUnsupported:
                return (
                    false,
                    string.Empty,
                    $"已识别 {gpu.Name} — GTX 16 / 10 系及更早架构无 Tensor Core 张量核心，硬件不支持 DLSS 5 神经渲染（仍可正常使用普通 ReShade 滤镜与附加 DLL 注入）。",
                    $"Detected {gpu.Name} — GTX 16/10 and older GPUs lack Tensor Cores and cannot run DLSS 5 Neural Rendering (standard ReShade & extra DLL injection remain available).");

            case GpuArchitectureTier.AmdRdna4Rx9000:
                return (
                    true,
                    RouteAmdNativeAmdnr,
                    $"已识别 {gpu.Name}（RDNA 4 / gfx1200，{gpu.DedicatedVramGiB} GB）— 具备 RDNA 4 WMMA 硬件矩阵加速，推荐走 AMDNR (OptiScaler + fakenvapi) 原生管线路线。",
                    $"Detected {gpu.Name} (RDNA 4 / gfx1200, {gpu.DedicatedVramGiB} GB) — RDNA 4 WMMA hardware acceleration available; AMDNR Native route recommended.");

            case GpuArchitectureTier.AmdRdna3Rx7000:
                advisories.Add("RDNA 3（RX 7000 系）建议使用 AMDNR 0.3.3+ 的 RDNA 3 后端或开启异步交错（Guided interleave）以稳定高帧率。");
                return (
                    true,
                    RouteAmdNativeAmdnr,
                    $"已识别 {gpu.Name}（RDNA 3 / gfx1100，{gpu.DedicatedVramGiB} GB）— 支持 AMD 神经渲染，推荐走 AMDNR 原生管线路线（或 OpenNR-ReShade 兼容路线）。",
                    $"Detected {gpu.Name} (RDNA 3 / gfx1100, {gpu.DedicatedVramGiB} GB) — supported via AMDNR Native route (or OpenNR-ReShade fallback).");

            case GpuArchitectureTier.AmdRdna2Rx6000:
                advisories.Add("RDNA 2（RX 6000 系）缺少 WMMA 矩阵指令，神经渲染计算负载较高，优先建议尝试 OpenNR-ReShade 或轻量超分配置。");
                return (
                    true,
                    RouteAmdReshadeOpenNr,
                    $"已识别 {gpu.Name}（RDNA 2，{gpu.DedicatedVramGiB} GB）— 受限支持，推荐走 OpenNR-ReShade 兼容路线。",
                    $"Detected {gpu.Name} (RDNA 2, {gpu.DedicatedVramGiB} GB) — limited support; OpenNR-ReShade route recommended.");

            case GpuArchitectureTier.IntelArc:
                advisories.Add("Intel Arc 独显可通过 OptiScaler + XeSS 路线桥接超分；神经渲染需社区兼容后端。");
                return (
                    true,
                    RouteAmdReshadeOpenNr,
                    $"已识别 {gpu.Name}（Intel Arc，{gpu.DedicatedVramGiB} GB）— 推荐使用 OptiScaler / ReShade 兼容路线。",
                    $"Detected {gpu.Name} (Intel Arc, {gpu.DedicatedVramGiB} GB) — OptiScaler / ReShade compatibility route recommended.");

            default:
                return (
                    false,
                    string.Empty,
                    $"已识别 {gpu.Name}（{gpu.DedicatedVramGiB} GB）— 暂未匹配到受支持的 DLSS 5 硬件加速架构，仍可使用通用 DLL 注入与标准 ReShade。",
                    $"Detected {gpu.Name} ({gpu.DedicatedVramGiB} GB) — unsupported architecture for DLSS 5 Neural Rendering; generic DLL injection remains available.");
        }
    }

    private static void CheckNvidiaDriverAdvisory(string? driverVersion, List<string> advisories)
    {
        var nvBranch = TryParseNvidiaMarketingVersion(driverVersion);
        if (nvBranch is null)
        {
            return;
        }

        if (nvBranch.Value >= 616.64m)
        {
            advisories.Add($"当前 NVIDIA 驱动版本约 {nvBranch.Value:0.00}（>= 616.64）：新版驱动变更了 NGX 神经渲染分发接口，请优先使用新版消费端（如 DFC 7+ 或最新 OptiScaler-DLSS5），切勿混用旧版插件以免闪烁或崩溃。");
        }
    }

    public static decimal? TryParseNvidiaMarketingVersion(string? rawDriver)
    {
        if (string.IsNullOrWhiteSpace(rawDriver))
        {
            return null;
        }

        var trimmed = rawDriver.Trim();
        // Direct marketing format like "616.64" or "572.16"
        if (Regex.IsMatch(trimmed, @"^\d{3}\.\d{2}$")
            && decimal.TryParse(trimmed, NumberStyles.Number, CultureInfo.InvariantCulture, out var direct))
        {
            return direct;
        }

        // Windows WDDM format like "32.0.15.7216" -> last two segments "15" + "7216" => "572.16", or "32.0.16.1664" => "616.64"
        var parts = trimmed.Split('.');
        if (parts.Length == 4
            && parts[2].Length >= 2
            && parts[3].Length == 4)
        {
            var combined = string.Concat(parts[2][^1], parts[3]); // e.g. '6' + "1664" = "61664"
            if (int.TryParse(combined, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fiveDigits)
                && fiveDigits is >= 40000 and <= 99999)
            {
                return fiveDigits / 100m;
            }
        }

        return null;
    }

    private static int GetDiscretePriorityScore(DetectedGpuAdapter a) => a.Tier switch
    {
        GpuArchitectureTier.NvidiaBlackwellRtx50 => 100,
        GpuArchitectureTier.AmdRdna4Rx9000 => 98,
        GpuArchitectureTier.NvidiaAdaRtx40 => 95,
        GpuArchitectureTier.AmdRdna3Rx7000 => 92,
        GpuArchitectureTier.NvidiaAmpereRtx30 => 88,
        GpuArchitectureTier.AmdRdna2Rx6000 => 84,
        GpuArchitectureTier.NvidiaTuringRtx20 => 80,
        GpuArchitectureTier.IntelArc => 75,
        GpuArchitectureTier.NvidiaLegacyUnsupported => 60,
        GpuArchitectureTier.AmdLegacy => 55,
        GpuArchitectureTier.IntelIntegrated => 10,
        _ => 30
    };

    private static GpuArchitectureTier ClassifyNvidiaTier(string upperName, uint deviceId)
    {
        if (Regex.IsMatch(upperName, @"\bRTX\s*50\d{2}\b") || deviceId is >= 0x2B80 and <= 0x2FFF)
        {
            return GpuArchitectureTier.NvidiaBlackwellRtx50;
        }
        if (Regex.IsMatch(upperName, @"\bRTX\s*40\d{2}\b") || deviceId is >= 0x2680 and <= 0x28FF)
        {
            return GpuArchitectureTier.NvidiaAdaRtx40;
        }
        if (Regex.IsMatch(upperName, @"\bRTX\s*30\d{2}\b") || deviceId is >= 0x2200 and <= 0x25FF)
        {
            return GpuArchitectureTier.NvidiaAmpereRtx30;
        }
        if (Regex.IsMatch(upperName, @"\bRTX\s*20\d{2}\b") || upperName.Contains("TITAN RTX", StringComparison.Ordinal))
        {
            return GpuArchitectureTier.NvidiaTuringRtx20;
        }
        if (upperName.Contains("GTX", StringComparison.Ordinal) || upperName.Contains("GT ", StringComparison.Ordinal))
        {
            return GpuArchitectureTier.NvidiaLegacyUnsupported;
        }
        return deviceId >= 0x1E00 ? GpuArchitectureTier.NvidiaTuringRtx20 : GpuArchitectureTier.NvidiaLegacyUnsupported;
    }

    private static GpuArchitectureTier ClassifyAmdTier(string upperName, uint deviceId, ulong vramBytes)
    {
        if (Regex.IsMatch(upperName, @"\bRX\s*90\d{2}\b") || deviceId is >= 0x7550 and <= 0x75FF)
        {
            return GpuArchitectureTier.AmdRdna4Rx9000;
        }
        if (Regex.IsMatch(upperName, @"\bRX\s*7\d{3}\b")
            || upperName.Contains("780M", StringComparison.Ordinal)
            || upperName.Contains("890M", StringComparison.Ordinal)
            || deviceId is >= 0x7440 and <= 0x74FF)
        {
            return GpuArchitectureTier.AmdRdna3Rx7000;
        }
        if (Regex.IsMatch(upperName, @"\bRX\s*6\d{3}\b") || deviceId is >= 0x73A0 and <= 0x743F)
        {
            return GpuArchitectureTier.AmdRdna2Rx6000;
        }
        return vramBytes < 2UL * 1024 * 1024 * 1024
            ? GpuArchitectureTier.AmdLegacy
            : GpuArchitectureTier.AmdLegacy;
    }

    private static GpuArchitectureTier ClassifyIntelTier(string upperName, ulong vramBytes)
    {
        if (upperName.Contains("ARC", StringComparison.Ordinal)
            && (Regex.IsMatch(upperName, @"\b[AB]\d{3}\b") || vramBytes >= 4UL * 1024 * 1024 * 1024))
        {
            return GpuArchitectureTier.IntelArc;
        }
        return GpuArchitectureTier.IntelIntegrated;
    }

    private static List<DetectedGpuAdapter> EnumerateDxgiAdapters(IReadOnlyDictionary<uint, string> driverByVendor)
    {
        var list = new List<DetectedGpuAdapter>();
        if (!OperatingSystem.IsWindows())
        {
            return list;
        }

        IntPtr factory = IntPtr.Zero;
        try
        {
            var hr = CreateDXGIFactory1(in IidIdxgiFactory1, out factory);
            if (hr < 0 || factory == IntPtr.Zero)
            {
                return list;
            }

            // IDXGIFactory1::EnumAdapters1 is vtable slot 12 (IUnknown 0..2, IDXGIObject 3..6, IDXGIFactory 7..11, EnumAdapters1 = 12)
            var factoryVtbl = Marshal.ReadIntPtr(factory);
            var enumAdaptersPtr = Marshal.ReadIntPtr(factoryVtbl, 12 * IntPtr.Size);
            var enumAdapters1 = Marshal.GetDelegateForFunctionPointer<EnumAdapters1Delegate>(enumAdaptersPtr);

            for (uint index = 0; index < 16; index++)
            {
                var enumHr = enumAdapters1(factory, index, out var adapter);
                if (enumHr == DxgiErrorNotFound || enumHr < 0 || adapter == IntPtr.Zero)
                {
                    break;
                }

                try
                {
                    // IDXGIAdapter1::GetDesc1 is vtable slot 10 (IUnknown 0..2, IDXGIObject 3..6, IDXGIAdapter 7..9, GetDesc1 = 10)
                    var adapterVtbl = Marshal.ReadIntPtr(adapter);
                    var getDesc1Ptr = Marshal.ReadIntPtr(adapterVtbl, 10 * IntPtr.Size);
                    var getDesc1 = Marshal.GetDelegateForFunctionPointer<GetDesc1Delegate>(getDesc1Ptr);

                    if (getDesc1(adapter, out var desc) >= 0)
                    {
                        var isSoftware = (desc.Flags & DxgiAdapterFlagSoftware) != 0;
                        driverByVendor.TryGetValue(desc.VendorId, out var driverVer);
                        list.Add(ClassifyAdapter(
                            desc.Description,
                            desc.VendorId,
                            desc.DeviceId,
                            desc.DedicatedVideoMemory.ToUInt64(),
                            isSoftware,
                            driverVer));
                    }
                }
                finally
                {
                    Marshal.Release(adapter);
                }
            }
        }
        catch
        {
            // Return whatever was enumerated safely.
        }
        finally
        {
            if (factory != IntPtr.Zero)
            {
                Marshal.Release(factory);
            }
        }

        return list;
    }

    private static Dictionary<uint, string> ReadRegistryDisplayDriverVersions()
    {
        var map = new Dictionary<uint, string>();
        if (!OperatingSystem.IsWindows())
        {
            return map;
        }

        try
        {
            using var baseKey = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (baseKey is null)
            {
                return map;
            }

            foreach (var subName in baseKey.GetSubKeyNames())
            {
                if (subName.Length != 4 || !char.IsDigit(subName[0]))
                {
                    continue;
                }

                using var sub = baseKey.OpenSubKey(subName);
                var drv = sub?.GetValue("DriverVersion") as string;
                var matchId = sub?.GetValue("MatchingDeviceId") as string;
                if (string.IsNullOrWhiteSpace(drv) || string.IsNullOrWhiteSpace(matchId))
                {
                    continue;
                }

                var m = Regex.Match(matchId, @"VEN_([0-9A-Fa-f]{4})", RegexOptions.IgnoreCase);
                if (m.Success && uint.TryParse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var ven))
                {
                    map[ven] = drv.Trim();
                }
            }
        }
        catch
        {
            // Ignore registry access restrictions.
        }

        return map;
    }
}
